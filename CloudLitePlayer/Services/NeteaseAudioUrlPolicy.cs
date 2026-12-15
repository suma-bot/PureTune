using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CloudLitePlayer.Services;

/// <summary>Validates NetEase audio destinations and pins each connection to the validated DNS answer.</summary>
public sealed class NeteaseAudioUrlPolicy
{
    // The dedicated CDN has rotating m<number>[c] audio nodes (including m701c/m801c).
    // Accept exactly one constrained audio-node label; image nodes, the root, API domains and
    // deeper suffixes are excluded. Public player-response examples:
    // https://docs.tenapi.cn/old/music.html (m8), https://docs.tenapi.cn/old/wyy.html (m10)
    // https://github.com/UnblockNeteaseMusic/server/issues/1300 (m701)
    // https://github.com/UnblockNeteaseMusic/server/issues/1416 (m801)
    // http://sosec.cc/2018/03/10/burp-mp3/ (m7)
    private static bool IsAudioHost(string host)
    {
        const string suffix = ".music.126.net";
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        var label = host.AsSpan(0, host.Length - suffix.Length);
        if (label.Length > 0 && label[^1] is 'c' or 'C') label = label[..^1];
        return label.Length is >= 2 and <= 8 && label[0] is 'm' or 'M' &&
            label[1..].IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>> _resolve;
    private readonly Func<IPAddress, int, CancellationToken, ValueTask<Stream>> _connect;
    public const int MaximumRedirects = 5;

    public NeteaseAudioUrlPolicy() : this(
        async (host, ct) => await Dns.GetHostAddressesAsync(host, ct), ConnectSocketAsync) { }

    /// <summary>Inject DNS and a connection factory for deterministic, network-free checks.</summary>
    public NeteaseAudioUrlPolicy(Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect)
    {
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
    }

    public static bool TryGetTrustedUri(string? url, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var candidate) ||
            candidate.Scheme is not ("https" or "http") || !candidate.IsDefaultPort ||
            candidate.UserInfo.Length != 0 || candidate.Fragment.Length != 0 ||
            candidate.HostNameType != UriHostNameType.Dns || !IsAudioHost(candidate.IdnHost)) return false;
        uri = candidate;
        return true;
    }

    public async Task ValidateAsync(Uri uri, CancellationToken ct)
    {
        await ResolvePublicAddressesAsync(uri, ct);
    }

    private async ValueTask<IPAddress[]> ResolvePublicAddressesAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryGetTrustedUri(uri.AbsoluteUri, out _)) throw new HttpRequestException("Untrusted audio destination.");
        var addresses = await _resolve(uri.IdnHost, ct);
        ct.ThrowIfCancellationRequested();
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("Audio DNS must resolve exclusively to public addresses.");
        return addresses;
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Special-use ranges: unspecified, RFC1918, CGNAT, loopback, link-local, documentation,
            // benchmarking, multicast and reserved. Be conservative about future special assignments.
            return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224 &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && (bytes[1] == 0 || bytes[1] == 168 || (bytes[1] == 88 && bytes[2] == 99))) &&
                // Allow 198.18.0.0/15 for Clash / Mihomo / Surge TUN Fake-IP proxy compatibility.
                !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) &&
                !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
        }
        // Only global unicast; exclude IETF special assignments, documentation, 6to4 and scoped addresses.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 0x02) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }

    internal HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1)
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var uri = context.InitialRequestMessage.RequestUri ?? throw new HttpRequestException("Missing audio URI.");
        if (!string.Equals(context.DnsEndPoint.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            context.DnsEndPoint.Port != uri.Port) throw new HttpRequestException("Audio connection target changed.");
        var addresses = await ResolvePublicAddressesAsync(uri, ct);
        Exception? failure = null;
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            try { return await _connect(address, uri.Port, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is SocketException or IOException)
            {
                failure = error;
            }
        }
        throw new HttpRequestException("Audio connection failed.", failure);
    }

    private static async ValueTask<Stream> ConnectSocketAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        for (var redirects = 0; ; redirects++)
        {
            await ValidateAsync(uri, ct);
            // This client has no session defaults, cookie jar or authorization. Each hop gets a fresh request.
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 NeteaseMusicDesktop/3.1.29.205117");
            request.Headers.Referrer = new Uri("https://music.163.com/");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
            {
                if (response.IsSuccessStatusCode) return response;
                response.Dispose();
                throw new HttpRequestException("Audio endpoint returned an unsuccessful status.", null, response.StatusCode);
            }
            var location = response.Headers.Location;
            response.Dispose();
            if (redirects >= MaximumRedirects || location == null || !Uri.TryCreate(uri, location, out var next) ||
                !TryGetTrustedUri(next.AbsoluteUri, out _) || (uri.Scheme == "https" && next.Scheme != "https"))
                throw new HttpRequestException("Audio redirect target or redirect limit is invalid.");
            uri = next;
        }
    }
}
