using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Services;

// No sockets, credentials or real account are used. Both transports reject unrecognised endpoints.
var sandbox = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "upload-checks-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(sandbox);
var passed = 0;
try
{
    async Task Run(string name, Func<Task> check)
    {
        await check();
        Console.WriteLine("PASS " + name);
        passed++;
    }
    await Run("real file, two streamed chunks, exact bytes/MD5/headers, info then publish", async () =>
    {
        using var fixture = await Fixture.Create(sandbox, 8 * 1024 * 1024 + 417);
        var events = new ImmediateProgress();
        await fixture.Client.UploadCloudTrackAsync(fixture.FilePath, events);
        Equal(fixture.Bytes, fixture.Service.Received.ToArray(), "uploaded bytes");
        Assert(fixture.Service.Chunks == 2, "two chunks");
        Assert(fixture.Service.InfoCalls == 1 && fixture.Service.PublishCalls == 1, "publish once");
        Assert(events.Values[0] == 0 && events.Values[^1] == 100 && events.Values.SequenceEqual(events.Values.Order()), "monotonic progress");
        Assert(fixture.Service.Order.SequenceEqual(new[] { "account", "check", "token", "token", "lbs", "chunk", "chunk", "info", "publish" }), "protocol order");
        Assert(fixture.Service.LastChunkComplete && fixture.Service.SecondChunkContext, "offset, context and final complete");
        Assert(fixture.Service.FileWritePrevented, "file locked against concurrent writes");
    });
    await Run("explicit needUpload=false skips transport but still allocates info and publishes", async () =>
    {
        using var f = await Fixture.Create(sandbox, 48);
        f.Service.CheckResponse = "{\"code\":200,\"needUpload\":false,\"songId\":\"800\"}";
        await f.Client.UploadCloudTrackAsync(f.FilePath);
        Assert(f.Service.NosCalls == 0 && f.Service.TokenCalls == 1 && f.Service.PublishCalls == 1, "deduplicated flow");
    });
    await Run("case-insensitive .MP3 and .m4a send correct MIME", async () =>
    {
        foreach (var pair in new[] { (".MP3", "audio/mpeg"), (".m4a", "audio/mp4") })
        {
            using var f = await Fixture.Create(sandbox, 129, pair.Item1);
            f.Service.ExpectedMime = pair.Item2;
            await f.Client.UploadCloudTrackAsync(f.FilePath);
            Assert(f.Service.PublishCalls == 1, "format published");
        }
    });
    foreach (var response in new[]
    {
        "{\"code\":200,\"songId\":\"800\"}",
        "{\"code\":200,\"needUpload\":true,\"songId\":\"\"}",
        "{\"code\":200,\"needUpload\":0,\"songId\":\"800\"}",
        "{\"code\":501,\"message\":\"file too large\"}",
        "{\"code\":301,\"message\":\"login expired\"}",
        "not json"
    })
        await Run("invalid/failed check cannot allocate or publish: " + response, async () =>
        {
            using var f = await Fixture.Create(sandbox, 51);
            f.Service.CheckResponse = response;
            await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
            Assert(f.Service.TokenCalls == 0 && f.Service.NosCalls == 0 && f.Service.PublishCalls == 0, "stop before allocation");
        });
    await Run("token error prevents all file transfer and publication", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.TokenResponse = "{\"code\":500,\"message\":\"token failed\"}";
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        Assert(f.Service.NosCalls == 0 && f.Service.PublishCalls == 0, "token stop");
    });
    foreach (var endpoint in new[]
    {
        "https://attacker.example/", "https://nosup-hz1.127.net.attacker.example/",
        "https://user@nosup-hz1.127.net/", "https://nosup-hz1.127.net:444/",
        "https://nosup-hz1.127.net/other", "http://127.0.0.1/", "file:///etc/passwd"
    })
        await Run("LBS destination rejected: " + endpoint, async () =>
        {
            using var f = await Fixture.Create(sandbox, 51);
            f.Service.LbsNode = endpoint;
            await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
            Assert(f.Service.Chunks == 0 && f.Service.PublishCalls == 0, "untrusted destination stop");
        });
    await Run("opaque hex check songId and nosup-jd1 LBS node succeed", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.CheckResponse = "{\"code\":200,\"needUpload\":true,\"songId\":\"8024EEF1A4A300CB655049E1FC4723AE0B3CF87E04DBB7BF60FF7C42E5A6EE6FACE09F440FC8A9481F1E29C95841353D76A9D9C30F23027B85F3127C0D9100B2\"}";
        f.Service.LbsNode = "http://nosup-jd1.127.net/";
        await f.Client.UploadCloudTrackAsync(f.FilePath);
        Assert(f.Service.Chunks == 1 && f.Service.PublishCalls == 1, "opaque songId and jd1 node");
    });
    await Run("HTTP-only official LBS node is upgraded to HTTPS", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.LbsNode = "http://nosup-hz1.127.net/";
        await f.Client.UploadCloudTrackAsync(f.FilePath);
        Assert(f.Service.Chunks == 1 && f.Service.PublishCalls == 1, "HTTPS node");
    });
    foreach (var mode in new[] { "http-error", "redirect", "bad-offset", "nos-error", "nos-numeric-error", "nos-code-error", "timeout", "bad-json", "no-context" })
        await Run("failed NOS cannot info/publish: " + mode, async () =>
        {
            using var f = await Fixture.Create(sandbox, mode == "no-context" ? 8 * 1024 * 1024 + 1 : 129);
            f.Service.NosFailure = mode;
            var events = new ImmediateProgress();
            await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath, events));
            Assert(f.Service.InfoCalls == 0 && f.Service.PublishCalls == 0 && !events.Values.Contains(100), "NOS failure stop");
        });
    await Run("cloud info rejection cannot publish", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.InfoResponse = "{\"code\":410,\"message\":\"server rejected\"}";
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        Assert(f.Service.Chunks == 1 && f.Service.InfoCalls == 1 && f.Service.PublishCalls == 0, "info stop");
    });
    await Run("publish failure does not report success", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.PublishResponse = "{\"code\":500,\"message\":\"publish failed\"}";
        var events = new ImmediateProgress();
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath, events));
        Assert(f.Service.PublishCalls == 1 && !events.Values.Contains(100), "publish failure");
    });
    await Run("201 only succeeds with matching cloud record", async () =>
    {
        using var f = await Fixture.Create(sandbox, 51);
        f.Service.PublishResponse = "{\"code\":201,\"privateCloud\":{\"songId\":801}}";
        await f.Client.UploadCloudTrackAsync(f.FilePath);
        using var mismatch = await Fixture.Create(sandbox, 51);
        mismatch.Service.PublishResponse = "{\"code\":201,\"privateCloud\":{\"songId\":999}}";
        await MustFail(() => mismatch.Client.UploadCloudTrackAsync(mismatch.FilePath));
    });
    await Run("cancel while streaming prevents further chunks, info and publish", async () =>
    {
        using var f = await Fixture.Create(sandbox, 8 * 1024 * 1024 + 417);
        using var cancel = new CancellationTokenSource();
        f.Service.CancelDuringWrite = cancel;
        await MustCancel(() => f.Client.UploadCloudTrackAsync(f.FilePath, ct: cancel.Token));
        Assert(f.Service.Received.Length is > 0 and < 8 * 1024 * 1024 && f.Service.InfoCalls == 0 && f.Service.PublishCalls == 0, "cancelled stream");
    });
    await Run("cancel after transfer before cloud info prevents publication", async () =>
    {
        using var f = await Fixture.Create(sandbox, 129);
        using var cancel = new CancellationTokenSource();
        await MustCancel(() => f.Client.UploadCloudTrackAsync(f.FilePath,
            new ImmediateProgress(p => { if (p == 92) cancel.Cancel(); }), cancel.Token));
        Assert(f.Service.InfoCalls == 0 && f.Service.PublishCalls == 0, "cancel before info");
    });
    await Run("logout during NOS stream stops upload before publication", async () =>
    {
        using var f = await Fixture.Create(sandbox, 8 * 1024 * 1024 + 417);
        f.Service.DuringStream = () => f.Client.Logout();
        await MustCancel(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        Assert(f.Service.InfoCalls == 0 && f.Service.PublishCalls == 0, "account changed");
    });
    await Run("authenticated server owner mismatch fails before check", async () =>
    {
        using var f = await Fixture.Create(sandbox, 129);
        f.Service.AccountId = 999;
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        Assert(f.Service.CheckCalls == 0 && f.Service.PublishCalls == 0, "server account mismatch");
    });
    await Run("unsupported extension/empty/oversize/missing files rejected without API call", async () =>
    {
        using var f = await Fixture.Create(sandbox, 129, ".exe");
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        var empty = Path.Combine(sandbox, "empty.mp3");
        await File.WriteAllBytesAsync(empty, []);
        await MustFail(() => f.Client.UploadCloudTrackAsync(empty));
        var large = Path.Combine(sandbox, "large.flac");
        using (var stream = File.Create(large)) stream.SetLength(NeteaseApiClient.CloudUploadMaxBytes + 1);
        await MustFail(() => f.Client.UploadCloudTrackAsync(large));
        await MustFail(() => f.Client.UploadCloudTrackAsync(Path.Combine(sandbox, "missing.mp3")));
        Assert(f.Service.Order.Count == 0, "no API for invalid local file");
    });
    await Run("unlogged/cancelled caller rejected immediately", async () =>
    {
        using var f = await Fixture.Create(sandbox, 129);
        f.Client.Logout();
        await MustFail(() => f.Client.UploadCloudTrackAsync(f.FilePath));
        Assert(f.Service.Order.Count == 0, "no guest API");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await MustCancel(() => f.Client.UploadCloudTrackAsync(f.FilePath, ct: cancel.Token));
    });
    await Run("file IO and network are never started on caller synchronization context", async () =>
    {
        using var f = await Fixture.Create(sandbox, 129);
        var original = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new ThrowingContext());
            var task = f.Client.UploadCloudTrackAsync(f.FilePath);
            SynchronizationContext.SetSynchronizationContext(original);
            await task;
            Assert(f.Service.SawOnlyWorkerContext, "all HTTP calls off UI context");
        }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
    });
    Console.WriteLine($"UploadChecks: {passed} passed; no network/account used.");
}
finally
{
    // Only this newly-created, absolute, per-run test directory is removed.
    if (!sandbox.StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) ||
        new DirectoryInfo(sandbox).Attributes.HasFlag(FileAttributes.ReparsePoint))
        throw new InvalidOperationException("Unsafe test cleanup path");
    Directory.Delete(sandbox, true);
}

