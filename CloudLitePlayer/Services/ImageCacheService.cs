using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer.Services;

/// <summary>
/// Dual-pool bounded LRU RAM cache (tiny thumbnails vs. large covers) + disk cache + in-flight deduplication.
/// Keeps total image RAM under ~4 MB while making artwork loads fast and responsive.
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _diskCacheDir;

    // Separate pools so large covers never pile up in RAM
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _smallMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _smallLru = new();
    private const int MaxSmallEntries = 20; // 64x64 (~16KB each => ~0.3MB total)

    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _largeMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _largeLru = new();
    private const int MaxLargeEntries = 4;

    /// <summary>封面解码上限：400px 兼顾高分屏锐利清晰度与极低前台内存占用。</summary>
    private const int MaxDecodeSize = 400;

    private readonly ConcurrentDictionary<string, Task<BitmapImage?>> _inFlight = new();
    private readonly SemaphoreSlim _decodeGate = new(3, 3);
    private readonly object _lock = new();

    public ImageCacheService()
    {
        _diskCacheDir = Path.Combine(AppPaths.DataDirectory, "covers");
        Directory.CreateDirectory(_diskCacheDir);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            MaxConnectionsPerServer = 6,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        _ = Task.Run(PruneDiskCacheIfOversized);
    }

    /// <summary>后台低优先级修剪封面磁盘缓存：超过 260 张时只清理最久未访问的旧图，长期使用不膨胀磁盘。</summary>
    private void PruneDiskCacheIfOversized()
    {
        try
        {
            var files = new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg");
            if (files.Length <= 260)
                return;

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int removeCount = files.Length - 180;
            for (int i = 0; i < removeCount; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch { }
    }

    public BitmapImage? TryGetCached(string? url, int decodeSize = 320)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        decodeSize = Math.Min(decodeSize, MaxDecodeSize);
        var cacheKey = $"{AppendResizeParam(url, decodeSize)}#{decodeSize}";
        bool isSmall = decodeSize <= 100;

        lock (_lock)
        {
            var map = isSmall ? _smallMap : _largeMap;
            var lru = isSmall ? _smallLru : _largeLru;
            if (map.TryGetValue(cacheKey, out var node))
            {
                lru.Remove(node);
                lru.AddFirst(node);
                return node.Value.Image;
            }
        }
        return null;
    }

    public Task<BitmapImage?> GetImageAsync(string? url, int decodeSize = 320, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<BitmapImage?>(null);

        decodeSize = Math.Min(decodeSize, MaxDecodeSize);

        var ramHit = TryGetCached(url, decodeSize);
        if (ramHit != null)
            return Task.FromResult<BitmapImage?>(ramHit);

        var sizedUrl = AppendResizeParam(url, decodeSize);
        var cacheKey = $"{sizedUrl}#{decodeSize}";

        // Deduplicate concurrent requests for the same cover
        var task = _inFlight.GetOrAdd(cacheKey, _ => FetchAndDecodeCoreAsync(sizedUrl, cacheKey, decodeSize));
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<BitmapImage?> FetchAndDecodeCoreAsync(string sizedUrl, string cacheKey, int decodeSize)
    {
        try
        {
            var diskFile = Path.Combine(_diskCacheDir, $"{HashKey(cacheKey)}.jpg");
            byte[]? bytes = null;

            if (File.Exists(diskFile))
            {
                try { bytes = await File.ReadAllBytesAsync(diskFile); }
                catch { bytes = null; }
            }

            if (bytes == null || bytes.Length == 0)
            {
                bytes = await DownloadWithRetryAsync(sizedUrl);
                if (bytes == null || bytes.Length == 0)
                    return null;
                _ = SaveToDiskAsync(diskFile, bytes);
            }

            await _decodeGate.WaitAsync().ConfigureAwait(false);
            BitmapImage bmp;
            try
            {
                bmp = await Task.Run(() => DecodeBitmap(bytes, decodeSize)).ConfigureAwait(false);
            }
            finally
            {
                _decodeGate.Release();
            }
            bool isSmall = decodeSize <= 100;

            lock (_lock)
            {
                var map = isSmall ? _smallMap : _largeMap;
                var lru = isSmall ? _smallLru : _largeLru;
                int limit = isSmall ? MaxSmallEntries : MaxLargeEntries;

                if (!map.ContainsKey(cacheKey))
                {
                    var node = lru.AddFirst((cacheKey, bmp));
                    map[cacheKey] = node;
                    while (lru.Count > limit)
                    {
                        var last = lru.Last!;
                        map.Remove(last.Value.Key);
                        lru.RemoveLast();
                    }
                }
            }
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    private async Task<byte[]?> DownloadWithRetryAsync(string sizedUrl)
    {
        // NetEase CDN nodes (p1-p4.music.126.net) share the same image paths; failover on transient timeout
        var candidates = BuildCdnCandidates(sizedUrl);
        foreach (var url in candidates)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
                var data = await _http.GetByteArrayAsync(url, cts.Token);
                if (data.Length > 0)
                    return data;
            }
            catch
            {
                // Try next CDN node / retry
            }
        }
        return null;
    }

    private static List<string> BuildCdnCandidates(string url)
    {
        var list = new List<string>(3) { url };
        if (url.Contains(".music.126.net", StringComparison.OrdinalIgnoreCase))
        {
            var alt1 = SwapCdnHost(url, "p1.music.126.net");
            var alt2 = SwapCdnHost(url, "p2.music.126.net");
            if (!string.Equals(alt1, url, StringComparison.OrdinalIgnoreCase)) list.Add(alt1);
            if (!string.Equals(alt2, url, StringComparison.OrdinalIgnoreCase)) list.Add(alt2);
            if (list.Count < 3) list.Add(url);
        }
        else
        {
            list.Add(url);
        }
        return list;
    }

    private static string SwapCdnHost(string url, string targetHost)
    {
        try
        {
            var ub = new UriBuilder(url) { Host = targetHost };
            return ub.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }

    private static BitmapImage DecodeBitmap(byte[] bytes, int decodeSize)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeSize;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static async Task SaveToDiskAsync(string path, byte[] bytes)
    {
        try { await File.WriteAllBytesAsync(path, bytes); }
        catch { }
    }

    private static string HashKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
    }

    private static string AppendResizeParam(string url, int size)
    {
        if (url.Contains("music.126.net", StringComparison.OrdinalIgnoreCase))
        {
            int idx = url.IndexOf("?param=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) url = url[..idx];
            var sep = url.Contains('?') ? "&" : "?";
            return $"{url}{sep}param={size}y{size}";
        }
        return url;
    }

    /// <summary>
    /// 最小化时把大封面池整个丢掉（小缩略图留着，恢复窗口时列表不闪白）。
    /// 大封面是 RAM 里最大的一块，重进歌词页/切歌时从磁盘缓存重建，代价很低。
    /// </summary>
    public void ClearLargePool()
    {
        lock (_lock)
        {
            _largeMap.Clear();
            _largeLru.Clear();
        }
    }

    public (long TotalBytes, int FileCount) GetDiskCacheStats()
    {
        try
        {
            if (!Directory.Exists(_diskCacheDir))
                return (0, 0);
            var files = new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg");
            long total = 0;
            foreach (var f in files) total += f.Length;
            return (total, files.Length);
        }
        catch
        {
            return (0, 0);
        }
    }

    public int ClearDiskCache()
    {
        int removed = 0;
        try
        {
            lock (_lock)
            {
                _smallMap.Clear();
                _smallLru.Clear();
                _largeMap.Clear();
                _largeLru.Clear();
            }

            if (Directory.Exists(_diskCacheDir))
            {
                foreach (var f in new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg"))
                {
                    try { f.Delete(); removed++; } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    public void Dispose()
    {
        _http.Dispose();
        _decodeGate.Dispose();
    }
}
