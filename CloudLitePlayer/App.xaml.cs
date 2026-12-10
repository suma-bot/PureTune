using System.IO;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class App : Application
{
    private static readonly string AppDataDir = AppPaths.DataDirectory;

    private static readonly string CrashLogPath = Path.Combine(AppDataDir, "crash.log");

    private DateTime _lastNotifyUtc = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        InstallGlobalExceptionHandlers();
        DiagnosticLogger.Info("App", $"Startup | OS={Environment.OSVersion} | .NET={Environment.Version}");

        var settings = AppSettingsService.Load();
        int fps = settings.TargetFps is 60 or 120 or 144 ? settings.TargetFps : 144;
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = fps });

        base.OnStartup(e);

        // If launched as installer package (filename contains "安装包" or "Setup", or --install arg),
        // launch the one-click install / in-place upgrade wizard!
        var exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        bool isInstallerMode =
            e.Args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)) ||
            exeName.Contains("安装包", StringComparison.OrdinalIgnoreCase) ||
            exeName.Contains("Setup", StringComparison.OrdinalIgnoreCase);

        Window startWindow = isInstallerMode ? new InstallerWindow() : new MainWindow();
        MainWindow = startWindow;
        startWindow.Show();
    }

    /// <summary>
    /// 任何一处 async void 都可能把异常抛到调度器上。没有这层兜底，
    /// 一次网络抖动（TLS 失败 / 接口返回 HTML）就会让整个播放器进程消失。
    /// </summary>
    private void InstallGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            DiagnosticLogger.Error("Crash", "DispatcherUnhandledException", args.Exception);
            args.Handled = true;
            TryNotifyUser();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private void TryNotifyUser()
    {
        var now = DateTime.UtcNow;
        if (now - _lastNotifyUtc < TimeSpan.FromSeconds(10)) return;
        _lastNotifyUtc = now;

        try
        {
            if (MainWindow is MainWindow main) main.NotifyUnhandledError();
        }
        catch
        {
            // 任何情况下都不允许兜底逻辑自己再抛异常
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            if (File.Exists(CrashLogPath) && new FileInfo(CrashLogPath).Length > 512 * 1024)
                File.Delete(CrashLogPath);

            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}" +
                       $"{ex?.ToString() ?? "(no exception object)"}{Environment.NewLine}" +
                       new string('-', 60) + Environment.NewLine;
            File.AppendAllText(CrashLogPath, text);
        }
        catch
        {
            // 日志失败不能影响主流程
        }
    }
}