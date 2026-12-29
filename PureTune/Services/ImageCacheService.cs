using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer.Services;

/// <summary>
/// 三档封面 LRU 缓存。相同封面和尺寸共用一次读取与解码，调用方可独立取消等待。
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _directHttp;
    private readonly string _diskCacheDir;

    // Three-tier bounded LRU RAM pools (aligned with YesPlayMusic's generous ~48MB idle artwork pool):
    // 1) Small (<=168px, covering 40..80 DIP thumbnails up to 200% DPI): 800 entries -> 0ms instant playlist switch!
    // 2) Medium (169..360px, e.g. 200px home cards & playlist hero covers): 120 entries
    // 3) Large (>360px, e.g. 800px HD lyrics covers): 4 entries (trimmed on minimize)
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _smallMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _smallLru = new();
    private const int MaxSmallEntries = 800;

    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _mediumMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _mediumLru = new();
    private const int MaxMediumEntries = 120;

    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _largeMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _largeLru = new();
    private const int MaxLargeEntries = 4;

    /// <summary>封面解码上限：1024px；调用方会按当前屏幕 DPI 放大解码尺寸，保证高分屏下封面锐利。</summary>
    public const int MaxDecodeSize = 1024;

    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _inFlight = new();
    private int _pendingWrites;
    private readonly HashSet<string> _embeddedFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _background;
    private int _pruning;
    private readonly SemaphoreSlim _decodeGate = new(6, 6);
    private readonly object _lock = new();

    private static readonly string CoverDirectory = Path.Combine(AppPaths.DataDirectory, "covers");
    private const string EmbeddedPrefix = "embedded:";

    /// <summary>兼容旧版本保存在磁盘缓存里的 embedded:&lt;SHA256&gt; 封面键。</summary>
    internal static byte[]? TryReadEmbeddedCoverBytes(string hashOrKey)
    {
        if (string.IsNullOrWhiteSpace(hashOrKey)) return null;
        try
        {
            string key = hashOrKey.StartsWith(EmbeddedPrefix, StringComparison.Ordinal)
                ? hashOrKey
                : EmbeddedPrefix + hashOrKey;
            string file = Path.Combine(CoverDirectory, $"{HashKey(key)}.jpg");
            if (File.Exists(file))
                return File.ReadAllBytes(file);
        }
        catch { }
        return null;
    }

    /// <summary>把本地音频内嵌封面写入磁盘缓存，返回可直接当作 CoverUrl 使用的键。</summary>
    internal static string CacheEmbeddedCover(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return string.Empty;
        string key = EmbeddedPrefix + Convert.ToHexString(SHA256.HashData(bytes));
        string file = Path.Combine(CoverDirectory, $"{HashKey(key)}.jpg");
        try
        {
            Directory.CreateDirectory(CoverDirectory);
            if (!File.Exists(file) || new FileInfo(file).Length != bytes.Length)
                File.WriteAllBytes(file, bytes);
            return key;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public ImageCacheService()
    {
        _diskCacheDir = CoverDirectory;
        Directory.CreateDirectory(_diskCacheDir);

        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            MaxConnectionsPerServer = 6,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");

        // 直连兜底客户端（UseProxy = false）：当系统代理拒连/重置/超时国内音乐 CDN 时自动绕过代理拉取封面
        var directHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            MaxConnectionsPerServer = 6,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _directHttp = new HttpClient(directHandler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _directHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        SchedulePrune();
    }

    // 每批写入后在后台检查，合并并发触发。启动时也清理上次运行留下的缓存。
    private void SchedulePrune()
    {
        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Exchange(ref _pendingWrites, 0);
                PruneDiskCacheIfOversized();
            }
            finally
            {
                Volatile.Write(ref _pruning, 0);
                if (Volatile.Read(ref _pendingWrites) >= 32) SchedulePrune();
            }
        });
    }

    private void PruneDiskCacheIfOversized()
    {
        try
        {
            var files = new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg");
            if (files.Length <= 2500) return;
            _embeddedFiles.IntersectWith(files.Select(f => f.Name));
            var candidates = files.Where(f => !_embeddedFiles.Contains(f.Name) &&
                f.Name.Length == 24 && f.Name[..20].All(Uri.IsHexDigit)).ToArray();
            if (candidates.Length <= 2500) return;
            int remaining = candidates.Length;
            foreach (var file in candidates.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (remaining <= 2000) break;
                try
                {
                    // 旧版网络封面和本地内嵌封面混存。只能淘汰可重新获取的网络图。
                    using (var stream = file.OpenRead())
                    {
                        string embeddedKey = EmbeddedPrefix + Convert.ToHexString(SHA256.HashData(stream));
                        if (string.Equals(file.Name, HashKey(embeddedKey) + ".jpg", StringComparison.OrdinalIgnoreCase))
                        {
                            _embeddedFiles.Add(file.Name);
                            remaining--;
                            continue;
                        }
                    }
                    file.Delete();
                    remaining--;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) { DiagnosticLogger.Warn("CoverCache", ex.GetType().Name); }
    }

    private (Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> Map,
             LinkedList<(string Key, BitmapImage Image)> Lru,
             int Limit) SelectPool(int decodeSize)
    {
        if (decodeSize <= 168) return (_smallMap, _smallLru, MaxSmallEntries);
        if (decodeSize <= 360) return (_mediumMap, _mediumLru, MaxMediumEntries);
        return (_largeMap, _largeLru, MaxLargeEntries);
    }

    /// <summary>
    /// 统一规范化封面缓存键：屏蔽 http/https 差异与网易云 p1~p6 CDN 轮换子域名，
    /// 让同一张封面无论何时从哪个节点返回都 100% 命中同一份 RAM/磁盘缓存。
    /// </summary>
    public static string GetCanonicalCacheKey(string? url, int decodeSize)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        decodeSize = Math.Min(decodeSize, MaxDecodeSize);
        string sized = AppendResizeParam(url, decodeSize);
        return $"{NormalizeCacheKeyUrl(sized)}#{decodeSize}";
    }

    private static string NormalizeCacheKeyUrl(string url)
    {
        if (url.StartsWith(EmbeddedPrefix, StringComparison.Ordinal))
            return url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url[7..];
        if (url.Contains(".music.126.net/", StringComparison.OrdinalIgnoreCase))
        {
            int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0)
            {
                int hostStart = schemeEnd + 3;
                int hostEnd = url.IndexOf('/', hostStart);
                if (hostEnd > hostStart)
                {
                    var host = url.AsSpan(hostStart, hostEnd - hostStart);
                    if (host.Length >= 17 && (host[0] == 'p' || host[0] == 'P') && char.IsDigit(host[1]) &&
                        host[2..].Equals(".music.126.net", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Concat("https://p1.music.126.net", url.AsSpan(hostEnd));
                    }
                }
            }
        }
        return url;
    }

    public BitmapImage? TryGetCached(string? url, int decodeSize = 320)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        decodeSize = Math.Min(decodeSize, MaxDecodeSize);
        return TryGetCachedByKey(GetCanonicalCacheKey(url, decodeSize), decodeSize);
    }

    private BitmapImage? TryGetCachedByKey(string cacheKey, int decodeSize)
    {
        lock (_lock)
        {
            var (map, lru, _) = SelectPool(decodeSize);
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

        var sizedUrl = AppendResizeParam(url, decodeSize);
        var cacheKey = $"{NormalizeCacheKeyUrl(sizedUrl)}#{decodeSize}";
        if (TryGetCachedByKey(cacheKey, decodeSize) is { } ramHit)
            return Task.FromResult<BitmapImage?>(ramHit);

        // Deduplicate concurrent requests for the same cover
        if (ct.IsCancellationRequested) return Task.FromCanceled<BitmapImage?>(ct);
        // 先登记再执行，避免同步完成时 finally 先于字典插入，永久保留失败任务。
        var task = _inFlight.GetOrAdd(cacheKey, key =>
            new Lazy<Task<BitmapImage?>>(() => FetchAndDecodeCoreAsync(sizedUrl, key, decodeSize))).Value;
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<BitmapImage?> FetchAndDecodeCoreAsync(string sizedUrl, string cacheKey, int decodeSize)
    {
        try
        {
            // 另一个并发请求可能已在首次查询和 GetOrAdd 之间完成。
            if (TryGetCachedByKey(cacheKey, decodeSize) is { } ready) return ready;
            bool embedded = sizedUrl.StartsWith(EmbeddedPrefix, StringComparison.Ordinal);
            var diskFile = Path.Combine(_diskCacheDir, $"{HashKey(embedded ? sizedUrl : cacheKey)}.jpg");
            BitmapImage? bmp = null;
            if (File.Exists(diskFile))
            {
                // 先取得解码名额再开文件，避免队列中同时堆积整批原图。
                await _decodeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    bmp = await Task.Run(() =>
                    {
                        using var stream = File.OpenRead(diskFile);
                        return DecodeStream(stream, decodeSize);
                    }).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
                finally { _decodeGate.Release(); }
            }

            if (bmp == null)
            {
                if (embedded) return null;
                var bytes = await DownloadWithRetryAsync(sizedUrl).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return null;
                await _decodeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    bmp = await Task.Run(() => DecodeBitmap(bytes, decodeSize)).ConfigureAwait(false);
                }
                finally { _decodeGate.Release(); }
                _ = SaveToDiskAsync(diskFile, bytes);
            }
            lock (_lock)
            {
                var (map, lru, limit) = SelectPool(decodeSize);

                // 后台只压缩大图池，保留小图缩略图池以便切回窗口时歌单秒开
                if (_background && decodeSize > 360) limit = 1;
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
        // NetEase/QQ CDN 节点容错 + 代理/直连双通道兜底：
        // 先走默认系统代理尝试首选节点；若挂代理后超时/断连，立即自动切直连通道重试，防止封面卡在上一首。
        var candidates = BuildCdnCandidates(sizedUrl);

        // 1) 首选走系统代理（或无代理直连）
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.0));
            var data = await _http.GetByteArrayAsync(candidates[0], cts.Token);
            if (data.Length > 0)
                return data;
        }
        catch { }

        // 2) 优先用直连绕过不稳定代理，依次尝试全部 CDN 备选节点
        foreach (var url in candidates)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
                var data = await _directHttp.GetByteArrayAsync(url, cts.Token);
                if (data.Length > 0)
                    return data;
            }
            catch { }
        }

        // 3) 若用户必须走代理才能出网，再用代理通道尝试剩余备选节点
        for (int i = 1; i < candidates.Count; i++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
                var data = await _http.GetByteArrayAsync(candidates[i], cts.Token);
                if (data.Length > 0)
                    return data;
            }
            catch { }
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
        using var stream = new CoverStream(bytes);
        return DecodeStream(stream, decodeSize);
    }

    // BitmapImage 冻结后仍引用 StreamSource。OnLoad 完成即可断开原图数组，
    // 普通 MemoryStream.Dispose() 仍会保留内部字节数组。
    private sealed class CoverStream : Stream
    {
        private MemoryStream? _inner;
        public CoverStream(byte[] bytes) => _inner = new MemoryStream(bytes, writable: false);
        private MemoryStream Inner => _inner ?? throw new ObjectDisposedException(nameof(CoverStream));
        public override bool CanRead => _inner != null;
        public override bool CanSeek => _inner != null;
        public override bool CanWrite => false;
        public override long Length => Inner.Length;
        public override long Position { get => Inner.Position; set => Inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner?.Dispose();
            _inner = null;
            base.Dispose(disposing);
        }
    }

    private static BitmapImage DecodeStream(Stream stream, int decodeSize)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeSize;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async Task SaveToDiskAsync(string path, byte[] bytes)
    {
        try
        {
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            if (Interlocked.Increment(ref _pendingWrites) >= 32) SchedulePrune();
        }
        catch (Exception ex) { DiagnosticLogger.Warn("CoverWrite", ex.GetType().Name); }
    }

    private static string HashKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
    }

    private static string AppendResizeParam(string url, int size)
    {
        if (url.StartsWith(EmbeddedPrefix, StringComparison.Ordinal))
            return url;
        if (url.Contains("music.126.net", StringComparison.OrdinalIgnoreCase))
        {
            int idx = url.IndexOf("?param=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) url = url[..idx];
            var sep = url.Contains('?') ? "&" : "?";
            return $"{url}{sep}param={size}y{size}";
        }
        if (size >= 600 && url.Contains("y.gtimg.cn", StringComparison.OrdinalIgnoreCase))
        {
            if (url.Contains("T002R300x300M000", StringComparison.OrdinalIgnoreCase))
                return url.Replace("T002R300x300M000", "T002R800x800M000", StringComparison.OrdinalIgnoreCase);
            if (url.Contains("T002R500x500M000", StringComparison.OrdinalIgnoreCase))
                return url.Replace("T002R500x500M000", "T002R800x800M000", StringComparison.OrdinalIgnoreCase);
        }
        return url;
    }

    // 后台仅释放高占用大图池（保留当前播放封面）并适度裁剪中图池；保留轻量歌单缩略图，避免最小化回来重新加载封面。
    public void SetBackgroundMode(bool background, BitmapImage? current)
    {
        lock (_lock)
        {
            _background = background;
            if (!background) return;
            while (_mediumLru.Count > 32)
            {
                var last = _mediumLru.Last!;
                _mediumMap.Remove(last.Value.Key);
                _mediumLru.RemoveLast();
            }
            var keep = _largeLru.FirstOrDefault(entry => ReferenceEquals(entry.Image, current));
            _largeMap.Clear();
            _largeLru.Clear();
            if (keep.Key != null) _largeMap[keep.Key] = _largeLru.AddFirst(keep);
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
                _mediumMap.Clear();
                _mediumLru.Clear();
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
        _directHttp.Dispose();
        _decodeGate.Dispose();
    }
}
