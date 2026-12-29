using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class DeviceAudioProfile
{
    public bool AudioExclusiveMode { get; set; }
    public string SpatialAudioMode { get; set; } = "Off";
    public double SpatialDepth { get; set; } = 0.70;
    public double SpatialClarity { get; set; } = 0.65;
    public bool LoudnessNormEnabled { get; set; }
    public bool EqEnabled { get; set; }
    public string EqPreset { get; set; } = "Flat";
    public double[] EqBands { get; set; } = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    internal DeviceAudioProfile Snapshot() => new()
    {
        AudioExclusiveMode = AudioExclusiveMode,
        SpatialAudioMode = string.IsNullOrWhiteSpace(SpatialAudioMode) ? "Off" : SpatialAudioMode,
        SpatialDepth = double.IsFinite(SpatialDepth) ? Math.Clamp(SpatialDepth, 0.15, 1.0) : 0.70,
        SpatialClarity = double.IsFinite(SpatialClarity) ? Math.Clamp(SpatialClarity, 0.0, 1.0) : 0.65,
        LoudnessNormEnabled = LoudnessNormEnabled,
        EqEnabled = EqEnabled,
        EqPreset = string.IsNullOrWhiteSpace(EqPreset) ? "Flat" : EqPreset,
        EqBands = NormalizeEqBands(EqBands)
    };

    internal static double[] NormalizeEqBands(double[]? bands)
    {
        var result = new double[AudioEqualizerDsp.BandCount];
        if (bands != null)
        {
            int copy = Math.Min(bands.Length, result.Length);
            for (int i = 0; i < copy; i++)
                result[i] = double.IsFinite(bands[i]) ? Math.Clamp(bands[i], -12.0, 12.0) : 0.0;
        }
        return result;
    }
}

public class AppSettings
{
    public const string CurrentAppVersion = "1.7.0";

