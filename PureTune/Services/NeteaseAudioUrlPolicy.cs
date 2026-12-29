using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CloudLitePlayer.Services;

/// <summary>Validates NetEase audio destinations and pins each connection to the validated DNS answer.</summary>
public sealed class NeteaseAudioUrlPolicy
{
    // Allow official NetEase audio CDN nodes under *.music.126.net:
    //   - m<digits>[a-z0-9-]*.music.126.net (e.g. m7, m8, m10, m701, m701c, m704a, m801c)
    //   - ymusic*.music.126.net
    //   - vod*.music.126.net
    // Explicitly exclude image nodes (p[0-9]+), root, API/web domains, and deeper subdomains.
    private static bool IsAudioHost(string host)
    {
        const string suffix = ".music.126.net";
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        var label = host.AsSpan(0, host.Length - suffix.Length);
        if (label.Length is < 2 or > 32) return false;
        if (label.Contains('.')) return false;
        if (label[0] == '-' || label[^1] == '-') return false;
        for (var i = 0; i < label.Length; i++)
        {
            var ch = label[i];
            var valid = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                        (ch >= '0' && ch <= '9') || ch == '-';
            if (!valid) return false;
        }

        // Explicitly reject image CDN nodes such as p1..p999.music.126.net
        if (label[0] is 'p' or 'P' && label[1..].IndexOfAnyExceptInRange('0', '9') < 0)
            return false;

        // Standard audio nodes: m<digits>[a-z]? (and extended numeric audio edge labels)
        if (label[0] is 'm' or 'M' && label[1] is >= '0' and <= '9')
        {
            var rest = label[1..];
            var idx = 0;
            while (idx < rest.Length && rest[idx] is >= '0' and <= '9') idx++;
            if (idx == rest.Length) return true;
            if (idx == rest.Length - 1 && rest[idx] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) return true;
            return false;
        }

        if (label.StartsWith("ymusic", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("vod", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>> _resolve;
    private readonly Func<IPAddress, int, CancellationToken, ValueTask<Stream>> _connect;
    private readonly bool _useSystemProxy;
    public const int MaximumRedirects = 5;

    public NeteaseAudioUrlPolicy() : this(
        async (host, ct) => await Dns.GetHostAddressesAsync(host, ct), ConnectSocketAsync, useSystemProxy: true) { }

    /// <summary>Inject DNS and a connection factory for deterministic, network-free checks.</summary>
    public NeteaseAudioUrlPolicy(Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect)
        : this(resolve, connect, useSystemProxy: false) { }

    private NeteaseAudioUrlPolicy(Func<string, CancellationToken, ValueTask<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect,
        bool useSystemProxy)
    {
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _useSystemProxy = useSystemProxy;
    }

    private static string SafeHostForLog(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "<empty>";
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.IdnHost)
            ? parsed.IdnHost
            : "<invalid>";
    }

    public bool HasActiveSystemProxy(Uri uri)
    {
        if (!_useSystemProxy) return false;
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(uri)) return false;
            var proxyUri = proxy.GetProxy(uri);
            return proxyUri != null && !string.Equals(proxyUri.AbsoluteUri, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetTrustedUri(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var candidate) ||
            candidate.Scheme is not ("https" or "http") || !candidate.IsDefaultPort ||
            candidate.UserInfo.Length != 0 || candidate.Fragment.Length != 0 ||
            candidate.HostNameType != UriHostNameType.Dns || !IsAudioHost(candidate.IdnHost))
        {
            DiagnosticLogger.Warn("AudioUrl", $"Rejected untrusted audio URI host={SafeHostForLog(url)}");
            return false;
        }
        uri = candidate;
        return true;
    }

    public async Task ValidateAsync(Uri uri, CancellationToken ct)
    {
        await ResolvePublicAddressesAsync(uri, ct);
    }

    internal async Task ValidateForRequestAsync(Uri uri, CancellationToken ct)
    {
        if (!TryGetTrustedUri(uri.AbsoluteUri, out _))
            throw new HttpRequestException("Untrusted audio destination.");
        // When routing through an active system proxy, skip pre-flight local DNS validation so
        // remote/proxy DNS environments still work; direct fallback enforces full DNS SSRF checks.
        if (HasActiveSystemProxy(uri)) return;
        await ResolvePublicAddressesAsync(uri, ct);
    }

    private async ValueTask<IPAddress[]> ResolvePublicAddressesAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryGetTrustedUri(uri.AbsoluteUri, out _)) throw new HttpRequestException("Untrusted audio destination.");
        IPAddress[] addresses;
        try
        {
            addresses = await _resolve(uri.IdnHost, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            DiagnosticLogger.Warn("AudioUrl", $"DNS resolve failed host={uri.IdnHost} error={error.GetType().Name}");
            throw;
        }
        ct.ThrowIfCancellationRequested();
        var allowed = addresses.Where(IsAllowedAudioAddress).ToArray();
        if (allowed.Length == 0)
        {
            DiagnosticLogger.Warn("AudioUrl",
                $"DNS rejected host={uri.IdnHost} total={addresses.Length} allowed=0");
            throw new HttpRequestException("Audio DNS returned no allowed addresses.");
        }
        return allowed;
    }

    internal static bool IsAllowedAudioAddress(IPAddress address) => IsPublicAddress(address);

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Explicitly allow CGNAT / TUN (100.64.0.0/10) and Fake-IP TUN (198.18.0.0/15).
            // Continue blocking unspecified (0/8), RFC1918 (10/8, 172.16/12, 192.168/16),
            // loopback (127/8), link-local (169.254/16), documentation, multicast and reserved.
            return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224 &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && (bytes[1] == 0 || bytes[1] == 168 || (bytes[1] == 88 && bytes[2] == 99))) &&
                !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) &&
                !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0)
            return false;
        // Allow IPv6 ULA / Fake-IP (fc00::/7) used by Clash / Mihomo / Sing-box IPv6 TUN.
        if ((bytes[0] & 0xfe) == 0xfc)
            return true;
        // Only global unicast; exclude IETF special assignments, documentation, 6to4 and scoped addresses.
        return (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 0x02) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }

    internal HttpClient CreateHttpClient()
    {
        var direct = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = ConnectAsync,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        if (!_useSystemProxy)
            return new HttpClient(direct) { Timeout = TimeSpan.FromSeconds(30) };

        var proxied = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        return new HttpClient(new ProxyFallbackHttpHandler(proxied, direct)) { Timeout = TimeSpan.FromSeconds(30) };
    }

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
        DiagnosticLogger.Warn("AudioUrl",
            $"Direct connect failed host={uri.IdnHost} tried={addresses.Length} error={failure?.GetType().Name ?? "Unknown"}");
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
            await ValidateForRequestAsync(uri, ct);
            // This client has no session defaults, cookie jar or authorization. Each hop gets a fresh request.
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 NeteaseMusicDesktop/3.1.29.205117");
            request.Headers.Referrer = new Uri("https://music.163.com/");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
            {
                if (response.IsSuccessStatusCode) return response;
                var status = (int)response.StatusCode;
                response.Dispose();
                DiagnosticLogger.Warn("AudioUrl", $"HTTP failure host={uri.IdnHost} status={status}");
                throw new HttpRequestException("Audio endpoint returned an unsuccessful status.", null, response.StatusCode);
            }
            var location = response.Headers.Location;
            response.Dispose();
            if (redirects >= MaximumRedirects || location == null || !Uri.TryCreate(uri, location, out var next) ||
                !TryGetTrustedUri(next.AbsoluteUri, out _) || (uri.Scheme == "https" && next.Scheme != "https"))
            {
                var nextHost = location != null && Uri.TryCreate(uri, location, out var parsedNext)
                    ? parsedNext.IdnHost : "<invalid>";
                DiagnosticLogger.Warn("AudioUrl",
                    $"Redirect rejected from={uri.IdnHost} to={nextHost} redirects={redirects}");
                throw new HttpRequestException("Audio redirect target or redirect limit is invalid.");
            }
            uri = next;
        }
    }
}
