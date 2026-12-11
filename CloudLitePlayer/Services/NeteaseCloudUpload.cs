using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient
{
    // Protocol references and licence notes: tests/UploadChecks/PROTOCOL.md.
    // This is a client resource limit, not a claim about every account's server limit.
    public const long CloudUploadMaxBytes = 1024L * 1024 * 1024;
    private const int CloudUploadChunkBytes = 8 * 1024 * 1024;
    private const string CloudUploadBucket = "jd-musicrep-privatecloud-audio-public";

    // Offline tests inject a transport only. The production destination validation remains active.
    internal Func<HttpMessageHandler>? CloudUploadHandlerFactory { get; set; }

    /// <summary>
    /// Uploads one MP3, FLAC or M4A file to the current user's own cloud drive.
    /// 100 is reported only after publish succeeds. File access, hashing and requests run off the caller's thread.
    /// Cancellation or a changed login aborts remaining steps; already transferred bytes cannot be recalled.
    /// </summary>
    public Task UploadCloudTrackAsync(string path, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var ownerId = RequireCloudOwner(ct);
        var revision = CaptureCloudSession(ownerId, ct);
        return Task.Run(() => UploadCloudTrackCoreAsync(path, ownerId, revision, progress, ct), ct);
    }

    private async Task UploadCloudTrackCoreAsync(string path, long ownerId, long revision,
        IProgress<int>? progress, CancellationToken ct)
    {
        void CheckSession() => EnsureCloudSession(ownerId, revision, ct);
        Task<JsonDocument> StartAuthenticatedPost(string endpoint, object payload)
        {
            lock (_urlCacheLock)
            {
                CheckSession();
                return PostCloudAsync(endpoint, payload, ct,
                    useInterfaceHost: endpoint is "/weapi/cloud/upload/check" or "/weapi/cloud/pub/v2");
            }
        }
        CheckSession();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var mimeType = extension switch
        {
            ".mp3" => "audio/mpeg",
            ".flac" => "audio/flac",
            ".m4a" => "audio/mp4",
            _ => throw new NeteaseCloudException("目前云盘上传支持 MP3、FLAC 和 M4A 文件。")
        };
        // Keep the same handle from hashing through transmission; disallow concurrent writes/replacement.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = file.Length;
        if (length <= 0 || length > CloudUploadMaxBytes)
            throw new NeteaseCloudException("请选择大于 0 字节、且不超过 1 GiB 的音频文件。此为本客户端上传限制。");
        progress?.Report(0);
        var hash = Convert.ToHexStringLower(await MD5.HashDataAsync(file, ct).ConfigureAwait(false));
        file.Position = 0;
        CheckSession();
        progress?.Report(5);

        // Verify that the authenticated server account agrees with the locally displayed owner.
        using (var account = await StartAuthenticatedPost("/weapi/nuser/account/get", new { }).ConfigureAwait(false))
        {
            CheckSession();
            EnsureCloudSuccess(account.RootElement);
            if (!account.RootElement.TryGetProperty("profile", out var profile) ||
                CloudNumber(profile, "userId") != ownerId)
                throw new NeteaseCloudException("网易云登录信息与当前账号不一致，请重新登录后上传。", requiresLogin: true);
        }

        async Task<JsonDocument> PostUploadAsync(string endpoint, object payload)
        {
            CheckSession();
            var doc = await StartAuthenticatedPost(endpoint, payload).ConfigureAwait(false);
            try
            {
                CheckSession();
                EnsureCloudSuccess(doc.RootElement);
                return doc;
            }
            catch { doc.Dispose(); throw; }
        }

        bool needUpload;
        string checkSongId;
        using (var check = await PostUploadAsync("/weapi/cloud/upload/check", new
        {
            bitrate = "999000", ext = "", length, md5 = hash, songId = "0", version = 1
        }).ConfigureAwait(false))
        {
            var root = check.RootElement;
            if (!root.TryGetProperty("needUpload", out var need) || need.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new NeteaseCloudException("网易云未明确确认是否需要传输文件，上传已停止。");
            needUpload = need.GetBoolean();
            checkSongId = RequiredCloudUploadCheckSongId(root, "songId");
        }
        progress?.Report(10);
        var filename = Path.GetFileName(path);
        var title = Path.GetFileNameWithoutExtension(filename);
        // The metadata resource allocation and the explicit audio bucket allocation are distinct
        // steps in both Enhanced and go-musicfox; the first resourceId is used for cloud/info.
        async Task<JsonDocument> AllocateAsync(string bucket) => await PostUploadAsync("/weapi/nos/token/alloc", new
        {
            bucket, ext = extension[1..], filename = title, local = false,
            nos_product = 3, type = "audio", md5 = hash
        }).ConfigureAwait(false);
        string resourceId;
        using (var allocation = await AllocateAsync("").ConfigureAwait(false))
            resourceId = RequiredCloudUploadId(RequiredCloudUploadResult(allocation.RootElement), "resourceId");

        if (needUpload)
        {
            string token;
            string objectKey;
            using (var allocation = await AllocateAsync(CloudUploadBucket).ConfigureAwait(false))
            {
                var result = RequiredCloudUploadResult(allocation.RootElement);
                token = CloudText(result, "token");
                objectKey = CloudText(result, "objectKey");
                var returnedBucket = CloudText(result, "bucket");
                if (returnedBucket.Length > 0 && returnedBucket != CloudUploadBucket)
                    throw new NeteaseCloudException("网易云返回的上传存储桶不匹配，上传已停止。");
                if (string.IsNullOrWhiteSpace(token) || token.Length > 8192 || token.Any(char.IsControl))
                    throw new NeteaseCloudException("网易云未返回有效的上传令牌。");
                if (string.IsNullOrWhiteSpace(objectKey) || objectKey is "." or ".." || objectKey.Length > 4096 || objectKey.Any(char.IsControl))
                    throw new NeteaseCloudException("网易云未返回有效的上传对象。");
            }
            CheckSession();
            using var nos = new HttpClient(CloudUploadHandlerFactory?.Invoke() ?? new HttpClientHandler
            {
                UseCookies = false, AllowAutoRedirect = false, UseDefaultCredentials = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            }) { Timeout = TimeSpan.FromMinutes(5) };
            // Never reuse _http: it carries the music account's cookies/default origin headers.
            try
            {
                var server = await GetCloudUploadServerAsync(nos, ct).ConfigureAwait(false);
                CheckSession();
                await TransferCloudFileAsync(nos, server, file, length, hash, token, objectKey, mimeType,
                    CheckSession, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
            {
                throw new HttpRequestException("网易云文件传输超时。", ex);
            }
        }
        CheckSession();
        progress?.Report(92);
        string publishSongId;
        using (var info = await PostUploadAsync("/weapi/upload/cloud/info/v2", new
        {
            md5 = hash, songid = checkSongId, filename, song = title,
            album = "未知专辑", artist = "未知艺术家", bitrate = "999000", resourceId
        }).ConfigureAwait(false))
            publishSongId = RequiredCloudUploadId(info.RootElement, "songId");
        progress?.Report(97);
        // Publish has a documented 201 duplicate/already-present response as well as 200.
        // Do not interpret a generic HTTP 2xx, or an absent response code, as publication.
        CheckSession();
        using (var published = await StartAuthenticatedPost("/weapi/cloud/pub/v2", new { songid = publishSongId }).ConfigureAwait(false))
        {
            CheckSession();
            var root = published.RootElement;
            var code = CloudNumber(root, "code");
            if (code is not (200 or 201)) EnsureCloudSuccess(root);
            if (code == 201 &&
                (!root.TryGetProperty("privateCloud", out var cloud) ||
                 CloudNumber(cloud, "songId")?.ToString(CultureInfo.InvariantCulture) != publishSongId))
                throw new NeteaseCloudException("网易云未确认此歌曲已存在于本人的云盘。", 201);
        }
        CheckSession();
        progress?.Report(100);
    }

    private static JsonElement RequiredCloudUploadResult(JsonElement root)
        => root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            ? result : throw new NeteaseCloudException("网易云未返回有效的上传令牌信息。");

    private static string RequiredCloudUploadCheckSongId(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text) && text.Length <= 512 && !text.Any(char.IsControl))
                    return text;
            }
            else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number.ToString(CultureInfo.InvariantCulture);
            }
        }
        throw new NeteaseCloudException("网易云上传响应缺少有效的歌曲或资源编号。");
    }

    private static string RequiredCloudUploadId(JsonElement root, string name)
    {
        var number = CloudNumber(root, name);
        return number is > 0 ? number.Value.ToString(CultureInfo.InvariantCulture)
            : throw new NeteaseCloudException("网易云上传响应缺少有效的歌曲或资源编号。");
    }

    private static async Task<Uri> GetCloudUploadServerAsync(HttpClient nos, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://wanproxy.127.net/lbs?version=1.0&bucketname=" + CloudUploadBucket);
        using var response = await nos.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        EnsureCloudUploadHttpSuccess(response);
        using var doc = await ReadCloudUploadResponseAsync(response, ct).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("upload", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.String ||
                    !Uri.TryCreate(node.GetString(), UriKind.Absolute, out var uri)) continue;
                // Only exact independently evidenced NOS hosts are trusted; never wildcard domains,
                // returned IPs, userinfo, arbitrary ports, paths, query strings or redirect targets.
                var trustedHost = uri.Host.ToLowerInvariant() switch
                {
                    "nosup-hz1.127.net" => "nosup-hz1.127.net",
                    "nosup-jd1.127.net" => "nosup-jd1.127.net",
                    _ => null
                };
                if (trustedHost is not null &&
                    uri.Scheme is "http" or "https" && uri.IsDefaultPort &&
                    uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0)
                    return new Uri("https://" + trustedHost + "/");
            }
        throw new NeteaseCloudException("网易云未提供受信任的 HTTPS 上传节点，上传已停止。");
    }

    private static async Task TransferCloudFileAsync(HttpClient nos, Uri server, FileStream file,
        long length, string md5, string token, string objectKey, string mimeType, Action checkSession,
        IProgress<int>? progress, CancellationToken ct)
    {
        // Escape the entire key as one segment, including '/', so it can never change the origin/path root.
        var target = new Uri(server, CloudUploadBucket + "/" + Uri.EscapeDataString(objectKey));
        string context = "";
        for (long offset = 0; offset < length;)
        {
            checkSession();
            var count = (int)Math.Min(CloudUploadChunkBytes, length - offset);
            var end = offset + count;
            var query = "?offset=" + offset.ToString(CultureInfo.InvariantCulture) +
                "&complete=" + (end == length ? "true" : "false") + "&version=1.0";
            if (context.Length > 0) query += "&context=" + Uri.EscapeDataString(context);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.AbsoluteUri + query));
            request.Headers.Add("x-nos-token", token);
            request.Content = new CloudUploadChunkContent(file, count, md5, mimeType, checkSession, sent =>
                progress?.Report(10 + (int)((offset + sent) * 80 / length)));
            using var response = await nos.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            checkSession();
            EnsureCloudUploadHttpSuccess(response);
            using var result = await ReadCloudUploadResponseAsync(response, ct).ConfigureAwait(false);
            var root = result.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new NeteaseCloudException("网易云存储服务返回了无法识别的响应。");
            if (root.TryGetProperty("errCode", out var error) && error.ValueKind != JsonValueKind.Null &&
                !(error.ValueKind == JsonValueKind.String && error.GetString() is "" or "0") &&
                !(error.ValueKind == JsonValueKind.Number && error.TryGetInt64(out var numericError) && numericError == 0))
                throw new NeteaseCloudException("网易云存储服务拒绝了文件传输。");
            if (root.TryGetProperty("code", out _) && CloudNumber(root, "code") != 200)
                throw new NeteaseCloudException("网易云存储服务返回了失败状态。");
            if (CloudNumber(root, "offset") != end)
                throw new NeteaseCloudException("网易云存储服务未确认完整接收此文件分块。");
            context = CloudText(root, "context");
            if (end < length && (string.IsNullOrWhiteSpace(context) || context.Length > 8192 || context.Any(char.IsControl)))
                throw new NeteaseCloudException("网易云存储服务未返回有效的分块上传凭据。");
            offset = end;
        }
    }

    private static void EnsureCloudUploadHttpSuccess(HttpResponseMessage response)
    {
        // 3xx is an error: the NOS token and file bytes must never follow a redirect.
        if (!response.IsSuccessStatusCode)
            throw new NeteaseCloudException("网易云文件传输请求失败（HTTP " + (int)response.StatusCode + "）。", (int)response.StatusCode);
    }

    private static async Task<JsonDocument> ReadCloudUploadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Small protocol replies only; avoid buffering an unbounded response in memory.
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (body.Length + count > 64 * 1024)
                throw new NeteaseCloudException("网易云存储服务返回了过大的响应。");
            await body.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }
        try { return JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length)); }
        catch (JsonException ex)
        { throw new NeteaseCloudException("网易云存储服务返回了无法识别的响应。", innerException: ex); }
    }

    private sealed class CloudUploadChunkContent : HttpContent
    {
        private readonly Stream _source;
        private readonly long _length;
        private readonly Action _checkSession;
        private readonly Action<long> _report;

        internal CloudUploadChunkContent(Stream source, long length, string md5, string mimeType, Action checkSession, Action<long> report)
        {
            _source = source;
            _length = length;
            _checkSession = checkSession;
            _report = report;
            Headers.ContentLength = length;
            Headers.ContentType = new MediaTypeHeaderValue(mimeType);
            // NetEase's NOS upload protocol uses the lowercase hexadecimal whole-file MD5.
            Headers.TryAddWithoutValidation("Content-MD5", md5);
        }

        protected override bool TryComputeLength(out long length) { length = _length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var buffer = new byte[128 * 1024];
            long sent = 0;
            while (sent < _length)
            {
                ct.ThrowIfCancellationRequested();
                _checkSession();
                var count = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, _length - sent)), ct).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("上传音频在传输期间长度发生变化。");
                await stream.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                sent += count;
                _report(sent);
            }
        }
    }
}
