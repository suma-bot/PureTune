using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Bridge;
using CloudLitePlayer.Services;
using Microsoft.Web.WebView2.Core;

namespace CloudLitePlayer;

public partial class MainWindow : Window
{
    private const int WM_SETTEXT = 0x000C;
    private const int WM_NCCALCSIZE = 0x0083;
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_DONOTROUND = 1;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private readonly bool _startSilent;
    private readonly PureTuneBridge _bridge;
    private TrayIconService? _trayIcon;
    private TrayMenuWindow? _trayMenu;
    private SmtcService? _smtc;
    private GlobalHotkeyService? _hotkeys;
    private TaskbarPreviewService? _taskbarPreview;
    private DesktopLyricsWindow? _desktopLyrics;
    private bool _desktopLyricsAutoShownOnMinimize;
    private HwndSource? _hwndSource;
    private uint _showInstanceMsg;
    private bool _isReallyExiting;
    private WindowState _lastWindowState = WindowState.Normal;
    private bool _resumePending;
    private bool _dragPending;
    private bool _isFullscreen;
    private bool _transitioningFullscreen;
    private string? _surfaceOverrideHex;
    private WindowState _preFullscreenState = WindowState.Normal;
    private RECT _preFullscreenRect;
    private WINDOWPLACEMENT _preFullscreenPlacement;
    private bool _hasPreFullscreenPlacement;
    private DispatcherTimer? _suspendTimer;
    private long _lastBgTrimTick;
    private int _visibilityVersion;
    private bool InBackground => !IsVisible || WindowState == WindowState.Minimized;

    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public MainWindow(bool startSilent = false)
    {
        _startSilent = startSilent;
        InitializeComponent();

        _bridge = new PureTuneBridge(this);
        // Apply saved theme to WPF window & WebView2 DefaultBackgroundColor BEFORE first frame paints (zero dark flash on light themes)
        UpdateThemeSurface(_bridge.IsDarkTheme);

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public bool IsFullscreen => _isFullscreen;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _showInstanceMsg = App.RegisterWindowMessageW(App.ShowInstanceMessageName);

        UpdateThemeSurface(_bridge.IsDarkTheme);

        _trayIcon = new TrayIconService(hwnd, () => _bridge.IsPlaying);
        _trayIcon.RestoreRequested += RestoreFromTray;
        _trayIcon.PlayPauseRequested += () => _bridge.TogglePlayPause();
        _trayIcon.NextTrackRequested += () => _bridge.PlayNextFromHost();
        _trayIcon.ExitRequested += ExitApplication;
        _trayIcon.ContextMenuRequested += ShowTrayContextMenu;
        _trayIcon.Show($"PureTune v{AppSettings.CurrentAppVersion}");

        _smtc = new SmtcService();
        if (_smtc.Initialize(hwnd))
        {
            _smtc.PlayRequested += () => Dispatcher.BeginInvoke(() => { if (!_bridge.IsPlaying) _bridge.TogglePlayPause(); });
            _smtc.PauseRequested += () => Dispatcher.BeginInvoke(() => { if (_bridge.IsPlaying) _bridge.TogglePlayPause(); });
            _smtc.NextRequested += () => Dispatcher.BeginInvoke(() => _bridge.PlayNextFromHost());
            _smtc.PreviousRequested += () => Dispatcher.BeginInvoke(() => _bridge.PlayPrevFromHost());
        }

        _hotkeys = new GlobalHotkeyService(hwnd);
        _hotkeys.HotkeyPressed += action => Dispatcher.BeginInvoke(() => _bridge.HandleGlobalHotkey(action));

        _taskbarPreview = new TaskbarPreviewService(
            this,
            () => _bridge.PlayPrevFromHost(),
            () => _bridge.TogglePlayPause(),
            () => _bridge.PlayNextFromHost(),
            _bridge.TaskbarCoverPreview);

        _bridge.AttachNativeServices(_smtc, _trayIcon, _desktopLyrics, _hotkeys, _taskbarPreview);

        if (_startSilent)
        {
            HideToTray();
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string userDataDir = Environment.GetEnvironmentVariable("PURETUNE_DATA_DIR") is { Length: > 0 } customDir
                && Path.IsPathFullyQualified(customDir)
                ? Path.Combine(Path.GetFullPath(customDir), "WebView2")
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PureTune", "WebView2");
            Directory.CreateDirectory(userDataDir);

            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--enable-features=FluentOverlayScrollbar " +
                    "--disable-features=msSmartScreenProtection " +
                    "--force-color-profile=srgb " +
                    "--disable-background-networking " +
                    "--disable-component-update " +
                    "--disable-domain-reliability " +
                    "--disable-sync " +
                    "--disable-translate " +
                    "--disable-spell-checking " +
                    "--disable-speech-api " +
                    "--metrics-recording-only " +
                    "--no-first-run " +
                    "--js-flags=--max-old-space-size=192"
            };
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, options);
            await WebView.EnsureCoreWebView2Async(env);
            UpdateThemeSurface(_bridge.IsDarkTheme);

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = false;
#endif