    public string LastSeenVersion { get; set; } = string.Empty;
    // RosePaper (默认绯红浅白), Porcelain, WarmSand, Carbon, PureBlack, Dynamic
    public string ThemePreset { get; set; } = "RosePaper";
    // "EditorialTone"（纯净主色 - 默认，与 v1.3.1 一致）、"CinematicCover"（流光氛围）或 "DominantBlur"（主色弥散）
    public string LyricsBackgroundStyle { get; set; } = "EditorialTone";
    public bool LyricsBgStyleUserCustomized { get; set; } = false;
    // 全局界面材质与玻璃档位："Off"（无玻璃 - 默认） / "Standard"（标准） / "High"（强 - 实时液态折射）
    public string GlassIntensity { get; set; } = "Off";
    public bool GlassQualityUserCustomized { get; set; } = false;
    // 毛玻璃遮罩不透明度系数（0.20 ~ 1.00，默认 1.00）
    public double GlassOpacity { get; set; } = 1.0;
    // 高透水晶玻璃开关：开启后大幅提升玻璃通透度，关闭则保持稳重高对比雾面（默认关闭）
    public bool CrystalGlassMode { get; set; } = false;
    // 是否将当前播放歌曲的封面氛围色模糊透出到主页背景与玻璃面板（默认开启）
    public bool CoverAmbientOnHome { get; set; } = true;
    public bool EnableAmbientMotion { get; set; } = true;
    public bool IsSidebarCollapsed { get; set; } = false;
    public bool HoverExpandSidebar { get; set; } = false;
    public bool EnableCoverRhythm { get; set; } = true;
    public bool EnableLyricsVisualizer { get; set; } = true;
    public bool EnableLyricBlur { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool EnableWordByWordLyrics { get; set; } = true;
    public bool AutoHideImmersiveControls { get; set; } = true;
    public bool AutoHideOnLyricsPage { get; set; } = true;
    public bool AutoHideOnCoverFocusPage { get; set; } = true;
    // 临时音频缓冲目录（留空则使用系统默认 %TEMP%\CloudLitePlayer；仅作临时缓冲，退出自动清理）
    public string CustomTempCacheDir { get; set; } = string.Empty;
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
    // 区分用户主动清空和旧版本尚未保存队列，避免重启后重新填充
    public bool QueueCleared { get; set; }
    public double LastPositionSeconds { get; set; } = 0;
    public int LastPlayMode { get; set; } = 0;
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public AudioQuality QQQuality { get; set; } = AudioQuality.ExHigh;
    // 记忆上次使用的音源账号："Netease" 或 "QQ"
    public string LastMusicSource { get; set; } = "Netease";
    public string PreferredAudioDeviceName { get; set; } = string.Empty;
    // 按音频输出设备自动记忆并切换专属音效配置
    public bool AutoDeviceAudioProfile { get; set; } = true;
    // 任务栏悬停预览显示歌曲封面（宽屏满尺寸渲染，不缩小 Alt+Tab 预览卡片）
    public bool TaskbarCoverPreview { get; set; } = true;
    public Dictionary<string, DeviceAudioProfile> DeviceAudioProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // WASAPI 独占模式（源码直出，绕过 Windows 混音器，自动匹配歌曲原生采样率）
    public bool AudioExclusiveMode { get; set; } = false;
    // 64 位双精度 10 段浮点均衡器（默认关闭直通）
    public bool EqEnabled { get; set; } = false;
    public string EqPreset { get; set; } = "Flat";
    public double[] EqBands { get; set; } = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    // 64 位 3D 环绕声场与智能响度平衡（默认关闭直通）
    public string SpatialAudioMode { get; set; } = "Off";
    public double SpatialOrbitSpeed { get; set; } = 0.75;
    public double SpatialDepth { get; set; } = 0.70;
    public double SpatialClarity { get; set; } = 0.65;
    public bool LoudnessNormEnabled { get; set; } = false;
    public bool ShowLyricsTranslation { get; set; } = true;
    public bool ShowLyricsRomaji { get; set; } = false;

    // 桌面顶层歌词设置（特调版默认最小化自动开启；标准版默认关闭）
    public bool? DesktopLyricsOnMinimize { get; set; }
    // 鼠标穿透模式（开启后悬停不显示任何按钮/背板，鼠标直接穿透点击底层应用）
    public bool DesktopLyricsClickThrough { get; set; } = false;
    // 桌面歌词是否全局置顶（关闭后不会全局覆盖其他窗口或游戏）
    public bool DesktopLyricsTopmost { get; set; } = true;
    // 桌面歌词“歌词页”模式下是否启用上下歌词渐隐模糊（关闭后完整清晰显示上下全部歌词）
    public bool DesktopLyricsImmersiveFade { get; set; } = true;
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

    // 其余字段均为值类型或字符串。后台序列化只读快照，不访问 UI 线程正在修改的对象。
    internal AppSettings Snapshot()
    {
        var snapshot = (AppSettings)MemberwiseClone();
        snapshot.LastTrack = LastTrack?.Snapshot();
        snapshot.EqBands = DeviceAudioProfile.NormalizeEqBands(EqBands);
        var profilesCopy = new Dictionary<string, DeviceAudioProfile>(StringComparer.OrdinalIgnoreCase);
        if (DeviceAudioProfiles != null)
        {
            foreach (var (key, profile) in DeviceAudioProfiles)
            {
                if (!string.IsNullOrWhiteSpace(key) && profile != null)
                    profilesCopy[key] = profile.Snapshot();
            }
        }
        snapshot.DeviceAudioProfiles = profilesCopy;
        return snapshot;
    }
}

/// <summary>用于持久化“上次播放曲目”的精简快照（JSON 体积 < 400B）。</summary>
public class SavedTrackSnapshot
{
    public long Id { get; set; }
    public long CloudOwnerId { get; set; }
    public long CloudSongId { get; set; }
    public bool IsSyntheticQqId { get; set; }
    public bool HasCloudCatalogMatch { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Netease;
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
    public bool IsLiked { get; set; }

    internal SavedTrackSnapshot Snapshot() => (SavedTrackSnapshot)MemberwiseClone();

    public static SavedTrackSnapshot FromTrack(TrackItem t) => new()
    {
        Id = t.Id,
        CloudOwnerId = t.CloudOwnerId,
        CloudSongId = t.CloudSongId,
        IsSyntheticQqId = t.IsSyntheticQqId,
        HasCloudCatalogMatch = t.HasCloudCatalogMatch,
        Source = t.Source,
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
        Fee = t.Fee,
        IsLiked = t.IsLiked
    };

    public TrackItem ToTrackItem() => new()
    {
        Id = Id,
        CloudOwnerId = CloudOwnerId,
        CloudSongId = CloudSongId,
        IsSyntheticQqId = IsSyntheticQqId,
        HasCloudCatalogMatch = HasCloudCatalogMatch,
        Source = Source,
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
        Fee = Fee,
        IsLiked = IsLiked
    };
}

public class SavedQueueSnapshot
{
    public long LikedPlaylistId { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public string QueueTitle { get; set; } = string.Empty;
    public List<SavedTrackSnapshot> Tracks { get; set; } = [];
}

public static class AppSettingsService
{
    private static readonly string SettingsPath = Path.Combine(AppPaths.DataDirectory, "settings.json");

