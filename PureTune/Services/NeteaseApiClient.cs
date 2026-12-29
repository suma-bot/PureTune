using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient : IDisposable
{
    private const string BaseUrl = "https://music.163.com";
    private const string EapiBaseUrl = "https://interfacepc.music.163.com";
    private const string ClientLogBaseUrl = "https://clientlog.music.163.com";
    private const string PcAppVersion = "3.1.29.205117";
    private const string PcOsVersion = "Microsoft-Windows-10-Professional-build-19045-64bit";
    private const string PcChannel = "netease";
    private const string ClientLogOs = "osx";
    private const string ClientLogAppVersion = "3.1.10.5100";
    private const string ClientLogOsVersion = "15.5";
    private const string ClientLogUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko)";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Safari/537.36 Chrome/91.0.4472.164 NeteaseMusicDesktop/3.1.29.205117";
    private const string WeApiUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";

    // Cookies are managed explicitly so QR candidates never rotate the active session.
    private CookieContainer _cookies = new();
    private string? _deviceId;
    // Cloud ownership checks, cookies and signed URLs must observe the same account change atomically.
    private readonly object _urlCacheLock = new();
    private object _sessionLock => _urlCacheLock;
    private readonly SemaphoreSlim _qrGate = new(1, 1);
    private readonly HttpClient _http;
    private readonly HttpClient _audioHttp;
    private readonly NeteaseAudioUrlPolicy _audioPolicy;
    internal Action<string, JsonElement>? RequestPayloadObserver { get; set; }
    private readonly string? _sessionFilePath;
    private long _sessionRevision;
    // QR identity changes are independent of active MUSIC_A/MUSIC_U ticket rotations.
    // Read and update this generation only under _sessionLock.
    private long _identityGeneration;
    private QrCandidate? _qrCandidate;
    private readonly Dictionary<(long SongId, AudioQuality Quality), (string Url, string? Level, long Size, double? ReplayGainDb, double? ReplayPeak, DateTime ExpiresAt)> _urlCache = new();
    private readonly Dictionary<long, long> _urlCacheVersions = new();
    // Explicit account resets cancel the caller; a ticket rotation only supersedes the signed URL.
    private long _lastPlaybackResetRevision;

    private sealed class QrCandidate
    {
        public CookieContainer Cookies { get; } = new();
        public string? Key { get; set; }
        public bool Confirmed { get; set; }
        public bool Completed { get; set; }
        public long IdentityGeneration { get; set; }
    }

    private sealed class ServiceException(int code) : HttpRequestException($"NetEase service code {code}.", null,
        code is >= 400 and <= 599 ? (HttpStatusCode)code : null)
    {
        public int Code { get; } = code;
    }

    public UserProfile CurrentUser { get; private set; } = new();
    public bool HasSavedLoginTicket
    {
        get
        {
            lock (_sessionLock)
                return CookieValue(_cookies, "MUSIC_U").Length > 0;
        }
    }
    public bool LastProfileRefreshTransientError { get; private set; }
    public long SessionRevision => Interlocked.Read(ref _sessionRevision);
    /// <summary>Queued after a revision changes; callbacks may arrive out of order. Read SessionRevision before using cached state.</summary>
    public event Action<long>? SessionChanged;

    public NeteaseApiClient() : this(CreateHandler(), DefaultSessionPath()) { }

    /// <summary>Inject a transport for offline verification. A null path disables session-file I/O.</summary>
    public NeteaseApiClient(HttpMessageHandler handler, string? sessionFilePath = null,
        NeteaseAudioUrlPolicy? audioPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (handler is HttpClientHandler native)
        {
            native.UseCookies = false;
            native.AllowAutoRedirect = false;
        }
        _sessionFilePath = sessionFilePath;
        _audioPolicy = audioPolicy ?? new NeteaseAudioUrlPolicy();
        _audioHttp = _audioPolicy.CreateHttpClient();
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", BaseUrl + "/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", BaseUrl);
        LoadSession();
        var hadDeviceId = CookieValue(_cookies, "deviceId").Length > 0;
        ApplyPcIdentity(_cookies);
        if (!hadDeviceId && _sessionFilePath != null && File.Exists(_sessionFilePath))
            SaveSession();
    }

    private static HttpMessageHandler CreateHandler() => ProxyFallbackHttpHandler.Create(
        cookies: null,
        allowAutoRedirect: false,
        decompression: DecompressionMethods.GZip | DecompressionMethods.Deflate);

    private static string DefaultSessionPath() => Path.Combine(AppPaths.DataDirectory, "session.json");

    private static void AddCookie(CookieContainer cookies, string name, string value) =>
        cookies.Add(new Cookie(name, value, "/", ".music.163.com"));

    private void ApplyPcIdentity(CookieContainer cookies)
    {
        AddCookie(cookies, "os", "pc");
        AddCookie(cookies, "appver", PcAppVersion);
        AddCookie(cookies, "osver", PcOsVersion);
        AddCookie(cookies, "channel", PcChannel);
        var existingDeviceId = CookieValue(cookies, "deviceId");
        if (existingDeviceId.Length == 0)
        {
            if (string.IsNullOrEmpty(_deviceId))
                _deviceId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            AddCookie(cookies, "deviceId", _deviceId);
        }
        else if (string.IsNullOrEmpty(_deviceId))
        {
            _deviceId = existingDeviceId;
        }
    }

    private static string CookieValue(CookieContainer cookies, string name) =>
        cookies.GetCookies(new Uri(BaseUrl))[name]?.Value ?? string.Empty;

    private static string GetCsrfToken(CookieContainer cookies) =>
        CookieValue(cookies, "__csrf") is { Length: > 0 } csrf ? csrf : CookieValue(cookies, "__csrf_token");

    private CookieContainer SessionCookies()
    {
        lock (_sessionLock) return _cookies;
    }

    private void ClearUrlCache(bool cancelPending = false)
    {
        var revision = Interlocked.Increment(ref _sessionRevision);
        lock (_urlCacheLock)
        {
            if (cancelPending) _lastPlaybackResetRevision = revision;
            _urlCache.Clear();
            _urlCacheVersions.Clear();
        }
        var subscribers = SessionChanged?.GetInvocationList();
        if (subscribers == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // Never execute external callbacks synchronously under _sessionLock. One subscriber's
            // failure must not prevent the others from invalidating their state.
            foreach (var subscriber in subscribers)
            {
                try { ((Action<long>)subscriber)(revision); }
                catch (Exception) { }
            }
        });
    }

    private void LoadSession()
    {
        if (_sessionFilePath == null) return;
        try
        {
            if (!File.Exists(_sessionFilePath)) return;
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_sessionFilePath));
            if (values == null) return;
            foreach (var entry in values)
                if (!string.IsNullOrEmpty(entry.Value)) AddCookie(_cookies, entry.Key, entry.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CookieException)
        {
            // A damaged local snapshot does not prevent starting a fresh session.
        }
    }

    public void SaveSession()
    {
        if (_sessionFilePath == null) return;
        lock (_sessionLock)
        {
            try
            {
                var values = new Dictionary<string, string>();
                foreach (Cookie cookie in _cookies.GetCookies(new Uri(BaseUrl))) values[cookie.Name] = cookie.Value;
                var directory = Path.GetDirectoryName(Path.GetFullPath(_sessionFilePath));
                if (directory != null) Directory.CreateDirectory(directory);
                var temporary = _sessionFilePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(values));
                File.Move(temporary, _sessionFilePath, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Invalidates signed URLs and in-flight URL requests when account/session state changes.</summary>
    public void ClearPlaybackUrlCache()
    {
        lock (_urlCacheLock) ClearUrlCache(cancelPending: true);
    }

    public void Logout()
    {
        lock (_sessionLock)
        {
            _identityGeneration++;
            _qrCandidate = null;
            _cookies = new CookieContainer();
            ApplyPcIdentity(_cookies);
            CurrentUser = new UserProfile();
            LastProfileRefreshTransientError = false;
            ClearUrlCache(cancelPending: true);
            try
            {
                if (_sessionFilePath != null && File.Exists(_sessionFilePath)) File.Delete(_sessionFilePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<string, object?> Payload(object payload) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(payload)) ?? new();

    private Task<JsonDocument> PostWeApiAsync(string path, object payload, CancellationToken ct = default) =>
        PostWeApiWithCookiesAsync(path, payload, SessionCookies(), ct);

    // The cloud partials interpret the original code/message themselves (including duplicate publish 201).
    private Task<JsonDocument> PostWeApiAsync(string path, object payload, CancellationToken ct, bool useInterfaceHost) =>
        PostWeApiWithCookiesAsync(path, payload, SessionCookies(), ct, allowedCodes: null, useInterfaceHost: useInterfaceHost);

    private Task<JsonDocument> PostWeApiWithCookiesAsync(string path, object payload, CookieContainer cookies,
        CancellationToken ct, params int[] allowedCodes) =>
        PostWeApiWithCookiesAsync(path, payload, cookies, ct, allowedCodes: (int[]?)allowedCodes, useInterfaceHost: false);

    private async Task<JsonDocument> PostWeApiWithCookiesAsync(string path, object payload, CookieContainer cookies,
        CancellationToken ct, int[]? allowedCodes, bool useInterfaceHost)
    {
        ct.ThrowIfCancellationRequested();
        var outgoing = Payload(payload);
        var csrf = GetCsrfToken(cookies);
        outgoing["e_r"] = false;
        outgoing["csrf_token"] = csrf;
        RequestPayloadObserver?.Invoke(path, JsonSerializer.SerializeToElement(outgoing));
        var encrypted = NeteaseCrypto.EncryptWeApi(JsonSerializer.Serialize(outgoing));
        var url = (useInterfaceHost ? "https://interface.music.163.com" : BaseUrl) + path;
        if (!string.IsNullOrEmpty(csrf))
            url += (url.Contains('?') ? "&" : "?") + "csrf_token=" + Uri.EscapeDataString(csrf);
        return await SendFormAsync(url, encrypted, WeApiUserAgent, cookies, ct, allowedCodes);
    }

    private async Task<JsonDocument> PostEApiAsync(string apiPath, object payload, CancellationToken ct = default, string? baseUrlOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        var cookies = SessionCookies();
        var header = new Dictionary<string, object?>
        {
            ["os"] = "pc", ["appver"] = PcAppVersion, ["osver"] = PcOsVersion, ["channel"] = PcChannel,
            ["__csrf"] = GetCsrfToken(cookies),
            ["requestId"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" +
                Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()
        };
        foreach (var name in new[] { "MUSIC_U", "MUSIC_A", "NMTID", "deviceId" })
        {
            var value = CookieValue(cookies, name);
            if (value.Length > 0) header[name] = value;
        }
        var outgoing = Payload(payload);
        outgoing["e_r"] = false;
        outgoing["header"] = header;
        RequestPayloadObserver?.Invoke(apiPath, JsonSerializer.SerializeToElement(outgoing));
        var encrypted = NeteaseCrypto.EncryptEApi(apiPath, JsonSerializer.Serialize(outgoing));
        return await SendFormAsync((baseUrlOverride ?? EapiBaseUrl) + apiPath.Replace("/api/", "/eapi/"), encrypted,
            UserAgent, cookies, ct);
    }

    /// <summary>
    /// 专用 clientlog 上报通道（使用隔离的临时 CookieContainer 与 os=osx 身份，且 header 序列化为 JSON 字符串），
    /// 严禁污染主会话 _cookies 中的 os=pc，避免影响 VIP / Hi-Res 直链与扫码登录。
    /// </summary>
    private async Task<JsonDocument> PostClientLogEApiAsync(string apiPath, object payload,
        CancellationToken ct = default, string? baseUrlOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        var logCookies = new CookieContainer();
        lock (_sessionLock)
        {
            foreach (var name in new[] { "MUSIC_U", "MUSIC_A", "NMTID", "deviceId", "__csrf", "__csrf_token" })
            {
                var value = CookieValue(_cookies, name);
                if (value.Length > 0) AddCookie(logCookies, name, value);
            }
        }
        AddCookie(logCookies, "os", ClientLogOs);
        AddCookie(logCookies, "appver", ClientLogAppVersion);
        AddCookie(logCookies, "osver", ClientLogOsVersion);
        AddCookie(logCookies, "channel", PcChannel);

        var header = new Dictionary<string, object?>
        {
            ["os"] = ClientLogOs,
            ["appver"] = ClientLogAppVersion,
            ["osver"] = ClientLogOsVersion,
            ["channel"] = PcChannel,
            ["__csrf"] = GetCsrfToken(logCookies),
            ["requestId"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" +
                Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()
        };
        foreach (var name in new[] { "MUSIC_U", "MUSIC_A", "NMTID", "deviceId" })
        {
            var value = CookieValue(logCookies, name);
            if (value.Length > 0) header[name] = value;
        }

        var outgoing = Payload(payload);
        outgoing["e_r"] = false;
        outgoing["header"] = JsonSerializer.Serialize(header);
        RequestPayloadObserver?.Invoke(apiPath, JsonSerializer.SerializeToElement(outgoing));
        var encrypted = NeteaseCrypto.EncryptEApi(apiPath, JsonSerializer.Serialize(outgoing));
        return await SendFormAsync((baseUrlOverride ?? ClientLogBaseUrl) + apiPath.Replace("/api/", "/eapi/"), encrypted,
            ClientLogUserAgent, logCookies, ct, absorbCookies: false);
    }

    private async Task<JsonDocument> SendFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form,
        string userAgent, CookieContainer cookies, CancellationToken ct, params int[]? allowedCodes)
        => await SendFormAsync(url, form, userAgent, cookies, ct, absorbCookies: true, allowedCodes);

    private async Task<JsonDocument> SendFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form,
        string userAgent, CookieContainer cookies, CancellationToken ct, bool absorbCookies, params int[]? allowedCodes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new FormUrlEncodedContent(form);
        request.Content.Headers.ContentType!.CharSet = "utf-8";
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        var cookieHeader = cookies.GetCookieHeader(new Uri(url));
        if (cookieHeader.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using var response = await _http.SendAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        if (absorbCookies)
            AbsorbResponseCookies(cookies, new Uri(url), response);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct);
        var document = JsonDocument.Parse(text);
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected an object response.");
            if (absorbCookies && root.TryGetProperty("cookie", out var cookie) && cookie.ValueKind == JsonValueKind.String)
                AbsorbCompactCookies(cookies, cookie.GetString() ?? string.Empty);
            var code = ReadInt(root, "code");
            if (allowedCodes != null && code != 0 && code != 200 && code != 201 && !allowedCodes.Contains(code)) throw new ServiceException(code);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private void AbsorbResponseCookies(CookieContainer cookies, Uri uri, HttpResponseMessage response)
    {
        lock (_sessionLock)
        {
            var previous = CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A");
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    // Plugin sessions are a compact service-wide Cookie header. Normalize host-only
                    // rotations too, so a music.163.com QR session also reaches interfacepc.
                    try
                    {
                        var parsed = new CookieContainer();
                        parsed.SetCookies(uri, value);
                        foreach (Cookie cookie in parsed.GetCookies(uri))
                            cookies.Add(new Cookie(cookie.Name, cookie.Value, "/", ".music.163.com")
                            {
                                Secure = cookie.Secure, HttpOnly = cookie.HttpOnly, Expires = cookie.Expires
                            });
                        // Expired rotations are omitted by GetCookies; explicitly remove their field.
                        if (parsed.GetCookies(uri).Count == 0)
                        {
                            var field = value.Split(';', 2)[0];
                            var separator = field.IndexOf('=');
                            if (separator > 0) AddCookie(cookies, field[..separator].Trim(), "");
                        }
                    }
                    catch (CookieException) { }
                }
            }
            InvalidateRotatedSession(cookies, previous);
        }
    }

    private void AbsorbCompactCookies(CookieContainer cookies, string text)
    {
        lock (_sessionLock)
        {
            var previous = CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A");
            foreach (var part in text.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var segment = part.Trim();
                if (segment.StartsWith("set-cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[11..].Trim();
                if (segment.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[7..].Trim();
                var equals = segment.IndexOf('=');
                if (equals <= 0) continue;
                var name = segment[..equals].Trim();
                if (name.ToLowerInvariant() is "domain" or "path" or "expires" or "max-age" or "samesite" or "priority") continue;
                try { AddCookie(cookies, name, segment[(equals + 1)..].Trim()); } catch (CookieException) { }
            }
            InvalidateRotatedSession(cookies, previous);
        }
    }

    private void InvalidateRotatedSession(CookieContainer cookies, string previous)
    {
        if (ReferenceEquals(cookies, _cookies) && previous != CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A"))
        {
            // An adopted candidate shares active cookies and no longer proves a login after its
            // last ticket is removed. Pending candidates own isolated cookies and remain usable.
            if (_qrCandidate is { Completed: true } candidate && ReferenceEquals(candidate.Cookies, cookies) &&
                CookieValue(cookies, "MUSIC_U").Length == 0 && CookieValue(cookies, "MUSIC_A").Length == 0)
            {
                _identityGeneration++;
                _qrCandidate = null;
            }
            ClearUrlCache();
        }
    }

    private static long ReadLong(JsonElement value, string property)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var number)) return 0;
        if (number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var result)) return result;
        return number.ValueKind == JsonValueKind.String && long.TryParse(number.GetString(),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out result) ? result : 0;
    }

    private static int ReadInt(JsonElement value, string property)
    {
        var number = ReadLong(value, property);
        return number is >= int.MinValue and <= int.MaxValue ? (int)number : 0;
    }

    // Cancellation, throttling and risk challenges must reach callers, not trigger endpoint ladders.
    private static bool CanIgnoreEndpointError(Exception error, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        error is not ServiceException { Code: 405 or 429 or 460 or 461 or 462 or 480 or 481 or 8821 } &&
        error is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized };

    #region QR Login & User Account

    public async Task<string?> CreateQrKeyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        QrCandidate candidate;
        lock (_sessionLock)
        {
            // Invalidate the old key immediately, including a profile fetch currently holding the gate.
            candidate = new QrCandidate { IdentityGeneration = ++_identityGeneration };
            ApplyPcIdentity(candidate.Cookies);
            _qrCandidate = candidate;
        }
        var enteredGate = false;
        try
        {
            await _qrGate.WaitAsync(ct);
            enteredGate = true;
            lock (_sessionLock)
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration) return null;
            using var document = await SendFormAsync(BaseUrl + "/api/login/qrcode/unikey",
                new Dictionary<string, string> { ["type"] = "3" }, UserAgent, candidate.Cookies, ct);
            var root = document.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;
            var key = root.TryGetProperty("unikey", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration) return null;
                candidate.Key = key;
            }
            return key;
        }
        catch
        {
            lock (_sessionLock)
                if (ReferenceEquals(candidate, _qrCandidate)) _qrCandidate = null;
            throw;
        }
        finally { if (enteredGate) _qrGate.Release(); }
    }

    public static string GetQrLoginUrl(string unikey) => BaseUrl + "/login?codekey=" + Uri.EscapeDataString(unikey);

    /// <summary>
    /// 800=expired/stale, 801=waiting, 802=confirming/profile pending, 8821=phone challenge.
    /// 803 is returned only after verifying and adopting the candidate account. After confirmation,
    /// subsequent calls query the candidate profile only; a consumed key is never polled again.
    /// </summary>
    public async Task<(int Code, string Message)> CheckQrStatusAsync(string unikey, CancellationToken ct = default)
    {
        await _qrGate.WaitAsync(ct);
        QrCandidate? candidate = null;
        try
        {
            lock (_sessionLock)
            {
                if (_qrCandidate is not { } active || active.Key != unikey || active.IdentityGeneration != _identityGeneration)
                    return (800, "二维码已失效，请刷新。");
                candidate = active;
                if (candidate.Completed) return (803, "登录成功。");
            }
            if (!candidate.Confirmed)
            {
                using var document = await SendFormAsync(BaseUrl + "/api/login/qrcode/client/login",
                    new Dictionary<string, string> { ["key"] = unikey, ["type"] = "3", ["secureCaptcha"] = "" },
                    UserAgent, candidate.Cookies, ct, 800, 801, 802, 803, 8821, 462, -462);
                var root = document.RootElement;
                var code = ReadInt(root, "code");
                var message = root.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() ?? "" : "";
                lock (_sessionLock)
                {
                    if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration)
                        return (800, "二维码已失效，请刷新。");
                    if (code is 800 or 8821 or 462 or -462) _qrCandidate = null;
                    if (code != 803) return (code, message);
                    candidate.Confirmed = true;
                }
            }
            var user = await FetchProfileAsync(candidate.Cookies, ct);
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration)
                    return (800, "二维码已失效，请刷新。");
                if (!user.IsLoggedIn || (CookieValue(candidate.Cookies, "MUSIC_U").Length == 0 &&
                    CookieValue(candidate.Cookies, "MUSIC_A").Length == 0))
                    return (802, "已确认，正在等待账号会话生效。");
                ApplyPcIdentity(candidate.Cookies);
                _cookies = candidate.Cookies;
                CurrentUser = user;
                LastProfileRefreshTransientError = false;
                ClearUrlCache();
                candidate.IdentityGeneration = ++_identityGeneration;
                candidate.Completed = true;
                SaveSession();
            }
            return (803, "登录成功。");
        }
        catch
        {
            lock (_sessionLock)
                if (ReferenceEquals(candidate, _qrCandidate)) _qrCandidate = null;
            throw;
        }
        finally { _qrGate.Release(); }
    }

    /// <summary>
    /// 使用浏览器复制的完整 Cookie 字符串或纯 MUSIC_U 值登录。
    /// 在独立 CookieContainer 上验证账号有效后才会原子替换当前会话，严禁在日志中输出 Cookie 内容。
    /// </summary>
    public async Task<(bool Ok, string Message)> LoginWithCookieAsync(string rawInput, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cleaned = (rawInput ?? string.Empty).Trim();
        if (cleaned.Length == 0)
            return (false, "请先粘贴 Cookie 或 MUSIC_U 内容");

        var candidate = new CookieContainer();
        ApplyPcIdentity(candidate);

        var looksLikeCookieList = cleaned.Contains(';') ||
            cleaned.Contains('\n') ||
            cleaned.Contains("MUSIC_U=", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("set-cookie:", StringComparison.OrdinalIgnoreCase);

        if (looksLikeCookieList)
        {
            foreach (var part in cleaned.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var segment = part.Trim();
                if (segment.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[7..].Trim();
                if (segment.StartsWith("set-cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[11..].Trim();
                var equals = segment.IndexOf('=');
                if (equals <= 0) continue;
                var name = segment[..equals].Trim();
                var value = segment[(equals + 1)..].Trim().Trim('"');
                if (name.Length == 0 || value.Length == 0) continue;
                if (name.ToLowerInvariant() is "domain" or "path" or "expires" or "max-age" or "samesite" or "priority" or "httponly" or "secure")
                    continue;
                try { AddCookie(candidate, name, value); } catch (CookieException) { }
            }
        }
        else
        {
            var token = cleaned.Trim('"').Replace("\r", "").Replace("\n", "").Trim();
            if (token.Length < 16 || token.Any(char.IsWhiteSpace))
                return (false, "Cookie 格式不正确，请粘贴完整的 MUSIC_U 值或 Cookie 字符串");
            try { AddCookie(candidate, "MUSIC_U", token); }
            catch (CookieException)
            {
                return (false, "Cookie 格式不正确，包含非法字符");
            }
        }

        if (CookieValue(candidate, "MUSIC_U").Length == 0)
            return (false, "未找到 MUSIC_U 字段，请确认已复制完整 Cookie 或 MUSIC_U 值");

        UserProfile user;
        try
        {
            user = await FetchProfileAsync(candidate, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            DiagnosticLogger.Warn("Auth", $"Cookie login validation failed: {error.GetType().Name}");
            return (false, "验证失败：无法连接网易云或触发限流，请稍后重试");
        }

        if (!user.IsLoggedIn)
            return (false, "Cookie 无效或已过期，请在浏览器重新登录后再试");

        lock (_sessionLock)
        {
            ct.ThrowIfCancellationRequested();
            ApplyPcIdentity(candidate);
            _cookies = candidate;
            CurrentUser = user;
            LastProfileRefreshTransientError = false;
            _identityGeneration++;
            _qrCandidate = null;
            ClearUrlCache();
            SaveSession();
        }
        DiagnosticLogger.Info("Auth", "Cookie login succeeded.");
        return (true, "登录成功");
    }

    private async Task<UserProfile> FetchProfileAsync(CookieContainer cookies, CancellationToken ct)
    {
        using var document = await PostWeApiWithCookiesAsync("/weapi/w/nuser/account/get", new { }, cookies, ct, 301, 302);
        var root = document.RootElement;
        if (ReadInt(root, "code") is 301 or 302) return new UserProfile();
        var envelope = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;
        var hasProfile = envelope.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object;
        if (!hasProfile) hasProfile = root.TryGetProperty("profile", out profile) && profile.ValueKind == JsonValueKind.Object;
        var hasAccount = envelope.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object;
        if (!hasAccount) hasAccount = root.TryGetProperty("account", out account) && account.ValueKind == JsonValueKind.Object;
        var id = hasProfile ? ReadLong(profile, "userId") : 0;
        if (id <= 0 && hasProfile) id = ReadLong(profile, "id");
        if (id <= 0 && hasAccount) id = ReadLong(account, "id");
        if (id <= 0) return new UserProfile();
        var name = hasProfile && profile.TryGetProperty("nickname", out var nickname) && nickname.ValueKind == JsonValueKind.String
            ? nickname.GetString() ?? "" : "";
        if (name.Length == 0 && hasAccount && account.TryGetProperty("userName", out var userName) && userName.ValueKind == JsonValueKind.String)
            name = userName.GetString() ?? "";
        var user = new UserProfile
        {
            UserId = id, Nickname = name.Length > 0 ? name : "网易云用户",
            AvatarUrl = hasProfile && profile.TryGetProperty("avatarUrl", out var avatar) && avatar.ValueKind == JsonValueKind.String
                ? EnsureHttps(avatar.GetString() ?? "") : "",
            VipType = hasProfile ? ReadInt(profile, "vipType") : 0
        };
        await EnrichVipStatusAsync(user, cookies, ct);
        return user;
    }

    private async Task EnrichVipStatusAsync(UserProfile user, CookieContainer cookies, CancellationToken ct)
    {
        if (user.UserId <= 0) return;
        try
        {
            using var vipDoc = await PostWeApiWithCookiesAsync("/weapi/music-vip-membership/client/vip/info", new { userId = user.UserId }, cookies, ct);
            var root = vipDoc.RootElement;
            if (ReadInt(root, "code") != 200) return;
            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            static bool HasActiveRight(JsonElement parent, string propName, long now)
            {
                if (!parent.TryGetProperty(propName, out var obj) || obj.ValueKind != JsonValueKind.Object)
                    return false;
                if (obj.TryGetProperty("rights", out var rEl) && rEl.ValueKind == JsonValueKind.True)
                    return true;
                long exp = ReadLong(obj, "expireTime");
                return exp > now;
            }

            bool hasSvip = HasActiveRight(data, "redplus", nowMs);
            bool hasVip = HasActiveRight(data, "associator", nowMs) || HasActiveRight(data, "musicPackage", nowMs);

            user.VipInfoLoaded = true;
            user.IsSvip = hasSvip;
            if ((hasSvip || hasVip) && user.VipType <= 0)
                user.VipType = 11;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            // 会员详情接口失败时不阻塞登录流程，回退到 profile.vipType
        }
    }

    private static bool IsTransientProfileError(Exception error, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        error is HttpRequestException or OperationCanceledException or JsonException &&
        error is not ServiceException { Code: 301 or 302 };

    public async Task<UserProfile> RefreshUserProfileAsync(CancellationToken ct = default)
    {
        var backoffsMs = new[] { 800, 1800 };
        var rotationRetried = false;

        for (var attempt = 0; ; attempt++)
        {
            CookieContainer cookies;
            long revision;
            bool hasMusicU;
            bool hasAnyTicket;
            lock (_sessionLock)
            {
                cookies = _cookies;
                revision = _sessionRevision;
                hasMusicU = CookieValue(cookies, "MUSIC_U").Length > 0;
                hasAnyTicket = hasMusicU || CookieValue(cookies, "MUSIC_A").Length > 0;
            }

            if (!hasAnyTicket)
            {
                lock (_sessionLock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(cookies, _cookies)) return CurrentUser;
                    LastProfileRefreshTransientError = false;
                    var accountChanged = CurrentUser.UserId != 0;
                    CurrentUser = new UserProfile();
                    if (accountChanged)
                    {
                        _identityGeneration++;
                        _qrCandidate = null;
                        ClearUrlCache();
                    }
                }
                try { await EnsureGuestCookieAsync(ct); }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or JsonException) { }
                ct.ThrowIfCancellationRequested();
                return CurrentUser;
            }

            UserProfile user;
            try
            {
                user = await FetchProfileAsync(cookies, ct);
            }
            catch (Exception error) when (IsTransientProfileError(error, ct))
            {
                if (hasMusicU && attempt < backoffsMs.Length)
                {
                    DiagnosticLogger.Warn("Auth",
                        $"Profile refresh transient failure (attempt {attempt + 1}/{backoffsMs.Length + 1}): {error.GetType().Name}: {error.Message}");
                    await Task.Delay(backoffsMs[attempt], ct);
                    continue;
                }

                DiagnosticLogger.Warn("Auth",
                    $"Profile refresh failed transiently after {attempt + 1} attempt(s); preserving local ticket state={hasMusicU}: {error.GetType().Name}: {error.Message}");
                lock (_sessionLock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(cookies, _cookies)) return CurrentUser;
                    if (hasMusicU)
                    {
                        // Never downgrade a valid saved MUSIC_U session to guest on transient network/SSL/5xx errors.
                        LastProfileRefreshTransientError = true;
                        return CurrentUser;
                    }
                    LastProfileRefreshTransientError = true;
                }
                return CurrentUser;
            }

            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(cookies, _cookies))
                    throw new OperationCanceledException("NetEase session changed during profile refresh.", ct);
                if (revision != _sessionRevision)
                {
                    if (!rotationRetried)
                    {
                        rotationRetried = true;
                        continue;
                    }
                    return CurrentUser;
                }
                if (CookieValue(cookies, "MUSIC_U").Length == 0 && CookieValue(cookies, "MUSIC_A").Length == 0)
                    user = new UserProfile();
                LastProfileRefreshTransientError = false;
                var accountChanged = CurrentUser.UserId != user.UserId;
                CurrentUser = user;
                if (accountChanged)
                {
                    _identityGeneration++;
                    _qrCandidate = null;
                    ClearUrlCache();
                }
            }
            if (!user.IsLoggedIn)
            {
                try { await EnsureGuestCookieAsync(ct); }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or JsonException) { }
            }
            ct.ThrowIfCancellationRequested();
            return CurrentUser;
        }
    }

    private async Task EnsureGuestCookieAsync(CancellationToken ct = default)
    {
        var cookies = SessionCookies();
        if (CookieValue(cookies, "MUSIC_A").Length > 0 || CookieValue(cookies, "MUSIC_U").Length > 0) return;
        var deviceId = CookieValue(cookies, "deviceId");
        if (deviceId.Length == 0)
        {
            deviceId = Guid.NewGuid().ToString("N").ToUpperInvariant();
            AddCookie(cookies, "deviceId", deviceId);
        }
        using var document = await PostWeApiWithCookiesAsync("/weapi/register/anonimous", new
        {
            username = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{deviceId} 1"))
        }, cookies, ct);
    }

    #endregion

    #region Playlists, Daily Recommend & Search

    public async Task<List<PlaylistItem>> GetUserPlaylistsAsync(long userId, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        using var doc = await PostWeApiAsync("/weapi/user/playlist", new
        {
            uid = userId,
            limit = 100,
            offset = 0,
            includeVideo = true
        }, ct);

        if (doc.RootElement.TryGetProperty("playlist", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long creatorId = 0;
                string creatorName = "";
                if (item.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object)
                {
                    creatorId = creator.TryGetProperty("userId", out var cid) ? cid.GetInt64() : 0;
                    creatorName = creator.TryGetProperty("nickname", out var cn) ? cn.GetString() ?? "" : "";
                }

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    CreatorName = creatorName,
                    Description = item.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
                    IsMine = creatorId == userId,
                    IsLikedPlaylist = item.TryGetProperty("specialType", out _) ? ReadLongFlexible(item, "specialType") == 5 : null
                });
            }
        }

        return list;
    }

    public async Task<List<PlaylistItem>> GetPersonalizedPlaylistsAsync(int limit = 14, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        using var doc = await PostWeApiAsync("/weapi/personalized/playlist", new { limit, total = true, n = 1000 }, ct);
        if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long playCount = 0;
                if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                    playCount = (long)pc.GetDouble();

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    PlayCount = playCount
                });
            }
        }
        return list;
    }

    /// <summary>分页拉取网易云热门精选歌单，支持按偏移量「换一批」刷新。</summary>
    public async Task<List<PlaylistItem>> GetTopPlaylistsAsync(int limit = 12, int offset = 0, string cat = "全部", CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/playlist/list", new
            {
                cat,
                order = "hot",
                limit,
                offset,
                total = true
            }, ct);
            if (doc.RootElement.TryGetProperty("playlists", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<List<PlaylistItem>> GetTopListsAsync(int limit = 8, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/toplist", new { }, ct);
            if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray().Take(limit))
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount,
                        UpdateFrequency = item.TryGetProperty("updateFrequency", out var uf) ? uf.GetString() ?? "" : ""
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    /// <summary>快速拉取歌单/排行榜第 1 首歌曲的高清专辑封面（仅取 n=1，极轻量）。</summary>
    public async Task<string?> GetPlaylistFirstTrackCoverAsync(long playlistId, CancellationToken ct = default)
    {
        if (playlistId <= 0) return null;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1, s = 0 }, ct);
            if (doc.RootElement.TryGetProperty("playlist", out var pl) &&
                pl.TryGetProperty("tracks", out var tracks) &&
                tracks.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tracks.EnumerateArray())
                {
                    if (t.TryGetProperty("al", out var al) &&
                        al.TryGetProperty("picUrl", out var pic) &&
                        pic.ValueKind == JsonValueKind.String)
                    {
                        var url = EnsureHttps(pic.GetString() ?? string.Empty);
                        if (!string.IsNullOrEmpty(url))
                            return url;
                    }
                    break;
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return null;
    }

    /// <summary>获取当前登录网易云账号收藏的专辑列表。</summary>
    public async Task<List<AlbumItem>> GetCollectedAlbumsAsync(int limit = 50, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (!CurrentUser.IsLoggedIn) return list;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/album/sublist", new { limit, offset = 0, total = true }, ct);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var aid) ? aid : 0;
                    string name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (id <= 0 || string.IsNullOrEmpty(name)) continue;

                    string artist = string.Empty;
                    if (item.TryGetProperty("artists", out var ars) && ars.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in ars.EnumerateArray())
                        {
                            if (a.TryGetProperty("name", out var an))
                            {
                                artist = an.GetString() ?? string.Empty;
                                break;
                            }
                        }
                    }

                    list.Add(new AlbumItem
                    {
                        Id = id,
                        Source = MusicSource.Netease,
                        Name = name,
                        ArtistName = artist,
                        CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt32(out var sz) ? sz : 0,
                        PublishTimeMs = item.TryGetProperty("subTime", out var st) && st.TryGetInt64(out var ms) ? ms : 0
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<List<TrackItem>> GetPersonalizedNewSongsAsync(int limit = 10, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/personalized/newsong", new { type = "recommend", limit, areaId = 0 }, ct);
            if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("song", out var song) && song.ValueKind == JsonValueKind.Object)
                    {
                        var track = ParseTrack(song, idx++);
                        if (string.IsNullOrEmpty(track.CoverUrl) && item.TryGetProperty("picUrl", out var pic))
                            track.CoverUrl = EnsureHttps(pic.GetString() ?? "");
                        list.Add(track);
                    }
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<HashSet<long>> GetLikedSongIdsAsync(long userId, CancellationToken ct = default)
    {
        var ids = new HashSet<long>();
        if (userId <= 0)
            return ids;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/like/get", new { uid = userId }, ct);
            if (doc.RootElement.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Number)
                        ids.Add(el.GetInt64());
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return ids;
    }

    /// <summary>听歌统计：账号等级 + 累计听歌首数（需登录）。</summary>
    public async Task<(int Level, int ListenSongs)> GetListenStatsAsync(CancellationToken ct = default)
    {
        int level = 0;
        int listenSongs = 0;

        // user/detail 单次请求同时返回 listenSongs 与 level，省掉一次串行网络往返
        if (CurrentUser.UserId > 0)
        {
            try
            {
                using var doc = await PostWeApiAsync($"/weapi/v1/user/detail/{CurrentUser.UserId}", new { }, ct);
                if (doc.RootElement.TryGetProperty("listenSongs", out var ls) && ls.ValueKind == JsonValueKind.Number)
                    listenSongs = ls.GetInt32();

                if (doc.RootElement.TryGetProperty("level", out var lv2) && lv2.ValueKind == JsonValueKind.Number)
                    level = lv2.GetInt32();
            }
            catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        }

        if (level == 0)
        {
            try
            {
                using var doc = await PostWeApiAsync("/weapi/user/level", new { }, ct);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number)
                {
                    level = lv.GetInt32();
                }
            }
            catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        }

        return (level, listenSongs);
    }

    /// <summary>听歌排行：week=false 全部时间 / true 最近一周，按播放次数降序（需登录）。</summary>
    public async Task<List<(TrackItem Track, int PlayCount)>> GetListenRankAsync(int take = 30, bool week = false, CancellationToken ct = default)
    {
        var result = new List<(TrackItem Track, int PlayCount)>();
        if (CurrentUser.UserId <= 0)
            return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/v1/play/record", new
            {
                uid = CurrentUser.UserId,
                type = week ? 1 : 0,
                limit = take,
                offset = 0,
                total = true
            }, ct);

            if (doc.RootElement.TryGetProperty(week ? "weekData" : "allData", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var el in arr.EnumerateArray())
                {
                    if (!el.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!el.TryGetProperty("playCount", out var pc) || pc.ValueKind != JsonValueKind.Number)
                        continue;

                    var track = ParseTrack(song, index++);
                    if (track.Id <= 0)
                        continue;

                    result.Add((track, pc.GetInt32()));
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
        }

        return result.OrderByDescending(r => r.PlayCount).ToList();
    }

    /// <summary>官方云端最近播放歌曲（即使关闭听歌排行隐私也可获取，需登录）。</summary>
    public async Task<List<(TrackItem Track, long PlayTimeMs)>> GetRecentPlayedSongsAsync(int limit = 50, CancellationToken ct = default)
    {
        var result = new List<(TrackItem Track, long PlayTimeMs)>();
        if (CurrentUser.UserId <= 0)
            return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/record/recent/song", new
            {
                limit = Math.Clamp(limit, 1, 100)
            }, ct);

            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("list", out var list) &&
                list.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var el in list.EnumerateArray())
                {
                    long playTime = el.TryGetProperty("playTime", out var pt) && pt.ValueKind == JsonValueKind.Number
                        ? pt.GetInt64()
                        : 0;
                    if (!el.TryGetProperty("data", out var song) || song.ValueKind != JsonValueKind.Object)
                        continue;

                    var track = ParseTrack(song, index++);
                    if (track.Id <= 0)
                        continue;

                    result.Add((track, playTime));
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
        }

        return result;
    }

    public async Task<bool> ToggleLikeSongAsync(long songId, bool like, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync("/weapi/radio/like", new
            {
                alg = "itembased",
                trackId = songId,
                like,
                time = "3"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return false;
        }
    }

    /// <summary>
    /// 获取网易云音乐官方「心动模式」智能推荐列表（/weapi/playmode/intelligence/list）：
    /// 根据指定种子歌曲与“我喜欢的音乐”歌单 ID，返回官方红心与相似推荐穿插的心动队列。
    /// </summary>
    public async Task<List<TrackItem>> GetHeartbeatListAsync(long songId, long playlistId, long startSongId = 0, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        if (songId <= 0 || playlistId <= 0)
            return list;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/playmode/intelligence/list", new
            {
                songId,
                type = "fromPlayOne",
                playlistId,
                startMusicId = startSongId > 0 ? startSongId : songId,
                count = 1
            }, ct);

            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
            {
                var seen = new HashSet<long>();
                int idx = 1;
                foreach (var item in dataArr.EnumerateArray())
                {
                    if (item.TryGetProperty("songInfo", out var songEl) && songEl.ValueKind == JsonValueKind.Object)
                    {
                        var track = ParseTrack(songEl, idx++);
                        if (track.Id > 0 && seen.Add(track.Id))
                            list.Add(track);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("NeteaseAPI", $"GetHeartbeatListAsync failed: {ex.Message}");
        }
        return list;
    }

    public async Task<List<TrackItem>> GetPlaylistTracksAsync(long playlistId, CancellationToken ct = default)
    {
        using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1000, s = 8 }, ct);
        if (!doc.RootElement.TryGetProperty("playlist", out var pl))
            return [];

        var trackIds = new List<long>();
        if (pl.TryGetProperty("trackIds", out var idsArr) && idsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in idsArr.EnumerateArray())
            {
                if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                    trackIds.Add(idEl.GetInt64());
            }
        }

        // Reuse pl.tracks first: NetEase embeds the most complete privateCloud (`pc`) metadata here
        // for the first 1000 tracks, avoiding redundant song/detail requests and preserving real titles.
        var byId = new Dictionary<long, TrackItem>();
        var directFallback = new List<TrackItem>();
        if (pl.TryGetProperty("tracks", out var directTracks) && directTracks.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in directTracks.EnumerateArray())
            {
                var parsed = ParseTrack(t, 0);
                if (parsed.Id > 0)
                    byId.TryAdd(parsed.Id, parsed);
                directFallback.Add(parsed);
            }
        }

        if (trackIds.Count == 0)
        {
            for (int i = 0; i < directFallback.Count; i++)
                directFallback[i].Index = i + 1;
            return directFallback;
        }

        // Fetch only trackIds not already covered by pl.tracks in parallel batches of 500
        var missingIds = trackIds.Where(id => id > 0 && !byId.ContainsKey(id)).Distinct().ToList();
        if (missingIds.Count > 0)
        {
            const int batchSize = 500;
            var batches = new List<List<long>>();
            for (int i = 0; i < missingIds.Count; i += batchSize)
                batches.Add(missingIds.Skip(i).Take(batchSize).ToList());

            var batchTasks = batches.Select(async batch =>
            {
                var list = new List<TrackItem>(batch.Count);
                var cParam = "[" + string.Join(",", batch.Select(id => $"{{\"id\":{id}}}")) + "]";
                using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
                if (detailDoc.RootElement.TryGetProperty("songs", out var songsArr) && songsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in songsArr.EnumerateArray())
                        list.Add(ParseTrack(s, 0));
                }
                return list;
            }).ToList();

            var batchResults = await Task.WhenAll(batchTasks);
            foreach (var part in batchResults)
            {
                foreach (var t in part)
                {
                    if (t.Id > 0)
                        byId.TryAdd(t.Id, t);
                }
            }
        }

        // Assemble strictly in official trackIds order (deduplicating repeated IDs)
        var result = new List<TrackItem>(trackIds.Count);
        var seen = new HashSet<long>();
        foreach (var id in trackIds)
        {
            if (id <= 0 || !seen.Add(id))
                continue;
            if (byId.TryGetValue(id, out var track))
            {
                track.Index = result.Count + 1;
                result.Add(track);
            }
        }

        return result;
    }

    public async Task<string> GetArtistFullDescAsync(long artistId, string fallbackBrief, CancellationToken ct = default)
    {
        if (artistId <= 0) return fallbackBrief;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/artist/desc", new { id = artistId }, ct);
            var sb = new System.Text.StringBuilder();

            if (doc.RootElement.TryGetProperty("briefDesc", out var briefEl) && briefEl.ValueKind == JsonValueKind.String)
            {
                var b = briefEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(b))
                    sb.AppendLine(b);
            }

            if (doc.RootElement.TryGetProperty("introduction", out var introArr) && introArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in introArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var ti = item.TryGetProperty("ti", out var tiEl) ? tiEl.GetString()?.Trim() : null;
                    var txt = item.TryGetProperty("txt", out var txtEl) ? txtEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(ti) && !string.IsNullOrEmpty(txt))
                    {
                        sb.AppendLine();
                        sb.AppendLine($"【{ti}】");
                        sb.AppendLine(txt);
                    }
                }
            }

            var full = sb.ToString().Trim();
            return string.IsNullOrEmpty(full) ? fallbackBrief : full;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return fallbackBrief;
        }
    }

    public async Task<List<AlbumItem>> GetArtistAlbumsAsync(long artistId, int limit = 500, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (artistId <= 0) return list;
        int maxItems = Math.Clamp(limit, 1, 800);
        const int pageSize = 100;
        var seen = new HashSet<long>();
        try
        {
            for (int offset = 0; offset < maxItems && !ct.IsCancellationRequested; offset += pageSize)
            {
                int fetch = Math.Min(pageSize, maxItems - offset);
                using var doc = await PostWeApiAsync($"/weapi/artist/albums/{artistId}", new
                {
                    limit = fetch,
                    offset,
                    total = true
                }, ct);

                if (!doc.RootElement.TryGetProperty("hotAlbums", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    break;

                int addedInPage = 0;
                int rawCount = 0;
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    rawCount++;
                    long albumId = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    if (albumId > 0 && !seen.Add(albumId)) continue;
                    addedInPage++;
                    list.Add(new AlbumItem
                    {
                        Id = albumId,
                        Name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(a.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = a.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : 0,
                        PublishTimeMs = a.TryGetProperty("publishTime", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number ? ptEl.GetInt64() : 0
                    });
                }

                bool hasMore = doc.RootElement.TryGetProperty("more", out var moreEl) && moreEl.ValueKind == JsonValueKind.True;
                if (!hasMore || rawCount == 0 || addedInPage == 0)
                    break;
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<long> SearchAlbumIdByNameAsync(string albumName, string? artistHint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumName)) return 0;
        try
        {
            var query = string.IsNullOrWhiteSpace(artistHint) ? albumName.Trim() : $"{albumName.Trim()} {artistHint.Trim()}";
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = query,
                type = 10,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("albums", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number)
                        return aidEl.GetInt64();
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return 0;
    }

    public async Task<(string AlbumName, string CoverUrl, string ArtistName, List<TrackItem> Tracks)> GetAlbumTracksAsync(long albumId, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/album/{albumId}", new { }, ct);
            string albumName = string.Empty;
            string cover = string.Empty;
            string artist = string.Empty;

            if (doc.RootElement.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                albumName = al.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                cover = EnsureHttps(al.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : "");
                if (al.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object &&
                    art.TryGetProperty("name", out var an))
                    artist = an.GetString() ?? "";
            }

            var tracks = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                    {
                        var t = ParseTrack(s, idx++);
                        if (string.IsNullOrEmpty(t.CoverUrl)) t.CoverUrl = cover;
                        tracks.Add(t);
                    }
                }
            }
            return (albumName, cover, artist, tracks);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return (string.Empty, string.Empty, string.Empty, []);
        }
    }

    public async Task<SearchSuggestResult> GetSearchSuggestAsync(string keyword, CancellationToken ct = default)
    {
        var result = new SearchSuggestResult();
        if (string.IsNullOrWhiteSpace(keyword)) return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/suggest/web", new
            {
                s = keyword.Trim()
            }, ct);

            if (!doc.RootElement.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
                return result;

            if (res.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arts.EnumerateArray().Take(4))
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    string picUrl = a.TryGetProperty("picUrl", out var p2) ? p2.GetString() ?? "" : "";
                    string img1v1Url = a.TryGetProperty("img1v1Url", out var p1) ? p1.GetString() ?? "" : "";
                    // Prefer real artist portrait picUrl; NetEase often puts a blank silhouette in img1v1Url
                    var avatar = EnsureHttps(!string.IsNullOrWhiteSpace(picUrl) ? picUrl : img1v1Url);
                    var id = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    if (!string.IsNullOrEmpty(name))
                    {
                        result.Artists.Add(new ArtistSuggestion { Id = id, Name = name, AvatarUrl = avatar });
                        if (result.Keywords.Count < 4) result.Keywords.Add(name);
                    }
                }
            }

            if (res.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray().Take(4))
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var t = ParseTrack(s, idx++);
                    result.Songs.Add(t);
                    if (result.Keywords.Count < 4 && !result.Keywords.Contains(t.Name))
                        result.Keywords.Add(t.Name);
                }
            }

            // 网易云 /weapi/search/suggest/web 的 songs 节点不返回封面 picUrl，顺手用单次批量详情补齐这 ≤4 首的真实封面
            var missingCoverIds = result.Songs.Where(s => s.Id > 0 && string.IsNullOrEmpty(s.CoverUrl)).Select(s => s.Id).ToList();
            if (missingCoverIds.Count > 0 && !ct.IsCancellationRequested)
            {
                try
                {
                    var cParam = "[" + string.Join(",", missingCoverIds.Select(id => $"{{\"id\":{id}}}")) + "]";
                    using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
                    if (detailDoc.RootElement.TryGetProperty("songs", out var detailArr) && detailArr.ValueKind == JsonValueKind.Array)
                    {
                        var byId = new Dictionary<long, TrackItem>();
                        foreach (var ds in detailArr.EnumerateArray())
                        {
                            var parsed = ParseTrack(ds, 0);
                            if (parsed.Id > 0) byId[parsed.Id] = parsed;
                        }
                        foreach (var song in result.Songs)
                        {
                            if (byId.TryGetValue(song.Id, out var full))
                            {
                                if (!string.IsNullOrEmpty(full.CoverUrl)) song.CoverUrl = full.CoverUrl;
                                if (song.DurationMs <= 0 && full.DurationMs > 0) song.DurationMs = full.DurationMs;
                                if (string.IsNullOrEmpty(song.Album) && !string.IsNullOrEmpty(full.Album)) song.Album = full.Album;
                            }
                        }
                    }
                }
                catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return result;
    }

    public async Task<bool> ToggleFollowArtistAsync(long artistId, bool follow, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || artistId <= 0)
            return false;
        try
        {
            var path = follow ? "/weapi/artist/sub" : "/weapi/artist/unsub";
            using var doc = await PostWeApiAsync(path, new
            {
                artistId,
                artistIds = $"[{artistId}]"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return false;
        }
    }

    public async Task<(bool Ok, bool AlreadyExists)> AddTrackToPlaylistAsync(long playlistId, long trackId, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || playlistId <= 0 || trackId <= 0)
            return (false, false);
        try
        {
            // 502 in the response body means this playlist already contains the track.
            using var doc = await PostWeApiWithCookiesAsync("/weapi/playlist/manipulate/tracks", new
            {
                op = "add",
                pid = playlistId,
                trackIds = $"[{trackId}]",
                imme = "true"
            }, SessionCookies(), ct, 502);
            int code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : 0;
            if (code == 200) return (true, false);
            if (code == 502) return (false, true);
            return (false, false);
        }
        catch
        {
            return (false, false);
        }
    }

    public async Task<bool> RemoveTrackFromPlaylistAsync(long playlistId, long trackId, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || playlistId <= 0 || trackId <= 0)
            return false;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/playlist/manipulate/tracks", new
            {
                op = "del",
                pid = playlistId,
                trackIds = $"[{trackId}]",
                imme = "true"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>获取当前登录网易云账号的「音乐云盘」曲目列表（自动分页拉取，最多 1000 首）。</summary>
    public async Task<(List<TrackItem> Tracks, int TotalCount, long UsedSize, long MaxSize)> GetCloudDiskTracksAsync(CancellationToken ct = default)
    {
        var tracks = new List<TrackItem>();
        int totalCount = 0;
        long usedSize = 0;
        long maxSize = 0;

        if (!CurrentUser.IsLoggedIn)
            return (tracks, 0, 0, 0);

        const int pageSize = 200;
        int offset = 0;
        int index = 1;

        try
        {
            while (offset < 1000)
            {
                using var doc = await PostWeApiAsync("/weapi/v1/cloud/get", new { limit = pageSize, offset }, ct);
                var root = doc.RootElement;
                if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 200)
                    break;

                if (offset == 0)
                {
                    if (root.TryGetProperty("count", out var cntEl) && cntEl.ValueKind == JsonValueKind.Number)
                        totalCount = cntEl.GetInt32();
                    usedSize = ReadLongFlexible(root, "size");
                    maxSize = ReadLongFlexible(root, "maxSize");
                }

                if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array || dataEl.GetArrayLength() == 0)
                    break;

                foreach (var item in dataEl.EnumerateArray())
                {
                    var track = ParseCloudDiskItem(item, index);
                    if (track == null) continue;
                    tracks.Add(track);
                    index++;
                }

                bool hasMore = root.TryGetProperty("hasMore", out var moreEl) && moreEl.ValueKind == JsonValueKind.True;
                if (!hasMore || dataEl.GetArrayLength() < pageSize)
                    break;
                offset += pageSize;
            }
        }
        catch { }

        if (totalCount < tracks.Count) totalCount = tracks.Count;
        return (tracks, totalCount, usedSize, maxSize);
    }

    private static TrackItem? ParseCloudDiskItem(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        TrackItem? t = null;
        if (item.TryGetProperty("simpleSong", out var simple) && simple.ValueKind == JsonValueKind.Object)
            t = ParseTrack(simple, index);

        JsonElement nested = default;
        bool hasNested = item.TryGetProperty("privateCloud", out nested) && nested.ValueKind == JsonValueKind.Object;

        long cloudSongId = ReadLongFlexible(item, "songId");
        if (cloudSongId <= 0 && hasNested) cloudSongId = ReadLongFlexible(nested, "songId");
        if (cloudSongId <= 0) cloudSongId = ReadLongFlexible(item, "id");
        if (cloudSongId <= 0 && t != null) cloudSongId = t.Id;

        string cloudName = ReadStringFlexible(item, "songName");
        if (cloudName.Length == 0 && hasNested) cloudName = ReadStringFlexible(nested, "song");
        string cloudArtist = ReadStringFlexible(item, "artist");
        if (cloudArtist.Length == 0 && hasNested) cloudArtist = ReadStringFlexible(nested, "artist");
        string cloudAlbum = ReadStringFlexible(item, "album");
        if (cloudAlbum.Length == 0 && hasNested) cloudAlbum = ReadStringFlexible(nested, "album");
        string cloudFile = ReadStringFlexible(item, "fileName");
        if (cloudFile.Length == 0 && hasNested) cloudFile = ReadStringFlexible(nested, "fileName");
        if (string.IsNullOrWhiteSpace(cloudName)) cloudName = Path.GetFileNameWithoutExtension(cloudFile);

        if (t == null)
        {
            t = new TrackItem
            {
                Id = cloudSongId,
                Name = string.IsNullOrWhiteSpace(cloudName) ? "云盘曲目" : cloudName,
                Artists = string.IsNullOrWhiteSpace(cloudArtist) ? "未知歌手" : cloudArtist,
                Album = cloudAlbum,
                Index = index
            };
        }
        else
        {
            if (t.Id <= 0 && cloudSongId > 0) t.Id = cloudSongId;
            if (string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(cloudName)) t.Name = cloudName;
            if (string.IsNullOrWhiteSpace(t.Artists) && !string.IsNullOrWhiteSpace(cloudArtist))
            {
                t.Artists = cloudArtist;
                t.ArtistList = [new ArtistRef { Id = 0, Name = cloudArtist, HasTrailingSeparator = false }];
            }
            if (string.IsNullOrWhiteSpace(t.Album) && !string.IsNullOrWhiteSpace(cloudAlbum)) t.Album = cloudAlbum;
        }

        // A private upload can carry its own ID without a catalog record.
        t.HasCloudCatalogMatch = t.Id > 0 && (t.Id != cloudSongId || (t.AlbumId > 0 && t.PrimaryArtistId > 0));
        t.CloudSongId = cloudSongId;
        if (t.Id <= 0 && t.CloudSongId > 0) t.Id = t.CloudSongId;
        return t.Id > 0 ? t : null;
    }

    private static long ReadLongFlexible(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long s)) return s;
        return 0;
    }

    private static string ReadStringFlexible(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? string.Empty,
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty
        };
    }

    public async Task<bool> ToggleCollectAlbumAsync(long albumId, bool collect, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || albumId <= 0)
            return false;
        try
        {
            var path = collect ? "/weapi/album/sub" : "/weapi/album/unsub";
            using var doc = await PostWeApiAsync(path, new { id = albumId }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(long ArtistId, string Name, string AvatarUrl, string BriefDesc, bool IsFollowed, List<TrackItem> HotSongs)> GetArtistDetailAsync(long artistId, string fallbackName, CancellationToken ct = default)
    {
        long targetId = artistId;
        if (targetId <= 0 && !string.IsNullOrWhiteSpace(fallbackName))
        {
            targetId = await SearchArtistIdByNameAsync(fallbackName, ct);
        }
        if (targetId <= 0)
            return (0, fallbackName, string.Empty, string.Empty, false, []);

        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/artist/{targetId}", new { }, ct);
            string name = fallbackName;
            string avatar = string.Empty;
            string brief = string.Empty;
            bool followed = false;

            if (doc.RootElement.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object)
            {
                if (art.TryGetProperty("name", out var nEl) && nEl.GetString() is string n && !string.IsNullOrEmpty(n))
                    name = n;
                if (art.TryGetProperty("picUrl", out var pEl) && pEl.GetString() is string p)
                    avatar = EnsureHttps(p);
                else if (art.TryGetProperty("img1v1Url", out var p2El) && p2El.GetString() is string p2)
                    avatar = EnsureHttps(p2);
                if (art.TryGetProperty("briefDesc", out var bEl) && bEl.GetString() is string b)
                    brief = b.Replace("\r", " ").Replace("\n", " ").Trim();
                if (art.TryGetProperty("followed", out var fEl) && (fEl.ValueKind == JsonValueKind.True || fEl.ValueKind == JsonValueKind.False))
                    followed = fEl.GetBoolean();
            }

            var songs = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("hotSongs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                        songs.Add(ParseTrack(s, idx++));
                }
            }

            return (targetId, name, avatar, brief, followed, songs);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return (targetId, fallbackName, string.Empty, string.Empty, false, []);
        }
    }

    private async Task<long> SearchArtistIdByNameAsync(string artistName, CancellationToken ct)
    {
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = artistName.Trim(),
                type = 100,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("artists", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                        return idEl.GetInt64();
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return 0;
    }

    public async Task<List<TrackItem>> SearchSongsAsync(string keyword, int limit = 40, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();

        // Try eapi cloudsearch first (most reliable on PC client protocol)
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 1,
                limit,
                offset = 0,
                total = true
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        // Fallback 1: weapi cloudsearch/get/web
        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0",
                total = "true"
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        // Fallback 2: classic weapi search/get
        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/get", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0"
            }, ct);

            TryExtractSearchSongs(doc.RootElement, list);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return list;
    }

    /// <summary>搜索网易云歌单（type=1000）。</summary>
    public async Task<List<PlaylistItem>> SearchPlaylistsAsync(string keyword, int limit = 12, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();

        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 1000,
                limit,
                offset = 0,
                total = true
            }, ct);
            if (TryExtractSearchPlaylists(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "1000",
                limit = limit.ToString(),
                offset = "0",
                total = "true"
            }, ct);
            TryExtractSearchPlaylists(doc.RootElement, list);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return list;
    }

    private static bool TryExtractSearchPlaylists(JsonElement root, List<PlaylistItem> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (!root.TryGetProperty("result", out var res) ||
            res.ValueKind != JsonValueKind.Object ||
            !res.TryGetProperty("playlists", out var pls) ||
            pls.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var pl in pls.EnumerateArray())
        {
            if (pl.ValueKind != JsonValueKind.Object) continue;
            long id = pl.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var parsedId) ? parsedId : 0;
            string name = pl.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;

            string cover = pl.TryGetProperty("coverImgUrl", out var cEl) ? (cEl.GetString() ?? string.Empty) : string.Empty;
            if (cover.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                cover = "https://" + cover[7..];
            int trackCount = pl.TryGetProperty("trackCount", out var tcEl) && tcEl.TryGetInt32(out var tc) ? tc : 0;
            long playCount = pl.TryGetProperty("playCount", out var pcEl) && pcEl.TryGetInt64(out var pc) ? pc : 0;
            string creator = pl.TryGetProperty("creator", out var crEl) && crEl.ValueKind == JsonValueKind.Object &&
                             crEl.TryGetProperty("nickname", out var nickEl)
                ? (nickEl.GetString() ?? string.Empty)
                : string.Empty;

            output.Add(new PlaylistItem
            {
                Id = id,
                Source = MusicSource.Netease,
                Name = name,
                CoverUrl = cover,
                TrackCount = trackCount,
                PlayCount = playCount,
                CreatorName = creator,
                IsMine = false
            });
        }
        return true;
    }

    /// <summary>搜索网易云歌手（type=100），严格过滤普通用户/播客/搬运/粉丝号。</summary>
    public async Task<List<ArtistSuggestion>> SearchArtistsAsync(string keyword, int limit = 16, CancellationToken ct = default)
    {
        var list = new List<ArtistSuggestion>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();
        int fetchLimit = Math.Clamp(limit * 2, 24, 40);

        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 100,
                limit = fetchLimit,
                offset = 0,
                total = true
            }, ct);
            if (TryExtractSearchArtists(doc.RootElement, kw, limit, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "100",
                limit = fetchLimit.ToString(),
                offset = "0",
                total = "true"
            }, ct);
            TryExtractSearchArtists(doc.RootElement, kw, limit, list);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return list;
    }

    private static bool TryExtractSearchArtists(JsonElement root, string keyword, int maxCount, List<ArtistSuggestion> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (!root.TryGetProperty("result", out var res) ||
            res.ValueKind != JsonValueKind.Object ||
            !res.TryGetProperty("artists", out var ars) ||
            ars.ValueKind != JsonValueKind.Array)
            return false;

        var candidates = new List<(ArtistSuggestion Item, bool IsExact, int AlbumSize, int MvSize, int MusicSize, bool HasRealPic)>();
        var seenIds = new HashSet<long>();
        foreach (var ar in ars.EnumerateArray())
        {
            if (ar.ValueKind != JsonValueKind.Object) continue;
            long id = ar.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var parsedId) ? parsedId : 0;
            string name = ar.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (id <= 0 || string.IsNullOrWhiteSpace(name) || !seenIds.Add(id)) continue;

            int albumSize = ar.TryGetProperty("albumSize", out var asEl) && asEl.TryGetInt32(out var aSz) ? aSz : 0;
            int mvSize = ar.TryGetProperty("mvSize", out var mvEl) && mvEl.TryGetInt32(out var vSz) ? vSz : 0;
            int musicSize = ar.TryGetProperty("musicSize", out var msEl) && msEl.TryGetInt32(out var mSz) ? mSz : 0;
            bool isExact = name.Equals(keyword, StringComparison.OrdinalIgnoreCase);

            string pic = ar.TryGetProperty("picUrl", out var pEl) ? (pEl.GetString() ?? string.Empty) : string.Empty;
            bool hasRealPic = !string.IsNullOrWhiteSpace(pic) && !pic.Contains("5639395138885805", StringComparison.Ordinal);
            if (!hasRealPic)
            {
                string img1v1 = ar.TryGetProperty("img1v1Url", out var iEl) ? (iEl.GetString() ?? string.Empty) : string.Empty;
                hasRealPic = !string.IsNullOrWhiteSpace(img1v1) && !img1v1.Contains("5639395138885805", StringComparison.Ordinal);
                pic = hasRealPic ? img1v1 : string.Empty;
            }
            if (pic.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                pic = "https://" + pic[7..];

            candidates.Add((new ArtistSuggestion
            {
                Id = id,
                Source = MusicSource.Netease,
                Name = name,
                AvatarUrl = pic
            }, isExact, albumSize, mvSize, musicSize, hasRealPic));
        }

        // 同名去重：同名艺人只保留主号（按 mvSize 与 musicSize 综合分最高），剔除同名小号/空号
        var bestByName = new Dictionary<string, (ArtistSuggestion Item, bool IsExact, int AlbumSize, int MvSize, int MusicSize, bool HasRealPic)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var c in candidates)
        {
            long score = (long)c.MvSize * 100 + c.MusicSize + (long)c.AlbumSize * 5;
            if (bestByName.TryGetValue(c.Item.Name, out var prev))
            {
                long prevScore = (long)prev.MvSize * 100 + prev.MusicSize + (long)prev.AlbumSize * 5;
                if (score > prevScore) bestByName[c.Item.Name] = c;
            }
            else
            {
                bestByName[c.Item.Name] = c;
                order.Add(c.Item.Name);
            }
        }

        foreach (var keyName in order)
        {
            var c = bestByName[keyName];
            if (c.IsExact)
            {
                // 精确命中歌手名：有 MV 或有正式专辑+作品即可保留（兼容极少数刚出道无 MV 的独立音乐人）
                if (c.MvSize <= 0 && (c.AlbumSize <= 0 || c.MusicSize < 3)) continue;
            }
            else
            {
                // 网易云大量普通用户/搬运号/播客号会靠刷单曲专辑获得高 albumSize，但 mvSize 恒为 0；
                // 真正的发行艺人（含独立音乐人）几乎全部具备 mvSize >= 1 与真实艺人头像。
                if (!c.HasRealPic) continue;
                if (c.MvSize <= 0) continue;
                if (c.Item.Name.Contains("翻唱", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("伴奏", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("粉丝", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("后援", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("搬运", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("小号", StringComparison.Ordinal) ||
                    c.Item.Name.Contains("播客", StringComparison.Ordinal))
                    continue;
            }

            output.Add(c.Item);
            if (output.Count >= maxCount) break;
        }
        return true;
    }

    /// <summary>搜索网易云专辑（type=10）。</summary>
    public async Task<List<AlbumItem>> SearchAlbumsAsync(string keyword, int limit = 20, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();

        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 10,
                limit,
                offset = 0,
                total = true
            }, ct);
            if (TryExtractSearchAlbums(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "10",
                limit = limit.ToString(),
                offset = "0",
                total = "true"
            }, ct);
            TryExtractSearchAlbums(doc.RootElement, list);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return list;
    }

    private static bool TryExtractSearchAlbums(JsonElement root, List<AlbumItem> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        if (!root.TryGetProperty("result", out var res) ||
            res.ValueKind != JsonValueKind.Object ||
            !res.TryGetProperty("albums", out var als) ||
            als.ValueKind != JsonValueKind.Array)
            return false;

        var seen = new HashSet<long>();
        foreach (var al in als.EnumerateArray())
        {
            if (al.ValueKind != JsonValueKind.Object) continue;
            long id = al.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var parsedId) ? parsedId : 0;
            string name = al.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (id <= 0 || string.IsNullOrWhiteSpace(name) || !seen.Add(id)) continue;

            string cover = al.TryGetProperty("picUrl", out var cEl) ? (cEl.GetString() ?? string.Empty) : string.Empty;
            if (cover.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                cover = "https://" + cover[7..];

            string artistName = string.Empty;
            if (al.TryGetProperty("artist", out var arEl) && arEl.ValueKind == JsonValueKind.Object &&
                arEl.TryGetProperty("name", out var anEl))
                artistName = (anEl.GetString() ?? string.Empty).Trim();

            int size = al.TryGetProperty("size", out var szEl) && szEl.TryGetInt32(out var sz) ? sz : 0;
            long pubMs = al.TryGetProperty("publishTime", out var ptEl) && ptEl.TryGetInt64(out var pt) ? pt : 0;

            output.Add(new AlbumItem
            {
                Id = id,
                Source = MusicSource.Netease,
                Name = name,
                ArtistName = artistName,
                CoverUrl = cover,
                Size = size,
                PublishTimeMs = pubMs
            });
        }
        return true;
    }

    private static bool TryExtractSearchSongs(JsonElement root, List<TrackItem> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("result", out var res) &&
            res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("songs", out var songs) &&
            songs.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in songs.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Object)
                    output.Add(ParseTrack(s, idx++));
            }
            return true;
        }
        return false;
    }

    #endregion

    #region Song URL & Lyrics

    public enum SongUrlFailureReason
    {
        None = 0,
        VipRequired,
        CopyrightOrUnavailable,
        RateLimitedOrRisk,
        NetworkOrPolicyError
    }

    public readonly record struct SongUrlResolution(string? Url, string? Level, long Size,
        SongUrlFailureReason FailureReason = SongUrlFailureReason.None,
        double? ReplayGainDb = null, double? ReplayPeak = null)
    {
        public int? PreviewSeconds { get; init; }
    }

    public async Task<(string? Url, string? Level, long Size)> GetSongUrlAsync(long songId, AudioQuality quality, CancellationToken ct = default)
    {
        var r = await GetSongUrlCoreAsync(songId, quality, forceRefresh: false, ct);
        return (r.Url, r.Level, r.Size);
    }

    /// <summary>Resolve a new signed URL after a stream fails. Invalidates every quality for this song,
    /// including resolutions already in flight, without changing the account/session revision.</summary>
    public async Task<(string? Url, string? Level, long Size)> RefreshSongUrlAsync(long songId, AudioQuality quality, CancellationToken ct = default)
    {
        var r = await GetSongUrlCoreAsync(songId, quality, forceRefresh: true, ct);
        return (r.Url, r.Level, r.Size);
    }

    public Task<SongUrlResolution> GetSongUrlDetailedAsync(long songId, AudioQuality quality, CancellationToken ct = default) =>
        GetSongUrlCoreAsync(songId, quality, forceRefresh: false, ct);

    public Task<SongUrlResolution> RefreshSongUrlDetailedAsync(long songId, AudioQuality quality, CancellationToken ct = default) =>
        GetSongUrlCoreAsync(songId, quality, forceRefresh: true, ct);

    /// <summary>Invalidate this song's cached URLs and prevent older in-flight requests from repopulating them.</summary>
    public void InvalidateSongUrl(long songId)
    {
        if (songId <= 0) return;
        lock (_urlCacheLock) InvalidateSongUrlUnderLock(songId);
    }

    private void InvalidateSongUrlUnderLock(long songId)
    {
        _urlCacheVersions[songId] = _urlCacheVersions.GetValueOrDefault(songId) + 1;
        foreach (var key in _urlCache.Keys.Where(key => key.SongId == songId).ToArray()) _urlCache.Remove(key);
    }

    private async Task<SongUrlResolution> GetSongUrlCoreAsync(long songId, AudioQuality quality,
        bool forceRefresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (songId <= 0) return new(null, null, 0, SongUrlFailureReason.CopyrightOrUnavailable);
        var cacheKey = (SongId: songId, Quality: quality);
        long revision, cacheVersion;
        lock (_sessionLock)
        {
            revision = _sessionRevision;
            lock (_urlCacheLock)
            {
                if (forceRefresh) InvalidateSongUrlUnderLock(songId);
                cacheVersion = _urlCacheVersions.GetValueOrDefault(songId);
                if (_urlCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                    return new(cached.Url, cached.Level, cached.Size, ReplayGainDb: cached.ReplayGainDb, ReplayPeak: cached.ReplayPeak);
            }
        }
        SongUrlResolution result;
        try
        {
            result = await FetchSongUrlCoreAsync(songId, quality, ct);
        }
        catch (ServiceException error) when (error.Code is 405 or 429 or 460 or 461 or 462 or 480 or 481 or 8821)
        {
            DiagnosticLogger.Warn("AudioUrl", $"Song URL risk/rate-limit songId={songId} code={error.Code}");
            return new(null, null, 0, SongUrlFailureReason.RateLimitedOrRisk);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is HttpRequestException or System.Net.Sockets.SocketException or OperationCanceledException or JsonException)
        {
            var reason = error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                ? SongUrlFailureReason.RateLimitedOrRisk
                : SongUrlFailureReason.NetworkOrPolicyError;
            DiagnosticLogger.Warn("AudioUrl", $"Song URL request failed songId={songId} error={error.GetType().Name}");
            return new(null, null, 0, reason);
        }
        if (result.Url != null)
        {
            var candidateUri = new Uri(result.Url);
            try { await _audioPolicy.ValidateForRequestAsync(candidateUri, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                DiagnosticLogger.Warn("AudioUrl",
                    $"Song URL validation failed songId={songId} host={candidateUri.IdnHost} error={error.GetType().Name}");
                return new(null, null, 0, SongUrlFailureReason.NetworkOrPolicyError);
            }
        }
        ct.ThrowIfCancellationRequested();
        lock (_sessionLock)
        {
            // A login/logout while resolving invalidates even an otherwise valid signed URL.
            if (revision != _sessionRevision)
            {
                if (_lastPlaybackResetRevision > revision)
                    throw new OperationCanceledException("NetEase playback URL request was superseded by session reset.", ct);
                return new(null, null, 0, SongUrlFailureReason.NetworkOrPolicyError);
            }
            lock (_urlCacheLock)
            {
                // A reconnect can supersede a request without changing the session. Do not return
                // or cache its old signed URL, even when it finishes after the fresh request.
                if (cacheVersion != _urlCacheVersions.GetValueOrDefault(songId))
                    return new(null, null, 0, SongUrlFailureReason.NetworkOrPolicyError);
                if (!string.IsNullOrEmpty(result.Url))
                {
                    if (_urlCache.Count > 30) _urlCache.Clear();
                    _urlCache[cacheKey] = (result.Url, result.Level, result.Size, result.ReplayGainDb, result.ReplayPeak, DateTime.UtcNow.AddMinutes(12));
                }
            }
        }
        return result;
    }

    private async Task<SongUrlResolution> FetchSongUrlCoreAsync(long songId, AudioQuality quality, CancellationToken ct = default)
    {
        var level = quality.ToApiLevel();
        var requestedBitrate = quality switch
        {
            AudioQuality.Standard => 128000,
            AudioQuality.Higher => 192000,
            AudioQuality.ExHigh => 320000,
            _ => 999000
        };
        var encodeType = requestedBitrate >= 999000 ? "flac" : "mp3";
        var sawNetworkError = false;
        var sawPolicyRejected = false;

        // Keep all seven v1 levels intact; only the classic endpoint uses bitrate classes.
        foreach (var useEapi in new[] { true, false })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var payload = new { ids = $"[{songId}]", level, encodeType };
                using var document = useEapi
                    ? await PostEApiAsync("/api/song/enhance/player/url/v1", payload, ct)
                    : await PostWeApiAsync("/weapi/song/enhance/player/url/v1", payload, ct);
                var result = ExtractSongUrl(document.RootElement, songId, out var previewSeconds, out var policyRejected);
                // A preview means this song is locked; changing tiers cannot unlock it.
                if (previewSeconds.HasValue)
                {
                    DiagnosticLogger.Warn("AudioUrl", $"Song locked/preview-only songId={songId} loggedIn={CurrentUser.IsLoggedIn}");
                    return new(null, null, 0, SongUrlFailureReason.VipRequired)
                    { PreviewSeconds = previewSeconds > 0 ? previewSeconds : null };
                }
                if (!string.IsNullOrEmpty(result.Url)) return new(result.Url, result.Level, result.Size, ReplayGainDb: result.ReplayGainDb, ReplayPeak: result.ReplayPeak);
                if (policyRejected) sawPolicyRejected = true;
            }
            catch (Exception error) when (CanTryAnotherSongEndpoint(error, ct))
            {
                if (error is not (ServiceException { Code: 404 } or HttpRequestException { StatusCode: HttpStatusCode.NotFound }))
                    sawNetworkError = true;
            }
        }

        foreach (var bitrate in new[] { 999000, 320000, 192000, 128000 })
        {
            if (bitrate > requestedBitrate) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = await PostWeApiAsync("/weapi/song/enhance/player/url", new
                {
                    ids = $"[{songId}]", br = bitrate
                }, ct);
                var result = ExtractSongUrl(document.RootElement, songId, out var previewSeconds, out var policyRejected);
                if (previewSeconds.HasValue)
                {
                    DiagnosticLogger.Warn("AudioUrl", $"Song locked/preview-only songId={songId} loggedIn={CurrentUser.IsLoggedIn}");
                    return new(null, null, 0, SongUrlFailureReason.VipRequired)
                    { PreviewSeconds = previewSeconds > 0 ? previewSeconds : null };
                }
                if (!string.IsNullOrEmpty(result.Url)) return new(result.Url, result.Level, result.Size, ReplayGainDb: result.ReplayGainDb, ReplayPeak: result.ReplayPeak);
                if (policyRejected) sawPolicyRejected = true;
            }
            catch (Exception error) when (CanTryAnotherSongEndpoint(error, ct))
            {
                if (error is not (ServiceException { Code: 404 } or HttpRequestException { StatusCode: HttpStatusCode.NotFound }))
                    sawNetworkError = true;
            }
        }

        // 先收到空地址、随后服务异常时，不误报版权下架。
        var failure = sawPolicyRejected || sawNetworkError
            ? SongUrlFailureReason.NetworkOrPolicyError
            : SongUrlFailureReason.CopyrightOrUnavailable;
        DiagnosticLogger.Warn("AudioUrl", $"Song URL unavailable songId={songId} reason={failure}");
        return new(null, null, 0, failure);
    }

    private static bool CanTryAnotherSongEndpoint(Exception error, CancellationToken ct) => !ct.IsCancellationRequested && error switch
    {
        ServiceException service => service.Code is 70 or 400 or 404 or 500 or 501 or 502 or 503 or 504,
        HttpRequestException http => http.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        _ => false
    };

    public async Task<string?> DownloadAudioToTempFileAsync(string url, long songId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out var uri)) return null;
        string? filePath = null;
        var completed = false;
        try
        {
            var tempDir = StreamTempStore.Prepare(AppSettingsService.ActiveAudioTempCacheDir, MusicSource.Netease);
            var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension is not (".flac" or ".m4a")) extension = ".mp3";
            var target = Path.Combine(tempDir, $"stream_{songId}_{Guid.NewGuid():N}{extension}");
            using var response = await _audioPolicy.GetAsync(_audioHttp, uri, ct);
            await using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                filePath = target;
                await response.Content.CopyToAsync(file, ct);
            }
            ct.ThrowIfCancellationRequested();
            completed = true;
            return filePath;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            DiagnosticLogger.Warn("AudioUrl",
                $"Audio download failed songId={songId} host={uri.IdnHost} error={error.GetType().Name}");
            return null;
        }
        finally
        {
            if (!completed && filePath != null)
            {
                try { File.Delete(filePath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static (string? Url, string? Level, long Size, double? ReplayGainDb, double? ReplayPeak) ExtractSongUrl(JsonElement root, long songId,
        out int? previewSeconds, out bool policyRejected)
    {
        previewSeconds = null;
        policyRejected = false;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var returnedId) && returnedId != songId)
                    continue;
                int itemCode = ReadInt(item, "code");
                if (itemCode != 0 && itemCode != 200)
                {
                    if (itemCode is 405 or 429 or 460 or 461 or 462 or 480 or 481 or 8821 or 500 or 501 or 502 or 503 or 504)
                        throw new ServiceException(itemCode);
                    continue;
                }
                if (item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null)
                {
                    previewSeconds = 0;
                    if (trial.ValueKind == JsonValueKind.Object &&
                        trial.TryGetProperty("start", out var from) && from.ValueKind == JsonValueKind.Number &&
                        trial.TryGetProperty("end", out var to) && to.ValueKind == JsonValueKind.Number &&
                        from.TryGetInt32(out int start) && to.TryGetInt32(out int end) && start >= 0 && end > start)
                        previewSeconds = end - start;
                    return (null, null, 0, null, null);
                }
                var bitrate = ReadInt(item, "br");
                var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var level = item.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                var size = item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                double? gainDb = null;
                double? peak = null;
                if (item.TryGetProperty("peak", out var pkEl) && pkEl.ValueKind == JsonValueKind.Number && pkEl.TryGetDouble(out var pkVal) &&
                    double.IsFinite(pkVal) && pkVal > 0.01 && pkVal <= 4.0)
                {
                    peak = pkVal;
                }
                if (item.TryGetProperty("gain", out var gnEl) && gnEl.ValueKind == JsonValueKind.Number && gnEl.TryGetDouble(out var gnVal) &&
                    double.IsFinite(gnVal) && gnVal is >= -24.0 and <= 18.0 && (Math.Abs(gnVal) > 1e-6 || peak.HasValue))
                {
                    gainDb = gnVal;
                }
                if (string.IsNullOrWhiteSpace(level) && bitrate > 0)
                    level = bitrate >= 900000 ? "lossless" : bitrate >= 256000 ? "exhigh" : bitrate >= 160000 ? "higher" : "standard";
                if (!string.IsNullOrWhiteSpace(url))
                {
                    if (NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out var uri))
                        return (uri.AbsoluteUri, level, size, gainDb, peak);
                    policyRejected = true;
                }
            }
        }
        return (null, null, 0, null, null);
    }

    /// <summary>
    /// 上报开播事件（action=startplay），走独立的 os=osx clientlog EAPI 通道，避免影响主会话 os=pc。
    /// </summary>
    public async Task<bool> ReportStartPlayAsync(long songId, long sourceId, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || songId <= 0)
            return false;

        string effectiveSourceId = sourceId > 0 ? sourceId.ToString() : songId.ToString();
        try
        {
            var logs = new[]
            {
                new
                {
                    action = "startplay",
                    json = new
                    {
                        id = songId,
                        type = "song",
                        source = sourceId > 0 ? "list" : "song",
                        sourceId = effectiveSourceId,
                        mainsite = "1",
                        mainsiteWeb = "1",
                        content = sourceId > 0 ? $"id={sourceId}" : ""
                    }
                }
            };
            var logsJson = JsonSerializer.Serialize(logs);
            using var doc = await PostClientLogEApiAsync("/api/feedback/weblog", new { logs = logsJson }, ct);
            int code = ReadInt(doc.RootElement, "code");
            bool ok = code == 200;
            DiagnosticLogger.Info("Scrobble", $"startplay songId={songId} sourceId={effectiveSourceId} ok={ok} code={code}");
            return ok;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            DiagnosticLogger.Warn("Scrobble", $"startplay failed songId={songId} error={error.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// 上报真实收听时长与播放结束事件：走独立的 os=osx clientlog EAPI 通道，失败回退一次 interfacepc 同格式 EAPI。
    /// </summary>
    public async Task<bool> ScrobbleTrackAsync(long songId, long sourceId, int playedSeconds, string endReason = "playend", int durationSeconds = 0, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || songId <= 0 || playedSeconds < 10)
            return false;

        int clampedSeconds = durationSeconds > 0
            ? Math.Clamp(playedSeconds, 10, durationSeconds)
            : playedSeconds;
        string effectiveSourceId = sourceId > 0 ? sourceId.ToString() : songId.ToString();
        string resolvedEnd = string.IsNullOrWhiteSpace(endReason) ? "playend" : endReason;

        var logs = new[]
        {
            new
            {
                action = "play",
                json = new
                {
                    type = "song",
                    wifi = 0,
                    download = 0,
                    id = songId,
                    time = clampedSeconds,
                    end = resolvedEnd,
                    source = sourceId > 0 ? "list" : "song",
                    sourceId = effectiveSourceId,
                    mainsite = "1",
                    mainsiteWeb = "1",
                    content = sourceId > 0 ? $"id={sourceId}" : ""
                }
            }
        };
        var logsJson = JsonSerializer.Serialize(logs);

        // 1. 首选独立 os=osx clientlog EAPI 通道：https://clientlog.music.163.com/eapi/feedback/weblog
        try
        {
            using var doc = await PostClientLogEApiAsync("/api/feedback/weblog", new { logs = logsJson }, ct);
            int code = ReadInt(doc.RootElement, "code");
            if (code == 200)
            {
                DiagnosticLogger.Info("Scrobble", $"play songId={songId} time={clampedSeconds}s end={resolvedEnd} via=clientlog ok=true");
                return true;
            }
            DiagnosticLogger.Warn("Scrobble", $"play clientlog non-200 songId={songId} code={code}; retrying interfacepc");
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            DiagnosticLogger.Warn("Scrobble", $"play clientlog failed songId={songId} error={error.GetType().Name}; retrying interfacepc");
        }

        // 2. 回退一次 interfacepc 同格式 os=osx EAPI（不再降级到已被静默丢弃的 weapi）
        try
        {
            using var doc = await PostClientLogEApiAsync("/api/feedback/weblog", new { logs = logsJson }, ct, baseUrlOverride: EapiBaseUrl);
            int code = ReadInt(doc.RootElement, "code");
            bool ok = code == 200;
            DiagnosticLogger.Info("Scrobble", $"play songId={songId} time={clampedSeconds}s end={resolvedEnd} via=interfacepc ok={ok} code={code}");
            return ok;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            DiagnosticLogger.Warn("Scrobble", $"play interfacepc fallback failed songId={songId} error={error.GetType().Name}");
            return false;
        }
    }

    /// <summary>只读查询网易云官方「最近播放」曲目 ID 列表，供验收核对听歌记录是否真实落账。</summary>
    public async Task<List<long>> GetRecentPlayedSongIdsAsync(int limit = 10, CancellationToken ct = default)
    {
        var ids = new List<long>();
        if (!CurrentUser.IsLoggedIn) return ids;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/play-record/song/list", new { limit = Math.Clamp(limit, 1, 100) }, ct);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    long id = ReadLong(item, "resourceId");
                    if (id <= 0 && item.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
                        id = ReadLong(inner, "id");
                    if (id > 0) ids.Add(id);
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return ids;
    }

    public async Task<List<LyricLine>> GetLyricsAsync(long songId, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/lyric/v1", new
            {
                id = songId,
                lv = -1,
                kv = -1,
                tv = -1,
                rv = -1,
                yv = -1,
                ytv = -1,
                yrv = -1,
                cp = false
            }, ct);

            string? Read(string key) =>
                doc.RootElement.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("lyric", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() : null;

            return LrcParser.ParseNetease(Read("lrc"), Read("tlyric"), Read("romalrc"),
                Read("yrc"), Read("ytlrc"), Read("yromalrc"));
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return [];
        }
    }

    #endregion

    private static TrackItem ParseTrack(JsonElement el, int index)
    {
        var artists = new List<string>();
        var artistRefs = new List<ArtistRef>();
        long primaryArtistId = 0;
        string primaryArtistName = string.Empty;

        JsonElement arSource = default;
        bool hasAr = (el.TryGetProperty("ar", out arSource) && arSource.ValueKind == JsonValueKind.Array)
                     || (el.TryGetProperty("artists", out arSource) && arSource.ValueKind == JsonValueKind.Array);

        if (hasAr)
        {
            foreach (var a in arSource.EnumerateArray())
            {
                if (a.TryGetProperty("name", out var an) && an.GetString() is string s && !string.IsNullOrEmpty(s))
                {
                    long aid = a.TryGetProperty("id", out var artistIdEl) && artistIdEl.ValueKind == JsonValueKind.Number ? artistIdEl.GetInt64() : 0;
                    artists.Add(s);
                    artistRefs.Add(new ArtistRef { Id = aid, Name = s });
                    if (primaryArtistId == 0 && aid > 0)
                    {
                        primaryArtistId = aid;
                        primaryArtistName = s;
                    }
                }
            }
            for (int i = 0; i < artistRefs.Count - 1; i++)
                artistRefs[i].HasTrailingSeparator = true;
        }

        long albumId = 0;
        string albumName = "";
        string coverUrl = "";
        if (el.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
        {
            albumId = al.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number ? aidEl.GetInt64() : 0;
            albumName = al.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }
        else if (el.TryGetProperty("album", out var al2) && al2.ValueKind == JsonValueKind.Object)
        {
            albumId = al2.TryGetProperty("id", out var aidEl2) && aidEl2.ValueKind == JsonValueKind.Number ? aidEl2.GetInt64() : 0;
            albumName = al2.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al2.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }

        long dt = 0;
        if (el.TryGetProperty("dt", out var dtEl) && dtEl.ValueKind == JsonValueKind.Number)
            dt = dtEl.GetInt64();
        else if (el.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number)
            dt = durEl.GetInt64();

        long id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;
        string name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
        string joinedArtists = string.Join(" / ", artists);
        string resolvedPrimaryArtist = string.IsNullOrEmpty(primaryArtistName) ? artists.FirstOrDefault() ?? "" : primaryArtistName;
        long cloudSongId = 0;

        // Parse NetEase privateCloud (`pc`) metadata embedded in liked/user playlist tracks.
        if (el.TryGetProperty("pc", out var pc) && pc.ValueKind == JsonValueKind.Object)
        {
            cloudSongId = id;
            var pcSn = ReadStringFlexible(pc, "sn").Trim();
            var pcAr = ReadStringFlexible(pc, "ar").Trim();
            var pcAlb = ReadStringFlexible(pc, "alb").Trim();

            bool appliedPcName = false;
            if (!string.IsNullOrEmpty(pcSn))
            {
                name = pcSn;
                appliedPcName = true;
            }
            if (!string.IsNullOrEmpty(pcAr) && (string.IsNullOrWhiteSpace(joinedArtists) || appliedPcName))
            {
                joinedArtists = pcAr;
                resolvedPrimaryArtist = pcAr;
                primaryArtistId = 0;
                artistRefs = [new ArtistRef { Id = 0, Name = pcAr, HasTrailingSeparator = false }];
            }
            if (!string.IsNullOrEmpty(pcAlb) && (string.IsNullOrWhiteSpace(albumName) || appliedPcName))
            {
                albumName = pcAlb;
            }
        }

        return new TrackItem
        {
            Id = id,
            CloudSongId = cloudSongId,
            Name = name,
            Artists = joinedArtists,
            PrimaryArtistId = primaryArtistId,
            PrimaryArtistName = resolvedPrimaryArtist,
            ArtistList = artistRefs,
            AlbumId = albumId,
            Album = albumName,
            CoverUrl = coverUrl,
            DurationMs = dt,
            Fee = el.TryGetProperty("fee", out var feeEl) && feeEl.ValueKind == JsonValueKind.Number ? feeEl.GetInt32() : 0,
            Index = index
        };
    }

    private readonly Dictionary<long, (long StartMs, long EndMs)?> _chorusCache = new();

    /// <summary>获取网易云官方歌曲副歌（高潮）起止时间戳（毫秒）。</summary>
    public async Task<(long StartMs, long EndMs)?> GetSongChorusAsync(long songId, CancellationToken ct = default)
    {
        if (songId <= 0) return null;
        lock (_chorusCache)
        {
            if (_chorusCache.TryGetValue(songId, out var cached))
                return cached;
        }

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["ids"] = $"[{songId}]"
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://music.163.com/api/song/chorus")
            {
                Content = content
            };
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement arr = default;
            if (root.TryGetProperty("chorus", out var c1) && c1.ValueKind == JsonValueKind.Array && c1.GetArrayLength() > 0)
                arr = c1;
            else if (root.TryGetProperty("data", out var c2) && c2.ValueKind == JsonValueKind.Array && c2.GetArrayLength() > 0)
                arr = c2;

            (long StartMs, long EndMs)? result = null;
            if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                var first = arr[0];
                long start = first.TryGetProperty("startTime", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt64() : 0;
                long end = first.TryGetProperty("endTime", out var et) && et.ValueKind == JsonValueKind.Number ? et.GetInt64() : 0;
                if (start > 0)
                    result = (start, end);
            }

            lock (_chorusCache)
            {
                if (_chorusCache.Count >= 64)
                    _chorusCache.Clear();
                _chorusCache[songId] = result;
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    public static string EnsureHttps(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url[7..]
            : url;
    }

    public void Dispose()
    {
        _http.Dispose();
        _audioHttp.Dispose();
    }
}
