using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private static int _passed;
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private static async Task Run(string name, Func<Task> check)
    {
        await check();
        Console.WriteLine("PASS " + name);
        _passed++;
    }
    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
    private static object Empty => new { code = 200, data = Array.Empty<object>() };
    private static object Song(string level = "exhigh", int br = 320000, object? trial = null,
        long songId = 101, string url = "https://m801.music.126.net/song.flac") => new
    {
        code = 200,
        data = new[] { new { id = songId, url, level, br, size = 12345L, freeTrialInfo = trial } }
    };
    private static Dictionary<string, string> Form(string text) => text.Split('&').Select(part => part.Split('=', 2))
        .ToDictionary(part => WebUtility.UrlDecode(part[0]), part => WebUtility.UrlDecode(part.Length == 2 ? part[1] : ""));
    private static string Header(HttpRequestMessage request, string name) => request.Headers.TryGetValues(name, out var values)
        ? string.Join("; ", values) : "";
    private static JsonDocument Eapi(HttpRequestMessage request, string text)
    {
        Check(request.RequestUri!.Host == "interfacepc.music.163.com", "wrong PC gateway");
        Check(Header(request, "User-Agent").Contains("NeteaseMusicDesktop/3.1.29.205117"), "wrong PC UA");
        var form = Form(text);
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes("e82ckenh8dichen8");
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        var bytes = Convert.FromHexString(form["params"]);
        var plain = Encoding.UTF8.GetString(aes.DecryptEcb(bytes, PaddingMode.PKCS7));
        var sections = plain.Split("-36cd479b6b5-");
        Check(sections.Length == 3, "bad EAPI envelope");
        string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("nobody" + sections[0] + "use" + sections[1] + "md5forencrypt"))).ToLowerInvariant();
        Check(sections[2] == digest, "EAPI digest mismatch");
        return JsonDocument.Parse(sections[1]);
    }
    private static NeteaseAudioUrlPolicy PublicPolicy() => new(
        (host, ct) => ValueTask.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
        (address, port, ct) => ValueTask.FromException<Stream>(new InvalidOperationException("Unexpected connection in API check.")));
    private static NeteaseApiClient Client(HttpMessageHandler handler, string? sessionFilePath = null) =>
        new(handler, sessionFilePath, PublicPolicy());
    public static async Task<int> Main()
    {
        try
        {
            await Run("seven native v1 quality levels and encrypted PC identity", async () =>
            {
                foreach (var quality in Enum.GetValues<AudioQuality>())
                {
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        using var payload = Eapi(request, body);
                        var root = payload.RootElement;
                        Check(root.GetProperty("level").GetString() == quality.ToApiLevel(), "quality level collapsed");
                        Check(root.GetProperty("ids").GetString() == "[101]", "song id missing");
                        Check(root.GetProperty("e_r").ValueKind == JsonValueKind.False, "encrypted response flag");
                        Check(root.GetProperty("encodeType").GetString() == (quality >= AudioQuality.Lossless ? "flac" : "mp3"), "wrong codec");
                        var header = root.GetProperty("header");
                        Check(header.GetProperty("os").GetString() == "pc", "os missing");
                        Check(header.GetProperty("appver").GetString() == "3.1.17.204416", "appver missing");
                        Check(header.GetProperty("osver").GetString() == "Microsoft-Windows-10-Professional-build-19045-64bit", "osver missing");
                        Check(header.GetProperty("channel").GetString() == "netease", "channel missing");
                        Check(header.GetProperty("requestId").GetString()!.Contains('_'), "request id missing");
                        await Task.CompletedTask;
                        return Json(Song(quality.ToApiLevel(), quality >= AudioQuality.Lossless ? 999000 : quality == AudioQuality.Standard ? 128000 : quality == AudioQuality.Higher ? 192000 : 320000));
                    });
                    using var client = Client(handler);
                    var result = await client.GetSongUrlAsync(101, quality);
                    Check(result.Level == quality.ToApiLevel() && handler.Calls == 1, "requested v1 result changed");
                }
            });
            await Run("classic bitrate fallback stays within requested class", async () =>
            {
                foreach (var (quality, calls) in new[] { (AudioQuality.Standard, 3), (AudioQuality.Higher, 4), (AudioQuality.ExHigh, 5), (AudioQuality.Lossless, 6) })
                {
                    var handler = new Fake((request, body, ct) => Task.FromResult(Json(Empty)));
                    using var client = Client(handler);
                    var observedBitrates = new List<int>();
                    client.RequestPayloadObserver = (path, payload) =>
                    {
                        if (path == "/weapi/song/enhance/player/url")
                        {
                            Check(payload.GetProperty("ids").GetString() == "[101]", "classic song id missing");
                            observedBitrates.Add(payload.GetProperty("br").GetInt32());
                        }
                    };
                    var result = await client.GetSongUrlAsync(101, quality);
                    var expectedBitrates = new[] { 999000, 320000, 192000, 128000 }
                        .Where(value => value <= (quality == AudioQuality.Standard ? 128000 : quality == AudioQuality.Higher ? 192000 : quality == AudioQuality.ExHigh ? 320000 : 999000));
                    Check(observedBitrates.SequenceEqual(expectedBitrates), "classic payload bitrate order exceeded requested class for " + quality);
                    Check(result.Url == null && handler.Calls == calls, "wrong bitrate retry count for " + quality);
                }
            });
            await Run("service downgrade is reported rather than relabelled", async () =>
            {
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(Song("exhigh"))));
                using var client = Client(handler);
                var result = await client.GetSongUrlAsync(101, AudioQuality.Master);
                Check(result.Level == "exhigh" && handler.Calls == 1, "actual quality was replaced with requested quality");
            });
            await Run("preview stops immediately without lower-quality retries", async () =>
            {
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(Song("standard", 128000, new { start = 0, end = 30 }))));
                using var client = Client(handler);
                var result = await client.GetSongUrlAsync(101, AudioQuality.Master);
                Check(result.Url == null && handler.Calls == 1, "preview returned or retried");
            });
            foreach (var code in new[] { 429, 460, 8821 })
            {
                await Run("service " + code + " stops retries", async () =>
                {
                    var handler = new Fake((request, body, ct) => Task.FromResult(Json(new { code })));
                    using var client = Client(handler);
                    bool threw = false;
                    try { await client.GetSongUrlAsync(101, AudioQuality.Master); } catch (HttpRequestException) { threw = true; }
                    Check(threw && handler.Calls == 1, "challenge swallowed/retried");
                });
            }
            await Run("HTTP 429 and network failure stop retries", async () =>
            {
                foreach (bool network in new[] { false, true })
                {
                    var handler = new Fake((request, body, ct) => network
                        ? Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture connection failure"))
                        : Task.FromResult(Json(new { }, HttpStatusCode.TooManyRequests)));
                    using var client = Client(handler);
                    bool threw = false;
                    try { await client.GetSongUrlAsync(101, AudioQuality.Master); } catch (HttpRequestException) { threw = true; }
                    Check(threw && handler.Calls == 1, "transport failure retried");
                }
            });
            await Run("cancelled request never retries or populates cache", async () =>
            {
                using var cancellation = new CancellationTokenSource();
                var handler = new Fake((request, body, ct) => { cancellation.Cancel(); return Task.FromResult(Json(Song())); });
                using var client = Client(handler);
                bool threw = false;
                try { await client.GetSongUrlAsync(101, AudioQuality.ExHigh, cancellation.Token); } catch (OperationCanceledException) { threw = true; }
                Check(threw && handler.Calls == 1, "cancellation swallowed");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                Check(handler.Calls == 2, "cancelled response cached");
            });
            await Run("QR type=3, isolated cookies, profile confirmation and consumed key", async () =>
            {
                int polls = 0, profiles = 0;
                var handler = new Fake((request, body, ct) =>
                {
                    string route = request.RequestUri!.AbsolutePath;
                    if (route == "/api/login/qrcode/unikey")
                    {
                        Check(Form(body)["type"] == "3" && !Form(body).ContainsKey("params"), "QR must use a plain type=3 form");
                        Check(Header(request, "User-Agent").Contains("NeteaseMusicDesktop"), "QR PC UA missing");
                        var initialCookies = Header(request, "Cookie");
                        foreach (var field in new[] { "os=pc", "appver=3.1.17.204416", "channel=netease", "osver=Microsoft-Windows-10-Professional-build-19045-64bit" })
                            Check(initialCookies.Contains(field), "first QR request lacks PC identity " + field);
                        Check(!initialCookies.Contains("MUSIC_U"), "first QR request reused active authentication");
                        var response = Json(new { code = 200, data = new { unikey = "fixture/key+1" }, cookie = "MUSIC_U=qr-candidate; __csrf=qr-csrf" });
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "deviceId=fixture-device; Path=/; HttpOnly");
                        return Task.FromResult(response);
                    }
                    if (route == "/api/login/qrcode/client/login")
                    {
                        polls++;
                        var form = Form(body);
                        Check(form["type"] == "3" && form["secureCaptcha"] == "" && form["key"] == "fixture/key+1", "wrong polling form");
                        Check(Header(request, "Cookie").Contains("MUSIC_U=qr-candidate"), "candidate cookie missing");
                        return Task.FromResult(Json(new { code = 803 }));
                    }
                    if (route == "/weapi/w/nuser/account/get")
                    {
                        profiles++;
                        Check(Header(request, "User-Agent").Contains("Edg/124"), "WEAPI UA missing");
                        Check(Header(request, "Cookie").Contains("qr-candidate"), "profile must use candidate");
                        return Task.FromResult(profiles == 1 ? Json(new { code = 200 }) : Json(new { code = 200, profile = new { userId = 42L, nickname = "fixture", vipType = 11 } }));
                    }
                    using var payload = Eapi(request, body);
                    var header = payload.RootElement.GetProperty("header");
                    if (polls == 0) Check(!header.TryGetProperty("MUSIC_U", out _), "QR cookie changed active session early");
                    else
                    {
                        Check(header.GetProperty("MUSIC_U").GetString() == "qr-candidate", "candidate session not adopted");
                        Check(header.GetProperty("deviceId").GetString() == "fixture-device", "host-only Set-Cookie was not shared with PC gateway");
                        Check(header.GetProperty("__csrf").GetString() == "qr-csrf", "csrf missing from encrypted header");
                    }
                    return Task.FromResult(Json(Song()));
                });
                using var client = Client(handler);
                string key = (await client.CreateQrKeyAsync())!;
                Check(NeteaseApiClient.GetQrLoginUrl(key).EndsWith("fixture%2Fkey%2B1"), "QR URL escaping");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                var pending = await client.CheckQrStatusAsync(key);
                Check(pending.Code == 802 && !client.CurrentUser.IsLoggedIn, "803 was reported before profile confirmation");
                var confirmed = await client.CheckQrStatusAsync(key);
                Check(confirmed.Code == 803 && client.CurrentUser.UserId == 42 && polls == 1 && profiles == 2, "spent QR was polled again");
                await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                Check(handler.Calls == 6, "login did not invalidate URL cache");
                client.Logout();
                Check((await client.CheckQrStatusAsync(key)).Code == 800 && !client.CurrentUser.IsLoggedIn, "logout revived old QR");
            });
            await Run("new QR invalidates older key", async () =>
            {
                int keys = 0;
                var handler = new Fake((request, body, ct) => Task.FromResult(Json(new { code = 200, unikey = "key" + ++keys })));
                using var client = Client(handler);
                string old = (await client.CreateQrKeyAsync())!;
                await client.CreateQrKeyAsync();
                Check((await client.CheckQrStatusAsync(old)).Code == 800 && handler.Calls == 2, "old QR still polls");
            });
            await Run("active ticket rotations preserve waiting confirmed and completed QR candidates", async () =>
            {
                foreach (var ticket in new[] { "MUSIC_A", "MUSIC_U" })
                foreach (var compact in new[] { false, true })
                {
                    int polls = 0, profiles = 0, rotations = 0, songs = 0;
                    var handler = new Fake((request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        if (route.EndsWith("unikey"))
                            return Task.FromResult(Json(new { code = 200, unikey = "candidate", cookie = "MUSIC_U=candidate-ticket" }));
                        if (route.EndsWith("client/login"))
                        {
                            Check(Header(request, "Cookie").Contains("MUSIC_U=candidate-ticket") &&
                                !Header(request, "Cookie").Contains("active-rotation"), "active rotation polluted QR cookies");
                            return Task.FromResult(Json(new { code = ++polls == 1 ? 801 : 803 }));
                        }
                        if (route.Contains("account/get"))
                            return Task.FromResult(++profiles == 1 ? Json(new { code = 200 }) :
                                Json(new { code = 200, profile = new { userId = 42L } }));
                        if (route.Contains("player/url"))
                        {
                            songs++;
                            return Task.FromResult(Json(Song()));
                        }
                        var cookie = ticket + "=active-rotation" + ++rotations;
                        var response = compact ? Json(new { code = 200, cookie }) : Json(new { code = 200 });
                        if (!compact) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie + "; Path=/");
                        return Task.FromResult(response);
                    });
                    using var client = Client(handler);
                    var notified = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    client.SessionChanged += revision => notified.TrySetResult(revision);
                    var key = (await client.CreateQrKeyAsync())!;
                    await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                    await client.GetUserPlaylistsAsync(1);
                    Check(client.SessionRevision == 1 && await notified.Task.WaitAsync(TimeSpan.FromSeconds(3)) == 1,
                        "ticket rotation lost playback revision/notification");
                    Check((await client.CheckQrStatusAsync(key)).Code == 801 && polls == 1,
                        "background ticket rotation prevented a waiting QR poll");
                    await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                    Check(songs == 2, "ticket rotation retained the playback URL cache");
                    Check((await client.CheckQrStatusAsync(key)).Code == 802 && polls == 2 && profiles == 1,
                        "unverified QR profile was adopted");
                    await client.GetUserPlaylistsAsync(1);
                    Check(client.SessionRevision == 2 && (await client.CheckQrStatusAsync(key)).Code == 803 &&
                        client.CurrentUser.UserId == 42 && polls == 2 && profiles == 2 && client.SessionRevision == 3,
                        "rotation discarded a confirmed candidate or re-polled its consumed key");
                    await client.GetUserPlaylistsAsync(1);
                    Check(client.SessionRevision == 4 && (await client.CheckQrStatusAsync(key)).Code == 803 &&
                        polls == 2 && profiles == 2, "rotation discarded a completed QR candidate");
                }
            });
            await Run("ticket deletion expires only completed QR candidates without a remaining active ticket", async () =>
            {
                foreach (var ticket in new[] { "MUSIC_A", "MUSIC_U" })
                foreach (var compact in new[] { false, true })
                foreach (var stage in new[] { "completed", "waiting", "confirmed", "retained-ticket" })
                {
                    int polls = 0, profiles = 0, activeCalls = 0;
                    var handler = new Fake((request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        if (route.EndsWith("unikey"))
                        {
                            var otherTicket = ticket == "MUSIC_A" ? "MUSIC_U" : "MUSIC_A";
                            var cookie = ticket + "=candidate-ticket" +
                                (stage == "retained-ticket" ? "; " + otherTicket + "=retained-ticket" : "");
                            return Task.FromResult(Json(new { code = 200, unikey = "candidate", cookie }));
                        }
                        if (route.EndsWith("client/login"))
                            return Task.FromResult(Json(new { code = ++polls == 1 && stage == "waiting" ? 801 : 803 }));
                        if (route.Contains("account/get"))
                        {
                            Check(Header(request, "Cookie").Contains(ticket + "=candidate-ticket"), "active deletion mutated isolated QR cookies");
                            return Task.FromResult(++profiles == 1 && stage == "confirmed" ? Json(new { code = 200 }) :
                                Json(new { code = 200, profile = new { userId = 42L } }));
                        }
                        if (++activeCalls == 1)
                            return Task.FromResult(Json(new { code = 200, cookie = ticket + "=active-ticket" }));
                        if (activeCalls == 2)
                        {
                            var response = compact ? Json(new { code = 200, cookie = ticket + "=" }) : Json(new { code = 200 });
                            if (!compact) response.Headers.TryAddWithoutValidation("Set-Cookie", ticket + "=; Max-Age=0; Path=/");
                            return Task.FromResult(response);
                        }
                        Check(!Header(request, "Cookie").Contains(ticket + "=active-ticket") &&
                            !Header(request, "Cookie").Contains(ticket + "=candidate-ticket"), "deleted active ticket survived the response");
                        return Task.FromResult(Json(new { code = 200 }));
                    });
                    using var client = Client(handler);
                    await client.GetUserPlaylistsAsync(1);
                    var key = (await client.CreateQrKeyAsync())!;
                    var initial = await client.CheckQrStatusAsync(key);
                    Check(initial.Code == (stage == "waiting" ? 801 : stage == "confirmed" ? 802 : 803), "wrong initial QR state");
                    var revision = client.SessionRevision;
                    await client.GetUserPlaylistsAsync(1);
                    Check(client.SessionRevision == revision + 1, "ticket deletion lost playback invalidation");
                    await client.GetUserPlaylistsAsync(1);
                    var status = await client.CheckQrStatusAsync(key);
                    Check(status.Code == (stage == "completed" ? 800 : 803),
                        $"{ticket} deletion via {(compact ? "JSON" : "header")} left {stage} QR status={status.Code}");
                    Check(polls == (stage == "waiting" ? 2 : 1) && profiles == (stage == "confirmed" ? 2 : 1),
                        "ticket deletion changed QR poll/profile reuse");
                    if (stage is "waiting" or "confirmed")
                        Check(client.CurrentUser.UserId == 42 && client.SessionRevision == revision + 2,
                            "isolated candidate was not adopted after active ticket deletion");
                }
            });
            await Run("ticket rotation during QR creation polling and profile verification preserves adoption", async () =>
            {
                foreach (var stage in new[] { "create", "poll", "profile" })
                foreach (var ticket in new[] { "MUSIC_A", "MUSIC_U" })
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    int polls = 0, profiles = 0;
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        var blocked = stage switch
                        {
                            "create" => route.EndsWith("unikey"),
                            "poll" => route.EndsWith("client/login"),
                            _ => route.Contains("account/get")
                        };
                        if (blocked) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
                        if (route.EndsWith("unikey"))
                            return Json(new { code = 200, unikey = "candidate", cookie = "MUSIC_U=candidate-ticket" });
                        if (route.EndsWith("client/login")) { polls++; return Json(new { code = 803 }); }
                        if (route.Contains("account/get")) { profiles++; return Json(new { code = 200, profile = new { userId = 42L } }); }
                        var response = Json(new { code = 200 });
                        response.Headers.TryAddWithoutValidation("Set-Cookie", ticket + "=background-rotation; Path=/");
                        return response;
                    });
                    using var client = Client(handler);
                    var creating = client.CreateQrKeyAsync();
                    string? key = stage == "create" ? null : await creating;
                    var pending = key == null ? null : client.CheckQrStatusAsync(key);
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    await client.GetUserPlaylistsAsync(1);
                    Check(client.SessionRevision == 1, "background rotation did not invalidate playback");
                    release.SetResult();
                    if (stage == "create")
                    {
                        key = await creating;
                        Check(key == "candidate", "rotation discarded the in-flight QR key");
                        pending = client.CheckQrStatusAsync(key!);
                    }
                    Check((await pending!).Code == 803 && client.CurrentUser.UserId == 42 &&
                        client.SessionRevision == 2 && polls == 1 && profiles == 1,
                        "rotation discarded QR adoption during " + stage);
                }
            });
            await Run("logout and new keys invalidate in-flight QR creation and polling", async () =>
            {
                foreach (var stage in new[] { "create", "poll" })
                foreach (var newKey in new[] { false, true })
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    int keys = 0, polls = 0, profiles = 0;
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        if (route.EndsWith("unikey"))
                        {
                            var index = ++keys;
                            if (stage == "create" && index == 1) { entered.SetResult(); await release.Task.WaitAsync(ct); }
                            return Json(new { code = 200, unikey = "key" + index, cookie = "MUSIC_U=candidate" + index });
                        }
                        if (route.EndsWith("client/login"))
                        {
                            if (++polls == 1 && stage == "poll")
                            {
                                entered.SetResult(); await release.Task.WaitAsync(ct);
                                return Json(new { code = 803 });
                            }
                            return Json(new { code = 801 });
                        }
                        profiles++;
                        return Json(new { code = 200, profile = new { userId = 42L } });
                    });
                    using var client = Client(handler);
                    var creating = client.CreateQrKeyAsync();
                    var key = stage == "create" ? "key1" : (await creating)!;
                    var pending = stage == "poll" ? client.CheckQrStatusAsync(key) : null;
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Task<string?>? replacement = null;
                    if (newKey) replacement = client.CreateQrKeyAsync(); else client.Logout();
                    release.SetResult();
                    if (stage == "create") Check(await creating == null, "stale QR creation published its key");
                    else Check((await pending!).Code == 800, "stale QR polling proceeded to adoption");
                    Check((await client.CheckQrStatusAsync(key)).Code == 800 && !client.CurrentUser.IsLoggedIn && profiles == 0,
                        "old QR survived an identity change");
                    if (replacement != null)
                    {
                        var fresh = await replacement;
                        Check(fresh == "key2" && (await client.CheckQrStatusAsync(fresh!)).Code == 801,
                            "old candidate cleanup discarded the replacement QR");
                    }
                }
            });
            await Run("account replacement invalidates waiting and in-flight QR candidates", async () =>
            {
                foreach (var pendingProfile in new[] { false, true })
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    int polls = 0;
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        if (route.EndsWith("unikey"))
                            return Json(new { code = 200, unikey = "candidate", cookie = "MUSIC_U=candidate-ticket" });
                        if (route.EndsWith("client/login")) { polls++; return Json(new { code = 803 }); }
                        if (route.Contains("account/get"))
                        {
                            if (Header(request, "Cookie").Contains("candidate-ticket"))
                            {
                                entered.SetResult(); await release.Task.WaitAsync(ct);
                                return Json(new { code = 200, profile = new { userId = 42L } });
                            }
                            return Json(new { code = 200, profile = new { userId = 99L } });
                        }
                        var response = Json(new { code = 200 });
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=active-ticket; Path=/");
                        return response;
                    });
                    using var client = Client(handler);
                    await client.GetUserPlaylistsAsync(1);
                    var key = (await client.CreateQrKeyAsync())!;
                    var pending = pendingProfile ? client.CheckQrStatusAsync(key) : null;
                    if (pendingProfile) await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Check((await client.RefreshUserProfileAsync()).UserId == 99, "replacement account did not load");
                    release.SetResult();
                    Check((await (pending ?? client.CheckQrStatusAsync(key))).Code == 800 && client.CurrentUser.UserId == 99 &&
                        client.SessionRevision == 2 && polls == (pendingProfile ? 1 : 0), "old QR overwrote the replacement account");
                }
            });
            await Run("HTTP and service 5xx use bounded alternate endpoints", async () =>
            {
                foreach (var code in new[] { 500, 502, 503, 504 })
                foreach (var service in new[] { false, true })
                {
                    int calls = 0;
                    var handler = new Fake((request, body, ct) => Task.FromResult(++calls == 1
                        ? service ? Json(new { code }) : Json(new { }, (HttpStatusCode)code)
                        : Json(Song())));
                    using var client = Client(handler);
                    Check((await client.GetSongUrlAsync(101, AudioQuality.Master)).Url != null && calls == 2,
                        "5xx did not use the next bounded endpoint");
                }
                var unavailable = new Fake((request, body, ct) => Task.FromResult(Json(new { }, HttpStatusCode.ServiceUnavailable)));
                using var bounded = Client(unavailable);
                Check((await bounded.GetSongUrlAsync(101, AudioQuality.Master)).Url == null && unavailable.Calls == 6,
                    "5xx retries exceeded the fixed endpoint ladder");
            });
            await Run("caller cancellation stops even a retryable 5xx", async () =>
            {
                using var cancellation = new CancellationTokenSource();
                var handler = new Fake((request, body, ct) =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(Json(new { }, HttpStatusCode.ServiceUnavailable));
                });
                using var client = Client(handler);
                await Throws<OperationCanceledException>(() => client.GetSongUrlAsync(101, AudioQuality.Master, cancellation.Token));
                Check(handler.Calls == 1, "cancelled 5xx retried");
            });
            await Run("general endpoint timeout falls back; caller cancellation propagates", async () =>
            {
                int calls = 0;
                var handler = new Fake((request, body, ct) => ++calls == 1
                    ? Task.FromException<HttpResponseMessage>(new TaskCanceledException("fixture HttpClient timeout", new TimeoutException()))
                    : Task.FromResult(Json(new { code = 200, result = new { songs = new[] { new { id = 101L, name = "fixture" } } } })));
                using var client = Client(handler);
                Check((await client.SearchSongsAsync("fixture")).Count == 1 && calls == 2, "timeout skipped search fallback");
                using var cancellation = new CancellationTokenSource();
                var cancelledHandler = new Fake((request, body, ct) =>
                {
                    cancellation.Cancel();
                    return Task.FromException<HttpResponseMessage>(new OperationCanceledException(ct));
                });
                using var cancelled = Client(cancelledHandler);
                await Throws<OperationCanceledException>(() => cancelled.SearchSongsAsync("fixture", ct: cancellation.Token));
                Check(cancelledHandler.Calls == 1, "caller cancellation fell back");
                var songTimeout = new Fake((request, body, ct) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")));
                using var songClient = Client(songTimeout);
                await Throws<OperationCanceledException>(() => songClient.GetSongUrlAsync(101, AudioQuality.Master));
                Check(songTimeout.Calls == 1, "song timeout must stop instead of expanding the endpoint ladder");
            });
            await Run("profile network service and invalid responses become guest", async () =>
            {
                foreach (var kind in new[] { "network", "service", "invalid", "timeout" })
                {
                    var handler = new Fake((request, body, ct) => kind switch
                    {
                        "network" => Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture offline")),
                        "service" => Task.FromResult(Json(new { code = 460 })),
                        "timeout" => Task.FromException<HttpResponseMessage>(new TaskCanceledException("fixture timeout")),
                        _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })
                    });
                    using var client = Client(handler);
                    Check(!(await client.RefreshUserProfileAsync()).IsLoggedIn, "profile failure was not guest: " + kind);
                    Check(handler.Calls == 2, "guest initialization was not attempted once");
                }
                using var cancellation = new CancellationTokenSource();
                var cancelledHandler = new Fake((request, body, ct) =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(Json(new { code = 200 }));
                });
                using var cancelled = Client(cancelledHandler);
                await Throws<OperationCanceledException>(() => cancelled.RefreshUserProfileAsync(cancellation.Token));
                Check(cancelledHandler.Calls == 1, "cancelled profile initialized guest");
            });
            await Run("active cookie rotation invalidates in-flight URL and queued notifications isolate failures", async () =>
            {
                var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int songs = 0;
                var handler = new Fake(async (request, body, ct) =>
                {
                    if (request.RequestUri!.AbsolutePath.Contains("player/url"))
                    {
                        if (++songs == 1) { arrived.SetResult(); await release.Task.WaitAsync(ct); }
                        return Json(Song());
                    }
                    var response = Json(new { code = 200 });
                    response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_A=rotated; Path=/");
                    return response;
                });
                using var client = Client(handler);
                var notifications = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.SessionChanged += _ => throw new InvalidOperationException("subscriber fixture");
                client.SessionChanged += revision =>
                {
                    // This API reads _sessionLock. Waiting for another thread here detects a callback
                    // accidentally invoked synchronously while that lock is held.
                    Task.Run(() => client.GetUserPlaylistsAsync(1)).GetAwaiter().GetResult();
                    notifications.TrySetResult(revision);
                };
                var pending = client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                await arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await client.GetUserPlaylistsAsync(1);
                Check(client.SessionRevision == 1, "active auth rotation did not increment revision");
                release.SetResult();
                Check((await pending).Url == null, "old in-flight URL survived rotation");
                Check(await notifications.Task.WaitAsync(TimeSpan.FromSeconds(3)) == 1, "session notification missing");
                Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url != null && songs == 2, "old URL populated cache");
            });
            await Run("profile response from an older revision cannot overwrite current account", async () =>
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int profiles = 0;
                var handler = new Fake(async (request, body, ct) =>
                {
                    if (request.RequestUri!.AbsolutePath.Contains("account/get"))
                    {
                        if (++profiles == 1)
                        {
                            entered.SetResult(); await release.Task.WaitAsync(ct);
                            return Json(new { code = 200, profile = new { userId = 99L } });
                        }
                        return Json(new { code = 200, profile = new { userId = 100L } });
                    }
                    var response = Json(new { code = 200 });
                    response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=newer; Path=/");
                    return response;
                });
                using var client = Client(handler);
                var pending = client.RefreshUserProfileAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await client.GetUserPlaylistsAsync(1);
                release.SetResult();
                Check((await pending).UserId == 100 && client.CurrentUser.UserId == 100 && profiles == 2,
                    "stale profile was published instead of re-reading the new session");
            });
            await Run("profile refresh requires a ticket and re-reads its own rotation once", async () =>
            {
                foreach (var rotate in new[] { false, true })
                {
                    int profiles = 0;
                    var handler = new Fake((request, body, ct) =>
                    {
                        if (!request.RequestUri!.AbsolutePath.Contains("account/get")) return Task.FromResult(Json(new { code = 200 }));
                        profiles++;
                        var response = Json(new { code = 200, profile = new { userId = profiles == 1 ? 42L : 43L } });
                        if (rotate && profiles == 1) response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=rotated-profile; Path=/");
                        return Task.FromResult(response);
                    });
                    using var client = Client(handler);
                    var user = await client.RefreshUserProfileAsync();
                    Check(rotate ? user.UserId == 43 && profiles == 2 : !user.IsLoggedIn && profiles == 1,
                        "profile ticket/rotation contract failed");
                }
                int perpetualCalls = 0;
                var perpetual = new Fake((request, body, ct) =>
                {
                    var response = Json(new { code = 200, profile = new { userId = 42L } });
                    response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=rotation" + ++perpetualCalls + "; Path=/");
                    return Task.FromResult(response);
                });
                using var bounded = Client(perpetual);
                Check(!(await bounded.RefreshUserProfileAsync()).IsLoggedIn && perpetualCalls == 2, "profile rotation retries were unbounded");
            });
            await Run("QR profile failure cancellation and missing ticket never adopt or persist", async () =>
            {
                foreach (var kind in new[] { "failure", "cancel", "no-ticket" })
                {
                    var directory = Path.Combine(Path.GetTempPath(), "puretune-qr-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    var session = Path.Combine(directory, "session.json");
                    File.WriteAllText(session, "{\"MUSIC_U\":\"active-fixture\"}");
                    using var cancellation = new CancellationTokenSource();
                    var handler = new Fake((request, body, ct) =>
                    {
                        var route = request.RequestUri!.AbsolutePath;
                        if (route.EndsWith("unikey")) return Task.FromResult(kind == "no-ticket"
                            ? Json(new { code = 200, unikey = "candidate" })
                            : Json(new { code = 200, unikey = "candidate", cookie = "MUSIC_U=candidate-secret" }));
                        if (route.EndsWith("client/login")) return Task.FromResult(Json(new { code = 803 }));
                        if (route.Contains("account/get"))
                        {
                            if (kind == "failure") return Task.FromException<HttpResponseMessage>(new HttpRequestException("profile offline"));
                            if (kind == "cancel") cancellation.Cancel();
                            return Task.FromResult(Json(new { code = 200, profile = new { userId = 42L } }));
                        }
                        using var payload = Eapi(request, body);
                        Check(payload.RootElement.GetProperty("header").GetProperty("MUSIC_U").GetString() == "active-fixture", "candidate polluted active cookies");
                        return Task.FromResult(Json(Song()));
                    });
                    try
                    {
                        using var client = Client(handler, session);
                        var key = (await client.CreateQrKeyAsync())!;
                        if (kind == "failure") await Throws<HttpRequestException>(() => client.CheckQrStatusAsync(key));
                        else if (kind == "cancel") await Throws<OperationCanceledException>(() => client.CheckQrStatusAsync(key, cancellation.Token));
                        else Check((await client.CheckQrStatusAsync(key)).Code == 802, "profile without ticket adopted");
                        Check(!client.CurrentUser.IsLoggedIn && client.SessionRevision == 0, "failed QR changed account/revision");
                        client.SaveSession();
                        var snapshot = File.ReadAllText(session);
                        Check(snapshot.Contains("active-fixture") && !snapshot.Contains("candidate-secret"), "candidate persisted");
                        await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                        if (kind != "no-ticket") Check((await client.CheckQrStatusAsync(key)).Code == 800, "failed QR remained usable");
                    }
                    finally { Directory.Delete(directory, recursive: true); }
                }
            });
            await Run("QR confirmed candidate persists only after profile verification", async () =>
            {
                var directory = Path.Combine(Path.GetTempPath(), "puretune-adopt-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var session = Path.Combine(directory, "session.json");
                var handler = new Fake((request, body, ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
                {
                    "/api/login/qrcode/unikey" => Json(new { code = 200, unikey = "candidate", cookie = "MUSIC_U=verified-ticket" }),
                    "/api/login/qrcode/client/login" => Json(new { code = 803 }),
                    _ => Json(new { code = 200, profile = new { userId = 42L } })
                }));
                try
                {
                    using var client = Client(handler, session);
                    var key = (await client.CreateQrKeyAsync())!;
                    client.SaveSession();
                    Check(!File.ReadAllText(session).Contains("verified-ticket"), "unverified candidate persisted");
                    Check((await client.CheckQrStatusAsync(key)).Code == 803 && client.SessionRevision == 1, "verified QR not adopted");
                    Check(File.ReadAllText(session).Contains("verified-ticket"), "verified QR not persisted");
                    client.Logout();
                    Check(!File.Exists(session) && client.SessionRevision == 2, "logout did not clear persisted session");
                }
                finally { Directory.Delete(directory, recursive: true); }
            });
            await Run("logout and new-key races invalidate a pending QR profile before persistence", async () =>
            {
                foreach (var newKey in new[] { false, true })
                {
                    var directory = Path.Combine(Path.GetTempPath(), "puretune-race-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    var session = Path.Combine(directory, "session.json");
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    int keys = 0;
                    var handler = new Fake(async (request, body, ct) =>
                    {
                        if (request.RequestUri!.AbsolutePath.EndsWith("unikey"))
                            return Json(new { code = 200, unikey = "key" + ++keys, cookie = "MUSIC_U=candidate-ticket" });
                        if (request.RequestUri.AbsolutePath.EndsWith("client/login")) return Json(new { code = 803 });
                        entered.SetResult(); await release.Task.WaitAsync(ct);
                        return Json(new { code = 200, profile = new { userId = 42L } });
                    });
                    try
                    {
                        using var client = Client(handler, session);
                        var key = (await client.CreateQrKeyAsync())!;
                        var pending = client.CheckQrStatusAsync(key);
                        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        Task<string?>? replacement = null;
                        if (newKey) replacement = client.CreateQrKeyAsync(); else client.Logout();
                        release.SetResult();
                        Check((await pending).Code == 800 && !client.CurrentUser.IsLoggedIn && !File.Exists(session), "stale profile adopted/persisted");
                        if (replacement != null) Check(await replacement == "key2", "new QR was not created");
                    }
                    finally { Directory.Delete(directory, recursive: true); }
                }
            });
            await RunSongUrlRefreshChecks();
            await RunAudioChecks();
            Console.WriteLine($"{_passed} checks passed; all HTTP was handled in memory.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL " + error); return 1; }
    }
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static async Task RunAudioChecks()
    {
        await Run("audio host policy accepts constrained CDN nodes only", () =>
        {
            foreach (var host in new[] { "m7.music.126.net", "m8.music.126.net", "m701c.music.126.net", "m801c.music.126.net", "M10.MUSIC.126.NET" })
                Check(NeteaseAudioUrlPolicy.TryGetTrustedUri("https://" + host + "/audio", out _), "CDN node rejected: " + host);
            foreach (var url in new[] { "http://127.0.0.1/a", "http://[::1]/a", "https://localhost/a", "https://music.163.com/a",
                "https://interfacepc.music.163.com/a", "https://music.126.net/a", "https://p1.music.126.net/a", "https://m801.music.126.net.evil.test/a",
                "https://other.m801.music.126.net/a", "https://m801.music.126.net:444/a", "https://user@ m801.music.126.net/a",
                "https://user@m801.music.126.net/a", "https://m801.music.126.net/a#fragment", "file:///C:/audio", "https://m1234.music.126.net/a" })
                Check(!NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out _), "untrusted audio accepted: " + url);
            return Task.CompletedTask;
        });
        await Run("DNS rejects special-use addresses and mixed public/private answers", async () =>
        {
            foreach (var text in new[] { "0.0.0.0", "10.1.2.3", "100.64.0.1", "127.0.0.1", "169.254.169.254", "172.16.0.1", "192.168.1.1",
                "192.0.2.1", "198.18.0.1", "198.51.100.1", "203.0.113.1", "224.0.0.1", "240.0.0.1", "::", "::1", "fc00::1", "fe80::1",
                "ff02::1", "::ffff:127.0.0.1", "64:ff9b::7f00:1", "2001:db8::1", "2002:7f00:1::1", "3fff::1" })
            {
                int connections = 0;
                var policy = new NeteaseAudioUrlPolicy(
                    (host, ct) => ValueTask.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse(text) }),
                    (address, port, ct) => { connections++; return ValueTask.FromException<Stream>(new InvalidOperationException()); });
                await Throws<HttpRequestException>(() => policy.ValidateAsync(new Uri("https://m801.music.126.net/audio"), default));
                Check(connections == 0, "DNS rejection connected: " + text);
            }
            Check(NeteaseAudioUrlPolicy.IsPublicAddress(IPAddress.Parse("223.5.5.5")) &&
                NeteaseAudioUrlPolicy.IsPublicAddress(IPAddress.Parse("2606:4700:4700::1111")), "public DNS addresses rejected");
        });
        await Run("untrusted URLs and private DNS never leave API result or populate cache", async () =>
        {
            var handler = new Fake((request, body, ct) => Task.FromResult(Json(Song())));
            var privatePolicy = new NeteaseAudioUrlPolicy(
                (host, ct) => ValueTask.FromResult(new[] { IPAddress.Loopback }),
                (address, port, ct) => ValueTask.FromException<Stream>(new InvalidOperationException("private connection")));
            using var client = new NeteaseApiClient(handler, audioPolicy: privatePolicy);
            Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == null, "private DNS URL returned");
            Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == null && handler.Calls == 2, "private DNS URL cached");
            var unsafeHandler = new Fake((request, body, ct) => Task.FromResult(Json(new
            {
                code = 200, data = new[] { new { id = 101L, url = "http://127.0.0.1/admin" } }
            })));
            using var unsafeClient = Client(unsafeHandler);
            Check((await unsafeClient.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == null, "untrusted host URL returned");
        });
        await Run("connection re-resolves DNS and pins validated IP without a second system lookup", async () =>
        {
            int resolutions = 0, connections = 0;
            var policy = new NeteaseAudioUrlPolicy(
                (host, ct) => ValueTask.FromResult(new[] { ++resolutions == 1 ? IPAddress.Parse("8.8.8.8") : IPAddress.Loopback }),
                (address, port, ct) => { connections++; return ValueTask.FromException<Stream>(new InvalidOperationException()); });
            using var http = policy.CreateHttpClient();
            await Throws<HttpRequestException>(() => policy.GetAsync(http, new Uri("http://m801.music.126.net/audio"), default));
            Check(resolutions == 2 && connections == 0, "DNS rebinding reached the connector");
        });
        await Run("audio follows bounded relative and cross-node redirects without session headers", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "puretune-audio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var session = Path.Combine(directory, "session.json");
            File.WriteAllText(session, "{\"MUSIC_U\":\"active-secret\"}");
            var harness = new AudioHarness(index => index switch
            {
                0 => "HTTP/1.1 302 Found\r\nLocation: /next\r\nSet-Cookie: MUSIC_U=redirect-secret; Domain=.music.126.net\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                1 => "HTTP/1.1 307 Temporary Redirect\r\nLocation: http://m7.music.126.net/final\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                _ => "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nsong"
            });
            var api = new Fake((request, body, ct) => Task.FromException<HttpResponseMessage>(new InvalidOperationException("audio used API transport")));
            try
            {
                using var client = new NeteaseApiClient(api, session, harness.Policy);
                var path = await client.DownloadAudioToTempFileAsync("http://m801.music.126.net/audio.flac", 101);
                Check(path != null && File.ReadAllText(path) == "song" && harness.Wires.Count == 3 && api.Calls == 0, "redirect audio download failed");
                File.Delete(path!);
                foreach (var wire in harness.Wires)
                {
                    Check(!wire.Request.Contains("Cookie:", StringComparison.OrdinalIgnoreCase) &&
                        !wire.Request.Contains("Authorization:", StringComparison.OrdinalIgnoreCase) && !wire.Request.Contains("active-secret") &&
                        wire.Request.Contains("Referer: https://music.163.com/"), "session headers leaked or public CDN referer missing");
                }
                Check(harness.Connected.All(address => address.Equals(IPAddress.Parse("8.8.8.8"))), "connection was not pinned to checked IP");
            }
            finally { Directory.Delete(directory, recursive: true); }
        });
        await Run("audio rejects redirect escape private DNS and excessive hops", async () =>
        {
            foreach (var destination in new[] { "http://127.0.0.1/admin", "http://evil.test/audio", "http://music.163.com/audio", "http://m801.music.126.net.evil.test/audio" })
            {
                var harness = new AudioHarness(index => "HTTP/1.1 302 Found\r\nLocation: " + destination + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                using var http = harness.Policy.CreateHttpClient();
                await Throws<HttpRequestException>(() => harness.Policy.GetAsync(http, new Uri("http://m801.music.126.net/audio"), default));
                Check(harness.Wires.Count == 1, "redirect escape was requested");
            }
            var privateRedirect = new AudioHarness(index => "HTTP/1.1 302 Found\r\nLocation: http://m7.music.126.net/private\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                host => host.StartsWith("m7.") ? IPAddress.Loopback : IPAddress.Parse("8.8.8.8"));
            using (var http = privateRedirect.Policy.CreateHttpClient())
                await Throws<HttpRequestException>(() => privateRedirect.Policy.GetAsync(http, new Uri("http://m801.music.126.net/audio"), default));
            Check(privateRedirect.Wires.Count == 1, "redirect private DNS was connected");
            var loop = new AudioHarness(index => "HTTP/1.1 302 Found\r\nLocation: /again\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            using (var http = loop.Policy.CreateHttpClient())
                await Throws<HttpRequestException>(() => loop.Policy.GetAsync(http, new Uri("http://m801.music.126.net/audio"), default));
            Check(loop.Wires.Count == NeteaseAudioUrlPolicy.MaximumRedirects + 1, "redirect limit was not enforced");
            var downgrade = new Fake((request, body, ct) =>
            {
                var response = Json(new { }, HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("http://m7.music.126.net/audio");
                return Task.FromResult(response);
            });
            using var fakeHttp = new HttpClient(downgrade);
            await Throws<HttpRequestException>(() => PublicPolicy().GetAsync(fakeHttp, new Uri("https://m801.music.126.net/audio"), default));
            Check(downgrade.Calls == 1, "HTTPS redirect downgraded");
        });
        await Run("audio caller cancellation propagates and partial download files are removed", async () =>
        {
            using var cancellation = new CancellationTokenSource();
            var harness = new AudioHarness(index =>
            {
                cancellation.Cancel();
                return "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nsong";
            });
            var handler = new Fake((request, body, ct) => Task.FromResult(Json(Empty)));
            using var client = new NeteaseApiClient(handler, audioPolicy: harness.Policy);
            var directory = Path.Combine(Path.GetTempPath(), "CloudLitePlayer");
            await Throws<OperationCanceledException>(() => client.DownloadAudioToTempFileAsync("http://m801.music.126.net/audio", 919191, cancellation.Token));
            Check(!Directory.GetFiles(directory, "stream_919191_*").Any(), "cancelled download left a file");
            var truncated = new AudioHarness(index => "HTTP/1.1 200 OK\r\nContent-Length: 40\r\nConnection: close\r\n\r\nsong");
            using var broken = new NeteaseApiClient(new Fake((request, body, ct) => Task.FromResult(Json(Empty))), audioPolicy: truncated.Policy);
            Check(await broken.DownloadAudioToTempFileAsync("http://m801.music.126.net/audio", 919192) == null &&
                !Directory.GetFiles(directory, "stream_919192_*").Any(), "partial download left a file");
        });
    }

    private sealed class AudioHarness
    {
        public List<Wire> Wires { get; } = [];
        public List<IPAddress> Connected { get; } = [];
        public NeteaseAudioUrlPolicy Policy { get; }
        public AudioHarness(Func<int, string> response, Func<string, IPAddress>? address = null)
        {
            Policy = new NeteaseAudioUrlPolicy(
                (host, ct) => ValueTask.FromResult(new[] { address?.Invoke(host) ?? IPAddress.Parse("8.8.8.8") }),
                (ip, port, ct) =>
                {
                    Connected.Add(ip);
                    var wire = new Wire(response(Wires.Count));
                    Wires.Add(wire);
                    return ValueTask.FromResult<Stream>(wire);
                });
        }
    }
    private sealed class Wire(string response) : Stream
    {
        private readonly MemoryStream _response = new(Encoding.ASCII.GetBytes(response));
        private readonly MemoryStream _request = new();
        public string Request => Encoding.ASCII.GetString(_request.ToArray());
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _response.ReadAsync(buffer, cancellationToken);
        }
        public override void Write(byte[] buffer, int offset, int count) => _request.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _request.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    private sealed class Fake(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return await send(request, body, cancellationToken);
        }
    }
}
