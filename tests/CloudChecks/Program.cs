using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

var failures = 0;
var checks = 0;
await Check("logged-out cloud is a login error, without HTTP", async () =>
{
    using var f = new Fixture();
    await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync(), e => e.RequiresLogin);
    Equal(0, f.Handler.Paths.Count);
});
await Check("invalid pagination and cancelled tokens do not send HTTP", async () =>
{
    using var f = new Fixture();
    await Throws<ArgumentOutOfRangeException>(() => f.Client.GetCloudDrivePageAsync(-1));
    await Throws<ArgumentOutOfRangeException>(() => f.Client.GetCloudDrivePageAsync(limit: 0));
    await Throws<ArgumentOutOfRangeException>(() => f.Client.GetCloudDrivePageAsync(limit: 1001));
    await Throws<OperationCanceledException>(() => f.Client.GetCloudDrivePageAsync(ct: new CancellationToken(true)));
    Equal(0, f.Handler.Paths.Count);
});
await Check("matched rows retain upload ID, owner, metadata, and original entitlement", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"count":3,"hasMore":true,"size":"1234567890123","maxSize":"9999999999999","data":[{"songId":"900000000001","songName":"自存歌曲","album":"原始专辑","cover":12345,"simpleSong":{"id":12,"name":"目录名","ar":[{"id":7,"name":"甲"},{"id":"8","name":"乙"}],"al":{"id":9,"name":"目录专辑","picUrl":"http://example.invalid/cover"},"dt":123456,"fee":1,"noCopyrightRcmd":{"type":2},"privilege":{"st":-200}}}]}""";
    var page = await f.Client.GetCloudDrivePageAsync(offset: 1, limit: 1);
    Equal(2, page.NextOffset); Equal(3, page.Total); Equal(1234567890123L, page.UsedBytes);
    Equal(9999999999999L, page.CapacityBytes);
    var track = page.Tracks.Single();
    Equal(900000000001L, track.Id); Equal(42L, track.CloudOwnerId); Equal(MusicSource.Netease, track.Source);
    Equal("自存歌曲", track.Name); Equal("甲 / 乙", track.Artists); Equal("原始专辑", track.Album);
    Equal("https://example.invalid/cover", track.CoverUrl); Equal(0, track.Fee); Equal(2, track.Index);
    Equal(123456L, track.DurationMs); Equal(7L, track.PrimaryArtistId);
    Equal(true, track.ArtistList[0].HasTrailingSeparator);
    Equal("/weapi/v1/cloud/get", f.Handler.Paths.Last());
});
await Check("unmatched files remain playable records without catalogue metadata", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"hasMore":false,"data":[{"songId":987,"fileName":"我的录音.flac","artist":"本人","album":"家庭录音"}]}""";
    var track = (await f.Client.GetCloudDrivePageAsync()).Tracks.Single();
    Equal(987L, track.Id); Equal("我的录音.flac", track.Name); Equal("本人", track.Artists);
    Equal("家庭录音", track.Album); Equal(42L, track.CloudOwnerId);
    f.Json = """{"code":200,"url":"https://example.invalid/original.flac","size":"7654321"}""";
    var url = await f.Client.GetCloudSongUrlAsync(track);
    Equal("https://example.invalid/original.flac", url.Url); Equal<string?>(null, url.Level); Equal(7654321L, url.Size);
    Equal("/weapi/cloud/dowonload", f.Handler.Paths.Last());
});
await Check("invalid upload IDs never fall back to public IDs and raw page size advances offset", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"count":99,"hasMore":true,"data":[{"simpleSong":{"id":11}},{"songId":"0","simpleSong":{"id":22}},{"songId":"9223372036854775808","simpleSong":{"id":33}},{"songId":"-5","simpleSong":{"id":44}}]}""";
    var page = await f.Client.GetCloudDrivePageAsync(10, 4);
    Equal(0, page.Tracks.Count); Equal(14, page.NextOffset); Equal(99, page.Total);
});
await Check("mixed invalid rows preserve raw positional indexes", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"hasMore":1,"data":[{"songId":0},{"songId":"123"}]}""";
    var page = await f.Client.GetCloudDrivePageAsync(10, 2);
    Equal(12, page.NextOffset); Equal(12, page.Tracks.Single().Index);
});
await Check("explicit last page overrides stale total", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"count":10000,"hasMore":false,"data":[{"songId":1}]}""";
    Equal<int?>(null, (await f.Client.GetCloudDrivePageAsync()).NextOffset);
});
await Check("count fallback and missing metadata are supported", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"count":"9","data":[{"songId":1}]}""";
    var page = await f.Client.GetCloudDrivePageAsync(2);
    Equal(3, page.NextOffset); Equal(9, page.Total); Equal<long?>(null, page.UsedBytes);
    f.Json = """{"code":200,"data":[{"songId":1}]}""";
    Equal(1, (await f.Client.GetCloudDrivePageAsync(limit: 1)).NextOffset);
});
await Check("empty page terminates even when upstream claims more", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"count":99,"hasMore":true,"data":[]}""";
    var page = await f.Client.GetCloudDrivePageAsync(9);
    Equal(0, page.Tracks.Count); Equal<int?>(null, page.NextOffset);
});
await Check("offset overflow fails explicitly", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"hasMore":true,"data":[{"songId":1}]}""";
    await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync(int.MaxValue));
});
await Check("malformed schema is not reported as an empty successful drive", async () =>
{
    using var f = await Fixture.LoggedIn();
    foreach (var json in new[] { "{}", "[]", "{\"code\":200}", "{\"code\":200,\"data\":{}}", "{\"code\":200,\"data\":[null]}", "{\"code\":200,\"data\":[],\"hasMore\":\"yes\"}", "invalid json" })
    {
        f.Json = json;
        await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync());
    }
});
await Check("login and upstream failures preserve distinct status", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":301,"message":"登录失效"}""";
    await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync(), e => e.RequiresLogin && e.Code == 301 && e.Message == "登录失效");
    f.Json = """{"code":-460,"msg":"验证失败"}""";
    await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync(), e => !e.RequiresLogin && e.Code == -460 && e.Message == "验证失败");
    f.Handler.Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    await Throws<NeteaseCloudException>(() => f.Client.GetCloudDrivePageAsync(), e => e.RequiresLogin && e.Code == 401);
});
await Check("network failures stay network failures", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Handler.Responder = (_, _) => throw new HttpRequestException("offline");
    await Throws<HttpRequestException>(() => f.Client.GetCloudDrivePageAsync());
    await Throws<HttpRequestException>(() => f.Client.GetCloudSongUrlAsync(Owned()));
});
await Check("request timeouts are network errors, not user cancellations", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Handler.Responder = (_, _) => throw new TaskCanceledException("HTTP timeout", new TimeoutException());
    await Throws<HttpRequestException>(() => f.Client.GetCloudDrivePageAsync());
    await Throws<HttpRequestException>(() => f.Client.GetCloudSongUrlAsync(Owned()));
    var timeout = await f.Client.GetSongUrlDetailedAsync(987, AudioQuality.Standard);
    Equal(NeteaseApiClient.SongUrlFailureReason.NetworkOrPolicyError, timeout.FailureReason);
});
await Check("in-flight cloud cancellation remains cancellation", async () =>
{
    using var f = await Fixture.LoggedIn();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Handler.Responder = async (_, ct) => { started.SetResult(); return await new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(ct); };
    using var cancel = new CancellationTokenSource();
    var pending = f.Client.GetCloudDrivePageAsync(ct: cancel.Token);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
    await Throws<OperationCanceledException>(() => pending);
});
await Check("raw playback and deletion reject other owners and sources before sending", async () =>
{
    using var f = await Fixture.LoggedIn();
    foreach (var track in new[] { Owned(43), new TrackItem { Id = 1 }, new TrackItem { Id = 1, Source = MusicSource.QQ, CloudOwnerId = 42 } })
    {
        await Throws<NeteaseCloudException>(() => f.Client.GetCloudSongUrlAsync(track), e => e.RequiresLogin);
        await Throws<NeteaseCloudException>(() => f.Client.DeleteCloudTrackAsync(track), e => e.RequiresLogin);
    }
    var invalid = Owned(); invalid.Id = 0;
    await Throws<NeteaseCloudException>(() => f.Client.DeleteCloudTrackAsync(invalid));
    Equal(2, f.Handler.Paths.Count); // Only the fake account and membership queries.
});
await Check("raw playback rejects missing addresses and non-HTTP schemes", async () =>
{
    using var f = await Fixture.LoggedIn();
    foreach (var url in new[] { "", "file:///c:/secret.mp3", "javascript:alert(1)" })
    {
        f.Json = "{\"code\":200,\"url\":\"" + url + "\"}";
        await Throws<NeteaseCloudException>(() => f.Client.GetCloudSongUrlAsync(Owned()));
    }
});
await Check("cloud page, raw URL and deletion reject late results after logout", async () =>
{
    foreach (var operation in new Func<NeteaseApiClient, Task>[] { c => c.GetCloudDrivePageAsync(), c => c.GetCloudSongUrlAsync(Owned()), c => c.DeleteCloudTrackAsync(Owned()) })
    {
        using var f = await Fixture.LoggedIn();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Handler.Responder = (_, _) => response.Task;
        var pending = operation(f.Client);
        f.Client.Logout();
        response.SetResult(JsonResponse("""{"code":200,"data":[{"songId":1}],"url":"https://example.invalid/old","succIds":[987]}"""));
        await Throws<OperationCanceledException>(() => pending);
    }
});
await Check("delete confirms the logged-in cloud endpoint and failure IDs", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = """{"code":200,"succIds":["987"],"failIds":[]}""";
    await f.Client.DeleteCloudTrackAsync(Owned());
    Equal("/weapi/cloud/del", f.Handler.Paths.Last());
    foreach (var json in new[] { "{\"code\":404}", "{\"code\":200,\"failIds\":[987]}", "{\"code\":200,\"succIds\":[111]}" })
    {
        f.Json = json;
        await Throws<NeteaseCloudException>(() => f.Client.DeleteCloudTrackAsync(Owned()));
    }
});
await Check("ordinary URL cache is reused only inside one session", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Json = SongUrl("old");
    Equal("https://m801.music.126.net/old", (await f.Client.GetSongUrlAsync(987, AudioQuality.Standard)).Url);
    var requests = f.Handler.Paths.Count;
    var cached = await f.Client.GetSongUrlDetailedAsync(987, AudioQuality.Standard);
    Equal(requests, f.Handler.Paths.Count);
    Equal<double?>(-3.5, cached.ReplayGainDb);
    Equal<double?>(0.9, cached.ReplayPeak);
    await Throws<OperationCanceledException>(() => f.Client.GetSongUrlAsync(987, AudioQuality.Standard, new CancellationToken(true)));
    f.Client.Logout(); await f.Login(43); f.Json = SongUrl("new");
    Equal("https://m801.music.126.net/new", (await f.Client.GetSongUrlAsync(987, AudioQuality.Standard)).Url);
    Equal(requests + 3, f.Handler.Paths.Count);
});
await Check("clear-cache generation blocks stale URL return and stale cache writes", async () =>
{
    using var f = await Fixture.LoggedIn();
    var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Handler.Responder = (_, _) => response.Task;
    var pending = f.Client.GetSongUrlAsync(987, AudioQuality.Standard);
    f.Client.ClearPlaybackUrlCache();
    response.SetResult(JsonResponse(SongUrl("stale")));
    await Throws<OperationCanceledException>(() => pending);
    f.Handler.Responder = null; f.Json = SongUrl("fresh");
    Equal("https://m801.music.126.net/fresh", (await f.Client.GetSongUrlAsync(987, AudioQuality.Standard)).Url);
});
await Check("late profile refresh cannot resurrect a logged-out account", async () =>
{
    using var f = await Fixture.LoggedIn();
    var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    f.Handler.InterceptProfile = true;
    f.Handler.Responder = (_, _) => response.Task;
    var pending = f.Client.RefreshUserProfileAsync();
    f.Client.Logout();
    response.SetResult(JsonResponse("""{"code":200,"profile":{"userId":42}}"""));
    await Throws<OperationCanceledException>(() => pending); Equal(false, f.Client.CurrentUser.IsLoggedIn);
});
await Check("ordinary URL distinguishes all-network failure from an unavailable response", async () =>
{
    using var f = await Fixture.LoggedIn();
    f.Handler.Responder = (_, _) => throw new HttpRequestException("offline");
    var failed = await f.Client.GetSongUrlDetailedAsync(987, AudioQuality.Standard);
    Equal(NeteaseApiClient.SongUrlFailureReason.NetworkOrPolicyError, failed.FailureReason);
    Equal<string?>(null, failed.Url);
    f.Handler.Responder = null; f.Json = """{"code":200,"data":[{"id":987,"url":null}]}""";
    var unavailable = await f.Client.GetSongUrlDetailedAsync(987, AudioQuality.Standard);
    Equal(NeteaseApiClient.SongUrlFailureReason.CopyrightOrUnavailable, unavailable.FailureReason);
    Equal<string?>(null, unavailable.Url);
});
await Check("ordinary URL refuses trials, different or missing IDs and invalid schemes", async () =>
{
    using var f = await Fixture.LoggedIn();
    foreach (var row in new[] { "{\"id\":987,\"url\":\"https://example.invalid/trial\",\"freeTrialInfo\":{\"start\":0,\"end\":30}}", "{\"id\":123,\"url\":\"https://example.invalid/wrong\"}", "{\"url\":\"https://example.invalid/missing-id\"}", "{\"id\":987,\"url\":\"file:///tmp/secret\"}" })
    {
        f.Json = "{\"code\":200,\"data\":[" + row + "]}";
        Equal<string?>(null, (await f.Client.GetSongUrlAsync(987, AudioQuality.Standard)).Url);
    }
    f.Json = SongUrl("full");
    Equal("https://m801.music.126.net/full", (await f.Client.GetSongUrlAsync(987, AudioQuality.Standard)).Url);
});
await Check("ordinary cancellation stops fallback requests", async () =>
{
    using var f = await Fixture.LoggedIn();
    using var cancel = new CancellationTokenSource();
    var before = f.Handler.Paths.Count;
    f.Handler.Responder = (_, ct) => { cancel.Cancel(); throw new OperationCanceledException(ct); };
    await Throws<OperationCanceledException>(() => f.Client.GetSongUrlAsync(987, AudioQuality.HiRes, cancel.Token));
    Equal(before + 1, f.Handler.Paths.Count);
});
Console.WriteLine($"CloudChecks: {checks - failures}/{checks} passed. Fake handlers only; no account or external HTTP access.");
return failures == 0 ? 0 : 1;