            string wwwroot = ResolveWwwRoot();
            core.SetVirtualHostNameToFolderMapping(
                "app.puretune.local",
                wwwroot,
                CoreWebView2HostResourceAccessKind.Allow);

            // 拦截本地音频嵌入封面请求：https://localart.puretune.local/?path=<urlEncoded>
            core.AddWebResourceRequestedFilter("https://localart.puretune.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnLocalArtResourceRequested;

            core.WebMessageReceived += (_, args) => _bridge.HandleWebMessage(args.WebMessageAsJson);

            _bridge.AttachWebView(core);
            if (InBackground) ScheduleWebViewSuspend();

            string indexPath = Path.Combine(wwwroot, "index.html");
            if (File.Exists(indexPath))
            {
                string preset = _bridge.ThemePreset;
                string themeParam = preset == "WarmSand"
                    ? "warm"
                    : (preset is "RosePaper" or "Porcelain" ? "light" : "dark");
                core.Navigate($"https://app.puretune.local/index.html?theme={themeParam}&preset={Uri.EscapeDataString(preset)}");
            }
            else
            {
                core.NavigateToString($"<html><body style='background:#121214;color:#fff;font-family:sans-serif;padding:40px'><h2>PureTune v{AppSettings.CurrentAppVersion} 前端资源未找到</h2><p>请先运行 web/npm run build 构建 wwwroot。</p></body></html>");
            }

            // 启动完成 8 秒后做一次温和的宿主 GC + 工作集收口，释放初始化期临时分配与 JIT 峰值内存
            _ = Task.Run(async () =>
            {
                await Task.Delay(8000);
                if (_isReallyExiting) return;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                SetProcessWorkingSetSize(new IntPtr(-1), -1, -1);
            });
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("WebView2", "Failed to initialize WebView2", ex);
            MessageBox.Show($"WebView2 初始化失败：{ex.Message}", $"PureTune v{AppSettings.CurrentAppVersion}", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // The dispatcher owns the cache and coalesces concurrent requests for the same thumbnail.
    private readonly Dictionary<(string Path, int Width), Task<(byte[] Bytes, string Mime)?>> _artRequests = new();
    private readonly Dictionary<(string Path, int Width), (byte[] Bytes, string Mime)> _artCache = new();
    private readonly Queue<(string Path, int Width)> _artOrder = new();
    private readonly SemaphoreSlim _artSlots = new(2);
    private int _artBytes;

    private async Task<(byte[] Bytes, string Mime)?> DecodeArtAsync(string path, int width)
    {
        await _artSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run<(byte[] Bytes, string Mime)?>(() =>
            {
                byte[]? bytes = null;
                string mime = "image/jpeg";

                if (File.Exists(path))
                {
                    string ext = Path.GetExtension(path);
                    if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
                    {
                        bytes = File.ReadAllBytes(path);
                        mime = LocalMusicMetadataReader.DetectImageMime(bytes);
                    }
                    else
                    {
                        var cover = LocalMusicMetadataReader.TryReadCover(path);
                        if (cover is { } c)
                        {
                            bytes = c.Bytes;
                            mime = c.MimeType;
                        }
                    }
                }
                else
                {
                    // 兼容旧快照里的 embedded:<SHA256> 缓存键
                    bytes = ImageCacheService.TryReadEmbeddedCoverBytes(path);
                    if (bytes is { Length: > 0 })
                        mime = LocalMusicMetadataReader.DetectImageMime(bytes);
                }

                if (bytes is not { Length: > 0 }) return null;
                if (width <= 0) return (bytes, mime);

                try
                {
                    using var input = new MemoryStream(bytes, writable: false);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = width;
                    bmp.StreamSource = input;
                    bmp.EndInit();
                    bmp.Freeze();

                    BitmapEncoder encoder = mime == "image/png"
                        ? new PngBitmapEncoder()
                        : new JpegBitmapEncoder { QualityLevel = 90 };
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    using var output = new MemoryStream();
                    encoder.Save(output);
                    return (output.ToArray(), mime == "image/png" ? "image/png" : "image/jpeg");
                }
                catch
                {
                    // 遇到 WebP 等 WPF WIC 不一定装有解码器的格式，直接透传原图给 Chromium 原生解码
                    return (bytes, mime);
                }
            }).ConfigureAwait(false);
        }
        finally { _artSlots.Release(); }
    }

    private async void OnLocalArtResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(e.Request.Uri).Query);
            string? path = query["path"];
            if (string.IsNullOrWhiteSpace(path))
            {
                if (!_isReallyExiting)
                    e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                return;
            }
            int width = query["w"] switch { "120" => 120, "360" => 360, "800" => 800, _ => 0 };
            var key = (path, width);
            if (!_artCache.TryGetValue(key, out var item))
            {
                bool owner = !_artRequests.TryGetValue(key, out var request);
                if (owner) _artRequests[key] = request = DecodeArtAsync(path, width);
                (byte[] Bytes, string Mime)? decoded;
                try { decoded = await request!; }
                finally { if (owner) _artRequests.Remove(key); }
                if (decoded is not { Bytes.Length: > 0 } valid)
                {
                    if (!_isReallyExiting)
                        e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                    return;
                }
                item = valid;
                const int budget = 8 * 1024 * 1024;
                if (owner && width > 0 && item.Bytes.Length <= budget)
                {
                    while (_artBytes + item.Bytes.Length > budget || _artCache.Count >= 160)
                    {
                        if (_artCache.Remove(_artOrder.Dequeue(), out var expired)) _artBytes -= expired.Bytes.Length;
                    }
                    _artCache[key] = item;
                    _artOrder.Enqueue(key);
                    _artBytes += item.Bytes.Length;
                }
            }
            if (_isReallyExiting) return;
            e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                new MemoryStream(item.Bytes, writable: false), 200, "OK",
                $"Content-Type: {item.Mime}\r\nCache-Control: public, max-age=86400\r\nAccess-Control-Allow-Origin: *");
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally { try { deferral.Complete(); } catch (COMException) { } }
    }

    private static string ResolveWwwRoot()
    {
        string baseDir = AppContext.BaseDirectory;
        string direct = Path.Combine(baseDir, "wwwroot");
        if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, "index.html")))
            return direct;

        string? parent = Directory.GetParent(baseDir)?.Parent?.Parent?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            string dev = Path.Combine(parent, "wwwroot");
            if (Directory.Exists(dev) && File.Exists(Path.Combine(dev, "index.html")))
                return dev;
        }

        Directory.CreateDirectory(direct);
        return direct;
    }

    internal static void SyncThemeBrushes(bool dark, string preset)
    {
        var resources = Application.Current.Resources;
        void Set(string key, uint argb)
        {
            var color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            if (resources[key] is SolidColorBrush existing && existing.Color == color) return;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        uint accent = preset switch
        {
            "Porcelain" => 0xFF335EEA,
            "WarmSand" => 0xFFB86B35,
            _ => 0xFFFA2D48
        };
        Set("ThemeAccentBrush", accent);
        Set("ThemeAccentEdgeBrush", (accent & 0xFFFFFFu) | (dark ? 0x48000000u : 0x30000000u));
        Set("ThemeAccentSoftBrush", (accent & 0xFFFFFFu) | (dark ? 0x24000000u : 0x14000000u));
        bool graphite = preset == "Carbon";
        bool warm = preset == "WarmSand";
        Set("ThemeSettingsBgBrush", dark ? (graphite ? 0xFF26262Au : 0xFF1D1D21u)
            : warm ? 0xFFFCFAF7u : 0xFFFFFFFFu);
        Set("ThemeSettingsCardBrush", dark ? (graphite ? 0xFF2A2A2Eu : 0xFF1F1F23u)
            : warm ? 0xFFEEE9E1u : 0xFFF5F5F7u);
        Set("ThemeTextPrimary", dark ? 0xEBFFFFFFu : warm ? 0xFF1F1B16u : 0xFF1D1D1Fu);
        Set("ThemeTextSecondary", dark ? 0x8FFFFFFFu : warm ? 0x991F1B16u : 0xFF6E6E73u);
        Set("ThemeIconFill", dark ? 0xEBFFFFFFu : warm ? 0xFF1F1B16u : 0xFF1D1D1Fu);
        Set("ThemeSurfaceBrush", dark ? 0x0BFFFFFFu : warm ? 0x0B2D241Au : 0x09000000u);
        Set("ThemeHoverBrush", dark ? 0x13FFFFFFu : warm ? 0x132D241Au : 0x11000000u);
        Set("ThemeBorderBrush", dark ? (graphite ? 0x17FFFFFFu : 0x12FFFFFFu)
            : warm ? 0x162D241Au : 0x13000000u);
        Set("ThemeTrackBgBrush", dark ? 0x22FFFFFFu : 0x1C000000u);
        Set("ThemeTrackFillBrush", accent);
        Set("ThemeScrollTrackBrush", dark ? 0x0EFFFFFFu : 0x0E000000u);
        Set("ThemeScrollThumbBrush", dark ? 0x76F7F7F8u : 0x76000000u);
        Set("ThemeScrollThumbHoverBrush", dark ? 0xBCF7F7F8u : 0xB2000000u);
    }
    public void SetSurfaceOverrideHex(string? hex)
    {
        _surfaceOverrideHex = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
        ApplyBackdropColor(_bridge.IsDarkTheme);
    }

    private void ApplyBackdropColor(bool isDark)
    {
        System.Drawing.Color color;
        if (_surfaceOverrideHex is { Length: >= 7 } h && TryParseHexRgb(h, out byte r, out byte g, out byte b))
        {
            color = System.Drawing.Color.FromArgb(r, g, b);
        }
        else
        {
            var preset = _bridge.ThemePreset;
            color = preset switch
            {
                "WarmSand" => System.Drawing.Color.FromArgb(250, 248, 245),
                "Carbon" => System.Drawing.Color.FromArgb(28, 28, 30),
                "RosePaper" or "Porcelain" => System.Drawing.Color.White,
                _ => System.Drawing.Color.FromArgb(18, 18, 20)
            };
        }
        var wpfColor = Color.FromRgb(color.R, color.G, color.B);
        Background = new SolidColorBrush(wpfColor);
        HostRoot.Background = Background;
        try { WebView.DefaultBackgroundColor = color; } catch { }
    }

    private static bool TryParseHexRgb(string hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        var s = hex.StartsWith('#') ? hex[1..] : hex;
        if (s.Length != 6) return false;
        return byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out r)
            && byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out g)
            && byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    public void UpdateThemeSurface(bool isDark)
    {
        var preset = _bridge.ThemePreset;
        SyncThemeBrushes(isDark, preset);
        ApplyBackdropColor(isDark);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            ApplyDwmChrome(hwnd, isDark, rounded: !_isFullscreen);
    }

    public void BeginNativeDrag()
    {
        if (_isFullscreen || _dragPending || InBackground) return;
        _dragPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            _dragPending = false;
            var hwnd = _hwndSource?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero || _isFullscreen || InBackground ||
                GetAsyncKeyState(1) >= 0 || !GetCursorPos(out var cursor)) return;
            // 在 WebView2 消息返回后进入系统拖动循环，传入实际屏幕坐标。
            var position = (IntPtr)((cursor.x & 0xffff) | (cursor.y << 16));
            ReleaseCapture();
            SendMessageW(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, position);
        });
    }

    public void MinimizeWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_MINIMIZE);
        else WindowState = WindowState.Minimized;
    }

    public void ToggleMaximizeWindow()
    {
        if (_isFullscreen)
        {
            SetFullscreen(false);
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            ShowWindow(hwnd, WindowState == WindowState.Maximized ? SW_RESTORE : SW_SHOWMAXIMIZED);
        else
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    public void SetFullscreen(bool enable)
    {
        if (_transitioningFullscreen || _isFullscreen == enable) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        RECT target;
        var placement = _preFullscreenPlacement;
        if (enable)
        {
            var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(mon, ref mi) || !GetWindowRect(hwnd, out _preFullscreenRect)) return;
            _preFullscreenState = WindowState;
            _preFullscreenPlacement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            _hasPreFullscreenPlacement = GetWindowPlacement(hwnd, ref _preFullscreenPlacement);
            target = mi.rcMonitor;
            if (_preFullscreenState == WindowState.Maximized)
            {
                if (!_hasPreFullscreenPlacement) return;
                // WINDOWPLACEMENT 使用工作区坐标，任务栏在左侧或上方时需补偿原点。
                int dx = mi.rcWork.Left - mi.rcMonitor.Left;
                int dy = mi.rcWork.Top - mi.rcMonitor.Top;
                placement = _preFullscreenPlacement;
                placement.flags = 0;
                placement.showCmd = SW_SHOWNORMAL;
                placement.rcNormalPosition = new RECT {
                    Left = target.Left - dx, Top = target.Top - dy,
                    Right = target.Right - dx, Bottom = target.Bottom - dy
                };
            }
        }
        else
        {
            target = _preFullscreenRect;
        }

        _transitioningFullscreen = true;
        SetDwmTransitionsDisabled(hwnd, true);
        try
        {
            // 最大化时一次提交状态和位置，避免先回到普通窗口再铺满屏幕。
            _isFullscreen = enable;
            ApplyDwmChrome(hwnd, _bridge.IsDarkTheme, rounded: !enable);
            // 先直接最大化，再在最大化状态下写回普通窗口还原位置，避免系统先应用旧尺寸。
            if (!enable && _preFullscreenState == WindowState.Maximized)
                ShowWindow(hwnd, SW_SHOWMAXIMIZED);
            bool moved = _preFullscreenState == WindowState.Maximized
                ? SetWindowPlacement(hwnd, ref placement)
                : SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top,
                    target.Right - target.Left, target.Bottom - target.Top,
                    SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOOWNERZORDER);
            if (!moved && !enable && _preFullscreenState != WindowState.Maximized && _hasPreFullscreenPlacement)
            {
                moved = SetWindowPlacement(hwnd, ref placement);
            }
            if (!moved)
            {
                _isFullscreen = !enable;
                ApplyDwmChrome(hwnd, _bridge.IsDarkTheme, rounded: !_isFullscreen);
            }
        }
        finally
        {
            _transitioningFullscreen = false;
            SetDwmTransitionsDisabled(hwnd, false);
        }
        _bridge.PushWindowState(WindowState == WindowState.Maximized, _isFullscreen);
    }

    public void HideToTray()
    {
        Hide();
        ScheduleWebViewSuspend();
        _bridge.OnHiddenToTray();
    }

    public void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_RESTORE);
            else WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        ResumeVisibleWindow();
    }

    private void ResumeVisibleWindow()
    {
        if (!_resumePending || InBackground) return;
        _resumePending = false;
        if (_desktopLyricsAutoShownOnMinimize)
        {
            _desktopLyricsAutoShownOnMinimize = false;
            _desktopLyrics?.Hide();
        }
        CancelWebViewSuspend();
        _bridge.OnRestoredFromTray();
    }

    public void SetDesktopLyricsVisible(bool visible)
    {
        _desktopLyricsAutoShownOnMinimize = false;
        if (visible)
        {
            EnsureDesktopLyricsWindow();
            _desktopLyrics?.Show();
            _desktopLyrics?.EnsureTopmostNoActivate(forceReassert: true);
            _bridge.OnDesktopLyricsShown();
        }
        else
        {
            _desktopLyrics?.Hide();
        }
        if (InBackground) _bridge.OnHiddenToTray();
    }

    public DesktopLyricsWindow EnsureDesktopLyricsWindow()
    {
        if (_desktopLyrics != null) return _desktopLyrics;
        var win = new DesktopLyricsWindow();
        _bridge.ApplyDesktopLyricsSavedConfig(win);
        win.PrevRequested += () => _bridge.PlayPrevFromHost();
        win.PlayPauseRequested += () => _bridge.TogglePlayPause();
        win.NextRequested += () => _bridge.PlayNextFromHost();
        win.RestoreMainRequested += RestoreFromTray;
        win.TranslateToggleRequested += () => _bridge.ToggleDesktopLyricsTranslationFromWindow();
        win.RomajiToggleRequested += () => _bridge.ToggleDesktopLyricsRomajiFromWindow();
        win.ClickThroughRequested += () => _bridge.ToggleDesktopLyricsClickThroughFromWindow();
        win.TopmostToggleRequested += () => _bridge.ToggleDesktopLyricsTopmostFromWindow();
        win.ImmersiveFadeToggleRequested += () => _bridge.ToggleDesktopLyricsImmersiveFadeFromWindow();
        win.ConfigChanged += cfg => _bridge.SaveDesktopLyricsConfig(cfg);
        win.HideRequested += () =>
        {
            _desktopLyricsAutoShownOnMinimize = false;
            win.Hide();
            _bridge.OnDesktopLyricsHidden();
        };
        _desktopLyrics = win;
        _bridge.AttachDesktopLyrics(win);
        return win;
    }

    private void ScheduleWebViewSuspend()
    {
        _resumePending = true;
        ++_visibilityVersion;
        WebView.Visibility = Visibility.Hidden;
        if (WebView.CoreWebView2 is { } core)
        {
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; }
            catch (NotImplementedException) { }
            catch (COMException) { }
        }
        _suspendTimer ??= new DispatcherTimer();
        _suspendTimer.Stop();
        _suspendTimer.Interval = TimeSpan.FromSeconds(IsVisible ? 5 : 3);
        _suspendTimer.Tick -= OnSuspendTick;
        _suspendTimer.Tick += OnSuspendTick;
        _suspendTimer.Start();
    }

    private void CancelWebViewSuspend()
    {
        ++_visibilityVersion;
        _suspendTimer?.Stop();
        if (WebView.CoreWebView2 is { } core)
        {
            try { core.Resume(); } catch (COMException) { }
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; }
            catch (NotImplementedException) { }
            catch (COMException) { }
        }
        WebView.Visibility = Visibility.Visible;
    }

    private async void OnSuspendTick(object? sender, EventArgs e)
    {
        _suspendTimer?.Stop();
        if (!InBackground || _isReallyExiting || WebView.CoreWebView2 is not { } core) return;
        int version = _visibilityVersion;
        try
        {
            bool ok = await core.TrySuspendAsync();
            if (_isReallyExiting) return;
            if (version != _visibilityVersion || !InBackground)
            {
                if (!InBackground) CancelWebViewSuspend();
                return;
            }
            DiagnosticLogger.Info("WebView2", $"Background suspend result={ok}");
            long nowTick = Environment.TickCount64;
            if (!ok || (nowTick - _lastBgTrimTick < 60_000 && _lastBgTrimTick != 0)) return;
            _lastBgTrimTick = nowTick;

            // 只收集属于 PureTune 自身 WebView2 环境的子进程 PID，绝不触碰外部浏览器
            List<uint> webViewPids = [];
            try
            {
                foreach (var info in core.Environment.GetProcessInfos())
                {
                    if (info.ProcessId > 0) webViewPids.Add((uint)info.ProcessId);
                }
            }
            catch { }

            await Task.Run(() =>
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                foreach (uint pid in webViewPids)
                {
                    IntPtr hProc = IntPtr.Zero;
                    try
                    {
                        hProc = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                        if (hProc != IntPtr.Zero)
                            SetProcessWorkingSetSize(hProc, -1, -1);
                    }
                    catch { }
                    finally
                    {
                        if (hProc != IntPtr.Zero) CloseHandle(hProc);
                    }
                }
            });
            if (version == _visibilityVersion && InBackground && !_isReallyExiting)
                SetProcessWorkingSetSize(new IntPtr(-1), -1, -1);
        }
        catch (Exception ex) { DiagnosticLogger.Error("WebView2", "Background suspend", ex); }
    }

    private void ShowTrayContextMenu(int physX, int physY)
    {
        try
        {
            _trayMenu?.CloseSafely();
            SyncThemeBrushes(_bridge.IsDarkTheme, _bridge.ThemePreset);
            var track = _bridge.CurrentTrack;
            _trayMenu = new TrayMenuWindow(
                track?.Name,
                track?.Artists,
                _bridge.CurrentCoverImage,
                _bridge.IsPlaying,
                _bridge.IsSpatialEnabled,
                _desktopLyrics is { IsVisible: true },
                _bridge.SleepChoice,
                RestoreFromTray,
                () => _bridge.TogglePlayPause(),
                () => _bridge.PlayPrevFromHost(),
                () => _bridge.PlayNextFromHost(),
                () => _bridge.ToggleSpatialQuick(),
                () => SetDesktopLyricsVisible(!(_desktopLyrics is { IsVisible: true })),
                choice => _bridge.SetSleepChoice(choice),
                ExitApplication);
            _trayMenu.ShowAtPhysicalCursor(physX, physY);
        }
        catch { }
    }

    public void ExitApplication()
    {
        _isReallyExiting = true;
        Close();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var previous = _lastWindowState;
        _lastWindowState = WindowState;
        if (_transitioningFullscreen || previous == WindowState) return;
        if (WindowState == WindowState.Minimized)
        {
            if (_bridge.DesktopLyricsOnMinimize && _bridge.IsPlaying && _desktopLyrics is not { IsVisible: true })
            {
                EnsureDesktopLyricsWindow();
                _desktopLyrics?.Show();
                _desktopLyrics?.EnsureTopmostNoActivate(forceReassert: true);
                _desktopLyricsAutoShownOnMinimize = true;
            }
            _bridge.OnWindowMinimized();
            ScheduleWebViewSuspend();
        }
        else if (previous == WindowState.Minimized || _resumePending)
        {
            ResumeVisibleWindow();
            return; // 恢复流程已同步窗口状态。
        }
        _bridge.PushWindowState(WindowState == WindowState.Maximized, _isFullscreen);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isReallyExiting && _bridge.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        _isReallyExiting = true;
        _bridge.SaveAndDispose();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _suspendTimer?.Stop();
        try { _trayMenu?.CloseSafely(); } catch { }
        try { _desktopLyrics?.Close(); } catch { }
        try { _taskbarPreview?.Dispose(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        try { _smtc?.Dispose(); } catch { }
        try { _hotkeys?.Dispose(); } catch { }
        _hwndSource?.RemoveHook(WndProc);
        Application.Current?.Shutdown();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WindowChrome temporarily clears WS_VISIBLE for caption updates.
        // Keep the WebView child presented while Windows updates the native title.
        if (msg == WM_SETTEXT)
        {
            handled = true;
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (_showInstanceMsg != 0 && (uint)msg == _showInstanceMsg)
        {
            Dispatcher.BeginInvoke(RestoreFromTray);
            handled = true;
            return IntPtr.Zero;
        }

        if (_trayIcon != null && _trayIcon.ProcessMessage(msg, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (_hotkeys != null && _hotkeys.ProcessMessage(msg, wParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        // 系统最大化时外框可超出工作区。只约束客户区，不在完成后再调整窗口位置。
        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero && !_isFullscreen && IsZoomed(hwnd))
        {
            var rect = Marshal.PtrToStructure<RECT>(lParam);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST), ref mi))
            {
                var work = mi.rcWork;
                if (rect.Left <= work.Left && rect.Top <= work.Top &&
                    rect.Right >= work.Right && rect.Bottom >= work.Bottom)
                {
                    Marshal.StructureToPtr(work, lParam, false);
                    handled = true;
                    return IntPtr.Zero;
                }
            }
        }

        if (msg == WM_GETMINMAXINFO)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(mon, ref mi))
                {
                    var bounds = _isFullscreen ? mi.rcMonitor : mi.rcWork;
                    mmi.ptMaxPosition.x = bounds.Left - mi.rcMonitor.Left;
                    mmi.ptMaxPosition.y = bounds.Top - mi.rcMonitor.Top;
                    mmi.ptMaxSize.x = bounds.Right - bounds.Left;
                    mmi.ptMaxSize.y = bounds.Bottom - bounds.Top;
                    Marshal.StructureToPtr(mmi, lParam, false);
                    handled = true;
                }
            }
        }

        return IntPtr.Zero;
    }

    private static void SetDwmTransitionsDisabled(IntPtr hwnd, bool disabled)
    {
        try
        {
            int val = disabled ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref val, sizeof(int));
        }
        catch { }
    }

    private static void ApplyDwmChrome(IntPtr hwnd, bool isDark, bool rounded)
    {
        try
        {
            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int pref = rounded ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPlacement(IntPtr hWnd, [In] ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
