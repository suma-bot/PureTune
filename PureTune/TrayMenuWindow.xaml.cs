using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

/// <summary>
/// 主题自适应系统托盘右键菜单窗口（与歌单右键弹窗完全一致的圆角投影、1px 细边与 DirectWrite 灰度抗锯齿质感）。
/// 按需创建，菜单外按下鼠标或按 Esc 时关闭并释放临时钩子。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private readonly Action _onRestore;
    private readonly Action _onPlayPause;
    private readonly Action _onPrev;
    private readonly Action _onNext;
    private readonly Action _onToggleSpatial;
    private readonly Action _onToggleLyrics;
    private readonly Action<int> _onSelectSleep;
    private readonly Action _onExit;

    private int _anchorPhysX;
    private int _anchorPhysY;
    private bool _closing;

    public TrayMenuWindow(
        string? trackTitle,
        string? trackArtist,
        ImageSource? coverImage,
        bool isPlaying,
        bool spatialEnabled,
        bool lyricsEnabled,
        int sleepChoice,
        Action onRestore,
        Action onPlayPause,
        Action onPrev,
        Action onNext,
        Action onToggleSpatial,
        Action onToggleLyrics,
        Action<int> onSelectSleep,
        Action onExit)
    {
        InitializeComponent();

        _onRestore = onRestore;
        _onPlayPause = onPlayPause;
        _onPrev = onPrev;
        _onNext = onNext;
        _onToggleSpatial = onToggleSpatial;
        _onToggleLyrics = onToggleLyrics;
        _onSelectSleep = onSelectSleep;
        _onExit = onExit;

        TitleText.Text = string.IsNullOrWhiteSpace(trackTitle) ? "PureTune" : trackTitle;
        SubtitleText.Text = string.IsNullOrWhiteSpace(trackArtist) ? "点击打开主界面" : trackArtist;
        if (coverImage != null)
        {
            CoverImage.Source = coverImage;
            BrandFallbackBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            CoverImage.Source = null;
            BrandFallbackBadge.Visibility = Visibility.Visible;
        }

        PlayPauseIcon.Data = TryFindResource(isPlaying ? "IconPauseGeometry" : "IconPlayGeometry") as Geometry;
        PlayPauseBtn.ToolTip = isPlaying ? "暂停播放" : "继续播放";

        ApplyStatusBadge(SpatialBadge, SpatialBadgeText, spatialEnabled);
        ApplyStatusBadge(LyricsBadge, LyricsBadgeText, lyricsEnabled);
        BuildSleepChips(sleepChoice);

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => { _closing = true; ReleaseHooks(); };
    }

    private void ApplyStatusBadge(Border badge, TextBlock label, bool enabled)
    {
        badge.SetResourceReference(Border.BackgroundProperty, enabled ? "ThemeAccentSoftBrush" : "ThemeSurfaceBrush");
        label.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "ThemeAccentBrush" : "ThemeTextSecondary");
        label.Text = enabled ? "已开启" : "关闭";
    }

    private void BuildSleepChips(int activeChoice)
    {
        var labels = TrayIconService.SleepLabels;
        int clamped = activeChoice >= 0 && activeChoice < labels.Length ? activeChoice : 0;
        bool active = clamped > 0;
        SleepStatusText.Text = active ? labels[clamped] : "关闭";
        SleepBadge.SetResourceReference(Border.BackgroundProperty, active ? "ThemeAccentSoftBrush" : "ThemeSurfaceBrush");
        SleepStatusText.SetResourceReference(TextBlock.ForegroundProperty, active ? "ThemeAccentBrush" : "ThemeTextSecondary");
        SleepChevronText.SetResourceReference(TextBlock.ForegroundProperty, active ? "ThemeAccentBrush" : "ThemeTextSecondary");

        SleepChipsHost.Children.Clear();

        for (int i = 0; i < labels.Length; i++)
        {
            int idx = i;
            bool selected = idx == clamped;
            var btn = new Button
            {
                Content = labels[i],
                FontSize = 11,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 4, 4),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(1),
                FocusVisualStyle = null
            };
            btn.SetResourceReference(Button.BackgroundProperty, selected ? "ThemeAccentBrush" : "ThemeSettingsBgBrush");
            if (selected)
            {
                btn.Foreground = Brushes.White;
                btn.BorderBrush = Brushes.Transparent;
            }
            else
            {
                btn.SetResourceReference(Button.ForegroundProperty, "ThemeTextPrimary");
                btn.SetResourceReference(Button.BorderBrushProperty, "ThemeBorderBrush");
            }
            btn.Template = CreateChipTemplate();
            btn.Click += (_, _) => InvokeAndClose(() => _onSelectSleep(idx));
            SleepChipsHost.Children.Add(btn);
        }
    }

    private static ControlTemplate CreateChipTemplate()
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "ChipBd";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86, "ChipBd"));
        tpl.Triggers.Add(hover);
        return tpl;
    }

    public void ShowAtPhysicalCursor(int physX, int physY)
    {
        _anchorPhysX = physX;
        _anchorPhysY = physY;

        Opacity = 0;
        Show();
        UpdateLayout();
        PositionNearCursor();
        // 跨显示器移动后，等窗口按目标屏幕的 DPI 重新测量再校正一次。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!_closing && IsVisible) PositionNearCursor();
        });

        WatchOutside();
        if (_closing) return;

        var dur = TimeSpan.FromMilliseconds(140);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
        CardSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6.0, 0.0, dur) { EasingFunction = ease });
    }

    private void PositionNearCursor()
    {
        if (!GetWindowRect(_handle, out var window)) return;
        int w = window.Right - window.Left, h = window.Bottom - window.Top;
        var anchor = new POINT { X = _anchorPhysX, Y = _anchorPhysY };
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(MonitorFromPoint(anchor, 2), ref info)) return;
        var work = info.rcWork;
        int x = Math.Clamp(anchor.X - w / 2, work.Left, Math.Max(work.Left, work.Right - w));
        int y = anchor.Y - h + 6;
        if (y < work.Top) y = anchor.Y - 4;
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - h));
        const uint SWP_NOSIZE = 1, SWP_NOACTIVATE = 0x10;
        SetWindowPos(_handle, new IntPtr(-1), x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        const int GWL_EXSTYLE = -20;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        const int WS_EX_NOACTIVATE = 0x08000000;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        _handle = hwnd;
        HwndSource.FromHwnd(hwnd)?.AddHook(OnWindowMessage);
    }

    private void InvokeAndClose(Action action)
    {
        CloseSafely();
        action();
    }

    public void CloseSafely()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSafely();
        }
    }

    private void RestoreBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onRestore);
    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onPlayPause);
    private void PrevBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onPrev);
    private void NextBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onNext);
    private void SpatialBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onToggleSpatial);
    private void LyricsBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onToggleLyrics);
    private void ExitBtn_Click(object sender, RoutedEventArgs e) => InvokeAndClose(_onExit);

    private void SleepToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        bool open = SleepOptionsPanel.Visibility != Visibility.Visible;
        SleepOptionsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SleepChevronText.Text = open ? "▴" : "▾";
        UpdateLayout();
        PositionNearCursor();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate IntPtr Hook(int code, IntPtr message, IntPtr data);
    private Hook? _mouseProc, _keyProc;
    private IntPtr _mouseHook, _keyHook, _handle;
    private bool _dismissPending;

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
    {
        if (msg != 0x21) return IntPtr.Zero; // WM_MOUSEACTIVATE
        handled = true;
        return (IntPtr)3; // MA_NOACTIVATE: deliver the click
    }

    private void WatchOutside()
    {
        _mouseProc = WatchMouse;
        _keyProc = WatchEscape;
        var module = GetModuleHandleW(null);
        _mouseHook = SetWindowsHookExW(14, _mouseProc, module, 0);
        _keyHook = SetWindowsHookExW(13, _keyProc, module, 0);
        if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
        {
            DiagnosticLogger.Warn("Tray", "Temporary dismissal hook unavailable.");
            CloseSafely();
        }
    }

    private void ReleaseHooks()
    {
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
        _mouseHook = _keyHook = IntPtr.Zero;
        _mouseProc = _keyProc = null;
    }

    private void DismissAfterHook()
    {
        if (_closing || _dismissPending || Dispatcher.HasShutdownStarted) return;
        _dismissPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, CloseSafely);
    }

    private IntPtr WatchMouse(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && (int)message is 0x201 or 0x204 or 0x207 && GetWindowRect(_handle, out var r))
        {
            var pt = Marshal.PtrToStructure<POINT>(data);
            if (pt.X < r.Left || pt.X >= r.Right || pt.Y < r.Top || pt.Y >= r.Bottom) DismissAfterHook();
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private IntPtr WatchEscape(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && (int)message is 0x100 or 0x104 && Marshal.ReadInt32(data) == 27)
            DismissAfterHook();
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookExW(int id, Hook proc, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr msg, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);


    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
