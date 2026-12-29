using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed record MixedPlaylist(Guid Id, string Name, IReadOnlyList<TrackItem> Tracks);
public sealed record MixedPlaylistSummary(Guid Id, string Name, int TrackCount);

/// <summary>
/// Local, account-independent playlists. Reads never repair or replace data. Each mutation
/// rereads under an interprocess file lock, then atomically commits one complete document.
/// I/O and validation errors propagate to the caller so the UI can report a failed save.
/// </summary>
public sealed class MixedPlaylistStore
{
    public const int MaxNameLength = 80;
    private const int CurrentVersion = 1;
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <param name="path">Optional JSON file path for an isolated library or tests.</param>
    public MixedPlaylistStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(
            AppPaths.DataDirectory, "mixed-playlists.json"));
    }

    public IReadOnlyList<MixedPlaylist> List() => Read();

    /// <summary>Fast metadata-only list for menus; avoids materializing all TrackItem/ArtistRef objects.</summary>
    public IReadOnlyList<MixedPlaylistSummary> ListSummaries() => Load().Playlists
        .Select(p => new MixedPlaylistSummary(p.Id, p.Name, p.Tracks.Count))
        .ToList().AsReadOnly();

    public IReadOnlyList<MixedPlaylist> Read() => Load().Playlists
        .Select(p => new MixedPlaylist(p.Id, p.Name,
            Array.AsReadOnly(p.Tracks.Select(ToTrack).ToArray())))
        .ToList().AsReadOnly();

    /// <summary>Creation and optional first song are saved together, or neither is saved.</summary>
    public Guid Create(string name, TrackItem? firstTrack = null) =>
        Create(name, firstTrack is null ? Array.Empty<TrackItem>() : [firstTrack]);

    /// <summary>Atomic creation with zero or more initial songs (deduplicated in input order).</summary>
    public Guid Create(string name, IEnumerable<TrackItem> initialTracks)
    {
        name = ValidateName(name);
        ArgumentNullException.ThrowIfNull(initialTracks);
        var songs = PrepareUniqueSongs(initialTracks);
        return Change(document =>
        {
            EnsureUniqueName(document, name);
            var playlist = new StoredPlaylist { Id = Guid.NewGuid(), Name = name };
            playlist.Tracks.AddRange(songs);
            document.Playlists.Add(playlist);
            return (playlist.Id, true);
        });
    }

    public void Rename(Guid id, string name)
    {
        name = ValidateName(name);
        Change(document =>
        {
            var playlist = Find(document, id);
            EnsureUniqueName(document, name, id);
            var changed = playlist.Name != name;
            playlist.Name = name;
            return (true, changed);
        });
    }

    public void Delete(Guid id) => Change(document =>
    {
        document.Playlists.Remove(Find(document, id));
        return (true, true);
    });

    public bool AddTrack(Guid id, TrackItem track) => AddTracks(id, [track]).Added > 0;

    /// <summary>
    /// Validates all tracks upfront, then appends unique new tracks in a single lock + atomic commit.
    /// Zero disk writes when all tracks are already present.
    /// </summary>
    public (int Added, int Skipped) AddTracks(Guid id, IEnumerable<TrackItem> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var prepared = PrepareSongsWithCount(tracks, out int inputCount);
        if (inputCount == 0) return (0, 0);
        return Change(document =>
        {
            var playlist = Find(document, id);
            var existing = new HashSet<TrackKey>(playlist.Tracks.Count);
            foreach (var t in playlist.Tracks) existing.Add(Key(t));
            int added = 0;
            foreach (var (song, key) in prepared)
            {
                if (existing.Add(key))
                {
                    playlist.Tracks.Add(song);
                    added++;
                }
            }
            return ((added, inputCount - added), added > 0);
        });
    }

    public bool RemoveTrack(Guid id, TrackItem track) => RemoveTracks(id, [track]) > 0;

    /// <summary>Removes all matching tracks in a single lock + atomic commit. Zero writes on no-op.</summary>
    public int RemoveTracks(Guid id, IEnumerable<TrackItem> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var removeKeys = new HashSet<TrackKey>();
        foreach (var track in tracks) removeKeys.Add(Key(FromTrack(track)));
        if (removeKeys.Count == 0) return 0;
        return Change(document =>
        {
            var playlist = Find(document, id);
            int removed = playlist.Tracks.RemoveAll(t => removeKeys.Contains(Key(t)));
            return (removed, removed > 0);
        });
    }

    private static List<StoredTrack> PrepareUniqueSongs(IEnumerable<TrackItem> tracks)
    {
        var seen = new HashSet<TrackKey>();
        var list = new List<StoredTrack>();
        foreach (var track in tracks)
        {
            var song = FromTrack(track);
            if (seen.Add(Key(song))) list.Add(song);
        }
        return list;
    }

    private static List<(StoredTrack Song, TrackKey Key)> PrepareSongsWithCount(IEnumerable<TrackItem> tracks, out int inputCount)
    {
        var seen = new HashSet<TrackKey>();
        var list = new List<(StoredTrack, TrackKey)>();
        inputCount = 0;
        foreach (var track in tracks)
        {
            inputCount++;
            var song = FromTrack(track);
            var key = Key(song);
            if (seen.Add(key)) list.Add((song, key));
        }
        return list;
    }

    private T Change<T>(Func<StoredDocument, (T Result, bool Changed)> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var writeLock = AcquireWriteLock();
        var document = Load();
        var (result, changed) = change(document);
        if (changed) Save(document);
        return result;
    }

    private FileStream AcquireWriteLock()
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (true)
        {
            try
            {
                // Keep the lock file: deleting it would let different writers lock different files.
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    private StoredDocument Load()
    {
        try
        {
            // Atomic replace plus delete-sharing lets readers see either complete generation.
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty(nameof(StoredDocument.Version), out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != CurrentVersion)
                throw new InvalidDataException("本地歌单版本缺失或不受支持；原文件已保留。");
            ValidateJsonMembers(json.RootElement);
            var document = json.Deserialize<StoredDocument>(JsonOptions)
                ?? throw new InvalidDataException("本地歌单数据为空；原文件已保留。");
            ValidateDocument(document);
            return document;
        }
        catch (FileNotFoundException) { return new StoredDocument(); }
        catch (DirectoryNotFoundException) { return new StoredDocument(); }
        catch (JsonException error)
        {
            throw new InvalidDataException("本地歌单数据损坏或格式不受支持；原文件已保留。", error);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("本地歌单包含无效数据；原文件已保留。", error);
        }
    }

    private static void ValidateJsonMembers(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("本地歌单包含重复数据字段；原文件已保留。");
                ValidateJsonMembers(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateJsonMembers(item);
    }

    private void Save(StoredDocument document)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            // No delete-then-move fallback: failure must leave the previous file intact.
            var deadline = Environment.TickCount64 + 1_000;
            while (true)
            {
                try
                {
                    if (File.Exists(_path)) File.Replace(temporary, _path, null);
                    else File.Move(temporary, _path);
                    break;
                }
                // Windows indexers/scanners can momentarily hold the replaced file open.
                // Retry only errors which leave both file names intact; persistent errors escape.
                catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33 or 1175 &&
                    Environment.TickCount64 < deadline && File.Exists(temporary))
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            // Cleanup must not hide the original commit error.
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static StoredPlaylist Find(StoredDocument document, Guid id) =>
        document.Playlists.FirstOrDefault(p => p.Id == id)
        ?? throw new KeyNotFoundException("本地歌单已不存在，请刷新列表。");

    private static string ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > MaxNameLength || trimmed.Any(char.IsControl))
            throw new ArgumentException($"歌单名称须为 1 至 {MaxNameLength} 个字符，且不能包含控制字符。", nameof(name));
        return trimmed;
    }

    private static void EnsureUniqueName(StoredDocument document, string name, Guid? except = null)
    {
        if (document.Playlists.Any(p => p.Id != except &&
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("已存在同名本地歌单。", nameof(name));
    }

    private static void ValidateDocument(StoredDocument document)
    {
        if (document.Playlists is null) throw new InvalidDataException("本地歌单列表缺失；原文件已保留。");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var playlist in document.Playlists)
        {
            if (playlist is null || playlist.Id == Guid.Empty || !ids.Add(playlist.Id) ||
                playlist.Name != ValidateName(playlist.Name) || !names.Add(playlist.Name) || playlist.Tracks is null)
                throw new InvalidDataException("本地歌单名称或标识无效/重复；原文件已保留。");
            var tracks = new HashSet<TrackKey>();
            foreach (var song in playlist.Tracks)
            {
                if (song is null) throw new InvalidDataException("本地歌单包含空歌曲；原文件已保留。");
                ValidateSong(song);
                if (!tracks.Add(Key(song)))
                    throw new InvalidDataException("本地歌单包含重复歌曲；原文件已保留。");
            }
        }
    }

    // Same stable identity contract as TrackKey.From, without allocating TrackItem/artist lists.
    // Validation guarantees persisted songs never need its unidentified-object fallback.
    private static TrackKey Key(StoredTrack song) => song.Source == MusicSource.QQ
        ? new(song.Source, 0, song.ExternalId.Trim())
        : new(song.Source, song.Id, null, song.CloudOwnerId);

    private static void ValidateSong(StoredTrack song)
    {
        if ((song.Source == MusicSource.Netease && song.Id <= 0) ||
            (song.Source == MusicSource.QQ && (string.IsNullOrWhiteSpace(song.ExternalId) || song.CloudOwnerId != 0)) ||
            !Enum.IsDefined(song.Source) || string.IsNullOrWhiteSpace(song.Name) ||
            song.DurationMs < 0 || song.DurationMs > long.MaxValue / TimeSpan.TicksPerMillisecond || song.CloudOwnerId < 0 ||
            song.ArtistList is null || song.ArtistList.Any(a => a is null || a.Name is null || a.ExternalId is null) ||
            song.ExternalId is null || song.MediaMid is null || song.Artists is null ||
            song.PrimaryArtistName is null || song.ExternalArtistId is null || song.ExternalAlbumId is null || song.Album is null ||
            song.CoverUrl is null || (song.CoverUrl.Length > 0 && song.CoverUrl != PublicCover(song.Source, song.CoverUrl, string.Empty)))
            throw new ArgumentException("歌曲缺少有效的平台标识、名称或必要元数据。", "track");
    }

    // Only the exact static image routes used by the providers are persisted. Strip query and
    // fragment, and rebuild a QQ album cover when an untrusted/temporary URL was supplied.
    private static string PublicCover(MusicSource source, string? value, string? albumMid)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0)
        {
            var authorityStart = value!.IndexOf("://", StringComparison.Ordinal) + 3;
            var authorityEnd = value.IndexOfAny(['/', '?', '#'], authorityStart);
            var authority = authorityEnd < 0 ? value[authorityStart..] : value[authorityStart..authorityEnd];
            var rawPath = authorityEnd < 0 ? string.Empty : value[authorityEnd..].Split('?', '#')[0];
            // Reject URI normalization tricks and even explicitly specified default ports.
            if (rawPath == uri.AbsolutePath && string.Equals(authority, uri.Host, StringComparison.OrdinalIgnoreCase))
            {
                var netease = source == MusicSource.Netease &&
                    uri.Host is "p1.music.126.net" or "p2.music.126.net" or "p3.music.126.net" or "p4.music.126.net" &&
                    Regex.IsMatch(uri.AbsolutePath, @"^/[A-Za-z0-9_=-]+/[0-9]+\.(jpg|jpeg|png|webp)$", RegexOptions.CultureInvariant);
                var qq = source == MusicSource.QQ && uri.Host == "y.gtimg.cn" &&
                    Regex.IsMatch(uri.AbsolutePath, @"^/music/photo_new/T002R[0-9]+x[0-9]+M000[A-Za-z0-9]+\.jpg$", RegexOptions.CultureInvariant);
                if (netease || qq) return "https://" + uri.Host + uri.AbsolutePath;
            }
        }
        return source == MusicSource.QQ && !string.IsNullOrEmpty(albumMid) &&
            Regex.IsMatch(albumMid, @"\A[A-Za-z0-9]+\z", RegexOptions.CultureInvariant)
            ? $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{albumMid}.jpg" : string.Empty;
    }

    // Explicit allowlist: never serialize TrackItem itself (play state and future URL/account fields).
    private static StoredTrack FromTrack(TrackItem track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (track.Artists is null)
            throw new ArgumentException("歌曲歌手元数据无效。", nameof(track));
        var song = new StoredTrack
        {
            Source = track.Source, Id = track.Id, CloudOwnerId = track.CloudOwnerId, ExternalId = track.ExternalId?.Trim()!,
            MediaMid = track.MediaMid, Name = track.Name, Artists = track.Artists,
            PrimaryArtistId = track.PrimaryArtistId, PrimaryArtistName = track.PrimaryArtistName,
            ExternalArtistId = track.ExternalArtistId, ExternalAlbumId = track.ExternalAlbumId,
            AlbumId = track.AlbumId, Album = track.Album, DurationMs = track.DurationMs, Fee = track.Fee,
            CoverUrl = PublicCover(track.Source, track.CoverUrl, track.ExternalAlbumId),
            ArtistList = track.ArtistList.Select(a => a is null ? null! : new StoredArtist
            { Id = a.Id, Name = a.Name, ExternalId = a.ExternalId }).ToList()
        };
        ValidateSong(song);
        return song;
    }

    private static TrackItem ToTrack(StoredTrack song) => new()
    {
        Source = song.Source, Id = song.Id, CloudOwnerId = song.CloudOwnerId, ExternalId = song.ExternalId,
        MediaMid = song.MediaMid, Name = song.Name, Artists = song.Artists,
        PrimaryArtistId = song.PrimaryArtistId, PrimaryArtistName = song.PrimaryArtistName,
        ExternalArtistId = song.ExternalArtistId, ExternalAlbumId = song.ExternalAlbumId,
        AlbumId = song.AlbumId, Album = song.Album, DurationMs = song.DurationMs, Fee = song.Fee, CoverUrl = song.CoverUrl,
        ArtistList = song.ArtistList.Select((a, i) => new ArtistRef
        { Id = a.Id, Name = a.Name, ExternalId = a.ExternalId, HasTrailingSeparator = i < song.ArtistList.Count - 1 }).ToList()
    };

    private sealed class StoredDocument
    {
        [JsonRequired] public int Version { get; set; } = CurrentVersion;
        [JsonRequired] public List<StoredPlaylist> Playlists { get; set; } = [];
        public StoredDocument() { }
    }

    private sealed class StoredPlaylist
    {
        [JsonRequired] public Guid Id { get; set; }
        [JsonRequired] public string Name { get; set; } = string.Empty;
        [JsonRequired] public List<StoredTrack> Tracks { get; set; } = [];
    }

    private sealed class StoredTrack
    {
        [JsonRequired] public MusicSource Source { get; set; }
        [JsonRequired] public long Id { get; set; }
        public long CloudOwnerId { get; set; }
        public string ExternalId { get; set; } = string.Empty;
        public string MediaMid { get; set; } = string.Empty;
        [JsonRequired] public string Name { get; set; } = string.Empty;
        public string Artists { get; set; } = string.Empty;
        public long PrimaryArtistId { get; set; }
        public string PrimaryArtistName { get; set; } = string.Empty;
        public string ExternalArtistId { get; set; } = string.Empty;
        public string ExternalAlbumId { get; set; } = string.Empty;
        public long AlbumId { get; set; }
        public string Album { get; set; } = string.Empty;
        public string CoverUrl { get; set; } = string.Empty;
        public long DurationMs { get; set; }
        public int Fee { get; set; }
        public List<StoredArtist> ArtistList { get; set; } = [];
    }

    private sealed class StoredArtist
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string ExternalId { get; set; } = string.Empty;
    }
}
