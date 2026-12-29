using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow : Window
{
    public sealed class DesktopLyricItem : INotifyPropertyChanged
    {
        public string Text { get; init; } = string.Empty;
        public string Romaji { get; init; } = string.Empty;
        public string Translation { get; init; } = string.Empty;
        public bool HasRomaji => !string.IsNullOrWhiteSpace(Romaji);
        public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

        private bool _showRomaji;
        public bool ShowRomaji
        {
            get => _showRomaji;
            set
            {
                if (_showRomaji != value)
                {
                    _showRomaji = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShouldShowRomaji));
                }
            }
        }
        public bool ShouldShowRomaji => HasRomaji && ShowRomaji;

        private bool _showTranslation = true;
        public bool ShowTranslation
        {
            get => _showTranslation;
            set
            {
                if (_showTranslation != value)
                {
                    _showTranslation = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShouldShowTranslation));
                }
            }
        }
        public bool ShouldShowTranslation => HasTranslation && ShowTranslation;

        private double _lineOpacity = 0.24;
        public double LineOpacity
        {
            get => _lineOpacity;
            set
            {
                if (Math.Abs(_lineOpacity - value) > 0.005)
                {
                    _lineOpacity = value;
                    OnPropertyChanged();
                }
            }
        }

        private double _mainFontSize = 22.0;
        public double MainFontSize
        {
            get => _mainFontSize;
            set
            {
                if (Math.Abs(_mainFontSize - value) > 0.05)
                {
                    _mainFontSize = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayFontSize));
                    OnPropertyChanged(nameof(DisplayLineHeight));
                    OnPropertyChanged(nameof(MainLineHeight));
                    OnPropertyChanged(nameof(RomajiFontSize));
                    OnPropertyChanged(nameof(TransFontSize));
                }
            }
        }

        private bool _isActive;
        public bool IsActive
        {
            get => _isActive;
            set
            {
                if (_isActive != value)
                {
                    _isActive = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayFontSize));
                    OnPropertyChanged(nameof(DisplayLineHeight));
                    OnPropertyChanged(nameof(DisplayFontWeight));
                    OnPropertyChanged(nameof(ActiveIndicatorOpacity));
                }
            }
        }

        public double DisplayFontSize => _isActive ? _mainFontSize : Math.Max(12.0, Math.Round(_mainFontSize * 0.84));
        public double DisplayLineHeight => Math.Round(DisplayFontSize * 1.32);
        public FontWeight DisplayFontWeight => _isActive ? FontWeights.Bold : FontWeights.Normal;
        public double ActiveIndicatorOpacity => _isActive ? 1.0 : 0.0;

        public double MainLineHeight => Math.Round(_mainFontSize * 1.32);
        public double RomajiFontSize => Math.Max(13.0, Math.Round(_mainFontSize * 0.68));
        public double TransFontSize => Math.Max(14.0, Math.Round(_mainFontSize * 0.74));

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed record DesktopLyricsConfig(
        string Style,
        double ClassicFontSize,
        double ImmersiveFontSize,
        double Opacity,
        double ClassicWidth,
        double ClassicHeight,
        double ImmersiveWidth,
        double ImmersiveHeight,
        double Left,
        double Top);

    private static readonly CubicEase EaseOutCubic = CreateFrozenEase();
    private static readonly SolidColorBrush BrushModeOnBg = FreezeBrush(Color.FromArgb(68, 255, 255, 255));
    private static readonly SolidColorBrush BrushModeOnBorder = FreezeBrush(Color.FromArgb(145, 255, 255, 255));
    private static readonly SolidColorBrush BrushModeOffBg = FreezeBrush(Color.FromArgb(26, 255, 255, 255));
    private static readonly SolidColorBrush BrushModeOffBorder = FreezeBrush(Color.FromArgb(64, 255, 255, 255));
    private static readonly SolidColorBrush BrushTransOnBg = FreezeBrush(Color.FromArgb(72, 255, 255, 255));
    private static readonly SolidColorBrush BrushTransOnBorder = FreezeBrush(Color.FromArgb(150, 255, 255, 255));
    private static readonly SolidColorBrush BrushTransOffBg = FreezeBrush(Color.FromArgb(22, 255, 255, 255));
    private static readonly SolidColorBrush BrushTransOffBorder = FreezeBrush(Color.FromArgb(46, 255, 255, 255));
    private static readonly SolidColorBrush BrushTransOffFg = FreezeBrush(Color.FromArgb(145, 255, 255, 255));
    // 纯白逐词扫亮（与主歌词页完全一致，无杂色）：未唱柔白 #70FFFFFF -> 已唱纯白 #FFFFFFFF，32 级冻结零分配
    private static readonly Brush[] WordBrushesWhite = CreateWordSweepBrushes(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
    private static readonly Regex FallbackWordTokenRegex = new(@"[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]|[^\s\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]+\s*|\s+", RegexOptions.Compiled);
    private static readonly LinearGradientBrush ImmersiveFadeMask = CreateImmersiveFadeMask();

    private static Brush[] CreateWordSweepBrushes(Color sungColor, Color pendingColor)
    {
        const int steps = 33;
        var table = new Brush[steps];
        table[0] = FreezeBrush(pendingColor);
        table[steps - 1] = FreezeBrush(sungColor);
        for (int i = 1; i < steps - 1; i++)
        {
            double p = (double)i / (steps - 1);
            double edge0 = Math.Max(0.0, p - 0.08);
            double edge1 = Math.Min(1.0, p + 0.08);
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(sungColor, 0.0),
                    new GradientStop(sungColor, edge0),
                    new GradientStop(pendingColor, edge1),
                    new GradientStop(pendingColor, 1.0)
                }
            };
            grad.Freeze();
            table[i] = grad;
        }
        return table;
    }

    private static LinearGradientBrush CreateImmersiveFadeMask()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0.0),
                new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.16),
                new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.84),
                new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1.0)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static CubicEase CreateFrozenEase()
    {
        var e = new CubicEase { EasingMode = EasingMode.EaseOut };
        e.Freeze();
        return e;
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint GW_HWNDPREV = 3;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_SWITCHEND = 0x0015;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int DWMWA_CLOAKED = 14;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private bool _isImmersiveMode = true;
    private double _classicFontSize = 26.0;
    private double _immersiveFontSize = 22.0;
    private double _lyricOpacity = 0.92;
    private double _classicWidth = 740.0;
    private double _classicHeight = 152.0;
    private double _immersiveWidth = 460.0;
    private double _immersiveHeight = 360.0;

    private bool _showTranslation = true;
    private bool _hasTranslationInTrack;
    private bool _showRomaji;
    private bool _hasRomajiInTrack;
    private bool _isClickThrough;
    private bool _isTopmost = true;
    private bool _immersiveFade = true;
    private bool _enableWordByWord = true;
    private List<LyricWord[]> _preparedWords = [];
    private int _wordRunIndex = -1;
    private TextBlock? _wordRunTextBlock;
    private string _wordRunPlainText = string.Empty;
    private Run[]? _wordRuns;
    private byte[]? _wordSteps;
    private TimeSpan _lastPlaybackPos;
    private long _lastPlaybackTick;
    private long _lastWordPaintTick;
    private bool _frameLoopAttached;
    private bool _isDraggingControl;
    private bool _suppressSliderCallback;
    private string _lastMainText = string.Empty;
    private string _lastRomajiText = string.Empty;
    private string _lastTransText = string.Empty;
    private string _fallbackTitle = "PureTune";
    private string _fallbackArtist = string.Empty;

    private List<DesktopLyricItem> _items = [];
    private int _activeIndex = -1;
    private double _targetScrollOffset;
    private double _currentScrollOffset;
    private bool _isSmoothScrolling;
    private long _lastScrollTick;
    private bool _playing;
    private DateTime _manualScrollUntil = DateTime.MinValue;
    private readonly WinEventDelegate _winEventProc;
    private IntPtr _foregroundHook;
    private IntPtr _switchEndHook;
    private readonly DispatcherTimer _topmostReassertTimer;
    private readonly DispatcherTimer _displayRecoverTimer;
    private bool _displaySubscribed;
    private bool _closed;

    public event Action? PrevRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? TranslateToggleRequested;
    public event Action? RomajiToggleRequested;
    public event Action? ClickThroughRequested;
    public event Action? TopmostToggleRequested;
    public event Action? ImmersiveFadeToggleRequested;
    public event Action? RestoreMainRequested;
    public event Action? HideRequested;
    public event Action? DisplayRecovered;
    public event Action<DesktopLyricsConfig>? ConfigChanged;

    public DesktopLyricsWindow()
    {
        InitializeComponent();
        _ = new LyricViewport(ImmersiveScrollViewer, ImmersiveLyricsItemsControl, 64);
        // 强引用委托字段，避免原生 SetWinEventHook 回调期间被 GC 回收
        _winEventProc = OnSystemWinEvent;

        _topmostReassertTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _topmostReassertTimer.Tick += (_, _) =>
        {
            _topmostReassertTimer.Stop();
            ReassertTopmostIfNeeded();
        };

        _displayRecoverTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _displayRecoverTimer.Tick += (_, _) =>
        {
            _displayRecoverTimer.Stop();
            RecoverAfterDisplayChange();
        };



        SourceInitialized += (_, _) =>
        {
            ApplyWin32ExStyles();
            EnsureTopmostNoActivate();
            UpdateTopmostHooks();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !_closed)
            {
                if (!_displaySubscribed)
                {
                    SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
                    _displaySubscribed = true;
                    _displayRecoverTimer.Start();
                }
                UpdateTopmostHooks();
            }
            else
            {
                UninstallTopmostHooks();
                UnsubscribeDisplay();
                _topmostReassertTimer.Stop();
                ReleaseHiddenLyrics();
            }
        };
        Closed += (_, _) =>
        {
            _closed = true;
            UninstallTopmostHooks();
            _topmostReassertTimer.Stop();
            UnsubscribeDisplay();
            ReleaseHiddenLyrics();
        };
    }

    private void OnSystemWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_closed || !IsVisible || !_isTopmost) return;
        if (eventType is EVENT_SYSTEM_FOREGROUND or EVENT_SYSTEM_SWITCHEND)
        {
            _topmostReassertTimer.Stop();
            _topmostReassertTimer.Start();
        }
    }

    private void UpdateTopmostHooks()
    {
        if (_closed || !IsVisible || !_isTopmost)
        {
            UninstallTopmostHooks();
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        if (_foregroundHook == IntPtr.Zero)
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, flags);
        if (_switchEndHook == IntPtr.Zero)
            _switchEndHook = SetWinEventHook(EVENT_SYSTEM_SWITCHEND, EVENT_SYSTEM_SWITCHEND, IntPtr.Zero, _winEventProc, 0, 0, flags);
    }

    private void UninstallTopmostHooks()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_foregroundHook); } catch { }
            _foregroundHook = IntPtr.Zero;
        }
        if (_switchEndHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_switchEndHook); } catch { }
            _switchEndHook = IntPtr.Zero;
        }
    }

    private static bool IsExclusiveD3DFullscreen()
    {
        try { return SHQueryUserNotificationState(out int quns) == 0 && quns == QUNS_RUNNING_D3D_FULL_SCREEN; }
        catch { return false; }
    }

    private static bool IsWindowObscuring(IntPtr hwnd, in RECT targetRect)
    {
        try
        {
            int hops = 0;
            IntPtr prev = GetWindow(hwnd, GW_HWNDPREV);
            while (prev != IntPtr.Zero && hops++ < 64)
            {
                if (IsWindowVisible(prev) && GetWindowRect(prev, out var r))
                {
                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    if (w > 1 && h > 1)
                    {
                        bool overlaps = r.Left < targetRect.Right && r.Right > targetRect.Left &&
                                        r.Top < targetRect.Bottom && r.Bottom > targetRect.Top;
                        if (overlaps)
                        {
                            bool cloaked = DwmGetWindowAttribute(prev, DWMWA_CLOAKED, out int cloakVal, sizeof(int)) == 0 && cloakVal != 0;
                            if (!cloaked) return true;
                        }
                    }
                }
                prev = GetWindow(prev, GW_HWNDPREV);
            }
        }
        catch { }
        return false;
    }

    private void ReassertTopmostIfNeeded()
    {
        if (_closed || !IsVisible || !_isTopmost) return;
        if (IsExclusiveD3DFullscreen()) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        bool lostTopmost = (exStyle & WS_EX_TOPMOST) == 0;
        bool obscured = !lostTopmost && GetWindowRect(hwnd, out var rect) && IsWindowObscuring(hwnd, in rect);
        if (!lostTopmost && !obscured) return;

        SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOREDRAW);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    private void UnsubscribeDisplay()
    {
        _displayRecoverTimer.Stop();
        if (!_displaySubscribed) return;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _displaySubscribed = false;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || !_displaySubscribed || !IsVisible) return;
            _displayRecoverTimer.Stop();
            _displayRecoverTimer.Start();
        });
    }

    private void RecoverAfterDisplayChange()
    {
        if (_closed) return;

        double vsLeft = SystemParameters.VirtualScreenLeft;
        double vsTop = SystemParameters.VirtualScreenTop;
        double vsRight = vsLeft + SystemParameters.VirtualScreenWidth;
        double vsBottom = vsTop + SystemParameters.VirtualScreenHeight;

        double clampedLeft = Math.Clamp(Left, vsLeft - Width + 100.0, vsRight - 100.0);
        double clampedTop = Math.Clamp(Top, vsTop, Math.Max(vsTop, vsBottom - 60.0));
        bool moved = Math.Abs(clampedLeft - Left) > 0.5 || Math.Abs(clampedTop - Top) > 0.5;
        if (moved)
        {
            Left = clampedLeft;
            Top = clampedTop;
            EmitConfigChanged();
        }

        if (IsVisible)
        {
            EnsureTopmostNoActivate(forceReassert: true);
            if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
                ScrollImmersiveToCenter(_activeIndex, immediate: true);
        }
        DisplayRecovered?.Invoke();
    }

    public void ApplySavedConfig(
        string style,
        double classicFontSize,
        double immersiveFontSize,
        double opacity,
        double classicWidth,
        double classicHeight,
        double immersiveWidth,
        double immersiveHeight,
        double? left,
        double? top,
        bool showTranslation,
        bool clickThrough)
    {
        _isImmersiveMode = !string.Equals(style, "Classic", StringComparison.OrdinalIgnoreCase);
        _classicFontSize = Math.Clamp(classicFontSize, 16.0, 48.0);
        _immersiveFontSize = Math.Clamp(immersiveFontSize, 14.0, 40.0);
        _lyricOpacity = Math.Clamp(opacity, 0.20, 1.0);
        _classicWidth = Math.Clamp(classicWidth, MinWidth, MaxWidth);
        _classicHeight = Math.Clamp(classicHeight, MinHeight, 420.0);
        _immersiveWidth = Math.Clamp(immersiveWidth, MinWidth, MaxWidth);
        _immersiveHeight = Math.Clamp(immersiveHeight, 180.0, MaxHeight);
        _showTranslation = showTranslation;
        _isClickThrough = clickThrough;

        ApplyModeWindowBounds(preserveAnchor: false);

        var wa = SystemParameters.WorkArea;
        if (left.HasValue && top.HasValue)
        {
            Left = Math.Clamp(left.Value, wa.Left - Width + 100, wa.Right - 100);
            Top = Math.Clamp(top.Value, wa.Top, wa.Bottom - 60);
        }
        else if (_isImmersiveMode)
        {
            Left = wa.Right - Width - 28.0;
            Top = wa.Top + (wa.Height - Height) / 2.0;
        }
        else
        {
            Left = wa.Left + (wa.Width - Width) / 2.0;
            Top = wa.Bottom - Height - 36.0;
        }

        ApplyModeVisuals();
        ApplyFontSizeVisual();
        ApplyOpacityVisual();
        UpdateTranslateButtonVisual();
        SetClickThrough(_isClickThrough);
    }

    public void SetClickThrough(bool enabled)
    {
        _isClickThrough = enabled;
        IsHitTestVisible = !enabled;
        if (enabled)
        {
            _isDraggingControl = false;
            HoverFrameBorder.BeginAnimation(OpacityProperty, null);
            HoverFrameBorder.Opacity = 0;
            ControlBar.BeginAnimation(OpacityProperty, null);
            ControlBar.Opacity = 0;
            ControlBar.IsHitTestVisible = false;
            ResizeCornerThumb.BeginAnimation(OpacityProperty, null);
            ResizeCornerThumb.Opacity = 0;
        }
        ApplyWin32ExStyles();
    }

    private void ApplyWin32ExStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (_isClickThrough)
            exStyle |= WS_EX_TRANSPARENT;
        else
            exStyle &= ~WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
    }

    public void SetTopmost(bool enabled)
    {
        _isTopmost = enabled;
        Topmost = enabled;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, enabled ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        UpdateTopmostHooks();

        if (TopmostToggleBtn != null && TopmostToggleBtnText != null)
        {
            if (enabled)
            {
                TopmostToggleBtn.Background = BrushTransOnBg;
                TopmostToggleBtn.BorderBrush = BrushTransOnBorder;
                TopmostToggleBtnText.Foreground = Brushes.White;
                TopmostToggleBtnText.Text = "置顶";
                TopmostToggleBtn.ToolTip = "全局置顶：已开启（点击取消置顶，不再全局覆盖其他窗口）";
            }
            else
            {
                TopmostToggleBtn.Background = BrushTransOffBg;
                TopmostToggleBtn.BorderBrush = BrushTransOffBorder;
                TopmostToggleBtnText.Foreground = BrushTransOffFg;
                TopmostToggleBtnText.Text = "不置顶";
                TopmostToggleBtn.ToolTip = "全局置顶：已关闭（不会全局覆盖其他窗口；点击恢复全局置顶）";
            }
        }
    }

    public void SetImmersiveFade(bool enabled)
    {
        _immersiveFade = enabled;
        ApplyImmersiveFadeVisual();
    }

    public void SetWordByWordEnabled(bool enabled)
    {
        if (_enableWordByWord == enabled) return;
        _enableWordByWord = enabled;
        if (!enabled)
        {
            ResetActiveWordRuns();
            SyncFrameLoop();
        }
        else if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
        {
            PrepareActiveWordRuns(_activeIndex);
            PaintActiveWordRuns(GetInterpolatedPosition());
            SyncFrameLoop();
        }
    }

    private double ComputeLineOpacity(int dist)
    {
        if (!_immersiveFade)
            return dist == 0 ? 1.0 : 0.62;
        return dist switch
        {
            0 => 1.0,
            1 => 0.50,
            2 => 0.34,
            3 => 0.22,
            _ => 0.14
        };
    }

    private void ApplyImmersiveFadeVisual()
    {
        if (ImmersiveScrollViewer != null)
            ImmersiveScrollViewer.OpacityMask = _immersiveFade ? ImmersiveFadeMask : null;

        if (DeskFadeToggleBtn != null && DeskFadeToggleBtnText != null)
        {
            DeskFadeToggleBtn.Visibility = _isImmersiveMode ? Visibility.Visible : Visibility.Collapsed;
            if (_immersiveFade)
            {
                DeskFadeToggleBtn.Background = BrushTransOnBg;
                DeskFadeToggleBtn.BorderBrush = BrushTransOnBorder;
                DeskFadeToggleBtnText.Foreground = Brushes.White;
                DeskFadeToggleBtn.ToolTip = "上下渐隐：已开启（点击关闭以完整清晰显示上下全部歌词）";
            }
            else
            {
                DeskFadeToggleBtn.Background = BrushTransOffBg;
                DeskFadeToggleBtn.BorderBrush = BrushTransOffBorder;
                DeskFadeToggleBtnText.Foreground = BrushTransOffFg;
                DeskFadeToggleBtn.ToolTip = "上下渐隐：已关闭，完整清晰显示上下歌词（点击恢复渐隐）";
            }
        }

        for (int i = 0; i < _items.Count; i++)
        {
            int dist = _activeIndex < 0 ? 99 : Math.Abs(i - _activeIndex);
            _items[i].IsActive = dist == 0;
            _items[i].LineOpacity = ComputeLineOpacity(dist);
        }

        SyncFrameLoop();
    }

    public void EnsureTopmostNoActivate(bool forceReassert = false)
    {
        Topmost = _isTopmost;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!_isTopmost)
        {
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            return;
        }
        if (IsExclusiveD3DFullscreen()) return;

        if (forceReassert)
        {
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOREDRAW);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        else
        {
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
    }

    private void ReleaseHiddenLyrics()
    {
        StopSmoothScroll();
        ResetActiveWordRuns();
        MainLyricTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        MainLyricText.BeginAnimation(OpacityProperty, null);
        HoverFrameBorder.BeginAnimation(OpacityProperty, null);
        ControlBar.BeginAnimation(OpacityProperty, null);
        ResizeCornerThumb.BeginAnimation(OpacityProperty, null);
        ImmersiveLyricsItemsControl.ItemsSource = null;
        _items.Clear();
        _preparedWords.Clear();
        _activeIndex = -1;
        _manualScrollUntil = DateTime.MinValue;
    }

    public void SetPlayState(bool isPlaying)
    {
        _playing = isPlaying;
        _lastPlaybackTick = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!isPlaying) StopSmoothScroll();
        SyncFrameLoop();
        var iconKey = isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            DeskPlayPauseIcon.Data = geom;
            DeskPlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);
        }
    }

    public void SetTrackFallback(TrackItem? track, bool hasTranslation, bool hasRomaji = false)
    {
        _hasTranslationInTrack = hasTranslation;
        _hasRomajiInTrack = hasRomaji;
        _fallbackTitle = track != null && !string.IsNullOrWhiteSpace(track.Name) ? track.Name : "PureTune";
        _fallbackArtist = track?.Artists ?? string.Empty;
        ImmersiveFallbackTitle.Text = _fallbackTitle;
        ImmersiveFallbackSub.Text = _fallbackArtist;
        UpdateTranslateButtonVisual();
        UpdateRomajiButtonVisual();

        if (string.IsNullOrEmpty(_lastMainText))
            SetClassicDisplayText(_fallbackTitle, string.Empty, _fallbackArtist, animate: false);
    }

    public void SetLyricsList(IReadOnlyList<LyricLine> lines, TrackItem? track)
    {
        _hasTranslationInTrack = lines.Any(l => l.HasTranslation);
        _hasRomajiInTrack = lines.Any(l => l.HasRomaji);
        _fallbackTitle = track != null && !string.IsNullOrWhiteSpace(track.Name) ? track.Name : "PureTune";
        _fallbackArtist = track?.Artists ?? string.Empty;
        ImmersiveFallbackTitle.Text = _fallbackTitle;
        ImmersiveFallbackSub.Text = _fallbackArtist;

        _activeIndex = -1;
        StopSmoothScroll();
        ResetActiveWordRuns();

        var built = new List<DesktopLyricItem>(lines.Count);
        var wordsList = new List<LyricWord[]>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            double nextMs = i + 1 < lines.Count ? lines[i + 1].Time.TotalMilliseconds : l.Time.TotalMilliseconds + 4000.0;
            wordsList.Add(BuildPreparedWords(l, nextMs));
            built.Add(new DesktopLyricItem
            {
                Text = l.Text,
                Romaji = l.Romaji,
                Translation = l.Translation,
                ShowRomaji = _showRomaji,
                ShowTranslation = _showTranslation,
                MainFontSize = _immersiveFontSize,
                IsActive = false,
                LineOpacity = _immersiveFade ? 0.24 : 0.62
            });
        }
        _items = built;
        _preparedWords = wordsList;
        ImmersiveLyricsItemsControl.ItemsSource = _items;

        bool empty = _items.Count == 0;
        ImmersiveScrollViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ImmersiveFallbackPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty)
        {
            ImmersiveScrollViewer.ScrollToVerticalOffset(0);
            _currentScrollOffset = 0;
            _targetScrollOffset = 0;
        }
        else
        {
            SetClassicDisplayText(_fallbackTitle, string.Empty, _fallbackArtist, animate: false);
        }

        UpdateTranslateButtonVisual();
        UpdateRomajiButtonVisual();
    }

    public void SetTranslationState(bool showTranslation, bool hasTranslationInTrack)
    {
        _showTranslation = showTranslation;
        _hasTranslationInTrack = hasTranslationInTrack;
        foreach (var item in _items)
            item.ShowTranslation = showTranslation;
        UpdateTranslateButtonVisual();

        if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
        {
            int idx = _activeIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollImmersiveToCenter(idx, immediate: false));
        }
    }

    public void SetRomajiState(bool showRomaji, bool hasRomajiInTrack)
    {
        _showRomaji = showRomaji;
        _hasRomajiInTrack = hasRomajiInTrack;
        foreach (var item in _items)
            item.ShowRomaji = showRomaji;
        UpdateRomajiButtonVisual();

        if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
        {
            int idx = _activeIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollImmersiveToCenter(idx, immediate: false));
        }
    }

    public void UpdateActiveLine(int index, LyricLine? line)
    {
        // 1) 更新传统单行模式文本
        if (line == null || string.IsNullOrWhiteSpace(line.Text))
        {
            SetClassicDisplayText(_fallbackTitle, string.Empty, _fallbackArtist, animate: false);
        }
        else
        {
            var main = line.Text.Trim();
            var romaji = (_showRomaji && line.HasRomaji) ? line.Romaji.Trim() : string.Empty;
            var trans = (_showTranslation && line.HasTranslation) ? line.Translation.Trim() : string.Empty;
            SetClassicDisplayText(main, romaji, trans, animate: !_isImmersiveMode);
        }

        // 2) 更新歌词页多行滚动模式高亮与平滑居中
        if (_items.Count == 0)
            return;

        int clamped = (index >= 0 && index < _items.Count) ? index : -1;
        int prev = _activeIndex;
        _activeIndex = clamped;

        int anchor = clamped < 0 ? 0 : clamped;
        int other = prev < 0 ? 0 : prev;
        int from = Math.Max(0, Math.Min(anchor, other) - 8);
        int to = Math.Min(_items.Count - 1, Math.Max(anchor, other) + 8);
        for (int i = from; i <= to; i++)
        {
            int dist = clamped < 0 ? 99 : Math.Abs(i - clamped);
            _items[i].IsActive = dist == 0;
            _items[i].LineOpacity = ComputeLineOpacity(dist);
        }

        if (_isImmersiveMode && _enableWordByWord && clamped >= 0)
        {
            PrepareActiveWordRuns(clamped);
            PaintActiveWordRuns(GetInterpolatedPosition());
        }
        else
        {
            ResetActiveWordRuns();
        }
        SyncFrameLoop();

        if (_isImmersiveMode && clamped >= 0 && DateTime.UtcNow >= _manualScrollUntil)
        {
            ScrollImmersiveToCenter(clamped, immediate: prev < 0);
        }
    }

    public void UpdatePlaybackPosition(TimeSpan pos)
    {
        _lastPlaybackPos = pos;
        _lastPlaybackTick = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!IsVisible || !_isImmersiveMode || !_enableWordByWord || _activeIndex < 0 || _activeIndex >= _items.Count)
            return;
        if (_wordRunIndex != _activeIndex || _wordRuns == null)
            PrepareActiveWordRuns(_activeIndex);
        if (!_playing)
            PaintActiveWordRuns(pos);
        else
            SyncFrameLoop();
    }

    private TimeSpan GetInterpolatedPosition()
    {
        if (!_playing || _lastPlaybackTick == 0)
            return _lastPlaybackPos;
        double elapsedMs = Math.Clamp(
            System.Diagnostics.Stopwatch.GetElapsedTime(_lastPlaybackTick).TotalMilliseconds,
            0.0,
            250.0);
        return _lastPlaybackPos + TimeSpan.FromMilliseconds(elapsedMs);
    }

    private static LyricWord[] BuildPreparedWords(LyricLine line, double nextLineStartMs)
    {
        if (line.Words is { Count: > 0 })
            return [.. line.Words];

        string text = line.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return [];

        double startMs = line.Time.TotalMilliseconds;
        double totalDurMs = line.Duration.TotalMilliseconds > 0
            ? line.Duration.TotalMilliseconds
            : (nextLineStartMs > startMs ? Math.Min(8000.0, (nextLineStartMs - startMs) * 0.92) : 3200.0);
        totalDurMs = Math.Max(400.0, totalDurMs);

        var matches = FallbackWordTokenRegex.Matches(text);
        if (matches.Count == 0)
            return [new LyricWord { Start = line.Time, Duration = TimeSpan.FromMilliseconds(totalDurMs), Text = text }];

        double step = totalDurMs / matches.Count;
        var arr = new LyricWord[matches.Count];
        for (int i = 0; i < matches.Count; i++)
        {
            arr[i] = new LyricWord
            {
                Start = TimeSpan.FromMilliseconds(startMs + i * step),
                Duration = TimeSpan.FromMilliseconds(Math.Max(70.0, step)),
                Text = matches[i].Value
            };
        }
        return arr;
    }

    private void ResetActiveWordRuns()
    {
        if (_wordRunTextBlock != null)
        {
            try
            {
                _wordRunTextBlock.Inlines.Clear();
                _wordRunTextBlock.Text = _wordRunPlainText;
            }
            catch { }
        }
        _wordRunIndex = -1;
        _wordRunTextBlock = null;
        _wordRunPlainText = string.Empty;
        _wordRuns = null;
        _wordSteps = null;
    }

    private void PrepareActiveWordRuns(int index)
    {
        if (!_enableWordByWord || index < 0 || index >= _preparedWords.Count || index >= _items.Count)
        {
            ResetActiveWordRuns();
            return;
        }

        var words = _preparedWords[index];
        if (words.Length == 0)
        {
            ResetActiveWordRuns();
            return;
        }

        if (_wordRunIndex == index && _wordRuns != null && _wordRunTextBlock != null)
            return;

        ResetActiveWordRuns();

        if (ImmersiveLyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not DependencyObject container)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isImmersiveMode && _enableWordByWord && _activeIndex == index && _wordRunIndex != index)
                {
                    PrepareActiveWordRuns(index);
                    PaintActiveWordRuns(_lastPlaybackPos);
                }
            });
            return;
        }

        var tb = FindMainLyricTextBlock(container);
        if (tb == null)
            return;

        var runs = new Run[words.Length];
        var steps = new byte[words.Length];
        Array.Fill(steps, (byte)255);

        tb.Inlines.Clear();
        for (int i = 0; i < words.Length; i++)
        {
            var run = new Run(words[i].Text) { Foreground = WordBrushesWhite[0] };
            runs[i] = run;
            tb.Inlines.Add(run);
        }

        _wordRunIndex = index;
        _wordRunTextBlock = tb;
        _wordRunPlainText = _items[index].Text;
        _wordRuns = runs;
        _wordSteps = steps;
        SyncFrameLoop();
    }

    private void PaintActiveWordRuns(TimeSpan pos)
    {
        if (_wordRuns == null || _wordSteps == null || _wordRunIndex < 0 || _wordRunIndex >= _preparedWords.Count)
            return;

        var words = _preparedWords[_wordRunIndex];
        int count = Math.Min(words.Length, _wordRuns.Length);
        int maxStep = WordBrushesWhite.Length - 1;
        double posMs = pos.TotalMilliseconds;

        for (int i = 0; i < count; i++)
        {
            double startMs = words[i].Start.TotalMilliseconds;
            double durMs = Math.Max(50.0, words[i].Duration.TotalMilliseconds);
            double t = Math.Clamp((posMs - startMs) / durMs, 0.0, 1.0);
            byte step = (byte)Math.Round(t * maxStep);
            if (_wordSteps[i] != step)
            {
                _wordSteps[i] = step;
                _wordRuns[i].Foreground = WordBrushesWhite[step];
            }
        }
    }

    private static TextBlock? FindMainLyricTextBlock(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && Equals(tb.Tag, "MainLyric"))
                return tb;
            var nested = FindMainLyricTextBlock(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    private void ScrollImmersiveToCenter(int index, bool immediate)
    {
        if (index < 0 || index >= _items.Count || ImmersiveScrollViewer.ViewportHeight <= 1)
            return;

        if (ImmersiveLyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isImmersiveMode && _activeIndex == index &&
                    ImmersiveLyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement loadedContainer)
                {
                    ScrollContainerToCenter(loadedContainer, immediate: true);
                }
            });
            return;
        }

        ScrollContainerToCenter(container, immediate);
    }

    private void ScrollContainerToCenter(FrameworkElement container, bool immediate)
    {
        try
        {
            var rel = container.TransformToAncestor(ImmersiveScrollViewer).Transform(new Point(0, 0));
            double absoluteTop = rel.Y + ImmersiveScrollViewer.VerticalOffset;
            double desired = absoluteTop - (ImmersiveScrollViewer.ViewportHeight - container.ActualHeight) / 2.0;
            desired = Math.Clamp(desired, 0, Math.Max(0, ImmersiveScrollViewer.ScrollableHeight));

            if (immediate || !IsVisible || !_playing)
            {
                StopSmoothScroll();
                _currentScrollOffset = desired;
                _targetScrollOffset = desired;
                ImmersiveScrollViewer.ScrollToVerticalOffset(desired);
                return;
            }

            _targetScrollOffset = desired;
            _currentScrollOffset = ImmersiveScrollViewer.VerticalOffset;
            if (!_isSmoothScrolling)
            {
                _lastScrollTick = System.Diagnostics.Stopwatch.GetTimestamp();
                _isSmoothScrolling = true;
            }
            SyncFrameLoop();
        }
        catch { }
    }

    private bool ShouldRunFrameLoop()
    {
        if (!IsVisible || _closed || !_isImmersiveMode)
            return false;
        return _isSmoothScrolling || (_playing && _enableWordByWord && _wordRuns != null);
    }

    private void SyncFrameLoop()
    {
        bool want = ShouldRunFrameLoop();
        if (want && !_frameLoopAttached)
        {
            _lastScrollTick = System.Diagnostics.Stopwatch.GetTimestamp();
            _lastWordPaintTick = 0;
            _frameLoopAttached = true;
            CompositionTarget.Rendering += OnSmoothScrollRendering;
        }
        else if (!want && _frameLoopAttached)
        {
            _frameLoopAttached = false;
            CompositionTarget.Rendering -= OnSmoothScrollRendering;
        }
    }

    private void OnSmoothScrollRendering(object? sender, EventArgs e)
    {
        if (!ShouldRunFrameLoop())
        {
            _isSmoothScrolling = false;
            SyncFrameLoop();
            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();

        if (_isSmoothScrolling)
        {
            double diff = _targetScrollOffset - _currentScrollOffset;
            if (Math.Abs(diff) < 0.35)
            {
                _currentScrollOffset = _targetScrollOffset;
                ImmersiveScrollViewer.ScrollToVerticalOffset(_currentScrollOffset);
                _isSmoothScrolling = false;
            }
            else
            {
                double dt = System.Diagnostics.Stopwatch.GetElapsedTime(_lastScrollTick, now).TotalSeconds;
                _lastScrollTick = now;
                // Preserve the original 16% step at 60 Hz.
                _currentScrollOffset += diff * (1 - Math.Pow(0.84, dt * 60));
                ImmersiveScrollViewer.ScrollToVerticalOffset(_currentScrollOffset);
            }
        }

        if (_playing && _enableWordByWord && _wordRuns != null)
        {
            // Cap layered-window word sweep updates at ~60fps (15.5ms) for silky smoothness without overloading WS_EX_LAYERED readback
            if (_lastWordPaintTick == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(_lastWordPaintTick, now).TotalMilliseconds >= 15.5)
            {
                _lastWordPaintTick = now;
                PaintActiveWordRuns(GetInterpolatedPosition());
            }
        }

        if (!ShouldRunFrameLoop())
            SyncFrameLoop();
    }

    private void StopSmoothScroll()
    {
        _isSmoothScrolling = false;
        SyncFrameLoop();
    }

    private void SetClassicDisplayText(string main, string romaji, string trans, bool animate)
    {
        bool changed = !string.Equals(main, _lastMainText, StringComparison.Ordinal) ||
                       !string.Equals(romaji, _lastRomajiText, StringComparison.Ordinal) ||
                       !string.Equals(trans, _lastTransText, StringComparison.Ordinal);
        if (!changed)
            return;

        _lastMainText = main;
        _lastRomajiText = romaji;
        _lastTransText = trans;

        MainLyricText.Text = main;
        if (string.IsNullOrEmpty(romaji))
        {
            RomajiLyricText.Text = string.Empty;
            RomajiLyricText.Visibility = Visibility.Collapsed;
        }
        else
        {
            RomajiLyricText.Text = romaji;
            RomajiLyricText.Visibility = Visibility.Visible;
        }

        if (string.IsNullOrEmpty(trans))
        {
            TransLyricText.Text = string.Empty;
            TransLyricText.Visibility = Visibility.Collapsed;
        }
        else
        {
            TransLyricText.Text = trans;
            TransLyricText.Visibility = Visibility.Visible;
        }

        if (animate && IsVisible)
        {
            MainLyricTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = EaseOutCubic });
            MainLyricText.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = EaseOutCubic });
        }
    }

    private void ApplyModeWindowBounds(bool preserveAnchor)
    {
        double targetW = _isImmersiveMode ? _immersiveWidth : _classicWidth;
        double targetH = _isImmersiveMode ? _immersiveHeight : _classicHeight;

        if (preserveAnchor)
        {
            double centerX = Left + Width / 2.0;
            double centerY = Top + Height / 2.0;
            Width = targetW;
            Height = targetH;
            var wa = SystemParameters.WorkArea;
            Left = Math.Clamp(centerX - Width / 2.0, wa.Left, Math.Max(wa.Left, wa.Right - Width));
            Top = Math.Clamp(centerY - Height / 2.0, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
        }
        else
        {
            Width = targetW;
            Height = targetH;
        }
    }

    private void ApplyModeVisuals()
    {
        ImmersiveLyricsContainer.Visibility = _isImmersiveMode ? Visibility.Visible : Visibility.Collapsed;
        ClassicLyricsContainer.Visibility = _isImmersiveMode ? Visibility.Collapsed : Visibility.Visible;

        ModeToggleBtnText.Text = _isImmersiveMode ? "歌词页" : "单行";
        if (_isImmersiveMode)
        {
            ModeToggleBtn.Background = BrushModeOnBg;
            ModeToggleBtn.BorderBrush = BrushModeOnBorder;
            ModeToggleBtn.ToolTip = "当前：歌词页多行滚动模式（点击切换为传统单行模式）";
        }
        else
        {
            ModeToggleBtn.Background = BrushModeOffBg;
            ModeToggleBtn.BorderBrush = BrushModeOffBorder;
            ModeToggleBtn.ToolTip = "当前：传统单行模式（点击切换为歌词页多行滚动模式）";
        }

        UpdateImmersiveSpacers();
        ApplyImmersiveFadeVisual();
    }

    private void UpdateImmersiveSpacers()
    {
        double h = Math.Max(80.0, (ActualHeight > 0 ? ActualHeight : Height) * 0.40);
        ImmersiveTopSpacer.Height = h;
        ImmersiveBottomSpacer.Height = h;
    }

    private void ApplyFontSizeVisual()
    {
        double activeSize = _isImmersiveMode ? _immersiveFontSize : _classicFontSize;
        FontSizeLabel.Text = ((int)Math.Round(activeSize)).ToString();

        MainLyricText.FontSize = _classicFontSize;
        RomajiLyricText.FontSize = Math.Max(13.0, Math.Round(_classicFontSize * 0.64));
        TransLyricText.FontSize = Math.Max(14.0, Math.Round(_classicFontSize * 0.70));

        ImmersiveFallbackTitle.FontSize = _immersiveFontSize;
        ImmersiveFallbackSub.FontSize = Math.Max(12.0, Math.Round(_immersiveFontSize * 0.64));
        foreach (var item in _items)
            item.MainFontSize = _immersiveFontSize;
    }

    private void ApplyOpacityVisual()
    {
        LyricsContentContainer.Opacity = _lyricOpacity;
        OpacityLabel.Text = $"{(int)Math.Round(_lyricOpacity * 100)}%";
        _suppressSliderCallback = true;
        OpacitySlider.Value = _lyricOpacity;
        _suppressSliderCallback = false;
    }

    private void UpdateTranslateButtonVisual()
    {
        if (_showTranslation)
        {
            DeskTranslateBtn.Background = BrushTransOnBg;
            DeskTranslateBtn.BorderBrush = BrushTransOnBorder;
            DeskTranslateBtnText.Foreground = Brushes.White;
            DeskTranslateBtn.ToolTip = _hasTranslationInTrack
                ? "歌词翻译：已开启（点击切换为仅原文）"
                : "歌词翻译：已开启（当前歌曲暂无译文）";
        }
        else
        {
            DeskTranslateBtn.Background = BrushTransOffBg;
            DeskTranslateBtn.BorderBrush = BrushTransOffBorder;
            DeskTranslateBtnText.Foreground = BrushTransOffFg;
            DeskTranslateBtn.ToolTip = _hasTranslationInTrack
                ? "歌词翻译：已关闭（点击开启译文）"
                : "歌词翻译：已关闭（当前歌曲暂无译文）";
        }
    }

    private void UpdateRomajiButtonVisual()
    {
        if (DeskRomajiBtn == null || DeskRomajiBtnText == null) return;
        if (_showRomaji)
        {
            DeskRomajiBtn.Background = BrushTransOnBg;
            DeskRomajiBtn.BorderBrush = BrushTransOnBorder;
            DeskRomajiBtnText.Foreground = Brushes.White;
            DeskRomajiBtn.ToolTip = _hasRomajiInTrack
                ? "音译：已开启（点击关闭罗马音 / 粤拼 / 注音）"
                : "音译：已开启（当前歌曲暂无音译）";
        }
        else
        {
            DeskRomajiBtn.Background = BrushTransOffBg;
            DeskRomajiBtn.BorderBrush = BrushTransOffBorder;
            DeskRomajiBtnText.Foreground = BrushTransOffFg;
            DeskRomajiBtn.ToolTip = _hasRomajiInTrack
                ? "音译：已关闭（点击开启罗马音 / 粤拼 / 注音）"
                : "音译：已关闭（当前歌曲暂无音译）";
        }
    }

    private void EmitConfigChanged()
    {
        if (_isImmersiveMode)
        {
            _immersiveWidth = Width;
            _immersiveHeight = Height;
        }
        else
        {
            _classicWidth = Width;
            _classicHeight = Height;
        }

        ConfigChanged?.Invoke(new DesktopLyricsConfig(
            _isImmersiveMode ? "Immersive" : "Classic",
            _classicFontSize,
            _immersiveFontSize,
            _lyricOpacity,
            _classicWidth,
            _classicHeight,
            _immersiveWidth,
            _immersiveHeight,
            Left,
            Top));
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isImmersiveMode)
        {
            UpdateImmersiveSpacers();
            if (_activeIndex >= 0 && _activeIndex < _items.Count)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollImmersiveToCenter(_activeIndex, immediate: true));
        }
    }

    private void SetHoverUiVisible(bool visible)
    {
        var dur = TimeSpan.FromMilliseconds(visible ? 160 : 220);
        double target = visible ? 1.0 : 0.0;
        HoverFrameBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(target, dur) { EasingFunction = EaseOutCubic });
        ControlBar.BeginAnimation(OpacityProperty, new DoubleAnimation(target, dur) { EasingFunction = EaseOutCubic });
        ResizeCornerThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(target, dur) { EasingFunction = EaseOutCubic });
        ControlBar.IsHitTestVisible = visible;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isClickThrough) return;
        SetHoverUiVisible(true);
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isClickThrough || _isDraggingControl)
            return;
        SetHoverUiVisible(false);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClickThrough)
            return;
        if (e.ClickCount == 2)
        {
            RestoreMainRequested?.Invoke();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                EmitConfigChanged();
            }
            catch { }
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            AdjustFontSize(e.Delta > 0 ? 2.0 : -2.0);
        }
    }

    private void ImmersiveScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            return;

        StopSmoothScroll();
        _manualScrollUntil = DateTime.UtcNow.AddSeconds(3.5);
        double next = Math.Clamp(ImmersiveScrollViewer.VerticalOffset - e.Delta * 0.55, 0, ImmersiveScrollViewer.ScrollableHeight);
        ImmersiveScrollViewer.ScrollToVerticalOffset(next);
        _currentScrollOffset = next;
        _targetScrollOffset = next;
        e.Handled = true;
    }

    private void ModeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        // 先记住当前模式的窗口宽高
        if (_isImmersiveMode)
        {
            _immersiveWidth = Width;
            _immersiveHeight = Height;
        }
        else
        {
            _classicWidth = Width;
            _classicHeight = Height;
        }

        _isImmersiveMode = !_isImmersiveMode;
        ApplyModeWindowBounds(preserveAnchor: true);
        ApplyModeVisuals();
        ApplyFontSizeVisual();
        EmitConfigChanged();

        if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
        {
            int idx = _activeIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollImmersiveToCenter(idx, immediate: true));
        }
    }

    private void AdjustFontSize(double delta)
    {
        if (_isImmersiveMode)
        {
            double next = Math.Clamp(_immersiveFontSize + delta, 14.0, 40.0);
            if (Math.Abs(next - _immersiveFontSize) < 0.1) return;
            _immersiveFontSize = next;
        }
        else
        {
            double next = Math.Clamp(_classicFontSize + delta, 16.0, 48.0);
            if (Math.Abs(next - _classicFontSize) < 0.1) return;
            _classicFontSize = next;
        }

        ApplyFontSizeVisual();
        EmitConfigChanged();

        if (_isImmersiveMode && _activeIndex >= 0 && _activeIndex < _items.Count)
        {
            int idx = _activeIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollImmersiveToCenter(idx, immediate: false));
        }
    }

    private void FontSmallerBtn_Click(object sender, RoutedEventArgs e) => AdjustFontSize(-2.0);
    private void FontLargerBtn_Click(object sender, RoutedEventArgs e) => AdjustFontSize(2.0);

    private void OpacitySlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _isDraggingControl = true;
    private void OpacitySlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isDraggingControl = false;
        EmitConfigChanged();
        if (!IsMouseOver) SetHoverUiVisible(false);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderCallback || LyricsContentContainer == null || OpacityLabel == null)
            return;
        _lyricOpacity = Math.Clamp(e.NewValue, 0.20, 1.0);
        LyricsContentContainer.Opacity = _lyricOpacity;
        OpacityLabel.Text = $"{(int)Math.Round(_lyricOpacity * 100)}%";
        if (!_isDraggingControl)
            EmitConfigChanged();
    }

    private void PrevBtn_Click(object sender, RoutedEventArgs e) => PrevRequested?.Invoke();
    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void TranslateBtn_Click(object sender, RoutedEventArgs e) => TranslateToggleRequested?.Invoke();
    private void RomajiBtn_Click(object sender, RoutedEventArgs e) => RomajiToggleRequested?.Invoke();
    private void ClickThroughBtn_Click(object sender, RoutedEventArgs e) => ClickThroughRequested?.Invoke();
    private void TopmostToggleBtn_Click(object sender, RoutedEventArgs e) => TopmostToggleRequested?.Invoke();
    private void FadeToggleBtn_Click(object sender, RoutedEventArgs e) => ImmersiveFadeToggleRequested?.Invoke();
    private void RestoreBtn_Click(object sender, RoutedEventArgs e) => RestoreMainRequested?.Invoke();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    // ---------- 四边 & 右下角拖拽缩放 ----------

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e) => _isDraggingControl = true;

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingControl = false;
        EmitConfigChanged();
        if (!IsMouseOver) SetHoverUiVisible(false);
    }

    private void ResizeTopThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double minH = _isImmersiveMode ? 180.0 : MinHeight;
        double maxH = _isImmersiveMode ? MaxHeight : 420.0;
        double nextH = Math.Clamp(Height - e.VerticalChange, minH, maxH);
        double actualDelta = Height - nextH;
        Top += actualDelta;
        Height = nextH;
    }

    private void ResizeRightThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
    }

    private void ResizeLeftThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double nextW = Math.Clamp(Width - e.HorizontalChange, MinWidth, MaxWidth);
        double actualDelta = Width - nextW;
        Left += actualDelta;
        Width = nextW;
    }

    private void ResizeBottomThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double minH = _isImmersiveMode ? 180.0 : MinHeight;
        double maxH = _isImmersiveMode ? MaxHeight : 420.0;
        Height = Math.Clamp(Height + e.VerticalChange, minH, maxH);
    }

    private void ResizeCornerThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double minH = _isImmersiveMode ? 180.0 : MinHeight;
        double maxH = _isImmersiveMode ? MaxHeight : 420.0;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(Height + e.VerticalChange, minH, maxH);
    }
}
