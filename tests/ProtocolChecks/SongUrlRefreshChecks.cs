using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private static async Task RunSongUrlRefreshChecks()
    {
        await Run("five reconnect refreshes request new URLs while ordinary reads retain caching", async () =>
        {
            int requests = 0;
            var handler = new Fake((request, body, ct) =>
            {
                using var payload = Eapi(request, body);
                long songId = long.Parse(payload.RootElement.GetProperty("ids").GetString()!.Trim('[', ']'));
                string level = payload.RootElement.GetProperty("level").GetString()!;
                return Task.FromResult(Json(Song(level, level == "lossless" ? 999000 : 320000,
                    songId: songId, url: $"https://m801.music.126.net/{songId}.flac?token={++requests}")));
            });
            using var client = Client(handler);
            var initial = await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
            var initialLossless = await client.GetSongUrlAsync(101, AudioQuality.Lossless);
            var unrelated = await client.GetSongUrlAsync(202, AudioQuality.ExHigh);
            Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == initial.Url && handler.Calls == 3,
                "ordinary read did not reuse the original URL");
            string? previous = initial.Url;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var fresh = await client.RefreshSongUrlAsync(101, AudioQuality.ExHigh);
                Check(fresh.Url != null && fresh.Url != previous && handler.Calls == 4 + attempt,
                    "reconnect reused a URL or failed to make exactly one request on attempt " + (attempt + 1));
                Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == fresh.Url && handler.Calls == 4 + attempt,
                    "fresh signed URL was not retained for ordinary playback");
                Check((await client.GetSongUrlAsync(202, AudioQuality.ExHigh)).Url == unrelated.Url && handler.Calls == 4 + attempt,
                    "targeted refresh invalidated another song");
                previous = fresh.Url;
            }
            Check((await client.GetSongUrlAsync(101, AudioQuality.Lossless)).Url != initialLossless.Url && handler.Calls == 9,
                "refresh retained a stale URL at a different quality");
            client.InvalidateSongUrl(101);
            Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url != previous && handler.Calls == 10,
                "explicit invalidation did not remove the requested quality");
            await client.GetSongUrlAsync(101, AudioQuality.Lossless);
            Check(handler.Calls == 11 && client.SessionRevision == 0,
                "explicit invalidation retained another quality or changed account revision");
        });
        await Run("refresh and explicit invalidation reject older in-flight URLs in either completion order", async () =>
        {
            foreach (bool forceRefresh in new[] { false, true })
            foreach (bool oldFinishesFirst in new[] { false, true })
            foreach (var oldQuality in new[] { AudioQuality.ExHigh, AudioQuality.Lossless })
            {
                var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var freshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseFresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int requests = 0;
                var handler = new Fake(async (request, body, ct) =>
                {
                    int index = Interlocked.Increment(ref requests);
                    if (index == 1)
                    {
                        oldEntered.SetResult();
                        await releaseOld.Task.WaitAsync(ct);
                        return Json(Song(oldQuality.ToApiLevel(), oldQuality == AudioQuality.Lossless ? 999000 : 320000,
                            url: "https://m801.music.126.net/old.flac"));
                    }
                    if (index == 2)
                    {
                        freshEntered.SetResult();
                        await releaseFresh.Task.WaitAsync(ct);
                    }
                    return Json(Song(url: $"https://m801.music.126.net/fresh{index}.flac"));
                });
                using var client = Client(handler);
                var oldRequest = client.GetSongUrlAsync(101, oldQuality);
                await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (!forceRefresh) client.InvalidateSongUrl(101);
                var freshRequest = forceRefresh
                    ? client.RefreshSongUrlAsync(101, AudioQuality.ExHigh)
                    : client.GetSongUrlAsync(101, AudioQuality.ExHigh);
                await freshEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (oldFinishesFirst)
                {
                    releaseOld.SetResult();
                    Check((await oldRequest).Url == null, "invalidated URL escaped before the fresh response");
                    releaseFresh.SetResult();
                }
                else
                {
                    releaseFresh.SetResult();
                    Check((await freshRequest).Url == "https://m801.music.126.net/fresh2.flac", "fresh request failed");
                    releaseOld.SetResult();
                }
                Check((await oldRequest).Url == null && (await freshRequest).Url == "https://m801.music.126.net/fresh2.flac",
                    "old resolution survived the song's invalidation generation");
                Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == "https://m801.music.126.net/fresh2.flac" && handler.Calls == 2,
                    "old response replaced the newly cached URL");
                if (oldQuality != AudioQuality.ExHigh)
                {
                    Check((await client.GetSongUrlAsync(101, AudioQuality.Lossless)).Url == "https://m801.music.126.net/fresh3.flac" && handler.Calls == 3,
                        "superseded lossless response populated its separate quality cache");
                }
            }
        });
        await Run("cancelled refresh preserves prior cache and failed refresh never revives expired URL", async () =>
        {
            int requests = 0;
            var handler = new Fake((request, body, ct) => ++requests == 2
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture refresh failure"))
                : Task.FromResult(Json(Song(url: $"https://m801.music.126.net/song.flac?token={requests}"))));
            using var client = Client(handler);
            var initial = await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Throws<OperationCanceledException>(() => client.RefreshSongUrlAsync(101, AudioQuality.ExHigh, cancellation.Token));
            Check((await client.GetSongUrlAsync(101, AudioQuality.ExHigh)).Url == initial.Url && handler.Calls == 1,
                "pre-cancelled refresh mutated cache");
            await Throws<HttpRequestException>(() => client.RefreshSongUrlAsync(101, AudioQuality.ExHigh));
            var recovered = await client.GetSongUrlAsync(101, AudioQuality.ExHigh);
            Check(recovered.Url != null && recovered.Url != initial.Url && handler.Calls == 3,
                "failed refresh revived the invalidated URL");
        });
        await Run("QQ requests a new vkey URL on each call and caches only song file metadata", async () =>
        {
            int details = 0, vkeys = 0;
            var handler = new Fake((request, body, ct) =>
            {
                Check(request.RequestUri!.AbsoluteUri == "https://u.y.qq.com/cgi-bin/musicu.fcg", "unexpected QQ endpoint");
                using var document = JsonDocument.Parse(body);
                var req = document.RootElement.GetProperty("req_1");
                string module = req.GetProperty("module").GetString()!;
                if (module == "music.pf_song_detail_svr")
                {
                    details++;
                    return Task.FromResult(Json(new { code = 0, req_1 = new { code = 0, data = new
                    {
                        track_info = new { file = new { media_mid = "media-fixture", size_128mp3 = 12345L } }
                    } } }));
                }
                Check(module == "vkey.GetVkeyServer" && req.GetProperty("method").GetString() == "CgiGetVkey",
                    "QQ URL did not reach vkey endpoint");
                vkeys++;
                return Task.FromResult(Json(new { code = 0, req_1 = new { code = 0, data = new
                {
                    sip = new[] { "https://dl.stream.qqmusic.qq.com/" },
                    midurlinfo = new[] { new { result = 0, purl = $"M500media-fixture.mp3?vkey={vkeys}" } }
                } } }));
            });
            using var client = new QQMusicApiClient(handler);
            var first = await client.GetSongUrlAsync("song-fixture", AudioQuality.Standard);
            var second = await client.GetSongUrlAsync("song-fixture", AudioQuality.Standard);
            Check(first.Url != null && second.Url != null && first.Url != second.Url && first.Error == null && second.Error == null,
                "QQ reused its prior vkey URL");
            Check(details == 1 && vkeys == 2 && handler.Calls == 3,
                "QQ cached playback URLs or re-fetched unchanged metadata");
        });
    }
}
