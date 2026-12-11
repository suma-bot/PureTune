using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>播放产物的身份；跨源兜底同时依赖网易云偏好与会话。</summary>
internal readonly record struct PlaybackCacheKey(
    MusicSource Source, long Id, AudioQuality Quality, int SourceRevision,
    long NeteaseSessionRevision = -1, int NeteaseFallbackRevision = -1)
{
    public TrackKey? LibraryTrack { get; init; }
    public bool IsTrack(TrackItem track) => LibraryTrack is { } key
        ? key == TrackKey.From(track)
        : Source == track.Source && Id == track.Id;
}

internal sealed class PlaybackRevisions
{
    private int _netease;
    private int _qq;

    public int Get(MusicSource source) => source == MusicSource.QQ
        ? Volatile.Read(ref _qq) : Volatile.Read(ref _netease);

    public void Advance(MusicSource source)
    {
        if (source == MusicSource.QQ) Interlocked.Increment(ref _qq);
        else Interlocked.Increment(ref _netease);
    }

    public bool IsCurrent(PlaybackCacheKey key, long neteaseSessionRevision) =>
        key.SourceRevision == Get(key.Source) &&
        (key.NeteaseSessionRevision < 0 || key.NeteaseSessionRevision == neteaseSessionRevision) &&
        (key.NeteaseFallbackRevision < 0 || key.NeteaseFallbackRevision == Get(MusicSource.Netease));
}

internal sealed record PlaybackResolution(PlaybackCacheKey Key, string? Url,
    AudioQuality? ActualQuality = null, string? Error = null);

internal sealed record PrefetchedPlayback(PlaybackResolution Resolution, DateTime At);
internal sealed record BufferedPlayback(string Path, AudioQuality? ActualQuality);

internal static class PlaybackPreparation
{
    /// <summary>取链与下载都属于同一次准备；任何阶段失效都重新准备，提交者只接收当前产物。</summary>
    public static async Task<PlaybackResolution> PrepareAsync(
        Func<PlaybackCacheKey> capture,
        Func<PlaybackCacheKey, CancellationToken, Task<PlaybackResolution>> resolve,
        Func<PlaybackResolution, CancellationToken, Task<PlaybackResolution>> prepare,
        Func<PlaybackCacheKey, bool> isCurrent, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var resolved = await resolve(capture(), ct);
            ct.ThrowIfCancellationRequested();
            if (!isCurrent(resolved.Key)) continue;
            if (string.IsNullOrEmpty(resolved.Url)) return resolved;
            var prepared = await prepare(resolved, ct);
            ct.ThrowIfCancellationRequested();
            if (isCurrent(prepared.Key)) return prepared;
        }
    }

    public static bool IsQqCdnUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        (uri.Host.Equals("qq.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".qq.com", StringComparison.OrdinalIgnoreCase));
}
