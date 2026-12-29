using System.Runtime.InteropServices;

namespace CloudLitePlayer.Services;

/// <summary>
/// 纯 Win32 Shell_NotifyIconW 系统托盘服务（零 WinForms 依赖、0 额外内存开销）。
/// 支持左键单击/双击还原窗口、右键原生菜单（显示 / 播放暂停 / 下一首 / 退出）以及动态歌曲悬停提示。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 0x101;
    private const int WM_NULL = 0x0000;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private int _lastMenuEvent;
    private long _lastMenuTick;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const uint CMD_RESTORE = 1;
    private const uint CMD_PLAY_PAUSE = 2;
    private const uint CMD_NEXT = 3;
    private const uint CMD_EXIT = 4;
    private const uint CMD_PREV = 5, CMD_SPATIAL = 6, CMD_LYRICS = 7, CMD_SLEEP = 8;
    private const uint MF_CHECKED = 8, MF_POPUP = 16;
    internal static readonly string[] SleepLabels = ["关闭", "15 分钟", "30 分钟", "60 分钟", "播完当前这首"];
    internal Func<(bool Spatial, bool Lyrics, int Sleep)>? ReadOptions { get; set; }
    internal event Action? PreviousTrackRequested;
    internal event Action? SpatialRequested;
    internal event Action? LyricsRequested;
    internal event Action<int>? SleepRequested;

    private readonly IntPtr _hwnd;
    private readonly Func<bool> _isPlayingProvider;
    private readonly uint _taskbarCreatedMsg;
    private IntPtr _hIcon;
    private bool _iconOwned;
    private bool _added;
    private bool _disposed;
    private string _tooltip = "PureTune";

    public event Action? RestoreRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextTrackRequested;
    public event Action? ExitRequested;
    public event Action<int, int>? ContextMenuRequested;

    public TrayIconService(IntPtr hwnd, Func<bool> isPlayingProvider)
    {
        _hwnd = hwnd;
        _isPlayingProvider = isPlayingProvider;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            IntPtr[] smallIcons = new IntPtr[1];
            uint count = ExtractIconExW(exePath, 0, null, smallIcons, 1);
            if (count > 0 && smallIcons[0] != IntPtr.Zero)
            {
                _hIcon = smallIcons[0];
                _iconOwned = true;
            }
        }
        if (_hIcon == IntPtr.Zero)
        {
            _hIcon = LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
            _iconOwned = false;
        }
    }

    public void Show(string? tooltip = null)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (!string.IsNullOrWhiteSpace(tooltip))
            _tooltip = TruncateTooltip(tooltip);

        var nid = CreateNotifyData();
        _added = (_added && Shell_NotifyIconW(NIM_MODIFY, ref nid)) || Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        string trimmed = TruncateTooltip(tooltip);
        if (trimmed == _tooltip) return;
        _tooltip = trimmed;
        if (!_added) return;

        var nid = CreateNotifyData();
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    public bool ProcessMessage(int msg, IntPtr lParam)
    {
        if (_disposed) return false;

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            if (_added)
            {
                _added = false;
                Show(_tooltip);
            }
            return false;
        }

        if (msg != WM_TRAYICON)
            return false;

        int ev = lParam.ToInt32() & 0xFFFF;
        if (ev == WM_LBUTTONUP || ev == WM_LBUTTONDBLCLK)
        {
            RestoreRequested?.Invoke();
            return true;
        }
        if (ev is WM_RBUTTONUP or WM_CONTEXTMENU)
        {
            // 某些外壳会为同一次操作连续发送两类通知。
            long now = Environment.TickCount64;
            if (_lastMenuEvent != 0 && ev != _lastMenuEvent && now - _lastMenuTick < 100)
                return true;
            _lastMenuEvent = ev;
            _lastMenuTick = now;
            if (ContextMenuRequested != null)
            {
                var pt = TrayAnchor();
                ContextMenuRequested.Invoke(pt.X, pt.Y);
            }
            else
            {
                ShowContextMenu();
            }
            return true;
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref IconIdentifier icon, out IconRect bounds);

    private POINT TrayAnchor()
    {
        // 回调送达时光标可能已移到另一台显示器，优先使用系统记录的图标位置。
        var icon = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = _hwnd, Id = 1 };
        if (Shell_NotifyIconGetRect(ref icon, out var r) >= 0 && r.Right > r.Left && r.Bottom > r.Top)
            return new POINT { X = r.Left + (r.Right - r.Left) / 2, Y = r.Top };
        GetCursorPos(out var cursor);
        return cursor;
    }

    internal void ShowContextMenu()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            bool playing = false;
            try { playing = _isPlayingProvider(); } catch { }

            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_RESTORE, "显示 PureTune");
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_PLAY_PAUSE, playing ? "暂停播放" : "继续播放");
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_PREV, "上一首");
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_NEXT, "下一首");
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            var options = ReadOptions?.Invoke() ?? default;
            AppendMenuW(menu, options.Spatial ? MF_CHECKED : MF_STRING, CMD_SPATIAL, "3D 丽音");
            AppendMenuW(menu, options.Lyrics ? MF_CHECKED : MF_STRING, CMD_LYRICS, "桌面歌词");
            var sleep = CreatePopupMenu();
            if (sleep != IntPtr.Zero)
            {
                try
                {
                    for (int i = 0; i < SleepLabels.Length; ++i)
                        AppendMenuW(sleep, i == options.Sleep ? MF_CHECKED : MF_STRING, CMD_SLEEP + (uint)i, SleepLabels[i]);
                    if (AppendMenuW(menu, MF_POPUP, (nuint)sleep, "睡眠定时"))
                        sleep = IntPtr.Zero; // DestroyMenu on the parent owns the submenu.
                }
                finally { if (sleep != IntPtr.Zero) DestroyMenu(sleep); }
            }
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_EXIT, "退出 PureTune");

            var pt = TrayAnchor();
            uint cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_RESTORE:
                    RestoreRequested?.Invoke();
                    break;
                case CMD_PLAY_PAUSE:
                    PlayPauseRequested?.Invoke();
                    break;
                case CMD_PREV: PreviousTrackRequested?.Invoke(); break;
                case CMD_SPATIAL: SpatialRequested?.Invoke(); break;
                case CMD_LYRICS: LyricsRequested?.Invoke(); break;
                case >= CMD_SLEEP and <= CMD_SLEEP + 4: SleepRequested?.Invoke((int)(cmd - CMD_SLEEP)); break;
                case CMD_NEXT:
                    NextTrackRequested?.Invoke();
                    break;
                case CMD_EXIT:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private NOTIFYICONDATAW CreateNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _tooltip
    };

    private static string TruncateTooltip(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "PureTune";
        return text.Length <= 120 ? text : text[..117] + "...";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added && _hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _added = false;
        }

        if (_iconOwned && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _iconOwned = false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);



    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
}