    public static string DefaultAudioTempCacheDir =>
        Path.Combine(Path.GetTempPath(), "CloudLitePlayer");

    private static volatile string _activeAudioTempCacheDir =
        Path.Combine(Path.GetTempPath(), "CloudLitePlayer");

    /// <summary>当前生效的临时音频缓冲根目录。两个平台各用独立子目录。</summary>
    public static string ActiveAudioTempCacheDir => _activeAudioTempCacheDir;

    public static string SetActiveAudioTempCacheDir(string? customDir)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            try
            {
                string full = Path.GetFullPath(customDir.Trim());
                Directory.CreateDirectory(full);
                _activeAudioTempCacheDir = full;
                return full;
            }
            catch { }
        }
        _activeAudioTempCacheDir = DefaultAudioTempCacheDir;
        try { Directory.CreateDirectory(_activeAudioTempCacheDir); } catch { }
        return _activeAudioTempCacheDir;
    }

    /// <summary>
    /// 清理各平台专属子目录中符合临时文件命名规则的缓冲（同时扫默认目录与自定义目录）。
    /// 绝不触碰自定义根目录中的用户自有文件；正在播放中被锁定的文件安全跳过。
    /// </summary>
    public static int CleanupAllStreamTempFiles(string? customDir = null, IReadOnlySet<string>? protectedPaths = null)
    {
        int removed = 0;
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DefaultAudioTempCacheDir };
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            try { dirs.Add(Path.GetFullPath(customDir.Trim())); } catch { }
        }
        if (!string.IsNullOrWhiteSpace(_activeAudioTempCacheDir))
            dirs.Add(_activeAudioTempCacheDir);

        foreach (var dir in dirs)
        {
            removed += StreamTempStore.Inspect(dir, MusicSource.Netease, DateTime.MaxValue, protectedPaths).Removed;
            removed += StreamTempStore.Inspect(dir, MusicSource.QQ, DateTime.MaxValue, protectedPaths).Removed;
        }
        return removed;
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                var normalizedProfiles = new Dictionary<string, DeviceAudioProfile>(StringComparer.OrdinalIgnoreCase);
                if (loaded.DeviceAudioProfiles != null)
                {
                    foreach (var (key, profile) in loaded.DeviceAudioProfiles)
                    {
                        if (!string.IsNullOrWhiteSpace(key) && profile != null)
                            normalizedProfiles[key.Trim()] = profile.Snapshot();
                    }
                }
                loaded.DeviceAudioProfiles = normalizedProfiles;
                loaded.EqBands = DeviceAudioProfile.NormalizeEqBands(loaded.EqBands);
                if (!loaded.LyricsBgStyleUserCustomized &&
                    string.Equals(loaded.LyricsBackgroundStyle, "CinematicCover", StringComparison.OrdinalIgnoreCase))
                {
                    loaded.LyricsBackgroundStyle = "EditorialTone";
                }
                return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    private static readonly object SaveLock = new();
    private static readonly object PendingLock = new();
    private static AppSettings? _pendingSettings;
    private static bool _writerRunning;

    public static void Save(AppSettings settings)
    {
        lock (SaveLock)
        {
            // 退出时的同步保存优先，旧的排队快照不得覆盖它。
            lock (PendingLock) _pendingSettings = null;
            WriteSettings(settings);
        }
    }