static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Equal(byte[] expected, byte[] actual, string message) => Assert(expected.SequenceEqual(actual), message);
static async Task MustFail(Func<Task> action)
{
    try { await action(); }
    catch (Exception ex) when (ex is NeteaseCloudException or IOException or HttpRequestException) { return; }
    throw new Exception("Expected a real failure");
}
static async Task MustCancel(Func<Task> action)
{
    try { await action(); }
    catch (OperationCanceledException) { return; }
    throw new Exception("Expected cancellation");
}

sealed class Fixture : IDisposable
{
    public required NeteaseApiClient Client { get; init; }
    public required FakeService Service { get; init; }
    public required string FilePath { get; init; }
    public required byte[] Bytes { get; init; }
    public static async Task<Fixture> Create(string root, int size, string ext = ".flac")
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(root, id + ext);
        var bytes = new byte[size];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 17 + 3);
        await File.WriteAllBytesAsync(path, bytes);
        var fake = new FakeService(path, bytes);
        var sessionPath = Path.Combine(root, id + ".json");
        await File.WriteAllTextAsync(sessionPath, "{\"MUSIC_U\":\"offline-ticket\"}");
        var client = new NeteaseApiClient(new DelegateHandler(fake.Auth), sessionPath);
        client.CloudUploadHandlerFactory = () => new DelegateHandler(fake.Nos);
        await client.RefreshUserProfileAsync();
        fake.Order.Clear();
        fake.SawOnlyWorkerContext = true;
        return new Fixture { Client = client, Service = fake, FilePath = path, Bytes = bytes };
    }
    public void Dispose() { Client.Dispose(); Service.Received.Dispose(); }
}

