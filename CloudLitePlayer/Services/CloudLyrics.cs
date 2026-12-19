using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class CloudLyrics
{
    internal static async Task<List<LyricLine>> ResolveAsync(TrackItem track,
        Func<long, CancellationToken, Task<List<LyricLine>>> fetch,
        Func<string, int, CancellationToken, Task<List<TrackItem>>> search, CancellationToken ct)
    {
        static bool HasLyrics(List<LyricLine> lines) => lines.Any(l =>
            !string.IsNullOrWhiteSpace(l.Text) && !l.Text.Contains("暂无歌词") && !l.Text.Contains("暂未收录歌词"));
        ct.ThrowIfCancellationRequested();
        var lines = track.Id > 0 ? await fetch(track.Id, ct) : new List<LyricLine>();
        if (HasLyrics(lines)) return lines;
        if (track.CloudSongId > 0 && track.CloudSongId != track.Id)
        {
            ct.ThrowIfCancellationRequested();
            lines = await fetch(track.CloudSongId, ct);
            if (HasLyrics(lines)) return lines;
        }

        // 仅在两个 ID 都没有歌词时搜索。保留 Live、翻唱、混音等版本标记。
        static string Key(string? value) => new string((value ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        static string Artist(TrackItem t) => string.IsNullOrWhiteSpace(t.PrimaryArtistName) ? t.Artists : t.PrimaryArtistName;
        var title = Key(track.Name);
        var artist = Key(Artist(track));
        if (title is "" or "云盘曲目" || artist is "" or "未知歌手" or "未知艺术家" or "UNKNOWN") return [];
        ct.ThrowIfCancellationRequested();
        var songs = await search($"{track.Name} {Artist(track)}", 8, ct);
        var match = songs.Where(s => s.Id > 0 && s.Id != track.Id && s.Id != track.CloudSongId &&
                Key(s.Name) == title && (Key(Artist(s)) == artist || Key(s.Artists) == artist) &&
                (track.DurationMs <= 0 || s.DurationMs <= 0 || Math.Abs(s.DurationMs - track.DurationMs) <= 3000))
            .OrderBy(s => s.DurationMs > 0 && track.DurationMs > 0 ? Math.Abs(s.DurationMs - track.DurationMs) : long.MaxValue)
            .FirstOrDefault();
        ct.ThrowIfCancellationRequested();
        return match == null ? [] : await fetch(match.Id, ct);
    }
}
