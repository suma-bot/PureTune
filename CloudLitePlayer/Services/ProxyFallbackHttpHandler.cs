using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CloudLitePlayer.Services;

/// <summary>
/// 先用系统代理发送请求；若代理已关闭/不可达导致连接失败，再直连重试一次。
/// 这样切换 VPN 或系统代理后无需重启应用即可恢复 API 连接。
/// </summary>
internal sealed class ProxyFallbackHttpHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker _proxied;
    private readonly HttpMessageInvoker _direct;

    public ProxyFallbackHttpHandler(HttpMessageHandler proxied, HttpMessageHandler direct)
    {
        ArgumentNullException.ThrowIfNull(proxied);
        ArgumentNullException.ThrowIfNull(direct);
        _proxied = new HttpMessageInvoker(proxied, disposeHandler: true);
        _direct = new HttpMessageInvoker(direct, disposeHandler: true);
    }

    public static HttpMessageHandler Create(CookieContainer? cookies, bool allowAutoRedirect, DecompressionMethods decompression)
    {
        bool useCookies = cookies != null;
        var proxied = new SocketsHttpHandler
        {
            UseCookies = useCookies,
            CookieContainer = cookies ?? new CookieContainer(),
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = decompression,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
        };
        var direct = new SocketsHttpHandler
        {
            UseCookies = useCookies,
            CookieContainer = cookies ?? new CookieContainer(),
            UseProxy = false,
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = decompression,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
        };
        return new ProxyFallbackHttpHandler(proxied, direct);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);

        byte[]? body = null;
        if (request.Content != null)
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var contentHeaders = request.Content?.Headers
            .Where(h => !string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        HttpRequestMessage CloneRequest()
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var option in request.Options)
                clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            if (body != null)
            {
                var content = new ByteArrayContent(body);
                if (contentHeaders != null)
                {
                    foreach (var header in contentHeaders)
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                clone.Content = content;
            }
            return clone;
        }

        try
        {
            using var primaryRequest = CloneRequest();
            var response = await _proxied.SendAsync(primaryRequest, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired)
                return response;
            response.Dispose();
        }
        catch (Exception error) when (IsTransportFailure(error, cancellationToken))
        {
            DiagnosticLogger.Info("Network",
                $"Proxy request failed for {request.RequestUri?.Host}; retrying direct ({error.Message})");
        }

        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);

        using var directRequest = CloneRequest();
        return await _direct.SendAsync(directRequest, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsTransportFailure(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        error is HttpRequestException or IOException or SocketException or OperationCanceledException;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _proxied.Dispose();
            _direct.Dispose();
        }
        base.Dispose(disposing);
    }
}
