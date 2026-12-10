using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

// All paths and HTTP responses belong to this test. No provider receives a request.
var profile = Path.GetFullPath(Path.Combine("artifacts", "account-checks", Guid.NewGuid().ToString("N")));
Environment.SetEnvironmentVariable("PURETUNE_DATA_DIR", profile);
var count = 0;
void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); count++; }
try
{
    var handler = new Handler();
    using var client = new QQMusicApiClient(handler);
    Check(client.SaveCookieString("uin=12345; qm_keyst=FAKE_ONE"), "fixture login");
    var revision = client.SessionRevision;
    Check(!client.SaveCookieString("uin=88888; unrelated=STALE"), "reject half-entered credentials");
    Check(client.HasCookie && revision == client.SessionRevision, "rejected paste keeps active session");
    var denied = await client.GetSongUrlAsync("fixtureA", AudioQuality.Standard, "fixtureFile");
    Check(handler.LastOwner == "12345" && handler.LastKey == "FAKE_ONE", "first source account intact");
    Check(denied.Url == null && handler.Vkeys == 1, "explicit rights denial stops even if a URL is present");
    Check(client.SaveCookieString("uin=23456; qqmusic_key=FAKE_TWO"), "replacement login");
    await client.GetSongUrlAsync("fixtureB", AudioQuality.Standard, "fixtureFile");
    Check(handler.LastOwner == "23456" && handler.LastKey == "FAKE_TWO", "no old qm_keyst paired with new uin");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { await client.GetSongUrlAsync("fixtureB", AudioQuality.Standard, "fixtureFile", cancelled.Token); throw new Exception("cancellation lost"); }
    catch (OperationCanceledException) { count++; }
    var load = client.LoadProfileAsync();
    await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    client.ClearCookie();
    handler.Reply.TrySetResult(true);
    Check(!await load && !client.HasCookie && client.Nickname == "" && !client.IsVip, "late response cannot restore signed-out profile");
    Check(!File.Exists(Path.Combine(profile,"qq_profile.json")), "logout stays logged out on disk");
    var cache = new StartupCacheData { LastQueueIsMixed = true, LastQueue = [new() { Id = 20, Source = MusicSource.Netease }] };
    LocalCacheService.Save(cache);
    Check(LocalCacheService.Load() is { LastQueueIsMixed: true, LastQueue.Count: 1 }, "startup snapshot round trip");
    LocalCacheService.SavePlaylistTracks("qq_daily_123", cache.LastQueue);
    Check(LocalCacheService.LoadPlaylistTracks("qq_daily_123")?.Single().Id == 20, "playlist cache round trip");
    await BufferChecks.RunAsync(Check);
    Console.WriteLine($"PASS: {count} account/cache/buffer assertions (offline)");
    if (args.Contains("--audio")) await NativeAudio.CheckAsync(profile);
}
finally { if (Directory.Exists(profile)) Directory.Delete(profile, true); }

sealed class Handler : HttpMessageHandler
{
    public int Vkeys; public string? LastOwner, LastKey;
    public TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously), Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var root = json.RootElement;
        var method = root.GetProperty("req_1").GetProperty("method").GetString();
        string result = "{\"req_1\":{\"code\":0,\"data\":{}}}";
        if (method == "CgiGetVkey")
        {
            Vkeys++; LastKey = root.GetProperty("comm").GetProperty("authst").GetString();
            LastOwner = root.GetProperty("comm").GetProperty("uin").GetString();
            result = "{\"req_1\":{\"data\":{\"midurlinfo\":[{\"result\":-1314,\"purl\":\"https://invalid.test/denied\"}]}}}";
        }
        if (method == "GetHomepageHeader")
        {
            Started.TrySetResult(true); await Reply.Task.WaitAsync(ct);
            result = "{\"req_1\":{\"code\":0,\"data\":{\"Info\":{\"BaseInfo\":{\"Name\":\"stale\"}}}}}";
        }
        return new(HttpStatusCode.OK) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
    }
}
