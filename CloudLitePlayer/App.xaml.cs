using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class App : Application
{
    public const string ShowInstanceMessageName = "PureTune_ShowExistingInstance_v1";
    private const string SingleInstanceMutexName = @"Local\PureTune_SingleInstance_Mutex_v1";
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private static readonly string AppDataDir = AppPaths.DataDirectory;

    private static readonly string CrashLogPath = Path.Combine(AppDataDir, "crash.log");

    private Mutex? _singleInstanceMutex;
    private DateTime _lastNotifyUtc = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        InstallGlobalExceptionHandlers();

        var exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        bool isInstallerMode =
            e.Args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)) ||
            exeName.Contains("安装包", StringComparison.OrdinalIgnoreCase) ||
            exeName.Contains("Setup", StringComparison.OrdinalIgnoreCase);

        if (!isInstallerMode)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                // 已有实例运行（哪怕已隐藏到托盘）：直接广播唤醒旧窗口并静默退出当前重复进程
                uint showMsg = RegisterWindowMessageW(ShowInstanceMessageName);
                if (showMsg != 0)
                    PostMessageW(HWND_BROADCAST, showMsg, IntPtr.Zero, IntPtr.Zero);
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }
        }

        DiagnosticLogger.Info("App", $"Startup | OS={Environment.OSVersion} | .NET={Environment.Version}");

        if (!isInstallerMode)
        {
            // 显式绑定进程 AUMID 并同步开始菜单快捷方式，确保 Win11 控制中心与锁屏媒体卡片稳定显示 PureTune 名称与应用图标
            try { SetCurrentProcessExplicitAppUserModelID(InstallerWindow.AppUserModelId); } catch { }
            InstallerWindow.EnsurePlayerShortcut();
        }

        var settings = AppSettingsService.Load();
        int monitorHz = AppSettingsService.GetMonitorRefreshRate();
        int fps = settings.TargetFps switch
        {
            30 => 30,
            60 => 60,
            120 => 120,
            _ => monitorHz   // 0（垂直同步）或旧档位自动对齐显示器真实物理刷新率
        };
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = fps });

        base.OnStartup(e);

        bool startSilent = !isInstallerMode &&
            e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        Window startWindow = isInstallerMode ? new InstallerWindow() : new MainWindow(startSilent);
        MainWindow = startWindow;
        startWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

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
