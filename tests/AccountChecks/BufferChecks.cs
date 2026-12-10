using System.IO;
using System.Net;
using System.Net.Http;
using CloudLitePlayer.Services;

internal static class BufferChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var handler = new Transport();
        using var http = new HttpClient(handler);
        string url = "http://fixture.invalid/a.flac";
        CheckNoFile(await AudioCompatibilityBuffer.FetchAsync(http, "file:///test.flac", default));
        var saved = await AudioCompatibilityBuffer.FetchAsync(http, url, default);
        check(handler.Calls == 1 && handler.LastUri?.AbsoluteUri == "https://fixture.invalid/a.flac", "no mirror or HTTP credential downgrade");
        check(saved != null && File.ReadAllBytes(saved).SequenceEqual(new byte[] { 1, 2, 3 }), "complete compatibility stream stored");
        AudioCompatibilityBuffer.TryDelete(saved!);
        handler.Truncated = true;
        CheckNoFile(await AudioCompatibilityBuffer.FetchAsync(http, url, default));
        check(!Directory.EnumerateFiles(Path.Combine(AppPaths.DataDirectory, "stream-temp")).Any(), "no partial audio left on failure");
        handler.Denied = true;
        CheckNoFile(await AudioCompatibilityBuffer.FetchAsync(http, url, default));
        check(handler.Calls == 3, "denied request is never retried at another host");
        void CheckNoFile(string? path) => check(path == null, "invalid, truncated or rejected buffer is not played");
    }

    private sealed class Transport : HttpMessageHandler
    {
        public int Calls; public Uri? LastUri; public bool Denied, Truncated;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++; LastUri = request.RequestUri;
            var reply = new HttpResponseMessage(Denied ? HttpStatusCode.Forbidden : HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            if (Truncated) reply.Content.Headers.ContentLength = 999;
            return Task.FromResult(reply);
        }
    }
}