async Task Check(string name, Func<Task> action)
{
    checks++;
    try { await action(); Console.WriteLine("PASS " + name); }
    catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e); }
}
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected '{expected}', got '{actual}'");
}
static async Task Throws<T>(Func<Task> action, Func<T, bool>? predicate = null) where T : Exception
{
    try { await action(); }
    catch (T e) { if (predicate == null || predicate(e)) return; throw new Exception("Exception status did not match", e); }
    throw new Exception("Expected " + typeof(T).Name);
}
static TrackItem Owned(long owner = 42) => new() { Id = 987, CloudOwnerId = owner, Source = MusicSource.Netease };
static string SongUrl(string name) => "{\"code\":200,\"data\":[{\"id\":987,\"url\":\"https://m801.music.126.net/" + name + "\",\"size\":123,\"level\":\"standard\",\"gain\":-3.5,\"peak\":0.9}]}";
static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

sealed class Fixture : IDisposable
{
    public readonly FakeHandler Handler = new();
    public NeteaseApiClient Client { get; }
    public string Json { set => Handler.Json = value; }
    public Fixture()
    {
        var path = Path.Combine(Environment.CurrentDirectory, "tests", "CloudChecks", "artifacts", "sessions", Guid.NewGuid().ToString("N"), "session.json");
        Client = new NeteaseApiClient(Handler, path, new NeteaseAudioUrlPolicy(
            (_, _) => ValueTask.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_, _, _) => ValueTask.FromException<Stream>(new InvalidOperationException("Unexpected audio connection"))));
    }
    public async Task Login(long user = 42)
    {
        Handler.UserId = user;
        var result = await Client.LoginWithCookieAsync("MUSIC_U=offline-fixture");
        if (!result.Ok || Client.CurrentUser.UserId != user) throw new InvalidOperationException("Fixture login failed");
    }
    public static async Task<Fixture> LoggedIn() { var f = new Fixture(); await f.Login(); return f; }
    public void Dispose() => Client.Dispose();
}
sealed class FakeHandler : HttpMessageHandler
{
    public long UserId = 42;
    public string Json = "{}";
    public bool InterceptProfile;
    public readonly List<string> Paths = [];
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Responder;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Host is not ("music.163.com" or "interfacepc.music.163.com") || uri.Scheme != "https") throw new Exception("Unexpected upstream address");
        if (request.Method != HttpMethod.Post) throw new Exception("Expected POST");
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        if (!body.StartsWith("params=", StringComparison.Ordinal)) throw new Exception("Expected production encryption");
        if (uri.AbsolutePath.StartsWith("/weapi/") && !body.Contains("encSecKey=", StringComparison.Ordinal)) throw new Exception("Missing WEAPI key");
        Paths.Add(uri.AbsolutePath);
        if (uri.AbsolutePath == "/weapi/music-vip-membership/client/vip/info") return Response("{\"code\":200}");
        if (!InterceptProfile && uri.AbsolutePath == "/weapi/w/nuser/account/get")
            return Response("{\"code\":200,\"profile\":{\"userId\":" + UserId + ",\"nickname\":\"offline fixture\"}}");
        if (Responder != null) return await Responder(request, cancellationToken);
        return Response(Json);
    }
    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
