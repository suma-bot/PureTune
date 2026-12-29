using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using ManagedBass;

namespace CloudLitePlayer.Services;

/// <summary>
/// 纯本地开放音频曲库管理服务（仅支持未加密标准音频格式，严禁解码任何加密/DRM 格式）。
/// </summary>
public sealed class LocalMusicService
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma"
    };

    private readonly string _storePath;
    private readonly List<string> _filePaths = [];
    private readonly object _lock = new();

    public LocalMusicService()
    {
        string appDir = AppPaths.DataDirectory;
        Directory.CreateDirectory(appDir);
        _storePath = Path.Combine(appDir, "local_music.json");
        Load();
    }

    public static bool IsSupportedOpenAudioFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedExtensions.Contains(ext);
    }

    public int Count
    {
        get { lock (_lock) return _filePaths.Count; }
    }

    public (int Added, int SkippedUnsupported) AddFiles(IEnumerable<string> paths)
    {
        int added = 0;
        int skipped = 0;
        lock (_lock)
        {
            var existing = new HashSet<string>(_filePaths, StringComparer.OrdinalIgnoreCase);
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string full;
                try { full = Path.GetFullPath(raw); }
                catch { continue; }

                if (!File.Exists(full)) continue;
                if (!IsSupportedOpenAudioFile(full))
                {
                    skipped++;
                    continue;
                }
                if (existing.Add(full))
                {
                    _filePaths.Add(full);
                    added++;
                }
            }
            if (added > 0)
                SaveLocked();
        }
        return (added, skipped);
    }

    public (int Added, int SkippedUnsupported) AddFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return (0, 0);

        var discovered = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories))
            {
                if (IsSupportedOpenAudioFile(file))
                    discovered.Add(file);
            }
        }
        catch { }

        return AddFiles(discovered);
    }

    public bool RemoveFile(string fullPath)
    {
        lock (_lock)
        {
            int removed = _filePaths.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveLocked();
                return true;
            }
            return false;
        }
    }

    public List<TrackItem> BuildTrackList()
    {
        List<string> snapshot;
        lock (_lock)
        {
            int before = _filePaths.Count;
            _filePaths.RemoveAll(p => !File.Exists(p));
            if (_filePaths.Count != before)
                SaveLocked();
            snapshot = [.. _filePaths];
        }

        var tracks = new List<TrackItem>(snapshot.Count);
        for (int i = 0; i < snapshot.Count; i++)
        {
            string path = snapshot[i];
            tracks.Add(CreateTrackItem(path, i + 1));
        }
        return tracks;
    }

    public static List<LyricLine> TryLoadLocalLyrics(string audioPath, long durationMs = 0)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
            return [];

        List<LyricLine>? plainFallback = null;

        // 1. 优先查找同目录及 Lyrics/lrc 子目录的外挂 .lrc 文件（自动识别 UTF-8 / UTF-16 / GB18030）
        foreach (string lrcPath in EnumerateCandidateLrcPaths(audioPath))
        {
            try
            {
                if (!File.Exists(lrcPath)) continue;
                string raw = LocalMusicMetadataReader.ReadTextWithAutoEncoding(lrcPath);
                if (string.IsNullOrWhiteSpace(raw)) continue;

                var parsed = LrcParser.Parse(raw, durationMs: durationMs);
                if (parsed.Count == 0) continue;

                // 如果外挂歌词有真实时间轴，直接使用；纯文本则先记为候选，看看音频内嵌是否带时间轴
                if (LooksTimedLyrics(raw))
                    return parsed;
                plainFallback ??= parsed;
            }
            catch { }
        }

        // 2. 读取音频文件内嵌歌词（MP3 USLT/SYLT、FLAC/OGG/Opus LYRICS/UNSYNCEDLYRICS、M4A ©lyr、WAV ID3、WMA WM/Lyrics）
        try
        {
            var meta = LocalMusicMetadataReader.TryRead(audioPath, includePicture: false, includeLyrics: true);
            if (!string.IsNullOrWhiteSpace(meta?.Lyrics))
            {
                var embedded = LrcParser.Parse(meta.Lyrics, durationMs: durationMs > 0 ? durationMs : meta.DurationMs);
                if (embedded.Count > 0)
                    return embedded;
            }
        }
        catch { }

        return plainFallback ?? [];
    }

    private static IEnumerable<string> EnumerateCandidateLrcPaths(string audioPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static IEnumerable<string> YieldIfUnique(string? candidate, HashSet<string> seenSet)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seenSet.Add(candidate))
                yield return candidate;
        }

        // 最常见：<音频同名>.lrc
        foreach (var p in YieldIfUnique(Path.ChangeExtension(audioPath, ".lrc"), seen)) yield return p;
        // 兼容：<完整文件名>.lrc（如 song.flac.lrc）
        foreach (var p in YieldIfUnique(audioPath + ".lrc", seen)) yield return p;

        string? dir = Path.GetDirectoryName(audioPath);
        string stem = Path.GetFileNameWithoutExtension(audioPath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem))
            yield break;

        // 常见歌词子目录
        foreach (var sub in new[] { "Lyrics", "lyrics", "lrc", "LRC", "lyric" })
        {
            foreach (var p in YieldIfUnique(Path.Combine(dir, sub, stem + ".lrc"), seen)) yield return p;
        }

        // 若文件名带 "歌手 - 歌名" 或 "01. 歌名"，顺带尝试纯歌名匹配
        int dash = stem.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && dash + 3 < stem.Length)
        {
            string titlePart = stem[(dash + 3)..].Trim();
            string artistPart = stem[..dash].Trim();
            foreach (var p in YieldIfUnique(Path.Combine(dir, titlePart + ".lrc"), seen)) yield return p;
            foreach (var p in YieldIfUnique(Path.Combine(dir, $"{titlePart} - {artistPart}.lrc"), seen)) yield return p;
        }
    }

    private static bool LooksTimedLyrics(string raw) =>
        raw.Contains('[') && raw.Contains(']') && (raw.Contains(':') || raw.Contains(','));

    private static TrackItem CreateTrackItem(string path, int index)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        string title = fileName;
        string artist = "本地音乐";

        int sep = fileName.IndexOf(" - ", StringComparison.Ordinal);
        if (sep > 0 && sep + 3 < fileName.Length)
        {
            artist = fileName[..sep].Trim();
            title = fileName[(sep + 3)..].Trim();
        }

        string? parentDir = Path.GetFileName(Path.GetDirectoryName(path));
        string album = string.IsNullOrWhiteSpace(parentDir) ? "本地曲库" : parentDir;
        var metadata = LocalMusicMetadataReader.TryRead(path, includePicture: false, includeLyrics: false);
        if (!string.IsNullOrWhiteSpace(metadata?.Title)) title = metadata.Title;
        if (!string.IsNullOrWhiteSpace(metadata?.Artist)) artist = metadata.Artist;
        if (!string.IsNullOrWhiteSpace(metadata?.Album)) album = metadata.Album;
        long durationMs = metadata?.DurationMs > 0 ? metadata.DurationMs : ProbeDurationMs(path);
        bool hasCover = LocalMusicMetadataReader.HasAnyCover(path, metadata);

        return new TrackItem
        {
            Index = index,
            Id = ComputeStableLocalId(path),
            Source = MusicSource.Local,
            ExternalId = path,
            Name = title,
            Artists = artist,
            Album = album,
            CoverUrl = hasCover ? $"embedded:{path}" : string.Empty,
            DurationMs = durationMs
        };
    }

    private static long ProbeDurationMs(string path)
    {
        try
        {
            int h = Bass.CreateStream(path, 0, 0, BassFlags.Decode | BassFlags.Prescan);
            if (h == 0) return 0;
            try
            {
                long len = Bass.ChannelGetLength(h, PositionFlags.Bytes);
                if (len <= 0) return 0;
                double sec = Bass.ChannelBytes2Seconds(h, len);
                return sec > 0 ? (long)Math.Round(sec * 1000.0) : 0;
            }
            finally
            {
                Bass.StreamFree(h);
            }
        }
        catch
        {
            return 0;
        }
    }

    private static long ComputeStableLocalId(string path)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        long raw = BitConverter.ToInt64(hash, 0) & 0x3FFF_FFFF_FFFF_FFFFL;
        return -(raw + 1_000_000_000L);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_storePath));
            if (list == null) return;
            foreach (var p in list)
            {
                if (IsSupportedOpenAudioFile(p) && File.Exists(p))
                    _filePaths.Add(p);
            }
        }
        catch { }
    }

    private void SaveLocked()
    {
        try
        {
            var tmp = _storePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_filePaths));
            File.Move(tmp, _storePath, overwrite: true);
        }
        catch { }
    }
}
