using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class App : Application
{
    public const string ShowInstanceMessageName = "PureTune_v140_ShowExistingInstance";
    private const string SingleInstanceMutexName = @"Local\PureTune_v140_WebUI_Mutex";
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CloudLitePlayer");

    private static readonly string CrashLogPath = Path.Combine(AppDataDir, "crash.log");
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        InstallGlobalExceptionHandlers();

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            uint showMsg = RegisterWindowMessageW(ShowInstanceMessageName);
            if (showMsg != 0)
                PostMessageW(HWND_BROADCAST, showMsg, IntPtr.Zero, IntPtr.Zero);
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        DiagnosticLogger.Info("App", $"PureTune v1.4.1 (WebView2 GPU Engine) Startup | OS={Environment.OSVersion} | .NET={Environment.Version}");
        try { SetCurrentProcessExplicitAppUserModelID(SmtcService.AppUserModelId); } catch { }
        try { SmtcService.EnsurePlayerShortcut(); } catch { }

        base.OnStartup(e);

        bool startSilent = e.Args.Any(a =>
            a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var main = new MainWindow(startSilent);
        MainWindow = main;
        main.Show();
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

    private void InstallGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            DiagnosticLogger.Error("Crash", "DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            if (File.Exists(CrashLogPath) && new FileInfo(CrashLogPath).Length > 512 * 1024)
                File.Delete(CrashLogPath);

            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [v1.4.1] {source}{Environment.NewLine}" +
                       $"{ex?.ToString() ?? "(no exception object)"}{Environment.NewLine}" +
                       new string('-', 60) + Environment.NewLine;
            File.AppendAllText(CrashLogPath, text);
        }
        catch { }
    }
}