    public static void SaveAsync(AppSettings settings)
    {
        lock (PendingLock)
        {
            _pendingSettings = settings.Snapshot();
            if (_writerRunning) return;
            _writerRunning = true;
        }
        _ = Task.Run(() =>
        {
            while (true)
            {
                lock (SaveLock)
                {
                    AppSettings next;
                    lock (PendingLock)
                    {
                        if (_pendingSettings == null)
                        {
                            _writerRunning = false;
                            return;
                        }
                        next = _pendingSettings;
                        _pendingSettings = null;
                    }
                    WriteSettings(next);
                }
            }
        });
    }

    private static void WriteSettings(AppSettings settings)
    {
        string staging = SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(settings));
            File.Move(staging, SettingsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Settings", ex.GetType().Name);
        }
    }

    private static readonly string LastQueuePath = Path.Combine(AppPaths.DataDirectory, "last_queue.json");

    private const int MaxSavedTracks = 500;

    public static void ClearLastQueue()
    {
        try
        {
            if (File.Exists(LastQueuePath))
                File.Delete(LastQueuePath);
        }
        catch { }
    }

    public static TrackItem[] CaptureQueue(IReadOnlyList<TrackItem> queue, long activeTrackId, MusicSource? activeSource = null)
    {
        int count = Math.Min(queue.Count, MaxSavedTracks);
        int start = 0;
        if (queue.Count > count)
        {
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].Id != activeTrackId || (activeSource != null && queue[i].Source != activeSource)) continue;
                start = Math.Clamp(i - 100, 0, queue.Count - count);
                break;
            }
        }
        var snapshot = new TrackItem[count];
        for (int i = 0; i < count; i++) snapshot[i] = queue[start + i];
        return snapshot;
    }

    public static void SaveLastQueue(string sourceName, IReadOnlyList<TrackItem> queue, long activeTrackId, long likedPlaylistId = 0, string queueTitle = "", MusicSource? activeSource = null)
    {
        try
        {
            if (queue == null || queue.Count == 0) return;

            if (queue.Count > MaxSavedTracks) queue = CaptureQueue(queue, activeTrackId, activeSource);
            int count = queue.Count;
            var list = new List<SavedTrackSnapshot>(count);
            for (int i = 0; i < count; i++)
                list.Add(SavedTrackSnapshot.FromTrack(queue[i]));

            var payload = new SavedQueueSnapshot
            {
                LikedPlaylistId = likedPlaylistId,
                SourceName = sourceName ?? string.Empty,
                QueueTitle = queueTitle ?? string.Empty,
                Tracks = list
            };

            var dir = Path.GetDirectoryName(LastQueuePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(LastQueuePath, JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public static (string SourceName, List<TrackItem> Tracks, long LikedPlaylistId, string QueueTitle) LoadLastQueue()
    {
        try
        {
            if (!File.Exists(LastQueuePath))
                return (string.Empty, [], 0, string.Empty);
            var json = File.ReadAllText(LastQueuePath);
            var payload = JsonSerializer.Deserialize<SavedQueueSnapshot>(json);
            if (payload?.Tracks == null || payload.Tracks.Count == 0)
                return (string.Empty, [], 0, string.Empty);
            return (payload.SourceName ?? string.Empty, payload.Tracks.Select(t => t.ToTrackItem()).ToList(), payload.LikedPlaylistId, payload.QueueTitle ?? string.Empty);
        }
        catch
        {
            return (string.Empty, [], 0, string.Empty);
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

    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "PureTune";

    /// <summary>读取 Windows 注册表 HKCU\...\Run 中实际的开机自启状态。</summary>
    public static bool IsLaunchAtStartupEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
            return !string.IsNullOrWhiteSpace(key?.GetValue(StartupValueName) as string);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取 Windows 注册表 HKCU\...\Run 中实际的是否静默自启状态（带 --silent 参数）。</summary>
    public static bool IsLaunchAtStartupSilent()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val) &&
                   val.Contains("--silent", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>开启或关闭开机自启（关闭时彻底删除注册表项，并校验结果）。</summary>
    public static bool SetLaunchAtStartup(bool enabled, bool silent = false)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true)
                ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(StartupRunKeyPath, writable: true);
            if (key == null)
                return false;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return false;
                string cmd = silent ? $"\"{exePath}\" --silent" : $"\"{exePath}\"";
                key.SetValue(StartupValueName, cmd);

                return IsLaunchAtStartupEnabled() && (IsLaunchAtStartupSilent() == silent);
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);

                return !IsLaunchAtStartupEnabled();
            }
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);
}
