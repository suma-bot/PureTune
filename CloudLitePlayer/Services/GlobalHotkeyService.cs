using System.Runtime.InteropServices;
using System.Windows.Input;

namespace CloudLitePlayer.Services;

public enum HotkeyAction
{
    PlayPause = 1,
    NextTrack = 2,
    PrevTrack = 3,
    VolumeUp = 4,
    VolumeDown = 5
}

/// <summary>
/// 纯 Win32 RegisterHotKey 全局快捷键服务：支持全屏游戏与托盘后台切歌/调音量，零额外依赖。
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private readonly IntPtr _hwnd;
    private readonly HashSet<int> _registeredIds = new();
    private readonly HashSet<(uint Mods, uint Vk)> _registeredKeys = new();
    internal bool Owns(ModifierKeys mods, Key key) =>
        _registeredKeys.Contains(((uint)mods, (uint)KeyInterop.VirtualKeyFromKey(key)));
    private readonly HashSet<HotkeyAction> _failedActions = new();
    private bool _disposed;

    public bool IsFailed(HotkeyAction action) => _failedActions.Contains(action);

    public event Action<HotkeyAction>? HotkeyPressed;

    public GlobalHotkeyService(IntPtr hwnd)
    {
        _hwnd = hwnd;
    }

    public List<string> ApplySettings(AppSettings settings)
    {
        UnregisterAll();
        _failedActions.Clear();
        var failed = new List<string>();
        if (_disposed || _hwnd == IntPtr.Zero || !settings.EnableGlobalHotkeys)
            return failed;

        TryRegister(HotkeyAction.PlayPause, settings.HotkeyPlayPause, "播放/暂停", failed);
        TryRegister(HotkeyAction.NextTrack, settings.HotkeyNext, "下一首", failed);
        TryRegister(HotkeyAction.PrevTrack, settings.HotkeyPrev, "上一首", failed);
        TryRegister(HotkeyAction.VolumeUp, settings.HotkeyVolUp, "音量+", failed);
        TryRegister(HotkeyAction.VolumeDown, settings.HotkeyVolDown, "音量-", failed);
        return failed;
    }

    private void TryRegister(HotkeyAction action, string combo, string label, List<string> failed)
    {
        if (!TryParseCombo(combo, out uint mods, out uint vk))
            return;

        // 音量调节允许长按连发，切歌/暂停加 MOD_NOREPEAT 防止误连切
        uint flags = (action is HotkeyAction.VolumeUp or HotkeyAction.VolumeDown) ? mods : (mods | MOD_NOREPEAT);
        int id = (int)action;
        if (RegisterHotKey(_hwnd, id, flags, vk))
        {
            _registeredIds.Add(id);
            _registeredKeys.Add((mods, vk));
        }
        else
        {
            _failedActions.Add(action);
            failed.Add($"{label}({FormatDisplay(combo)})");
        }
    }

    public bool ProcessMessage(int msg, IntPtr wParam)
    {
        if (_disposed || msg != WM_HOTKEY)
            return false;

        int id = wParam.ToInt32();
        if (_registeredIds.Contains(id) && Enum.IsDefined(typeof(HotkeyAction), id))
        {
            HotkeyPressed?.Invoke((HotkeyAction)id);
            return true;
        }
        return false;
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (int id in _registeredIds)
            UnregisterHotKey(_hwnd, id);
        _registeredIds.Clear();
        _registeredKeys.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
    }

    public static bool TryParseCombo(string? combo, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(combo)) return false;

        Key mainKey = Key.None;
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || raw.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_CONTROL;
            else if (raw.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_ALT;
            else if (raw.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_SHIFT;
            else if (Enum.TryParse<Key>(raw, ignoreCase: true, out var parsed) && parsed != Key.None)
                mainKey = parsed;
        }

        if (modifiers == 0 || mainKey == Key.None)
            return false;

        int vk = KeyInterop.VirtualKeyFromKey(mainKey);
        if (vk <= 0) return false;
        virtualKey = (uint)vk;
        return true;
    }

    public static string? BuildComboString(ModifierKeys mods, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None)
            return null;

        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if (parts.Count == 0)
            return null; // 至少包含一个修饰键，避免在游戏里拦截普通字母键

        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public static string FormatDisplay(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return "未设置";
        return combo
            .Replace("+", " + ")
            .Replace("Right", "→")
            .Replace("Left", "←")
            .Replace("Up", "↑")
            .Replace("Down", "↓");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
