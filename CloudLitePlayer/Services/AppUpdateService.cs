using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CloudLitePlayer.Services;

public sealed record ReleaseUpdateInfo(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? DownloadUrl,
    string? AssetFileName,
    long AssetSizeBytes);

public sealed record UpdateDownloadProgress(
    long DownloadedBytes,
    long TotalBytes,
    double SpeedBytesPerSec,
    string SourceLabel);

/// <summary>
/// 检查 GitHub 仓库（suma-bot/PureTune）最新 Release，支持一键下载并自动替换重启。
/// </summary>
public static class AppUpdateService
{
    public const string RepoOwner = "suma-bot";
    public const string RepoName = "PureTune";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Http = CreateClient(useProxy: true);
    private static readonly HttpClient DirectHttp = CreateClient(useProxy: false);

    private static HttpClient CreateClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PureTune", AppSettings.CurrentAppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<ReleaseUpdateInfo> CheckLatestReleaseAsync(CancellationToken ct = default)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await Http.GetAsync(LatestReleaseApi, ct);
            resp.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // 若系统代理不可用或异常断连，自动回退直连再试一次
            resp = await DirectHttp.GetAsync(LatestReleaseApi, ct);
            resp.EnsureSuccessStatusCode();
        }
        using var _ = resp;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty).Trim() : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases") : $"https://github.com/{RepoOwner}/{RepoName}/releases";
        string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty).Trim() : string.Empty;

        string latestVerStr = tagName.TrimStart('v', 'V');
        bool hasUpdate = IsNewerVersion(latestVerStr, AppSettings.CurrentAppVersion);

        string? downloadUrl = null;
        string? assetName = null;
        long assetSize = 0;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            // 优先匹配可直接覆盖运行的 .exe 单文件包，其次 .zip
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                long sz = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var parsedSz) ? parsedSz : 0;

                if (string.IsNullOrWhiteSpace(dl)) continue;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = dl;
                    assetName = name;
                    assetSize = sz;
                    break;
                }
                if (downloadUrl == null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = dl;
                    assetName = name;
                    assetSize = sz;
                }
            }
        }

        return new ReleaseUpdateInfo(
            hasUpdate,
            AppSettings.CurrentAppVersion,
            string.IsNullOrEmpty(latestVerStr) ? tagName : latestVerStr,
            body,
            htmlUrl,
            downloadUrl,
            assetName,
            assetSize);
    }

    public static bool IsNewerVersion(string remoteVersion, string localVersion)
    {
        if (Version.TryParse(NormalizeVersion(remoteVersion), out var remote) &&
            Version.TryParse(NormalizeVersion(localVersion), out var local))
        {
            return remote > local;
        }
        return !string.IsNullOrWhiteSpace(remoteVersion) &&
               !string.Equals(remoteVersion.Trim(), localVersion.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dash = cleaned.IndexOfAny(['-', '+']);
        if (dash > 0) cleaned = cleaned[..dash];
        return cleaned;
    }

    private static (string Label, string Url)[] BuildDownloadCandidates(string githubUrl)
    {
        if (!githubUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            return [("官方直连", githubUrl)];

        // 优先走实测可用的高速国内反代加速节点（连接超时 8 秒自动切换下一节点），全部失败后回退 GitHub 官方直连
        return
        [
            ("国内加速镜像 1 (hk.gh-proxy.com)", $"https://hk.gh-proxy.com/{githubUrl}"),
            ("国内加速镜像 2 (gh-proxy.org)", $"https://gh-proxy.org/{githubUrl}"),
            ("国内加速镜像 3 (gh-proxy.com)", $"https://gh-proxy.com/{githubUrl}"),
            ("GitHub 官方直连", githubUrl)
        ];
    }

    public static async Task<string> DownloadAssetAsync(
        string downloadUrl,
        string fileName,
        IProgress<UpdateDownloadProgress>? progress,
        long expectedSizeBytes = 0,
        CancellationToken ct = default)
    {
        string updateDir = Path.Combine(Path.GetTempPath(), "PureTune_Update");
        Directory.CreateDirectory(updateDir);
        string safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "PureTune_update.exe";
        string destPath = Path.Combine(updateDir, safeName);
        string tmpPath = destPath + ".downloading";

        var candidates = BuildDownloadCandidates(downloadUrl);
        Exception? lastError = null;

        foreach (var (label, candidateUrl) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                progress?.Report(new UpdateDownloadProgress(0, expectedSizeBytes > 0 ? expectedSizeBytes : -1, 0, $"正在连接 {label}..."));

                // 优先直连国内加速镜像（避免失效系统代理阻断）；若当前是 GitHub 直连或直连失败则走系统代理
                bool preferDirect = !string.Equals(candidateUrl, downloadUrl, StringComparison.OrdinalIgnoreCase);
                using var dlHandler = new SocketsHttpHandler
                {
                    UseProxy = !preferDirect,
                    ConnectTimeout = TimeSpan.FromSeconds(8)
                };
                using var dlClient = new HttpClient(dlHandler) { Timeout = Timeout.InfiniteTimeSpan };
                dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PureTune", AppSettings.CurrentAppVersion));

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var resp = await dlClient.GetAsync(candidateUrl, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? (expectedSizeBytes > 0 ? expectedSizeBytes : -1);
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = File.Create(tmpPath))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    long lastReportTicks = Environment.TickCount64;
                    long lastReportBytes = 0;
                    double smoothedSpeed = 0;

                    while (true)
                    {
                        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        chunkCts.CancelAfter(TimeSpan.FromSeconds(15));
                        int read = await src.ReadAsync(buffer, chunkCts.Token);
                        if (read <= 0)
                            break;

                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        downloaded += read;

                        long now = Environment.TickCount64;
                        long elapsedMs = now - lastReportTicks;
                        if (elapsedMs >= 120)
                        {
                            double instSpeed = (downloaded - lastReportBytes) * 1000.0 / Math.Max(1, elapsedMs);
                            smoothedSpeed = smoothedSpeed <= 0 ? instSpeed : (smoothedSpeed * 0.65 + instSpeed * 0.35);
                            lastReportTicks = now;
                            lastReportBytes = downloaded;
                            progress?.Report(new UpdateDownloadProgress(downloaded, totalBytes, smoothedSpeed, label));
                        }
                    }
                    progress?.Report(new UpdateDownloadProgress(downloaded, totalBytes > 0 ? totalBytes : downloaded, smoothedSpeed, label));
                }

                // 完整性校验：防止镜像站返回错误 HTML 页或截断文件
                var fi = new FileInfo(tmpPath);
                if (expectedSizeBytes > 0 && Math.Abs(fi.Length - expectedSizeBytes) > 4096)
                    throw new InvalidDataException($"文件大小校验不匹配（{fi.Length} / {expectedSizeBytes}）");

                if (destPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (fi.Length < 1024 * 1024)
                        throw new InvalidDataException("下载的安装包体积异常");
                    byte[] header = new byte[2];
                    using (var fs = File.OpenRead(tmpPath))
                        _ = fs.Read(header, 0, 2);
                    if (header[0] != (byte)'M' || header[1] != (byte)'Z')
                        throw new InvalidDataException("下载文件不是有效的 Windows 可执行程序");
                }

                File.Move(tmpPath, destPath, overwrite: true);
                return destPath;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        throw lastError ?? new HttpRequestException("所有更新镜像节点均连接失败");
    }

    /// <summary>
    /// 启动独立更新批处理：等待当前进程退出 -> 覆盖原 exe -> 自动重启新版本并清理临时脚本。
    /// </summary>
    public static bool LaunchSelfReplaceAndRestart(string downloadedExePath)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe) || !File.Exists(downloadedExePath))
            return false;

        int pid = Environment.ProcessId;
        string updateDir = Path.GetDirectoryName(downloadedExePath) ?? Path.GetTempPath();
        string scriptPath = Path.Combine(updateDir, "apply_puretune_update.cmd");

        string script = $"""
            @echo off
            chcp 65001 >nul
            :waitloop
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 (
                timeout /t 1 /nobreak >nul
                goto waitloop
            )
            timeout /t 1 /nobreak >nul
            copy /Y "{downloadedExePath}" "{currentExe}" >nul
            if errorlevel 1 (
                timeout /t 2 /nobreak >nul
                copy /Y "{downloadedExePath}" "{currentExe}" >nul
            )
            start "" "{currentExe}"
            del /F /Q "{downloadedExePath}" >nul 2>&1
            del /F /Q "%~f0" >nul 2>&1
            """;

        File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(psi);
        return true;
    }
}