sealed class FakeService(string filePath, byte[] expected)
{
    public List<string> Order { get; } = [];
    public MemoryStream Received { get; } = new();
    public int AccountId = 42;
    public string CheckResponse = "{\"code\":200,\"needUpload\":true,\"songId\":\"800\"}";
    public string? TokenResponse;
    public string InfoResponse = "{\"code\":200,\"songId\":\"801\"}";
    public string PublishResponse = "{\"code\":200}";
    public string LbsNode = "https://nosup-hz1.127.net/";
    public string? NosFailure;
    public string ExpectedMime = "audio/flac";
    public int Chunks, TokenCalls, InfoCalls, PublishCalls, NosCalls, CheckCalls;
    public bool LastChunkComplete, SecondChunkContext, FileWritePrevented, SawOnlyWorkerContext = true;
    public CancellationTokenSource? CancelDuringWrite;
    public Action? DuringStream;

    public async Task<HttpResponseMessage> Auth(HttpRequestMessage request, CancellationToken ct)
    {
        SawOnlyWorkerContext &= SynchronizationContext.Current == null;
        var path = request.RequestUri!.AbsolutePath;
        var expectedHost = path is "/weapi/cloud/upload/check" or "/weapi/cloud/pub/v2" ? "interface.music.163.com" : "music.163.com";
        Require(request.Method == HttpMethod.Post && request.RequestUri.Scheme == "https" && request.RequestUri.Host == expectedHost, "authenticated origin and path");
        Require(request.Headers.GetValues("Origin").Single() == "https://music.163.com", "authenticated origin header");
        var body = await request.Content!.ReadAsStringAsync(ct);
        var fields = body.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Require(fields.Count == 2 && fields.ContainsKey("params") && fields.TryGetValue("encSecKey", out var encryptedKey) && encryptedKey.Length == 256, "actual WEAPI encryption");
        switch (path)
        {
            case "/weapi/nuser/account/get":
            case "/weapi/w/nuser/account/get":
                Order.Add("account");
                return Json($"{{\"code\":200,\"profile\":{{\"userId\":{AccountId},\"nickname\":\"offline fake\"}}}}");
            case "/weapi/cloud/upload/check":
                Order.Add("check"); CheckCalls++;
                return Json(CheckResponse);
            case "/weapi/nos/token/alloc":
                Order.Add("token"); TokenCalls++;
                return Json(TokenResponse ?? "{\"code\":200,\"result\":{\"resourceId\":\"900\",\"bucket\":\"jd-musicrep-privatecloud-audio-public\",\"token\":\"offline-nos-token\",\"objectKey\":\"obj/test/key.flac\"}}");
            case "/weapi/upload/cloud/info/v2":
                Order.Add("info"); InfoCalls++;
                return Json(InfoResponse);
            case "/weapi/cloud/pub/v2":
                Order.Add("publish"); PublishCalls++;
                return Json(PublishResponse);
            default: throw new Exception("Unexpected authenticated request: " + path);
        }
    }
    public async Task<HttpResponseMessage> Nos(HttpRequestMessage request, CancellationToken ct)
    {
        SawOnlyWorkerContext &= SynchronizationContext.Current == null;
        NosCalls++;
        Require(!request.Headers.Contains("Cookie") && !request.Headers.Contains("Authorization") &&
            !request.Headers.Contains("Origin") && !request.Headers.Contains("Referer"), "no account header on NOS");
        var uri = request.RequestUri!;
        Require(uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0, "HTTPS only");
        if (uri.Host == "wanproxy.127.net")
        {
            Order.Add("lbs");
            Require(request.Method == HttpMethod.Get && !request.Headers.Contains("x-nos-token"), "LBS without upload token");
            return Json(JsonSerializer.Serialize(new { upload = new[] { LbsNode } }));
        }
        Require(uri.Host is "nosup-hz1.127.net" or "nosup-jd1.127.net", "exact NOS origin");
        Require(request.Method == HttpMethod.Post && uri.AbsolutePath.StartsWith("/jd-musicrep-privatecloud-audio-public/", StringComparison.Ordinal), "upload path and method");
        Require(request.Headers.GetValues("x-nos-token").Single() == "offline-nos-token", "NOS token");
        Require(request.Content!.Headers.GetValues("Content-MD5").Single() == Convert.ToHexStringLower(MD5.HashData(expected)), "whole-file MD5");
        Require(request.Content.Headers.ContentType!.MediaType == ExpectedMime, "audio MIME");
        var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Require(long.Parse(query["offset"]) == Received.Length && query["version"] == "1.0", "exact offset/version");
        if (Chunks > 0) SecondChunkContext = query.TryGetValue("context", out var context) && context == "offline+context/=";
        LastChunkComplete = query["complete"] == "true";
        try { using var writer = File.Open(filePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
        catch (IOException) { FileWritePrevented = true; }
        var start = Received.Length;
        using var sink = new InspectingStream(Received, () =>
        {
            CancelDuringWrite?.Cancel();
            var change = DuringStream;
            DuringStream = null;
            change?.Invoke();
        });
        await request.Content.CopyToAsync(sink, ct);
        Require(Received.Length - start == request.Content.Headers.ContentLength, "per-chunk content length");
        Chunks++; Order.Add("chunk");
        if (NosFailure == "redirect")
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://attacker.example/steal");
            return response;
        }
        if (NosFailure == "http-error") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        if (NosFailure == "bad-json") return Json("not json");
        if (NosFailure == "nos-error") return Json("{\"errCode\":\"UploadFailed\",\"offset\":" + Received.Length + "}");
        if (NosFailure == "nos-numeric-error") return Json("{\"errCode\":500,\"offset\":" + Received.Length + "}");
        if (NosFailure == "nos-code-error") return Json("{\"code\":500,\"offset\":" + Received.Length + "}");
        if (NosFailure == "timeout") throw new TaskCanceledException("offline timeout", new TimeoutException("offline timeout"), ct);
        return Json(JsonSerializer.Serialize(new
        {
            offset = NosFailure == "bad-offset" ? Received.Length - 1 : Received.Length,
            context = NosFailure == "no-context" ? "" : "offline+context/=",
            requestId = "offline-request"
        }));
    }
    private static void Require(bool ok, string why) { if (!ok) throw new Exception("Fake service assertion: " + why); }
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
}
sealed class ImmediateProgress(Action<int>? changed = null) : IProgress<int>
{
    public List<int> Values { get; } = [];
    public void Report(int value) { Values.Add(value); changed?.Invoke(value); }
}
sealed class ThrowingContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => throw new Exception("UI synchronization context used");
}
sealed class InspectingStream(Stream output, Action written) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => output.Length;
    public override long Position { get => output.Position; set => throw new NotSupportedException(); }
    public override void Flush() => output.Flush();
    public override void Write(byte[] buffer, int offset, int count) { output.Write(buffer, offset, count); written(); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    { await output.WriteAsync(buffer, ct); written(); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
