using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class AppSettings
{
    public const string CurrentAppVersion = "1.3.0";

    public string LastSeenVersion { get; set; } = string.Empty;
    // RosePaper (默认绯红浅白), Porcelain, WarmSand, Carbon, PureBlack, Dynamic
    public string ThemePreset { get; set; } = "RosePaper";
    // "CinematicCover"（流光氛围）或 "DominantBlur"（主色纯晕）
    public string LyricsBackgroundStyle { get; set; } = "CinematicCover";
    // 全局液态毛玻璃画质档位："Off"（关 - 极速） / "Standard"（标准 - 默认） / "High"（强 - 实时液态折射）
    public string GlassIntensity { get; set; } = "Standard";
    public bool GlassQualityUserCustomized { get; set; } = false;
    public bool EnableAmbientMotion { get; set; } = true;
    public bool IsSidebarCollapsed { get; set; } = false;
    public bool EnableCoverRhythm { get; set; } = true;
    public bool EnableLyricsVisualizer { get; set; } = true;
    public bool EnableLyricBlur { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool AutoHideImmersiveControls { get; set; } = true;
    public bool AutoHideOnLyricsPage { get; set; } = true;
    public bool AutoHideOnCoverFocusPage { get; set; } = true;
    public bool UltraLowMemoryMode { get; set; } = false;
    // 0 = 垂直同步（自动匹配显示器原生刷新率），或固定档位 30 / 60 / 120
    public int TargetFps { get; set; } = 0;
    public int PauseFadeMs { get; set; } = 650;
    public bool EnableGlobalHotkeys { get; set; } = false;
    public string HotkeyPlayPause { get; set; } = "Ctrl+Shift+Space";
    public string HotkeyNext { get; set; } = "Ctrl+Shift+Right";
    public string HotkeyPrev { get; set; } = "Ctrl+Shift+Left";
    public string HotkeyVolUp { get; set; } = "Ctrl+Shift+Up";
    public string HotkeyVolDown { get; set; } = "Ctrl+Shift+Down";
    public double Volume { get; set; } = 0.75;
    public bool IsMuted { get; set; } = false;
    public SavedTrackSnapshot? LastTrack { get; set; }
    public double LastPositionSeconds { get; set; } = 0;
    public int LastPlayMode { get; set; } = 0;
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public AudioQuality QQQuality { get; set; } = AudioQuality.ExHigh;
    public bool ShowLyricsTranslation { get; set; } = true;

    // 桌面顶层歌词设置（特调版默认最小化自动开启；标准版默认关闭）
    public bool? DesktopLyricsOnMinimize { get; set; }
    // 鼠标穿透模式（开启后悬停不显示任何按钮/背板，鼠标直接穿透点击底层应用）
    public bool DesktopLyricsClickThrough { get; set; } = false;
    // "Immersive"（歌词页滚动多行模式）或 "Classic"（传统单行模式）
    public string DesktopLyricsStyle { get; set; } = "Immersive";
    public double DesktopLyricsFontSize { get; set; } = 26.0;
    public double DesktopLyricsImmersiveFontSize { get; set; } = 22.0;
    public double DesktopLyricsOpacity { get; set; } = 0.92;
    public double DesktopLyricsWidth { get; set; } = 740.0;
    public double DesktopLyricsHeight { get; set; } = 152.0;
    public double DesktopLyricsImmersiveWidth { get; set; } = 460.0;
    public double DesktopLyricsImmersiveHeight { get; set; } = 360.0;
    public double? DesktopLyricsLeft { get; set; }
    public double? DesktopLyricsTop { get; set; }
}

/// <summary>用于持久化“上次播放曲目”的精简快照（JSON 体积 < 400B）。</summary>
public class SavedTrackSnapshot
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Netease;
    public long CloudOwnerId { get; set; }
    public string ExternalId { get; set; } = string.Empty;
    public string MediaMid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Artists { get; set; } = string.Empty;
    public long PrimaryArtistId { get; set; }
    public string PrimaryArtistName { get; set; } = string.Empty;
    public string ExternalArtistId { get; set; } = string.Empty;
    public string ExternalAlbumId { get; set; } = string.Empty;
    public long AlbumId { get; set; }
    public string Album { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int Fee { get; set; }

    public static SavedTrackSnapshot FromTrack(TrackItem t) => new()
    {
        Id = t.Id,
        Source = t.Source,
        CloudOwnerId = t.CloudOwnerId,
        ExternalId = t.ExternalId,
        MediaMid = t.MediaMid,
        Name = t.Name,
        Artists = t.Artists,
        PrimaryArtistId = t.PrimaryArtistId,
        PrimaryArtistName = t.PrimaryArtistName,
        ExternalArtistId = t.ExternalArtistId,
        ExternalAlbumId = t.ExternalAlbumId,
        AlbumId = t.AlbumId,
        Album = t.Album,
        CoverUrl = t.CoverUrl,
        DurationMs = t.DurationMs,
        Fee = t.Fee
    };

    public TrackItem ToTrackItem() => new()
    {
        Id = Id,
        Source = Source,
        CloudOwnerId = CloudOwnerId,
        ExternalId = ExternalId,
        MediaMid = MediaMid,
        Name = Name,
        Artists = Artists,
        PrimaryArtistId = PrimaryArtistId,
        PrimaryArtistName = PrimaryArtistName,
        ExternalArtistId = ExternalArtistId,
        ExternalAlbumId = ExternalAlbumId,
        AlbumId = AlbumId,
        Album = Album,
        CoverUrl = CoverUrl,
        DurationMs = DurationMs,
        Fee = Fee
    };
}

public class SavedQueueSnapshot
{
    public string SourceName { get; set; } = string.Empty;
    public List<SavedTrackSnapshot> Tracks { get; set; } = [];
}

public static class AppSettingsService
{
    private static readonly string SettingsPath = Path.Combine(AppPaths.DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    private static readonly object _saveLock = new();

    public static void Save(AppSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings);
            lock (_saveLock)
            {
                var dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(SettingsPath, json);
            }
        }
        catch { }
    }

    public static void SaveAsync(AppSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings);
            _ = Task.Run(() =>
            {
                try
                {
                    lock (_saveLock)
                    {
                        var dir = Path.GetDirectoryName(SettingsPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);
                        File.WriteAllText(SettingsPath, json);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    private static readonly string LastQueuePath = Path.Combine(AppPaths.DataDirectory, "last_queue.json");

    public static void SaveLastQueue(string sourceName, IReadOnlyList<TrackItem> queue, long activeTrackId)
    {
        try
        {
            if (queue == null || queue.Count == 0) return;

            // 超大歌单（如数千首红心）围绕当前播放位截取最多 500 首，读写仅需几毫秒且保留前后数百首连播
            const int maxSaved = 500;
            int start = 0;
            int count = queue.Count;
            if (count > maxSaved)
            {
                int idx = -1;
                for (int i = 0; i < queue.Count; i++)
                {
                    if (queue[i].Id == activeTrackId) { idx = i; break; }
                }
                if (idx < 0) idx = 0;
                start = Math.Clamp(idx - 100, 0, Math.Max(0, count - maxSaved));
                count = maxSaved;
            }

            var list = new List<SavedTrackSnapshot>(count);
            for (int i = start; i < start + count; i++)
                list.Add(SavedTrackSnapshot.FromTrack(queue[i]));

            var payload = new SavedQueueSnapshot
            {
                SourceName = sourceName ?? string.Empty,
                Tracks = list
            };

            var dir = Path.GetDirectoryName(LastQueuePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(LastQueuePath, JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public static (string SourceName, List<TrackItem> Tracks) LoadLastQueue()
    {
        try
        {
            if (!File.Exists(LastQueuePath))
                return (string.Empty, []);
            var json = File.ReadAllText(LastQueuePath);
            var payload = JsonSerializer.Deserialize<SavedQueueSnapshot>(json);
            if (payload?.Tracks == null || payload.Tracks.Count == 0)
                return (string.Empty, []);
            return (payload.SourceName ?? string.Empty, payload.Tracks.Select(t => t.ToTrackItem()).ToList());
        }
        catch
        {
            return (string.Empty, []);
        }
    }

    /// <summary>通过 Win32 EnumDisplaySettings 读取主显示器真实物理刷新率（Hz），用于真正意义上的垂直同步。</summary>
    public static int GetMonitorRefreshRate()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                return (int)dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    /// <summary>获取窗口当前所在显示器的工作区物理像素矩形（rcWork，自动适配多屏不同分辨率与任务栏位置）。</summary>
    public static bool TryGetMonitorWorkAreaPixels(IntPtr hwnd, out int left, out int top, out int width, out int height)
    {
        left = top = width = height = 0;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, 2);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    left = mi.rcWork.Left;
                    top = mi.rcWork.Top;
                    width = mi.rcWork.Right - mi.rcWork.Left;
                    height = mi.rcWork.Bottom - mi.rcWork.Top;
                    return width > 0 && height > 0;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>极轻量获取窗口当前所在显示器句柄（仅 1 次 ~0.5μs 句柄查询，用于拖动时快速短路零开销）。</summary>
    public static IntPtr GetMonitorHandleForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        try { return MonitorFromWindow(hwnd, 2); } catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// 根据显示器句柄读取该屏幕的真实物理刷新率（Hz），仅在跨屏瞬间调用一次。
    /// </summary>
    public static int GetMonitorRefreshRateForHandle(IntPtr monitorHandle)
    {
        if (monitorHandle != IntPtr.Zero)
        {
            try
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(monitorHandle, ref mi) && !string.IsNullOrEmpty(mi.szDevice))
                {
                    var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                    if (EnumDisplaySettingsW(mi.szDevice, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                        return (int)dm.dmDisplayFrequency;
                }
            }
            catch { }
        }
        return GetMonitorRefreshRate();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);
}
