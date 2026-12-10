using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed record CloudDrivePage(
    IReadOnlyList<TrackItem> Tracks, int? NextOffset, int? Total,
    long? UsedBytes = null, long? CapacityBytes = null);

/// <summary>An upstream or account error; an empty cloud drive is a successful page with no tracks.</summary>
public sealed class NeteaseCloudException : Exception
{
    public int? Code { get; }
    public bool RequiresLogin { get; }

    internal NeteaseCloudException(string message, int? code = null, bool requiresLogin = false,
        Exception? innerException = null) : base(message, innerException)
        => (Code, RequiresLogin) = (code, requiresLogin);
}

public partial class NeteaseApiClient
{
    /// <summary>Lists only the current session's cloud drive. Id is the upload songId, not the matched catalogue id.</summary>
    public async Task<CloudDrivePage> GetCloudDrivePageAsync(int offset = 0, int limit = 100,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        var ownerId = RequireCloudOwner(ct);
        var revision = CaptureCloudSession(ownerId, ct);
        using var doc = await PostOwnedCloudAsync("/weapi/v1/cloud/get", new { offset, limit }, ownerId, revision, ct);
        EnsureCloudSession(ownerId, revision, ct);
        var root = doc.RootElement;
        EnsureCloudSuccess(root);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new NeteaseCloudException("网易云返回了无法识别的云盘列表。");

        var tracks = new List<TrackItem>(data.GetArrayLength());
        long index = offset;
        foreach (var row in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object)
                throw new NeteaseCloudException("网易云返回了无法识别的云盘记录。");
            if (ParseCloudTrack(row, ownerId, ++index) is { } track) tracks.Add(track);
        }
        var next = (long)offset + data.GetArrayLength();
        var count = CloudNumber(root, "count");
        int? total = count is >= 0 and <= int.MaxValue ? (int)count.Value : null;
        bool more;
        if (root.TryGetProperty("hasMore", out var hasMore) && hasMore.ValueKind != JsonValueKind.Null)
        {
            more = hasMore.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when hasMore.TryGetInt32(out var value) && value is 0 or 1 => value == 1,
                _ => throw new NeteaseCloudException("网易云返回了无法识别的云盘分页状态。")
            };
        }
        else more = count.HasValue ? count > next : data.GetArrayLength() >= limit;
        more &= data.GetArrayLength() > 0;
        if (more && next > int.MaxValue)
            throw new NeteaseCloudException("云盘分页偏移量超出支持范围。");
        EnsureCloudSession(ownerId, revision, ct);
        return new CloudDrivePage(tracks.AsReadOnly(), more ? (int)next : null, total,
            CloudNumber(root, "size"), CloudNumber(root, "maxSize"));
    }

    /// <summary>Returns the user's original uploaded file, including unmatched private songs; no quality conversion.</summary>
    public async Task<(string? Url, string? Level, long Size)> GetCloudSongUrlAsync(TrackItem track,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ValidateCloudTrack(track, ct);
        var ownerId = track.CloudOwnerId;
        var revision = CaptureCloudSession(ownerId, ct);
        // This spelling is NetEase's upstream contract, also used by the desktop client.
        using var doc = await PostOwnedCloudAsync("/weapi/cloud/dowonload", new { songId = track.Id.ToString(CultureInfo.InvariantCulture) }, ownerId, revision, ct);
        EnsureCloudSession(ownerId, revision, ct);
        var root = doc.RootElement;
        EnsureCloudSuccess(root);
        var url = CloudText(root, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new NeteaseCloudException("网易云未提供此云盘原始文件的播放地址。");
        return (url, null, CloudNumber(root, "size") ?? 0);
    }

    /// <summary>Deletes one record from the logged-in user's own cloud drive. The UI must confirm this action.</summary>
    public async Task DeleteCloudTrackAsync(TrackItem track, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ValidateCloudTrack(track, ct);
        var ownerId = track.CloudOwnerId;
        var songId = track.Id;
        var revision = CaptureCloudSession(ownerId, ct);
        using var doc = await PostOwnedCloudAsync("/weapi/cloud/del", new { songIds = new[] { songId } }, ownerId, revision, ct);
        EnsureCloudSession(ownerId, revision, ct);
        var root = doc.RootElement;
        EnsureCloudSuccess(root);
        if (root.TryGetProperty("failIds", out var failed) &&
            (failed.ValueKind != JsonValueKind.Array || failed.GetArrayLength() > 0))
            throw new NeteaseCloudException("网易云未能删除此云盘记录。");
        if (root.TryGetProperty("succIds", out var succeeded) &&
            (succeeded.ValueKind != JsonValueKind.Array || !succeeded.EnumerateArray().Any(id => CloudInteger(id) == songId)))
            throw new NeteaseCloudException("网易云未确认此云盘记录已删除。");
        lock (_urlCacheLock)
        {
            EnsureCloudSession(ownerId, revision, ct);
            ClearPlaybackUrlCache();
        }
    }

    private long RequireCloudOwner(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_urlCacheLock)
        {
            if (!CurrentUser.IsLoggedIn)
                throw new NeteaseCloudException("请先登录网易云音乐，再访问本人的云盘。", requiresLogin: true);
            return CurrentUser.UserId;
        }
    }

    private void ValidateCloudTrack(TrackItem track, CancellationToken ct)
    {
        var ownerId = RequireCloudOwner(ct);
        if (track.Source != MusicSource.Netease || track.CloudOwnerId <= 0 || track.CloudOwnerId != ownerId)
            throw new NeteaseCloudException("此云盘记录不属于当前登录账号，请切换到所属账号。", requiresLogin: true);
        if (track.Id <= 0)
            throw new NeteaseCloudException("此云盘记录缺少有效的歌曲编号。");
    }

    private long CaptureCloudSession(long ownerId, CancellationToken ct)
    {
        lock (_urlCacheLock)
        {
            ct.ThrowIfCancellationRequested();
            if (!CurrentUser.IsLoggedIn || ownerId != CurrentUser.UserId)
                throw new NeteaseCloudException("网易云登录账号已变化，请重新加载云盘。", requiresLogin: true);
            return _sessionRevision;
        }
    }

    private void EnsureCloudSession(long ownerId, long revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_urlCacheLock)
            if (revision != _sessionRevision || ownerId != CurrentUser.UserId)
                throw new OperationCanceledException("网易云账号已切换，请重新加载云盘。", ct);
    }

    private Task<JsonDocument> PostOwnedCloudAsync(string path, object payload, long ownerId, long revision,
        CancellationToken ct, bool useInterfaceHost = false)
    {
        lock (_urlCacheLock)
        {
            EnsureCloudSession(ownerId, revision, ct);
            // Calling the async method while holding this lock reaches HttpClient.PostAsync synchronously;
            // the response is still checked after await by the caller.
            return PostCloudAsync(path, payload, ct, useInterfaceHost);
        }
    }

    private async Task<JsonDocument> PostCloudAsync(string path, object payload, CancellationToken ct,
        bool useInterfaceHost = false)
    {
        try { return await PostWeApiAsync(path, payload, ct, useInterfaceHost); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
        {
            throw new HttpRequestException("网易云云盘请求超时。", ex);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new NeteaseCloudException("网易云拒绝了当前账号的云盘请求，请重新登录。", (int)ex.StatusCode.Value, true, ex);
        }
        catch (JsonException ex)
        {
            throw new NeteaseCloudException("网易云返回了无法识别的响应。", innerException: ex);
        }
    }

    private static void EnsureCloudSuccess(JsonElement root)
    {
        int? code = null;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numeric)) code = numeric;
            else if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out numeric)) code = numeric;
        }
        if (code == 200) return;
        var login = code is 301 or 302 or 401 or 403;
        var message = FirstCloudText(CloudText(root, "message"), CloudText(root, "msg"),
            login ? "网易云登录已失效，请重新登录。" : "网易云云盘请求失败，请稍后重试。");
        throw new NeteaseCloudException(message, code, login);
    }

    private static TrackItem? ParseCloudTrack(JsonElement row, long ownerId, long index)
    {
        var song = row.TryGetProperty("simpleSong", out var simple) && simple.ValueKind == JsonValueKind.Object ? simple : default;
        var id = CloudNumber(row, "songId");
        // A catalogue match cannot identify an uploaded record, especially for deletion.
        if (id is not > 0) return null;
        var artists = new List<ArtistRef>();
        JsonElement ar = default;
        if (song.ValueKind == JsonValueKind.Object &&
            ((!song.TryGetProperty("ar", out ar) || ar.ValueKind != JsonValueKind.Array || ar.GetArrayLength() == 0) &&
             (!song.TryGetProperty("artists", out ar) || ar.ValueKind != JsonValueKind.Array))) ar = default;
        if (ar.ValueKind == JsonValueKind.Array)
            foreach (var artist in ar.EnumerateArray())
                if (CloudText(artist, "name") is { Length: > 0 } name)
                    artists.Add(new ArtistRef { Id = CloudNumber(artist, "id") ?? 0, Name = name });
        if (artists.Count == 0)
            artists.Add(new ArtistRef { Name = FirstCloudText(CloudText(row, "artist"), "未知歌手") });
        for (var i = 0; i < artists.Count - 1; i++) artists[i].HasTrailingSeparator = true;
        JsonElement album = default;
        if (song.ValueKind == JsonValueKind.Object &&
            (!song.TryGetProperty("al", out album) || album.ValueKind != JsonValueKind.Object) &&
            (!song.TryGetProperty("album", out album) || album.ValueKind != JsonValueKind.Object)) album = default;
        var cover = FirstCloudText(CloudText(row, "cover"), CloudText(album, "picUrl"));
        if (!Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) || coverUri.Scheme is not ("http" or "https"))
            cover = CloudText(album, "picUrl");
        return new TrackItem
        {
            Source = MusicSource.Netease, Id = id ?? 0, CloudOwnerId = ownerId,
            Name = FirstCloudText(CloudText(row, "songName"), CloudText(song, "name"), CloudText(row, "fileName"), "未知歌曲"),
            Artists = string.Join(" / ", artists.Select(a => a.Name)), ArtistList = artists,
            PrimaryArtistId = artists[0].Id, PrimaryArtistName = artists[0].Name,
            AlbumId = CloudNumber(album, "id") ?? 0,
            Album = FirstCloudText(CloudText(row, "album"), CloudText(album, "name"), "未知专辑"),
            CoverUrl = EnsureHttps(cover), DurationMs = CloudNumber(song, "dt") ?? CloudNumber(song, "duration") ?? 0,
            // Public catalogue fee/unavailability does not determine access to an owned original file.
            Fee = 0, Index = index <= int.MaxValue ? (int)index : 0
        };
    }

    private static string FirstCloudText(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
    private static string CloudText(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
    private static long? CloudNumber(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? CloudInteger(value) : null;
    private static long? CloudInteger(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None,
            CultureInfo.InvariantCulture, out number) && number >= 0) return number;
        return null;
    }
}
