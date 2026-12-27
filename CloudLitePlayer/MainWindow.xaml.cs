using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Effects;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow : Window
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private readonly NeteaseApiClient _api;
    private readonly AudioPlayerService _player = new();
    private readonly ImageCacheService _imageCache = new();
    private readonly TaskbarPreviewService _taskbarPreview;
    private readonly PlaybackRevisions _playbackRevisions = new();
    private int _prefetchRevision; // 队列、播放模式或当前曲目变化；音质失效按源记录。
    private long _observedNeteaseSessionRevision;
    private readonly QQMusicApiClient _qq;
    private readonly LocalMusicService _localMusic = new();
    // Browsing source; the queue dispatches by each track’s source.
    private MusicSource _activeSource = MusicSource.Netease;
    private readonly DispatcherTimer _memoryTrimTimer;
    private readonly DispatcherTimer _fullscreenWatchTimer;
    private readonly char[] _fgClassBuf = new char[64];
    private bool _isOccludedByFullscreenApp;
    private bool _isInLowPowerBackground;
    private TrayIconService? _trayIcon;
    private GlobalHotkeyService? _globalHotkeys;
    private HotkeyAction? _recordingHotkeyAction;
    private uint _showInstanceMsg;
    private bool _isHiddenToTray;
    private bool _isReallyExiting;
    private DateTime _lastUserInputUtc = DateTime.UtcNow;
    private AppSettings _settings = new();
    private AmbientPalette _lastCoverPalette = new();
    private bool _initializingSettings = true;

    private readonly ObservableCollection<PlaylistItem> _userPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _createdPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _favPlaylists = [];
    private readonly ObservableCollection<AlbumItem> _collectedAlbums = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylistsRow2 = [];
    private readonly ObservableCollection<PlaylistItem> _topLists = [];
    private readonly ObservableCollection<TrackItem> _newSongs = [];
    private readonly ObservableCollection<TrackItem> _artistTopSongs9 = [];
    private readonly ObservableCollection<AlbumItem> _artistAlbums = [];
    // 曲目列表整批替换（List + 重新赋 ItemsSource），而不是对 ObservableCollection 逐个 Add：
    // 上千首歌逐个 Add 会触发上千次 CollectionChanged，切页时肉眼可见地卡。
    private List<TrackItem> _currentTracks = [];
    private List<TrackItem> _allTracksInView = [];
    private List<TrackItem> _currentArtistAllHotSongs = [];
    private AlbumItem? _currentArtistLatestAlbum;
    private long _currentArtistId;
    private bool _currentArtistFollowed;
    private string _currentArtistMid = string.Empty;
    private bool _currentArtistIsQQ;
    private string _currentArtistBrief = string.Empty;
    private string _currentArtistName = string.Empty;
    private string _currentArtistAvatar = string.Empty;
    private CancellationTokenSource? _suggestCts;

    // 最近播放记录（持久化到本地 JSON，0ms 秒开，支持跨音源）
    private List<TrackItem> _recentTracks = [];
    private static string RecentTracksPath => Path.Combine(AppPaths.DataDirectory, "recent_tracks.json");

    // QQ 音乐"我喜欢"的曲目 mid 集合，用来点亮收藏红心（网易云的 _likedSongIds 只对网易云有效）
    private readonly HashSet<string> _qqLikedExternalIds = [];

    // Navigation history stack & collapsible sidebar state
    private readonly Stack<Func<Task>> _navHistory = new();
    private Func<Task>? _currentNavAction;
    private bool _isNavigatingBack;
    private int _sidebarLoadingGen;
    private bool _isSidebarLoading;
    private bool _isHeartbeatQueueActive;
    private int _heartbeatGeneration, _qqHeartbeatPage;
    private IReadOnlyList<TrackItem>? _heartbeatQueue;
    private readonly HashSet<long> _qqHeartSeeds = [];
    private static long QqSongId(TrackItem t) =>
        t.Source == MusicSource.QQ && !t.IsSyntheticQqId && t.Id is < 0 and > long.MinValue ? -t.Id : 0;

    private PlayMode _globalPlayMode = PlayMode.Sequential;
    private bool _installingHeartbeat;

    private bool CanUseHeartbeatMode(TrackItem? track)
    {
        if (track == null || track.Source == MusicSource.Local || track.CloudSongId > 0 || track.CloudOwnerId > 0) return false;
        if (_isHeartbeatQueueActive && ReferenceEquals(_heartbeatQueue, _player.Queue))
            return track.Source == (_qqHeartbeatPage > 0 ? MusicSource.QQ : MusicSource.Netease);
        return track.Source == MusicSource.QQ ? _player.LikedPlaylistId == -1 : _player.LikedPlaylistId > 0;
    }

    private void ResetHeartbeat()
    {
        _heartbeatGeneration++;
        _isHeartbeatQueueActive = _isFetchingHeartbeatBatch = false;
        _heartbeatQueue = null;
        _qqHeartbeatPage = 0;
        _heartbeatPlaylistId = _heartbeatLastSeedSongId = 0;
    }

    private void RestoreGlobalMode()
    {
        ResetHeartbeat();
        _player.Mode = _globalPlayMode;
        UpdatePlayModeVisual();
        if (_isQueueOpen) RefreshQueueList();
    }

    private const int ModeSettleMs = 1500;
    private readonly DispatcherTimer _modeSaveTimer = new();
    private long _modeChangedAt;

    // The button and playback react immediately. Only a settled regular mode becomes the default.
    private void SelectRegularMode(PlayMode mode)
    {
        bool unchanged = _player.Mode == mode;
        ResetHeartbeat();
        _player.Mode = mode;
        UpdatePlayModeVisual();
        if (_isQueueOpen) RefreshQueueList();
        if (unchanged && _modeSaveTimer.IsEnabled) return;
        _modeSaveTimer.Stop();
        if (mode == _globalPlayMode) return;
        _modeSaveTimer.Interval = TimeSpan.FromMilliseconds(ModeSettleMs);
        _modeChangedAt = Stopwatch.GetTimestamp();
        _modeSaveTimer.Start();
    }

    private void CommitSettledMode()
    {
        if (!_modeSaveTimer.IsEnabled) return;
        double remaining = ModeSettleMs - Stopwatch.GetElapsedTime(_modeChangedAt).TotalMilliseconds;
        if (remaining > 0)
        {
            _modeSaveTimer.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(remaining));
            return;
        }
        _modeSaveTimer.Stop();
        if (_player.Mode is not (PlayMode.Sequential or PlayMode.SingleLoop or PlayMode.Shuffle)) return;
        _globalPlayMode = _player.Mode;
        _settings.LastPlayMode = (int)_globalPlayMode;
        AppSettingsService.SaveAsync(_settings);
    }

    private void CheckHeartbeatTrack(TrackItem? track)
    {
        if (_installingHeartbeat || _player.Mode != PlayMode.Heartbeat) return;
        if (!ReferenceEquals(_heartbeatQueue, _player.Queue) || !CanUseHeartbeatMode(track))
            RestoreGlobalMode();
    }

    private long _heartbeatPlaylistId;
    private long _heartbeatLastSeedSongId;
    private bool _isFetchingHeartbeatBatch;
    private List<LyricLine> _lyrics = [];
    private readonly LyricDisplayState _lyricDisplayState = new();
    private bool _lyricsBound;
    private TrackKey? _lastUiTrackId;
    private readonly Dictionary<string, List<TrackItem>> _playlistMemoryCache = new();
    private HashSet<long> _likedSongIds = [];
    private string _activeViewKey = string.Empty;
    private long _currentSourcePlaylistId, _queuePlaylistId, _listeningPlaylistId, _listeningOwner;
    private bool _waitingToRecordRecent;
    private int _recentSaveRevision;
    private readonly object _recentSaveLock = new();
    private string _queueSourceName = string.Empty;
    private TrackKey? _scrobbledTrackId;
    private bool _currentPlaySessionScrobbled;
    private double _currentPlayRealSeconds;
    private TimeSpan _lastPlayPosSample;
    private long _lastPlaySampleTickMs;
    private (MusicSource Source, long Id) _playSampleTrack;
    private double _wallPlayAccumulatedSeconds;
    private long _wallPlayRunningSinceMs;
    private bool _playSawBackgroundSuspend;

    private void ResetPlaytimeSession(TrackItem? track)
    {
        _scrobbledTrackId = null;
        _currentPlaySessionScrobbled = false;
        _currentPlayRealSeconds = 0;
        _lastPlayPosSample = TimeSpan.Zero;
        _lastPlaySampleTickMs = Environment.TickCount64;
        _playSampleTrack = track != null ? (track.Source, track.Id) : default;
        _wallPlayAccumulatedSeconds = 0;
        _wallPlayRunningSinceMs = _player.IsPlaying ? Environment.TickCount64 : 0;
        _playSawBackgroundSuspend = _isInLowPowerBackground && !IsDesktopLyricsEnabled;
    }

    private double GetEffectivePlayedSeconds()
    {
        double wall = _wallPlayAccumulatedSeconds;
        if (_wallPlayRunningSinceMs > 0)
            wall += Math.Max(0, (Environment.TickCount64 - _wallPlayRunningSinceMs) / 1000.0);
        // 前台/桌面歌词开启时以真实自然推进秒数为准（拒绝拖动与卡顿虚高）；
        // 若期间因最小化且关闭桌面歌词挂起了 50ms tick，则以真实播放壁钟时长补足。
        return _playSawBackgroundSuspend ? Math.Max(_currentPlayRealSeconds, wall) : _currentPlayRealSeconds;
    }

    private bool IsPreviewSnippet(TrackItem track) =>
        track.DurationMs > 60000 && _player.Duration.TotalSeconds is > 0 and <= 35.0;

    private bool CanScrobbleNeteaseTrack(TrackItem? track) =>
        track is { Source: MusicSource.Netease, Id: > 0, CloudSongId: <= 0, CloudOwnerId: <= 0 } && !IsPreviewSnippet(track);

    private bool _isDraggingSlider;
    private double _currentProgressRatio;
    private bool _isLyricsViewOpen;
    private bool _isLyricsFullscreen;
    private WindowState _preFullscreenWindowState = WindowState.Normal;
    private Rect _preFullscreenBounds = Rect.Empty;
    private bool _isImmersiveIdle;
    private int _activeLyricIndex = -1;
    private DesktopLyricsWindow? _desktopLyricsWindow;
    private int _desktopLyricIndex = -1;
    private readonly DispatcherTimer _idleHideTimer;
    private Point _lastMousePos;

    private bool _isRenderHooked;

    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _playTrackCts;
    private TrackItem? _pendingResumeTrack;
    private double _pendingResumeSeconds;
    private long _lastProgressSaveTickMs;
    private (long Revision, TrackKey Active, string Name, long LikedPlaylistId)? _lastSavedQueue;
    private SmtcService? _smtc;

    // 共享冻结缓动函数：避免每次动画在 UI 线程分配新对象，同时允许 WPF 合成线程走零拷贝快速路径
    private static readonly CubicEase SharedEaseOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SharedEaseInOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly CubicEase SharedEaseInCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });
    private static readonly QuarticEase SharedEaseOutQuart = FreezeEase(new QuarticEase { EasingMode = EasingMode.EaseOut });
    private static readonly SineEase SharedSineOut = FreezeEase(new SineEase { EasingMode = EasingMode.EaseOut });
    private static readonly SineEase SharedSineInOut = FreezeEase(new SineEase { EasingMode = EasingMode.EaseInOut });
    private static readonly DoubleAnimation ImageFade300 = FreezeEase(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = SharedEaseOutCubic });
    private static readonly DoubleAnimation ImageFade260 = FreezeEase(new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = SharedEaseOutCubic });
    private static readonly ExponentialEase SharedEaseOutExpo = FreezeEase(new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 });
    private static readonly BackEase SharedBackEaseOut = FreezeEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 });

    // 冻结画刷单例：消除高频交互/切歌/弹窗时的非冻结 Freezable 堆分配与合成器订阅开销
    private static readonly SolidColorBrush BrushLikeRed = FreezeBrush(Color.FromRgb(255, 55, 95));
    private static readonly SolidColorBrush BrushLikeIdleWhite = FreezeBrush(Color.FromArgb(232, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOnBg = FreezeBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOnBorder = FreezeBrush(Color.FromArgb(135, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBg = FreezeBrush(Color.FromArgb(20, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBorder = FreezeBrush(Color.FromArgb(44, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffFg = FreezeBrush(Color.FromArgb(148, 255, 255, 255));
    private static readonly SolidColorBrush BrushNeteaseRed = FreezeBrush(Color.FromRgb(250, 45, 72));
    private static readonly SolidColorBrush BrushNeteaseRedBg = FreezeBrush(Color.FromArgb(40, 250, 45, 72));
    private static readonly SolidColorBrush BrushQQGreen = FreezeBrush(Color.FromRgb(49, 194, 124));
    private static readonly SolidColorBrush BrushQQGreenBg = FreezeBrush(Color.FromArgb(42, 49, 194, 124));
    private static readonly SolidColorBrush BrushVipGold = FreezeBrush(Color.FromRgb(229, 181, 92));
    private static readonly SolidColorBrush BrushVipGoldBg = FreezeBrush(Color.FromArgb(42, 229, 181, 92));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T FreezeEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    // --- 2026-12 优化：内存裁剪 / 并发导航 / 过滤防抖 / 上报收尾 ---
    private int _memoryTrimming;                 // 0 = 空闲，1 = 已有一个裁剪任务在跑
    private int _loadingGeneration;              // LoadingOverlay 代际，防止旧请求关掉新请求的遮罩
    private CancellationTokenSource? _filterCts; // 过滤框防抖
    private CancellationTokenSource? _searchCts; // 搜索请求取消（防止连续回车旧结果覆盖）
    private bool _skeletonActive;                // 骨架屏是否正在展示
    private int _neteaseDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 120;
    private int _qqDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 84;
    private bool _refreshingDiscoverRow2;
    private readonly List<Task> _pendingReports = [];
    private int _lastProgressSecond = -1;
    private long _lastDurationSecond = -1;
    private bool _ambientPaused;
    private readonly bool _startSilentToTray;

    public MainWindow(bool startSilentToTray = false)
        : this(new NeteaseApiClient(), new QQMusicApiClient(), startSilentToTray) { }

    internal MainWindow(NeteaseApiClient api, QQMusicApiClient qq, bool startSilentToTray = false)
    {
        _api = api;
        _qq = qq;
        _startSilentToTray = startSilentToTray;
        AsyncImage.CacheService = _imageCache;
        InitializeComponent();
        _modeSaveTimer.Tick += (_, _) => CommitSettledMode();
        _lyricViewport = new LyricViewport(LyricsScrollViewer, LyricsItemsControl, 410);
        LyricsScrollViewer.ScrollChanged += (_, args) =>
        {
            if (args.VerticalChange != 0) _pendingLyricOffset = null;
        };
        _browseTimer.Tick += (_, _) => EndLyricBrowse(true);
        if (_startSilentToTray)
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            Opacity = 0;
        }
        _taskbarPreview = new TaskbarPreviewService(this,
            () => PrevBtn_Click(this, new RoutedEventArgs()),
            () => PlayPauseBtn_Click(this, new RoutedEventArgs()),
            () => NextBtn_Click(this, new RoutedEventArgs()),
            coverPreviewEnabled: _settings.TaskbarCoverPreview);

        UserPlaylistsList.ItemsSource = _createdPlaylists;
        if (CompactPlaylistsList != null)
            CompactPlaylistsList.ItemsSource = _createdPlaylists;
        if (CompactFavPlaylistsList != null)
            CompactFavPlaylistsList.ItemsSource = _favPlaylists;
        if (CompactFavAlbumsList != null)
            CompactFavAlbumsList.ItemsSource = _collectedAlbums;
        FavPlaylistsList.ItemsSource = _favPlaylists;
        FavAlbumsList.ItemsSource = _collectedAlbums;
        DiscoverPlaylistsGrid.ItemsSource = _discoverPlaylists;
        DiscoverPlaylistsRow2Grid.ItemsSource = _discoverPlaylistsRow2;
        TopListsGrid.ItemsSource = _topLists;
        NewSongsGrid.ItemsSource = _newSongs;
        ArtistTopSongsGrid.ItemsSource = _artistTopSongs9;
        ArtistAlbumsGrid.ItemsSource = _artistAlbums;
        TracksListBox.ItemsSource = _currentTracks;
        LyricsItemsControl.ItemsSource = null;

        ApplyAntiBandingDither();
        UpdateDiscoverGreeting(null);
        UpdateSourceVisuals();
        UpdateLyricsTranslationVisual();
        if (QQCookieStatusText != null)
            QQCookieStatusText.Text = _qq.HasCookie ? "QQ 音乐：Cookie 已保存" : "QQ 音乐：尚未配置 Cookie";

        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource src)
            {
                src.AddHook(WndProcHook);
                _trayIcon = new TrayIconService(src.Handle, () => _player.IsPlaying);
                _trayIcon.RestoreRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
                _trayIcon.PlayPauseRequested += () => Dispatcher.BeginInvoke(() => PlayPauseBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.NextTrackRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitFromTray);
                _trayIcon.ReadOptions = () => (AudioSpatialDsp.ParseMode(_settings.SpatialAudioMode) == SpatialAudioMode.Wide3D,
                    IsDesktopLyricsEnabled, _sleepChoice);
                _trayIcon.PreviousTrackRequested += () => Dispatcher.BeginInvoke(() => PrevBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.SpatialRequested += () => Dispatcher.BeginInvoke(ToggleTraySpatial);
                _trayIcon.LyricsRequested += () => Dispatcher.BeginInvoke(() => DesktopLyricsToggleBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.SleepRequested += choice => Dispatcher.BeginInvoke(() => SetSleep(choice));
                _trayIcon.Show("PureTune");
                if (_startSilentToTray)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                    {
                        HideToTray();
                        Opacity = 1;
                    });
                }

                _globalHotkeys = new GlobalHotkeyService(src.Handle);
                _globalHotkeys.HotkeyPressed += action => Dispatcher.BeginInvoke(() => HandleGlobalHotkeyAction(action));
                ApplyGlobalHotkeys(showConflictToast: false);

                _smtc = new SmtcService();
                if (_smtc.Initialize(src.Handle))
                {
                    _smtc.PlayRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (_pendingResumeTrack != null || !_player.IsPlaying)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.PauseRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (_player.IsPlaying)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.NextRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                    _smtc.PreviousRequested += () => Dispatcher.BeginInvoke(() => PrevBtn_Click(this, new RoutedEventArgs()));
                }

                _showInstanceMsg = App.RegisterWindowMessageW(App.ShowInstanceMessageName);
                ApplyGlassMaterialStyling();
            }
            if (Application.Current != null)
                Application.Current.SessionEnding += OnSessionEnding;
        };

        SearchBox.TextChanged += async (_, _) =>
        {
            var kw = SearchBox.Text;
            bool empty = string.IsNullOrEmpty(kw);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            await TriggerSearchSuggestAsync(kw);
        };

        _observedNeteaseSessionRevision = _api.SessionRevision;
        _api.SessionChanged += OnNeteaseSessionChanged;
        _player.TrackChanged += track =>
        {
            _listeningOwner = track.Source == MusicSource.Netease ? _api.CurrentUser.UserId : 0;
            _listeningPlaylistId = _queuePlaylistId;
            _waitingToRecordRecent = true;
            OnTrackChanged(track);
        };
        _player.TrackFinished += OnTrackFinished;
        _player.PlayStateChanged += OnPlayStateChanged;
        _player.PositionUpdated += OnPositionUpdated;
        _player.PlaybackError += msg => Dispatcher.Invoke(() => ShowToast($"播放失败：{msg}"));
        _player.RequestPlayTrack += track => Dispatcher.Invoke(async () =>
            await PlayTrackAsync(track, _player.GetResumePosition(track)?.TotalSeconds ?? 0));
        _player.GaplessTrackAdvanced += track => Dispatcher.Invoke(async () => await OnGaplessTrackAdvancedAsync(track));
        _player.RequestNextPrefetch += next => Dispatcher.Invoke(async () => await PrefetchNextTrackWithSkipAsync(next));
        _player.PlaybackOrderChanged += OnPlaybackOrderChanged;
        _player.StreamReconnectRequested += (track, resumePos) => Dispatcher.Invoke(async () => await ReconnectCurrentTrackAsync(track, resumePos));

        _player.SleepTrackFinished += SleepTrackFinished;
        RefreshSleepStatus();
        Loaded += MainWindow_Loaded;
        LocationChanged += (_, _) =>
        {
            RefreshCurrentMonitorHz();
            RecordNormalWindowBoundsIfValid();
        };
        DpiChanged += (_, _) =>
        {
            RefreshCurrentMonitorHz(force: true);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshArtworkForDpi);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, SyncPillOpticsSize);
        };
        Deactivated += (_, _) =>
        {
            SetImmersiveCursorHidden(false);
            SetLiveVisualBrushActive(false);
            // 仅失焦但窗口仍可见时，保持歌词跟随、逐字高亮与呼吸动效继续运转；
            // 真正最小化/隐藏托盘/被全屏游戏覆盖时由 UpdateLowPowerBackgroundState 统一休眠。
        };
        Closed += (_, _) => { SuspendImmersiveMotion(); SetLiveVisualBrushActive(false); };
        PlayerPillLiveRefractHost.SizeChanged += (_, _) => SyncPillOpticsSize();

        _idleHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _idleHideTimer.Tick += (_, _) =>
        {
            _idleHideTimer.Stop();
            if (_isLyricsViewOpen && !_isDraggingSlider && !HasOpenOverlayOrPopup() && ShouldAutoHideImmersiveControlsNow)
            {
                SetImmersiveIdleState(true);
            }
        };

        // 常规回收交给运行时。只有高内存压力且窗口闲置时才主动清理。
        _memoryTrimTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(45)
        };
        _memoryTrimTimer.Tick += (_, _) =>
        {
            TryTrimWhenIdle();
            MaybeCheckQqSessionRefresh();
        };


        // 每 2 秒极轻量检测一次前台是否有游戏/浏览器进入全屏（<0.02ms，零分配），
        // 只要全屏应用遮挡了播放器，即使未手动点最小化也自动切入低功耗瘦身模式（8-20MB / <0.5% CPU）
        _fullscreenWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _fullscreenWatchTimer.Tick += (_, _) => CheckFullscreenOcclusion();
        SyncWindowTimers();

        PreviewMouseDown += Window_PreviewMouseDown;
        PreviewMouseWheel += Window_PreviewMouseWheel;
        PreviewKeyDown += Window_PreviewKeyDown;

        LoadAndApplySettings();
    }

    private void LoadAndApplySettings()
    {
        _initializingSettings = true;
        _settings = AppSettingsService.Load();
        AppSettingsService.SetActiveAudioTempCacheDir(_settings.CustomTempCacheDir);

        // 记忆上次使用的音源账号：在 _settings 从磁盘加载完成后立即恢复上次音源与对应音质
        if (string.Equals(_settings.LastMusicSource, "QQ", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(_settings.LastMusicSource) && _qq.HasCookie && !_api.CurrentUser.IsLoggedIn))
        {
            _activeSource = MusicSource.QQ;
        }
        else
        {
            _activeSource = MusicSource.Netease;
        }
        _player.Quality = GetPreferredQuality(_activeSource);
        _player.PauseFadeMs = _settings.PauseFadeMs;
        _player.SetPreferredOutputDevice(_settings.PreferredAudioDeviceName);
        _taskbarPreview.SetCoverPreviewEnabled(_settings.TaskbarCoverPreview);
        InitializeAudioHiFiSettings();
        UpdateSourceVisuals();
        UpdateQualityBadgeTexts();

        _settings.UltraLowMemoryMode = false;
        _settings.EnableAmbientMotion = true;
        ChkLyricBlur.IsChecked = _settings.EnableLyricBlur;
        ChkCloseToTray.IsChecked = _settings.CloseToTray;
        if (ChkWordByWordLyrics != null)
            ChkWordByWordLyrics.IsChecked = _settings.EnableWordByWordLyrics;
        UpdateWordByWordButtonVisual();
        if (ChkCoverAmbientOnHome != null)
            ChkCoverAmbientOnHome.IsChecked = _settings.CoverAmbientOnHome;
        if (ChkCrystalGlassMode != null)
            ChkCrystalGlassMode.IsChecked = _settings.CrystalGlassMode;
        if (ChkCoverRhythm != null)
            ChkCoverRhythm.IsChecked = _settings.EnableCoverRhythm;
        if (ChkLyricsVisualizer != null)
            ChkLyricsVisualizer.IsChecked = _settings.EnableLyricsVisualizer;
        if (ChkAutoHideMaster != null)
            ChkAutoHideMaster.IsChecked = _settings.AutoHideImmersiveControls;
        if (ChkAutoHideLyrics != null)
            ChkAutoHideLyrics.IsChecked = _settings.AutoHideOnLyricsPage;
        if (ChkAutoHideCoverFocus != null)
            ChkAutoHideCoverFocus.IsChecked = _settings.AutoHideOnCoverFocusPage;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.Visibility = _settings.AutoHideImmersiveControls ? Visibility.Visible : Visibility.Collapsed;
        if (ChkGlobalHotkeys != null)
            ChkGlobalHotkeys.IsChecked = _settings.EnableGlobalHotkeys;
        UpdateGlobalHotkeyVisuals();
        SetSidebarCollapsed(_settings.IsSidebarCollapsed, animate: false);
        InitLyricsVisualizerBars();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;
        DesktopLyricsToggleBtn.Visibility = Visibility.Visible;
        UpdateDesktopLyricsToggleVisual();

        UpdateQualityBadgeTexts();
        CurrentFpsText.Text = FormatFpsStatusText(_settings.TargetFps);
        ApplyAmbientFrameRate(_settings.TargetFps);
        // 首次启动且用户未手动改过玻璃强度时，默认使用纯质极简无玻璃（零 GPU 开销，可随时在设置切换为标准/强）
        if (!_settings.GlassQualityUserCustomized)
        {
            _settings.GlassIntensity = "Off";
        }
        else if (string.Equals(_settings.GlassIntensity, "Strong", StringComparison.OrdinalIgnoreCase))
        {
            _settings.GlassIntensity = "High";
        }

        ApplyThemePreset(_settings.ThemePreset, save: false);
        ApplyLyricsBackgroundStyleVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();
        UpdateTempCacheDirUi();

        // 恢复上次记忆的音量与静音状态（静音时滑块视觉归零，取消静音立即还原记忆音量）
        double savedVol = Math.Clamp(_settings.Volume, 0.0, 1.0);
        double visualVol = _settings.IsMuted ? 0.0 : savedVol;
        _player.Volume = savedVol;
        _player.IsMuted = _settings.IsMuted;
        SetVolumeVisualImmediate(visualVol);
        UpdateMuteGlyph();

        _initializingSettings = false;
    }

    private int _monitorRefreshHz = AppSettingsService.GetMonitorRefreshRate();
    private IntPtr _currentMonitorHandle;

    private void RefreshCurrentMonitorHz(bool force = false)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            // 同屏拖动时直接指针比对短路返回（< 1 微秒，零内存分配、零驱动查询）
            IntPtr hMon = AppSettingsService.GetMonitorHandleForWindow(hwnd);
            if (!force && hMon != IntPtr.Zero && hMon == _currentMonitorHandle)
                return;

            _currentMonitorHandle = hMon;
            int hz = AppSettingsService.GetMonitorRefreshRateForHandle(hMon);
            if (hz != _monitorRefreshHz || force)
            {
                _monitorRefreshHz = hz;
                if (CurrentFpsText != null)
                    CurrentFpsText.Text = FormatFpsStatusText(_settings.TargetFps);
                if (_settings.TargetFps <= 0)
                    ApplyAmbientFrameRate(_settings.TargetFps);
            }
        }
        catch { }
    }

    private int EffectiveAnimationFps => _settings.TargetFps switch
    {
        30 => 30,
        60 => 60,
        120 => 120,
        _ => _monitorRefreshHz
    };

    private string FormatFpsStatusText(int fps) => fps switch
    {
        30 => "当前刷新率：30 Hz（极致省电）",
        60 => "当前刷新率：60 Hz（标准均衡）",
        120 => "当前刷新率：120 Hz（高刷流畅）",
        _ => $"当前刷新率：垂直同步（{_monitorRefreshHz} Hz）"
    };

    private void ApplyAmbientFrameRate(int fps)
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            int eff = fps switch { 30 => 20, 60 => 30, 120 => 45, _ => Math.Clamp(_monitorRefreshHz / 2, 30, 60) };
            Timeline.SetDesiredFrameRate(sb, eff);
        }
    }

    private void ApplyAntiBandingDither()
    {
        // 128x128 monochrome noise tile (~64KB RAM) eliminates 8-bit dark gradient banding / ripples
        const int size = 128;
        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[size * size * 4];
        var rng = new Random(2026);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte v = (byte)rng.Next(0, 256);
            pixels[i] = v;
            pixels[i + 1] = v;
            pixels[i + 2] = v;
            pixels[i + 3] = 255;
        }
        bmp.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bmp.Freeze();

        var tile = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, size, size),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        tile.Freeze();

        ShellDitherLayer.Background = tile;
        LyricsDitherLayer.Background = tile;
    }

    private void UpdateDiscoverGreeting(string? nickname)
    {
        var now = DateTime.Now;
        string[] weekDays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
        string dateLabel = $"{now.Month}月{now.Day}日 {weekDays[(int)now.DayOfWeek]}";
        DiscoverDateText.Text = dateLabel;

        string hello = now.Hour switch
        {
            < 6 => "夜深了",
            < 11 => "早上好",
            < 14 => "中午好",
            < 18 => "下午好",
            _ => "晚上好"
        };
        DiscoverGreetingText.Text = string.IsNullOrWhiteSpace(nickname) ? $"{hello}，音乐探索者" : $"{hello}，{nickname}";
    }

    private readonly LatestFileWriter _queueWriter = new();
    private readonly LatestFileWriter _startupWriter = new();
    private UserProfile? _cachedUser;

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        RefreshCurrentMonitorHz(force: true);
        UpdateTopBarCompactLayout();
        _ = Task.Delay(450).ContinueWith(_ => Dispatcher.BeginInvoke(MaybeShowWhatsNewModal));
        _ = CheckForUpdatesAsync(silentIfUpToDateOrError: true, initialDelayMs: 4000);
        var source = _activeSource;
        var revision = _transportRevision;
        _activeViewKey = "discover";
        _currentNavAction = LoadDiscoverAsync;
        UpdateNavIndicators();
        var saved = (PlayMode)_settings.LastPlayMode;
        _globalPlayMode = saved is PlayMode.SingleLoop or PlayMode.Shuffle ? saved : PlayMode.Sequential;
        _settings.LastPlayMode = (int)_globalPlayMode;
        _player.Mode = _globalPlayMode;
        UpdatePlayModeVisual();
        try
        {
            var (cached, queue, recent) = await Task.Run(() =>
                (LocalCacheService.Load(), AppSettingsService.LoadLastQueue(), LoadRecentTracksFromDisk()));
            if (_recentSaveRevision == 0) _recentTracks = recent;
            if (_isReallyExiting || _activeSource != source) return;
            _cachedUser = cached?.User;
            if (_player.CurrentTrack == null && _transportRevision == revision && _startingTrackCts == null)
            {
                RestoreLastPlaybackState(queue, cached);
                RestoreLastPlayedTrack(cached);
            }
            if (IsDesktopLyricsEnabled) ShowDesktopLyricsWindow();
            if (_activeViewKey != "discover")
            {
                await RefreshAccountPanelAsync();
                return;
            }
            await LoadInitialDataAsync(cached);
        }
        catch (Exception ex)
        {
            ShowToast($"启动加载失败：{ex.Message}");
        }
    }

    private async Task LoadInitialDataAsync(StartupCacheData? cached)
    {
        // QQ 音乐如果留着登录票据，启动时先把昵称/头像准备好（本地有缓存就零网络）
        if (_qq.HasCookie)
            _ = _qq.LoadProfileAsync();

        if (_activeSource == MusicSource.QQ)
        {
            ViewTitleText.Text = "QQ 音乐";
            ViewSubtitleText.Text = "为你精选 QQ 音乐的热歌与新碟";

            _currentNavAction = LoadDiscoverAsync;
            int sidebarGen = BeginSidebarLibraryLoading("正在同步 QQ 音乐歌单...");
            var qqAccountTask = RefreshAccountPanelAsync(sidebarLoadingGen: sidebarGen);
            var qqDiscoverTask = RefreshDiscoverInBackgroundAsync(showSpinner: true);
            await Task.WhenAll(qqAccountTask, qqDiscoverTask);

            return;
        }

        if (cached?.BrowseSource == _activeSource)
        {
            if (cached.User != null && cached.User.IsLoggedIn)
            {
                RenderUserHeader(cached.User);
                _ = LoadUserAvatarAsync(cached.User.AvatarUrl);
                _userPlaylists.Clear();
                foreach (var p in cached.UserPlaylists) _userPlaylists.Add(p);
                SyncSidebarPlaylistGroups();
                if (cached.LikedSongIds.Count > 0)
                    _likedSongIds = [.. cached.LikedSongIds];
            }
            if (cached.DiscoverPlaylists.Count > 0)
            {
                _discoverPlaylists.Clear();
                _discoverPlaylistsRow2.Clear();
                foreach (var p in cached.DiscoverPlaylists.Take(12)) _discoverPlaylists.Add(p);
                foreach (var p in cached.DiscoverPlaylists.Skip(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (cached.TopLists.Count > 0)
            {
                _topLists.Clear();
                foreach (var p in cached.TopLists) _topLists.Add(p);
                TopListsSection.Visibility = Visibility.Visible;
            }
            if (cached.NewSongs.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in cached.NewSongs) _newSongs.Add(s);
            }
        }

        // 2. Refresh user profile, playlists, and rich discover sections concurrently
        _currentNavAction = LoadDiscoverAsync;
        var userTask = RefreshUserAndPlaylistsAsync();
        var discoverTask = RefreshDiscoverInBackgroundAsync(showSpinner: _discoverPlaylists.Count == 0);
        await Task.WhenAll(userTask, discoverTask);
        SaveStartupCache();
    }

    /// <summary>
    /// 并发导航时，旧请求的 finally 不能关掉新请求刚打开的遮罩，所以用代际号配对。
    /// 悬浮玻璃药丸平滑淡入/微缩放/下浮，并按需启停旋转弧线动画（隐藏后零开销）。
    /// </summary>
    private int BeginLoading(string? message = null)
    {
        int gen = ++_loadingGeneration;
        LoadingOverlayText.Text = string.IsNullOrWhiteSpace(message) ? "正在加载..." : message;

        bool alreadyVisible = LoadingOverlay.Visibility == Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;

        var dur = TimeSpan.FromMilliseconds(180);

        if (!alreadyVisible || LoadingOverlay.Opacity < 0.95)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(LoadingOverlay.Opacity, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
        }

        if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndLoading(int generation)
    {
        if (generation != _loadingGeneration)
            return;

        var dur = TimeSpan.FromMilliseconds(150);

        var fadeOut = new DoubleAnimation(LoadingOverlay.Opacity, 0.0, dur) { EasingFunction = SharedEaseInOutCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (generation == _loadingGeneration)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };

        LoadingOverlay.BeginAnimation(OpacityProperty, fadeOut);
        LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -6, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
    }

    /// <summary>进入异步加载（搜索/未缓存歌单/专辑）时，隐藏旧列表并展示轻量呼吸骨架屏，避免旧数据闪烁与布局跳动。</summary>
    private void BeginTrackListSkeleton(bool includeArtistStrip = false)
    {
        _skeletonActive = true;
        TracksListBox.CacheMode = null;
        TracksListBox.BeginAnimation(OpacityProperty, null);
        TracksListBox.Opacity = 0;
        TracksListBox.IsHitTestVisible = false;

        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;

        SearchArtistsSkeleton.Visibility = includeArtistStrip ? Visibility.Visible : Visibility.Collapsed;
        TrackListSkeleton.BeginAnimation(OpacityProperty, null);
        TrackListSkeleton.Visibility = Visibility.Visible;
        TrackListSkeleton.Opacity = 0.65;

        if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
            sb.Begin(this, true);
    }

    /// <summary>加载完成或取消时收起骨架屏，并可选触发列表与艺人卡片的丝滑上浮淡入。</summary>
    private void EndTrackListSkeleton(bool animateReveal = false)
    {
        if (_skeletonActive)
        {
            _skeletonActive = false;
            if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
                sb.Stop(this);
            TrackListSkeleton.BeginAnimation(OpacityProperty, null);
            TrackListSkeleton.Visibility = Visibility.Collapsed;
            SearchArtistsSkeleton.Visibility = Visibility.Collapsed;
        }

        TracksListBox.IsHitTestVisible = true;
        TracksListBox.CacheMode = null;
        if (animateReveal)
        {
            AnimateTrackListReveal();
        }
        else
        {
            TracksListBox.BeginAnimation(OpacityProperty, null);
            TracksListBox.Opacity = 1.0;
            TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            TracksListTranslate.Y = 0;
        }
    }

    private void AnimateTrackListReveal()
    {
        int fps = EffectiveAnimationFps;
        var dur = TimeSpan.FromMilliseconds(270);
        var delay = TimeSpan.FromMilliseconds(36);

        var opAnim = new DoubleAnimation(0.0, 1.0, dur) { BeginTime = delay, EasingFunction = SharedEaseOutQuart };
        var yAnim = new DoubleAnimation(14.0, 0.0, dur) { BeginTime = delay, EasingFunction = SharedEaseOutQuart };
        Timeline.SetDesiredFrameRate(opAnim, fps);
        Timeline.SetDesiredFrameRate(yAnim, fps);
        // Limit transient cache to the viewport; skip large textures and software rendering.
        var dpi = VisualTreeHelper.GetDpi(TracksListBox);
        double pixels = TracksListBox.ActualWidth * TracksListBox.ActualHeight * dpi.DpiScaleX * dpi.DpiScaleY;
        if (!_settings.UltraLowMemoryMode && NormalizedGlassIntensity == "High" &&
            RenderCapability.Tier >= 0x20000 && pixels is > 0 and <= 3200000)
        {
            var cache = new BitmapCache { EnableClearType = true, RenderAtScale = 1.0 };
            TracksListBox.CacheMode = cache;
            opAnim.Completed += (_, _) =>
            {
                if (ReferenceEquals(TracksListBox.CacheMode, cache)) TracksListBox.CacheMode = null;
            };
        }
        TracksListBox.Opacity = 0.0;
        TracksListTranslate.Y = 14.0;
        TracksListBox.BeginAnimation(OpacityProperty, opAnim);
        TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim);

        if (SearchArtistsSection.Visibility == Visibility.Visible)
        {
            var artistDur = TimeSpan.FromMilliseconds(240);
            var aOp = new DoubleAnimation(0.0, 1.0, artistDur) { EasingFunction = SharedEaseOutQuart };
            var aY = new DoubleAnimation(10.0, 0.0, artistDur) { EasingFunction = SharedEaseOutQuart };
            Timeline.SetDesiredFrameRate(aOp, fps);
            Timeline.SetDesiredFrameRate(aY, fps);
            SearchArtistsSection.BeginAnimation(OpacityProperty, aOp);
            SearchArtistsTranslate.BeginAnimation(TranslateTransform.YProperty, aY);
        }
    }

    private void ResetTracksScrollToTop()
    {
        if (FindDescendant<ScrollViewer>(TracksListBox) is ScrollViewer sv)
            sv.ScrollToTop();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    private void TrimIdleMemory(bool trimWorkingSet = true, bool manual = false)
    {
        if (Interlocked.CompareExchange(ref _memoryTrimming, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (trimWorkingSet && !manual)
                {
                    // 等 WPF 完成隐藏帧与渲染目标释放后再压缩回收，避免工作集刚清完又被立刻摸回
                    await Task.Delay(450).ConfigureAwait(false);
                    if (!_mainVisualsSuspended) return;
                }

                if (manual || trimWorkingSet)
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
                else
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                }

                if (trimWorkingSet && (manual || _mainVisualsSuspended))
                {
                    using var proc = Process.GetCurrentProcess();
                    SetProcessWorkingSetSize(proc.Handle, -1, -1);
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _memoryTrimming, 0);
            }
        });
    }

    private void MarkUserActivity()
    {
        _lastUserInputUtc = DateTime.UtcNow;
        ResumeAmbientMotion();
    }

    private void SyncWindowTimers()
    {
        if (_fullscreenWatchTimer == null || _memoryTrimTimer == null || _isReallyExiting) return;
        bool hidden = MainWindowHidden;
        _fullscreenWatchTimer.IsEnabled = !hidden;
        _memoryTrimTimer.IsEnabled = !hidden || _player.IsPlaying;
    }

    private void TryTrimWhenIdle()
    {
        bool hidden = WindowState == WindowState.Minimized || _isHiddenToTray;
        if (hidden)
        {
            // 托盘/最小化后台期间定时轻量归还闲置工作集，保持 5~20MB 低占用（前台绝不触发）
            if (_player.IsPlaying && Environment.WorkingSet >= 24L * 1024 * 1024)
                TrimTrayWorkingSetLight();
            return;
        }

        if (_isLyricsViewOpen || _isSidebarAnimating ||
            (DateTime.UtcNow - _lastUserInputUtc).TotalSeconds < 45) return;

        var memory = GC.GetGCMemoryInfo();
        if (memory.HighMemoryLoadThresholdBytes <= 0 ||
            memory.MemoryLoadBytes < memory.HighMemoryLoadThresholdBytes ||
            GC.GetTotalMemory(false) < 120L * 1024 * 1024) return;
        TrimIdleMemory(trimWorkingSet: false);
    }

    private void TrimTrayWorkingSetLight()
    {
        if (Interlocked.CompareExchange(ref _memoryTrimming, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                if (_mainVisualsSuspended)
                {
                    using var proc = Process.GetCurrentProcess();
                    SetProcessWorkingSetSize(proc.Handle, -1, -1);
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _memoryTrimming, 0);
            }
        });
    }

    private void CachePlaylistInMemory(string key, List<TrackItem> tracks)
    {
        // 保留最近访问的 3 个歌单在内存（最小化/全屏自动清空），快速来回切换零磁盘反序列化卡顿
        if (!_playlistMemoryCache.ContainsKey(key) && _playlistMemoryCache.Count >= 3)
        {
            var oldestKey = _playlistMemoryCache.Keys.FirstOrDefault(k => k != _activeViewKey);
            if (oldestKey != null)
                _playlistMemoryCache.Remove(oldestKey);
        }
        _playlistMemoryCache[key] = tracks;
    }

    private void ReleaseHiddenArtistVisuals()
    {
        if (ArtistProfileView.Visibility == Visibility.Visible)
            return;
        if (_artistAlbums.Count == 0 && _artistTopSongs9.Count == 0 && ArtistHeroAvatarBrush.ImageSource == null)
            return;

        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistLatestCover.Source = null;
        ArtistBioBlurBg.Source = null;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
    }

    private DateTime _lastQqRefreshCheckUtc = DateTime.MinValue;

    private void MaybeCheckQqSessionRefresh()
    {
        if (!_qq.HasCookie) return;
        var now = DateTime.UtcNow;
        if (now - _lastQqRefreshCheckUtc < TimeSpan.FromHours(6)) return;
        _lastQqRefreshCheckUtc = now;
        _ = _qq.TryRefreshSessionAsync(force: false);
    }

    private string GetPlaylistCacheKey(PlaylistItem pl) => PlaylistCacheKey(pl);

    internal static bool HasPlaylistTracksChanged(IReadOnlyList<TrackItem>? cached, IReadOnlyList<TrackItem> fresh)
    {
        if (cached == null || cached.Count == 0) return fresh.Count > 0;
        if (cached.Count != fresh.Count) return true;
        for (int i = 0; i < fresh.Count; i++)
        {
            var a = cached[i];
            var b = fresh[i];
            if (a.Id != b.Id ||
                !string.Equals(a.ExternalId, b.ExternalId, StringComparison.Ordinal) ||
                !string.Equals(a.Name, b.Name, StringComparison.Ordinal) ||
                !string.Equals(a.Artists, b.Artists, StringComparison.Ordinal) ||
                !string.Equals(a.MediaMid, b.MediaMid, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task PrewarmTopPlaylistsAsync()
    {
        var topPlaylists = _userPlaylists.Take(2).ToList();
        foreach (var pl in topPlaylists)
        {
            var key = GetPlaylistCacheKey(pl);
            if (!_playlistMemoryCache.ContainsKey(key))
            {
                var disk = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(key));
                if (disk != null && disk.Count > 0)
                {
                    CachePlaylistInMemory(key, disk);
                }
                else
                {
                    try
                    {
                        var tracks = pl.Source == MusicSource.QQ
                            ? await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind)
                            : await _api.GetPlaylistTracksAsync(pl.Id);
                        if (tracks.Count > 0)
                        {
                            CachePlaylistInMemory(key, tracks);
                            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(key, tracks));
                        }
                    }
                    catch { }
                }
            }
        }
    }

    private bool _profileRetryScheduled;

    private async Task RefreshUserAndPlaylistsAsync(bool isAutoRetry = false)
    {
        var user = await _api.RefreshUserProfileAsync();
        if (_activeViewKey == CloudViewKey && user.IsLoggedIn && _cloudNeedsLogin) OnLibraryAccountChanged(MusicSource.Netease);
        if (_api.LastProfileRefreshTransientError && (_api.HasSavedLoginTicket || user.IsLoggedIn || _userPlaylists.Count > 0))
        {
            if (!isAutoRetry && !_profileRetryScheduled)
            {
                _profileRetryScheduled = true;
                ShowToast("网易云网络连接波动，正在后台重试恢复登录态…");
                _ = RetryRefreshUserProfileAfterDelayAsync();
            }
            return;
        }
        await ApplyUserProfileAsync(user);
    }

    private async Task RetryRefreshUserProfileAfterDelayAsync()
    {
        try
        {
            await Task.Delay(5000);
            if (_isReallyExiting || !_api.HasSavedLoginTicket) return;
            if (_api.CurrentUser.IsLoggedIn && !_api.LastProfileRefreshTransientError) return;
            await RefreshUserAndPlaylistsAsync(isAutoRetry: true);
            if (!_api.LastProfileRefreshTransientError && _api.CurrentUser.IsLoggedIn)
                SaveStartupCache();
        }
        catch { }
        finally
        {
            _profileRetryScheduled = false;
        }
    }

    private async Task RefreshDiscoverInBackgroundAsync(bool showSpinner)
    {
        if (_activeSource == MusicSource.QQ)
        {
            await RefreshQQDiscoverAsync(showSpinner);
            return;
        }

        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var plTask = _api.GetPersonalizedPlaylistsAsync(12);
            var row2Task = _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            var topTask = _api.GetTopListsAsync();
            var newTask = _api.GetPersonalizedNewSongsAsync(12);
            await Task.WhenAll(plTask, row2Task, topTask, newTask);
            if (_activeSource != MusicSource.Netease) return;

            var list = plTask.Result;
            if (list.Count > 0)
            {
                _discoverPlaylists.Clear();
                foreach (var p in list.Take(12)) _discoverPlaylists.Add(p);
            }

            var row2 = row2Task.Result;
            if (row2.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in row2.Take(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = Visibility.Visible;
            }
            else if (list.Count > 12)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in list.Skip(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            var tops = topTask.Result;
            if (tops.Count > 0)
            {
                _topLists.Clear();
                foreach (var t in tops.Take(12)) _topLists.Add(t);
                TopListsSection.Visibility = Visibility.Visible;
                _ = EnrichTopListCoversAsync(_topLists.ToList());
            }

            var news = newTask.Result;
            if (news.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in news) _newSongs.Add(s);
            }
        }
        catch (Exception ex)
        {
            if (showSpinner) ShowToast($"加载推荐内容失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>将官方排行榜封面替换为各榜第 1 首歌曲的高清专辑封面。</summary>
    private async Task EnrichTopListCoversAsync(List<PlaylistItem> charts)
    {
        var tasks = charts.Select(async chart =>
        {
            var firstCover = await _api.GetPlaylistFirstTrackCoverAsync(chart.Id);
            if (!string.IsNullOrEmpty(firstCover))
            {
                _ = Dispatcher.BeginInvoke(() => chart.CoverUrl = firstCover);
            }
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>QQ 音源的首页：公开推荐歌单 + 新歌速递（匿名即可用）。</summary>
    private async Task RefreshQQDiscoverAsync(bool showSpinner)
    {
        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var plTask = _qq.GetRecommendPlaylistsAsync(12, from: 0);
            var row2Task = _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            var newTask = _qq.GetNewSongsAsync(5);
            await Task.WhenAll(plTask, row2Task, newTask);
            if (_activeSource != MusicSource.QQ) return;

            var list = plTask.Result;
            if (list.Count > 0)
            {
                _discoverPlaylists.Clear();
                foreach (var p in list.Take(12)) _discoverPlaylists.Add(p);
            }

            var row2 = row2Task.Result;
            if (row2.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in row2.Take(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = Visibility.Visible;
            }

            _topLists.Clear();
            TopListsSection.Visibility = Visibility.Collapsed;

            var news = newTask.Result;
            if (news.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in news.Take(12)) _newSongs.Add(s);
            }

            if (list.Count == 0 && news.Count == 0)
                ShowToast("QQ 音乐推荐内容暂时取不到，检查一下网络");
        }
        catch (Exception ex)
        {
            if (showSpinner) ShowToast($"加载 QQ 音乐推荐失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>点击「换一批」：按分页偏移拉取全新 12 个精选好歌单并平滑过渡呈现。</summary>
    private async void RefreshDiscoverRow2Btn_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshingDiscoverRow2)
            return;
        _refreshingDiscoverRow2 = true;
        RefreshDiscoverRow2Btn.IsEnabled = false;

        try
        {
            var easeOut = SharedEaseOutQuart;
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.28, TimeSpan.FromMilliseconds(140)));

            var source = _activeSource;
            List<PlaylistItem> nextBatch;
            if (_activeSource == MusicSource.QQ)
            {
                _qqDiscoverOffset = (_qqDiscoverOffset + 12) % 84;
                nextBatch = await _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            }
            else
            {
                _neteaseDiscoverOffset = (_neteaseDiscoverOffset + 12) % 180;
                nextBatch = await _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            }

            if (_activeSource != source) return;
            if (nextBatch.Count > 0 && nextBatch[0].Source == _activeSource)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in nextBatch.Take(12))
                    _discoverPlaylistsRow2.Add(p);
                DiscoverPlaylistsRow2Scroll.ScrollToHorizontalOffset(0);
                SaveStartupCache();
            }

            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
            DiscoverRow2Translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
        }
        catch (Exception ex)
        {
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
            ShowToast($"刷新精选歌单失败：{ex.Message}");
        }
        finally
        {
            RefreshDiscoverRow2Btn.IsEnabled = true;
            _refreshingDiscoverRow2 = false;
        }
    }

    private void SaveStartupCache()
    {
        var curTrack = _player.CurrentTrack;
        var queue = _player.Queue;
        List<TrackItem> savedQueue = [];
        if (queue.Count > 0)
        {
            int curIdx = curTrack != null ? queue.ToList().FindIndex(t => TrackKey.From(t) == TrackKey.From(curTrack)) : 0;
            if (curIdx < 0) curIdx = 0;
            int start = Math.Max(0, curIdx - 15);
            savedQueue = queue.Skip(start).Take(50).ToList();
        }

        var userToCache = _api.CurrentUser;
        if (!userToCache.IsLoggedIn && _api.LastProfileRefreshTransientError && _api.HasSavedLoginTicket)
        {
            if (_cachedUser is { IsLoggedIn: true }) userToCache = _cachedUser;
        }

        _cachedUser = userToCache;
        var snapshot = new StartupCacheData
        {
            BrowseSource = _activeSource,
            User = userToCache,
            UserPlaylists = _userPlaylists.ToList(),
            DiscoverPlaylists = _discoverPlaylists.Concat(_discoverPlaylistsRow2).ToList(),
            TopLists = _topLists.ToList(),
            NewSongs = _newSongs.ToList(),
            LikedSongIds = _likedSongIds.ToList(),
            LastPlayedTrack = curTrack,
            LastQueue = savedQueue,
            LastQueueIsMixed = _isMixedQueue,
            LastLikedPlaylistId = _player.LikedPlaylistId,
            LastQueueSourceName = _queueSourceName
        };
        _startupWriter.Post(() => LocalCacheService.Save(snapshot));
    }

    /// <summary>启动时将上次听到的歌曲恢复到播控栏与播放队列（仅展示与预备，不自动出声）。</summary>
    private void RestoreLastPlayedTrack(StartupCacheData? cached)
    {
        if (_player.CurrentTrack != null)
            return;

        var lastTrack = cached?.LastPlayedTrack ?? _recentTracks.FirstOrDefault();
        if (lastTrack == null)
            return;

        var restoredQueue = cached?.LastQueue is { Count: > 0 } q
            ? q
            : (_recentTracks.Count > 0 ? _recentTracks.Take(50).ToList() : [lastTrack]);

        if (!restoredQueue.Any(t => TrackKey.From(t) == TrackKey.From(lastTrack)))
            restoredQueue.Insert(0, lastTrack);

        SyncLikedFlags(restoredQueue);
        _queueSourceName = !string.IsNullOrWhiteSpace(cached?.LastQueueSourceName)
            ? cached.LastQueueSourceName
            : (_recentTracks.Count > 0 ? "最近播放" : string.Empty);
        SetPlaybackQueue(restoredQueue, lastTrack, mixed: cached?.LastQueueIsMixed == true,
            likedPlaylistId: cached?.LastQueue is { Count: > 0 } ? cached.LastLikedPlaylistId : 0);
        _pendingResumeTrack = lastTrack;
        _pendingResumeSeconds = 0;
        OnTrackChanged(lastTrack);

        if (lastTrack.DurationMs > 0)
        {
            var durText = FormatTime(TimeSpan.FromMilliseconds(lastTrack.DurationMs));
            BigTotalTimeText.Text = durText;
            TotalTimeText.Text = durText;
            _lastDurationSecond = lastTrack.DurationMs / 1000;
        }

        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        var restoreCts = _playTrackCts = new CancellationTokenSource();
        _ = LoadArtworkAndAmbientAsync(lastTrack, restoreCts.Token);
        _ = LoadLyricsAsync(lastTrack, restoreCts.Token);
    }

    private void RenderUserHeader(UserProfile user)
    {
        UserNameText.Text = user.Nickname;
        UserSubText.Text = (user.IsSvip || user.VipType > 0) ? $"{user.VipDisplayLabel} · 已登录" : "已登录网易云音乐";
        LogoutBtn.Visibility = Visibility.Visible;
        AvatarPlaceholder.Visibility = Visibility.Collapsed;
        UpdateDiscoverGreeting(user.Nickname);
        UpdateSourceVisuals();
    }

    private async Task LoadUserAvatarAsync(string avatarUrl)
    {
        var source = _activeSource;
        var avatar = await _imageCache.GetImageAsync(avatarUrl, ScaleImageDecodeSize(96));
        if (avatar != null && source == _activeSource && avatarUrl == (source == MusicSource.QQ ? _qq.AvatarUrl : _api.CurrentUser.AvatarUrl))
        {
            UserAvatarBrush.ImageSource = avatar;
        }
    }

    #region User Account & Navigation

    private async Task ApplyUserProfileAsync(UserProfile user)
    {
        if (!user.IsLoggedIn) _likedSongIds.Clear();
        bool IsCurrent() => _activeSource == MusicSource.Netease && _api.CurrentUser.UserId == user.UserId;
        if (!IsCurrent()) { UpdateSourceVisuals(); return; }
        if (user.IsLoggedIn)
        {
            RenderUserHeader(user);
            var avatarTask = LoadUserAvatarAsync(user.AvatarUrl);
            var likedTask = _api.GetLikedSongIdsAsync(user.UserId);
            var plsTask = _api.GetUserPlaylistsAsync(user.UserId);
            var albumsTask = _api.GetCollectedAlbumsAsync(50);
            try
            {
                var pls = await plsTask;
                if (!IsCurrent()) return;
                // 网易云列表接口的摘要 trackCount 经常与详情真实 trackIds 相差 1-2 首；
                // 若本地已核对过真实数量且差值在 2 首以内，保持已核对数量，避免每次打开先显示 1538 点开又变 1539
                var prevCounts = _userPlaylists.ToDictionary(x => x.Id, x => x.TrackCount);
                foreach (var p in pls)
                {
                    if (prevCounts.TryGetValue(p.Id, out int verified) && verified > 0 && Math.Abs(verified - p.TrackCount) <= 2)
                        p.TrackCount = verified;
                }
                _userPlaylists.Clear();
                foreach (var p in pls) _userPlaylists.Add(p);
                SyncSidebarPlaylistGroups();
            }
            catch
            {
                if (_userPlaylists.Count == 0)
                    ShowToast("获取个人歌单失败");
            }
            try
            {
                var albums = await albumsTask;
                if (!IsCurrent()) return;
                _collectedAlbums.Clear();
                foreach (var a in albums) _collectedAlbums.Add(a);
                SyncSidebarAlbumGroup();
            }
            catch { }

            var liked = await likedTask;
            if (!IsCurrent()) return;
            if (liked.Count > 0)
            {
                _likedSongIds = liked;
                SyncLikedFlags(_allTracksInView);
                SyncLikedFlags(_currentTracks);
                SyncLikedFlags(_player.Queue);
                RefreshCurrentTrackLikeAfterSync();
            }
            await avatarTask;
        }
        else
        {
            UserNameText.Text = "未登录";
            UserSubText.Text = "点击扫码登录网易云音乐";
            LogoutBtn.Visibility = Visibility.Collapsed;
            AvatarPlaceholder.Visibility = Visibility.Visible;
            UserAvatarBrush.ImageSource = null;
            _userPlaylists.Clear();
            _collectedAlbums.Clear();
            SyncSidebarPlaylistGroups();
            SyncSidebarAlbumGroup();
            _likedSongIds.Clear();
            SyncLikedFlags(_allTracksInView);
            SyncLikedFlags(_currentTracks);
            SyncLikedFlags(_player.Queue);
            RefreshCurrentTrackLikeAfterSync();
            UpdateDiscoverGreeting(null);
        }
    }

    private async void UserCard_Click(object sender, MouseButtonEventArgs e) => await OpenAccountActionAsync();

    private async void AvatarButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await OpenAccountActionAsync();
    }

    private async Task OpenAccountActionAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            if (_qq.HasCookie)
            {
                ShowToast("QQ 音乐已登录");
                return;
            }

            await EnsureQQLoginAsync();
            return;
        }

        await PromptNeteaseLoginAsync();
    }

    /// <summary>
    /// 网易云登录提示：已登录直接返回，否则弹应用内扫码面板并刷新账号信息。
    /// 以前这里靠 UserCard_Click(this, null!) 硬调事件处理器，e 为 null 时会 NRE。
    /// </summary>
    private async Task PromptNeteaseLoginAsync()
    {
        if (_api.CurrentUser.IsLoggedIn)
            return;

        if (!await ShowLoginOverlayAsync(MusicSource.Netease))
            return;

        await ApplyUserProfileAsync(_api.CurrentUser);
        SaveStartupCache();
        ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (_activeSource == MusicSource.QQ)
        {
            SignOut(MusicSource.QQ);
            QQCookieStatusText.Text = "QQ 音乐：尚未配置 Cookie";
            await RefreshAccountPanelAsync();
            ShowToast("已退出 QQ 音乐");
            return;
        }

        SignOut(MusicSource.Netease);
        await ApplyUserProfileAsync(_api.CurrentUser);
        SaveStartupCache();
        ShowToast("已退出登录");
    }

    private void PushNavAction(Func<Task> action)
    {
        if (!_isNavigatingBack && _currentNavAction != null)
        {
            _navHistory.Push(_currentNavAction);
            if (_navHistory.Count > 25)
            {
                // Keep history bounded
                var keep = _navHistory.Take(20).Reverse().ToList();
                _navHistory.Clear();
                foreach (var item in keep) _navHistory.Push(item);
            }
        }
        _currentNavAction = action;
        UpdateBackButtonState();
    }

    private void UpdateBackButtonState()
    {
        bool canBack = _navHistory.Count > 0;
        BackNavBtn.IsEnabled = canBack;
        BackNavBtn.Opacity = canBack ? 1.0 : 0.35;
    }

    private async void BackNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistory.Count == 0) return;
        var prev = _navHistory.Pop();
        _isNavigatingBack = true;
        try
        {
            await prev();
        }
        catch (Exception ex)
        {
            ShowToast($"返回失败：{ex.Message}");
        }
        finally
        {
            _isNavigatingBack = false;
            UpdateBackButtonState();
        }
    }

    private void BrandHome_Click(object sender, MouseButtonEventArgs e)
    {
        NavDiscover_Click(this, new RoutedEventArgs());
    }

    private void RailSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(false, animate: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        });
    }

    private bool _isSidebarCollapsed;
    private int _sidebarAnimGen;
    private bool _isSidebarAnimating;

    private void SidebarCollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    private void SidebarLogo_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isSidebarCollapsed)
        {
            SetSidebarCollapsed(false, animate: true);
            return;
        }
        BrandHome_Click(sender, e);
    }

    private void CompactSearchRailBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(false, animate: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        });
    }

    private async void CompactPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is PlaylistItem pl)
            await OpenPlaylistAsync(pl);
    }

    private async void CompactAlbumItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is AlbumItem album)
            await OpenAlbumAsync(album);
    }

    private static readonly IEasingFunction SharedEaseOutQuint = CreateFrozenEase(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedDrawerEase = CreateFrozenEase(new PowerEase { Power = 3.6, EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedAppleSpringRail = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.30 });
    private static readonly IEasingFunction SharedAppleSpringDrawer = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 });
    private static readonly IEasingFunction SharedAppleSpringContent = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.14 });
    private static readonly IEasingFunction SharedFastFadeOut = CreateFrozenEase(new QuadraticEase { EasingMode = EasingMode.EaseIn });

    private static T CreateFrozenEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    private CancellationTokenSource? _settingsSaveDebounceCts;
    private async void ScheduleDebouncedSettingsSave()
    {
        _settingsSaveDebounceCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _settingsSaveDebounceCts = cts;
        try
        {
            await Task.Delay(300, cts.Token);
            if (!_isReallyExiting && !cts.IsCancellationRequested) AppSettingsService.SaveAsync(_settings);
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(cts, _settingsSaveDebounceCts)) _settingsSaveDebounceCts = null; }
    }

    private void AnimateSidebarTextFade(bool fadeIn, bool immediate)
    {
        double target = fadeIn ? 1.0 : 0.0;
        UIElement?[] nonIconElements =
        [
            SidebarBrandText,
            SidebarHeaderActions,
            SearchBarBorder,
            SearchBarShadowBorder,
            NavDiscoverText,
            NavCloudText,
            NavMixedText,
            NavLikedText,
            NavLocalMusicText,
            SidebarUserCard
        ];

        if (immediate)
        {
            foreach (var el in nonIconElements)
            {
                if (el == null) continue;
                el.BeginAnimation(OpacityProperty, null);
                el.Opacity = target;
            }
            return;
        }

        var dur = TimeSpan.FromMilliseconds(fadeIn ? 280 : 220);
        var delay = fadeIn ? TimeSpan.FromMilliseconds(60) : TimeSpan.Zero;
        var ease = SharedSineOut;
        int fps = EffectiveAnimationFps;
        foreach (var el in nonIconElements)
        {
            if (el == null) continue;
            double startOp = el.Opacity;
            var anim = new DoubleAnimation(startOp, target, dur)
            {
                EasingFunction = ease,
                BeginTime = delay
            };
            Timeline.SetDesiredFrameRate(anim, fps);
            el.BeginAnimation(OpacityProperty, anim);
        }
    }

    private const double CompactSidebarWidth = 64.0;
    private const double ExpandedSidebarWidth = 248.0;
    private const double SidebarWidthDelta = ExpandedSidebarWidth - CompactSidebarWidth;

    // 展开层始终按完整宽度排版。选中框单独跟随面板，保留两端的圆角和留白。
    private double SidebarLensWidth(double expandedWidth)
    {
        const double compactWidth = 46.0;
        double progress = Math.Clamp((SidebarContainer.Width - CompactSidebarWidth) / SidebarWidthDelta, 0, 1);
        return compactWidth + (expandedWidth - compactWidth) * progress;
    }

    private void SetSidebarCollapsed(bool collapsed, bool animate)
    {
        _isSidebarCollapsed = collapsed;
        int animGen = ++_sidebarAnimGen;
        if (_settings.IsSidebarCollapsed != collapsed)
        {
            _settings.IsSidebarCollapsed = collapsed;
            if (!_initializingSettings)
                ScheduleDebouncedSettingsSave();
        }

        if (collapsed)
        {
            SearchSuggestPopup.IsOpen = false;
        }


        // 仅在系统关闭客户区动画时才 0ms 瞬时切换；“无玻璃”纯质模式下保留全部丝滑动效
        if (!SystemParameters.ClientAreaAnimation)
            animate = false;

        // 保持推挤式常驻交互，绝不启用遮罩、绝不对主内容区或底栏做 TranslateTransform 假位移
        if (SidebarDrawerBackdrop != null) SidebarDrawerBackdrop.Visibility = Visibility.Collapsed;
        if (ContentSwitchTranslate != null) { ContentSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null); ContentSwitchTranslate.X = 0; }
        if (TopPlayerBarTranslate != null) { TopPlayerBarTranslate.BeginAnimation(TranslateTransform.XProperty, null); TopPlayerBarTranslate.X = 0; }
        if (SidebarSlideTranslate != null) { SidebarSlideTranslate.BeginAnimation(TranslateTransform.XProperty, null); SidebarSlideTranslate.X = 0; }
        if (SidebarContentTranslate != null) { SidebarContentTranslate.BeginAnimation(TranslateTransform.XProperty, null); SidebarContentTranslate.X = 0; }
        if (MainContentContainer != null) { MainContentContainer.CacheMode = null; MainContentContainer.Margin = new Thickness(-SidebarWidthDelta, 0, 0, 0); }

        if (!animate || SidebarContainer == null || CollapsedRailContainer == null || SidebarLayoutSpacer == null)
        {
            _isSidebarAnimating = false;
            if (SidebarContainer != null)
            {
                SidebarContainer.BeginAnimation(WidthProperty, null);
                SidebarContainer.CacheMode = null;
                SidebarContainer.Width = collapsed ? CompactSidebarWidth : ExpandedSidebarWidth;
                SidebarContainer.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                SidebarContainer.Opacity = 1;
            }
            if (SidebarLayoutSpacer != null)
            {
                SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
                SidebarLayoutSpacer.Width = collapsed ? 0.0 : SidebarWidthDelta;
            }
            if (SidebarContent != null)
            {
                SidebarContent.BeginAnimation(OpacityProperty, null);
                SidebarContent.CacheMode = null;
                SidebarContent.Opacity = 1;
                SidebarContent.IsHitTestVisible = !collapsed;
            }
            AnimateSidebarTextFade(fadeIn: !collapsed, immediate: true);
            if (CollapsedRailContainer != null)
            {
                SyncCompactSidebarGroups();
                CollapsedRailContainer.BeginAnimation(OpacityProperty, null);
                CollapsedRailContainer.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
                CollapsedRailContainer.Opacity = 1;
                if (collapsed && CompactPlaylistsScroll != null && SidebarLibraryScroll != null)
                {
                    CollapsedRailContainer.UpdateLayout();
                    CompactPlaylistsScroll.ScrollToVerticalOffset(SidebarLibraryScroll.VerticalOffset);
                }
            }
            SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                UpdateGlassBackdropRects();
                SyncSidebarLensImmediate();
            });
            return;
        }

        int fps = EffectiveAnimationFps;
        var dur = TimeSpan.FromMilliseconds(collapsed ? 390 : 440);
        var ease = SharedSineInOut;
        _isSidebarAnimating = true;
        SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");

        SidebarContainer.BeginAnimation(WidthProperty, null);
        SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
        SidebarContent?.BeginAnimation(OpacityProperty, null);
        CollapsedRailContainer.BeginAnimation(OpacityProperty, null);

        bool wasPreviouslyVisible = SidebarContainer.Visibility == Visibility.Visible;
        double startSidebarW = wasPreviouslyVisible && SidebarContainer.ActualWidth > 1
            ? SidebarContainer.ActualWidth
            : (collapsed ? ExpandedSidebarWidth : CompactSidebarWidth);
        double targetSidebarW = collapsed ? CompactSidebarWidth : ExpandedSidebarWidth;
        double startSpacerW = wasPreviouslyVisible
            ? Math.Clamp(SidebarLayoutSpacer.ActualWidth, 0.0, SidebarWidthDelta)
            : (collapsed ? SidebarWidthDelta : 0.0);
        double targetSpacerW = collapsed ? 0.0 : SidebarWidthDelta;

        CollapsedRailContainer.Visibility = Visibility.Collapsed;
        SidebarContainer.Visibility = Visibility.Visible;
        SidebarContainer.Opacity = 1;
        SidebarContainer.CacheMode = null;
        if (SidebarContent != null)
        {
            SidebarContent.CacheMode = null;
            SidebarContent.Opacity = 1;
            SidebarContent.IsHitTestVisible = !collapsed;
        }
        if (!wasPreviouslyVisible && !collapsed)
            AnimateSidebarTextFade(fadeIn: false, immediate: true);
        AnimateSidebarTextFade(fadeIn: !collapsed, immediate: false);

        SidebarContainer.Width = startSidebarW;
        SidebarLayoutSpacer.Width = startSpacerW;

        // 先将窄栏的滚动位置交给展开层，首帧就显示正确的选中项。
        if (!wasPreviouslyVisible && !collapsed)
        {
            SidebarLibraryScroll.ScrollToVerticalOffset(CompactPlaylistsScroll.VerticalOffset);
            SidebarContainer.UpdateLayout();
        }
        SyncSidebarLensImmediate();

        var sidebarWidthAnim = new DoubleAnimation(startSidebarW, targetSidebarW, dur) { EasingFunction = ease };
        var spacerWidthAnim = new DoubleAnimation(startSpacerW, targetSpacerW, dur) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(sidebarWidthAnim, fps);
        Timeline.SetDesiredFrameRate(spacerWidthAnim, fps);

        sidebarWidthAnim.Completed += (_, _) =>
        {
            if (animGen != _sidebarAnimGen) return;
            _isSidebarAnimating = false;
            SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");
            SidebarContainer.BeginAnimation(WidthProperty, null);
            SidebarContainer.Width = targetSidebarW;
            SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
            SidebarLayoutSpacer.Width = targetSpacerW;

            if (collapsed)
            {
                SyncCompactSidebarGroups();
                CollapsedRailContainer.Opacity = 1;
                CollapsedRailContainer.Visibility = Visibility.Visible;
                SidebarContainer.Visibility = Visibility.Collapsed;
                CollapsedRailContainer.UpdateLayout();
                if (CompactPlaylistsScroll != null && SidebarLibraryScroll != null)
                    CompactPlaylistsScroll.ScrollToVerticalOffset(SidebarLibraryScroll.VerticalOffset);
            }
            else
            {
                CollapsedRailContainer.Visibility = Visibility.Collapsed;
                SidebarContainer.Visibility = Visibility.Visible;
                SidebarContainer.UpdateLayout();
            }

            UpdateGlassBackdropRects();
            SyncSidebarLensImmediate();
        };

        SidebarContainer.BeginAnimation(WidthProperty, sidebarWidthAnim);
        SidebarLayoutSpacer.BeginAnimation(WidthProperty, spacerWidthAnim);
    }

    private void SidebarToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    /// <summary>左侧导航的选中态：保留左侧竖条并用柔和灰底标出当前行，不加粗文字与图标。</summary>
    private void UpdateNavIndicators()
    {
        if (NavDiscoverIndicator == null) return;

        bool discover = _activeViewKey == "discover";
        bool cloud = _activeViewKey == CloudViewKey;
        bool mixed = IsMixedView;
        bool localMusic = _activeViewKey == "local_music";
        bool stats = _activeViewKey == "listening_stats";
        bool recent = _activeViewKey == "recent";
        if (!stats) ListeningStatsView.Visibility = Visibility.Collapsed;
        var likedPl = FindLikedPlaylist();
        bool likedShortcut = likedPl != null && _currentSourcePlaylistId == likedPl.Id &&
                             (_activeViewKey == "liked_music" || _activeViewKey == PlaylistCacheKey(likedPl));

        SetNavActive(NavDiscoverBtn, NavDiscoverIndicator, NavDiscoverText, discover);
        SetNavActive(NavCloudBtn, NavCloudIndicator, NavCloudText, cloud);
        SetNavActive(NavMixedBtn, NavMixedIndicator, NavMixedText, mixed);
        SetNavActive(NavLikedBtn, NavLikedIndicator, NavLikedText, likedShortcut);
        SetNavActive(NavLocalMusicBtn, NavLocalMusicIndicator, NavLocalMusicText, localMusic);
        SetNavActive(NavStatsBtn, NavStatsIndicator, NavStatsText, stats);
        SetNavActive(NavRecentBtn, NavRecentIndicator, NavRecentText, recent);

        // 窄图标栏同步高亮选中底色与左侧绯红小条
        SetNavActive(CompactDiscoverBtn, CompactDiscoverIndicator, null, discover);
        SetNavActive(CompactCloudDiskBtn, CompactCloudDiskIndicator, null, cloud);
        SetNavActive(CompactMixedBtn, CompactMixedIndicator, null, mixed);
        SetNavActive(CompactLikedBtn, CompactLikedIndicator, null, likedShortcut);
        SetNavActive(CompactLocalMusicBtn, CompactLocalMusicIndicator, null, localMusic);

        // 同步侧边栏（含收起态窄栏）歌单选中高亮与左侧绯红竖条
        bool isPlaylistView = !discover && !cloud && !mixed && !localMusic && !likedShortcut && !stats && !recent;
        var activePl = isPlaylistView
            ? (UserPlaylistsList?.SelectedItem as PlaylistItem ?? FavPlaylistsList?.SelectedItem as PlaylistItem)
            : null;
        long activePlId = activePl?.Id ?? (isPlaylistView ? _currentSourcePlaylistId : 0);
        var playlistSource = _activeViewKey.StartsWith("pl_qq_", StringComparison.Ordinal) ? MusicSource.QQ : MusicSource.Netease;
        foreach (var pl in _createdPlaylists)
            pl.IsActive = isPlaylistView && activePlId != 0 && pl.Source == playlistSource && pl.Id == activePlId;
        foreach (var pl in _favPlaylists)
            pl.IsActive = isPlaylistView && activePlId != 0 && pl.Source == playlistSource && pl.Id == activePlId;

        if (!isPlaylistView)
        {
            _syncingPlaylistSelection = true;
            try
            {
                if (UserPlaylistsList != null && UserPlaylistsList.SelectedItem != null)
                    UserPlaylistsList.SelectedItem = null;
                if (FavPlaylistsList != null && FavPlaylistsList.SelectedItem != null)
                    FavPlaylistsList.SelectedItem = null;
                if (FavAlbumsList != null && FavAlbumsList.SelectedItem != null)
                    FavAlbumsList.SelectedItem = null;
            }
            finally { _syncingPlaylistSelection = false; }
        }

        if (!cloud && !mixed)
        {
            CancelLibraryRequest();
            LibraryTools.Visibility = LibraryNotice.Visibility = Visibility.Collapsed;
            TrackTableHeader.Visibility = Visibility.Visible;
            TracksListBox.Tag = null;
        }

        // 驱动侧边栏液态玻璃选中透镜平滑滑动
        FrameworkElement? expandedTarget = null;
        FrameworkElement? compactTarget = null;
        if (discover) { expandedTarget = NavDiscoverBtn; compactTarget = CompactDiscoverBtn; }
        else if (cloud) { expandedTarget = NavCloudBtn; compactTarget = CompactCloudDiskBtn; }
        else if (mixed) { expandedTarget = NavMixedBtn; compactTarget = CompactMixedBtn; }
        else if (likedShortcut) { expandedTarget = NavLikedBtn; compactTarget = CompactLikedBtn; }
        else if (localMusic) { expandedTarget = NavLocalMusicBtn; compactTarget = CompactLocalMusicBtn; }
        else if (stats) { expandedTarget = NavStatsBtn; }
        else if (recent) { expandedTarget = NavRecentBtn; }
        else if (isPlaylistView && activePlId != 0)
        {
            var createdMatch = _createdPlaylists.FirstOrDefault(p => p.Id == activePlId);
            var favMatch = createdMatch == null ? _favPlaylists.FirstOrDefault(p => p.Id == activePlId) : null;
            if (createdMatch != null)
            {
                if (UserPlaylistsList != null)
                    expandedTarget = UserPlaylistsList.ItemContainerGenerator.ContainerFromItem(createdMatch) as FrameworkElement;
                compactTarget = FindCompactItemButton(CompactPlaylistsList, createdMatch);
            }
            else if (favMatch != null)
            {
                if (FavPlaylistsList != null)
                    expandedTarget = FavPlaylistsList.ItemContainerGenerator.ContainerFromItem(favMatch) as FrameworkElement;
                compactTarget = FindCompactItemButton(CompactFavPlaylistsList, favMatch);
            }
        }
        else if (isPlaylistView && (_activeViewKey.StartsWith("album_", StringComparison.Ordinal) || _activeViewKey.StartsWith("qq_album_", StringComparison.Ordinal)))
        {
            var albumMatch = FavAlbumsList?.SelectedItem as AlbumItem
                ?? _collectedAlbums.FirstOrDefault(a =>
                    (!string.IsNullOrEmpty(a.ExternalId) && _activeViewKey == $"qq_album_{a.ExternalId}") ||
                    (a.Id > 0 && _activeViewKey == $"album_{a.Id}"));
            if (albumMatch != null)
            {
                if (FavAlbumsList != null)
                    expandedTarget = FavAlbumsList.ItemContainerGenerator.ContainerFromItem(albumMatch) as FrameworkElement;
                compactTarget = FindCompactItemButton(CompactFavAlbumsList, albumMatch);
            }
        }

        _activeExpandedLensTarget = expandedTarget;
        _activeCompactLensTarget = compactTarget;
        MoveSidebarLens(SidebarLensFlight, SidebarLens, SidebarLensTravel, SidebarLensScale, SidebarLibraryScroll, expandedTarget, animate: _sidebarLensInitialized);
        MoveSidebarLens(CompactLensFlight, CompactSidebarLens, CompactSidebarLensTravel, CompactSidebarLensScale, CompactPlaylistsScroll, compactTarget, animate: _compactLensInitialized);
    }

    private FrameworkElement? _activeExpandedLensTarget;
    private FrameworkElement? _activeCompactLensTarget;
    private bool _sidebarLensInitialized;
    private bool _compactLensInitialized;

    private void SidebarLens_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 仅当当前高亮项确实位于该 ScrollViewer 内部且发生滚动或内容高度变化时才同步透镜位置；
        // 绝不因歌单区布局重排意外打断顶部导航按钮之间的滑动过渡动画！
        bool moved = Math.Abs(e.VerticalChange) >= 0.1 || Math.Abs(e.HorizontalChange) >= 0.1 || Math.Abs(e.ExtentHeightChange) >= 0.1;
        if (!moved)
            return;

        if (ReferenceEquals(sender, SidebarLibraryScroll))
        {
            if (_activeExpandedLensTarget != null && SidebarLibraryScroll != null && IsDescendantOf(_activeExpandedLensTarget, SidebarLibraryScroll))
                MoveSidebarLens(SidebarLensFlight, SidebarLens, SidebarLensTravel, SidebarLensScale, SidebarLibraryScroll, _activeExpandedLensTarget, animate: false);
        }
        else if (ReferenceEquals(sender, CompactPlaylistsScroll))
        {
            if (_activeCompactLensTarget != null && CompactPlaylistsScroll != null && IsDescendantOf(_activeCompactLensTarget, CompactPlaylistsScroll))
                MoveSidebarLens(CompactLensFlight, CompactSidebarLens, CompactSidebarLensTravel, CompactSidebarLensScale, CompactPlaylistsScroll, _activeCompactLensTarget, animate: false);
        }
    }

    private void SyncLibraryLens()
    {
        if (_activeExpandedLensTarget is ListBoxItem)
            MoveSidebarLens(SidebarLensFlight, SidebarLens, SidebarLensTravel, SidebarLensScale,
                SidebarLibraryScroll, _activeExpandedLensTarget, animate: false);
    }

    private static FrameworkElement? FindCompactItemButton(ItemsControl? list, object? item)
    {
        if (list == null || item == null) return null;
        if (list.ItemContainerGenerator.ContainerFromItem(item) is not DependencyObject container)
            return null;
        if (container is Button btn)
            return btn;
        if (VisualTreeHelper.GetChildrenCount(container) > 0 &&
            VisualTreeHelper.GetChild(container, 0) is FrameworkElement child)
            return child;
        return container as FrameworkElement;
    }

    private void RefreshMissingLibraryLensTargets()
    {
        if (_isLyricsViewOpen)
            return;
        if (_activeViewKey is "discover" or CloudViewKey or "local_music" or "listening_stats" or "recent" or "liked_music" || IsMixedView)
            return;

        var activePl = UserPlaylistsList?.SelectedItem as PlaylistItem ?? FavPlaylistsList?.SelectedItem as PlaylistItem;
        long plId = activePl?.Id ?? _currentSourcePlaylistId;
        var likedPl = FindLikedPlaylist();
        if (likedPl != null && plId == likedPl.Id && _activeViewKey == GetPlaylistCacheKey(likedPl))
            return;

        if (plId != 0 && !_activeViewKey.StartsWith("album_", StringComparison.Ordinal) && !_activeViewKey.StartsWith("qq_album_", StringComparison.Ordinal))
        {
            var createdMatch = _createdPlaylists.FirstOrDefault(p => p.Id == plId);
            var favMatch = createdMatch == null ? _favPlaylists.FirstOrDefault(p => p.Id == plId) : null;
            if (createdMatch != null)
            {
                _activeExpandedLensTarget ??= UserPlaylistsList?.ItemContainerGenerator.ContainerFromItem(createdMatch) as FrameworkElement;
                _activeCompactLensTarget ??= FindCompactItemButton(CompactPlaylistsList, createdMatch);
            }
            else if (favMatch != null)
            {
                _activeExpandedLensTarget ??= FavPlaylistsList?.ItemContainerGenerator.ContainerFromItem(favMatch) as FrameworkElement;
                _activeCompactLensTarget ??= FindCompactItemButton(CompactFavPlaylistsList, favMatch);
            }
        }
        else if (_activeViewKey.StartsWith("album_", StringComparison.Ordinal) || _activeViewKey.StartsWith("qq_album_", StringComparison.Ordinal))
        {
            var albumMatch = FavAlbumsList?.SelectedItem as AlbumItem
                ?? _collectedAlbums.FirstOrDefault(a =>
                    (!string.IsNullOrEmpty(a.ExternalId) && _activeViewKey == $"qq_album_{a.ExternalId}") ||
                    (a.Id > 0 && _activeViewKey == $"album_{a.Id}"));
            if (albumMatch != null)
            {
                _activeExpandedLensTarget ??= FavAlbumsList?.ItemContainerGenerator.ContainerFromItem(albumMatch) as FrameworkElement;
                _activeCompactLensTarget ??= FindCompactItemButton(CompactFavAlbumsList, albumMatch);
            }
        }
    }

    private void SyncSidebarLensImmediate()
    {
        RefreshMissingLibraryLensTargets();
        MoveSidebarLens(SidebarLensFlight, SidebarLens, SidebarLensTravel, SidebarLensScale, SidebarLibraryScroll, _activeExpandedLensTarget, animate: false);
        MoveSidebarLens(CompactLensFlight, CompactSidebarLens, CompactSidebarLensTravel, CompactSidebarLensScale, CompactPlaylistsScroll, _activeCompactLensTarget, animate: false);
    }

    private static void HideSidebarLens(Border lens)
    {
        lens.BeginAnimation(OpacityProperty, null);
        lens.Opacity = 0;
    }

    private void MoveSidebarLens(
        Canvas? flight, Border? lens, TranslateTransform? travel, ScaleTransform? scale,
        ScrollViewer? scrollHost, FrameworkElement? target, bool animate)
    {
        if (flight == null || lens == null || travel == null || scale == null)
            return;

        if (target == null)
        {
            if (animate && flight.IsVisible)
                lens.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)) { EasingFunction = SharedEaseOutCubic });
            else
                HideSidebarLens(lens);
            return;
        }

        // 选中框在独立画布上，不继承列表分组的裁剪或透明度。
        if (!flight.IsVisible) return;
        if (!target.IsVisible || (target is ListBoxItem &&
            ((!_createdGroupOpen && IsDescendantOf(target, CreatedPlaylistsHost)) ||
             (!_favGroupOpen && IsDescendantOf(target, FavPlaylistsHost)) ||
             (!_albumsGroupOpen && IsDescendantOf(target, FavAlbumsHost)))))
        {
            HideSidebarLens(lens);
            return;
        }

        if (target.ActualWidth <= 1 || target.ActualHeight <= 1 || flight.ActualHeight <= 1)
        {
            HideSidebarLens(lens);
            if (animate)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, SyncSidebarLensImmediate);
            return;
        }

        Point pos;
        try
        {
            pos = target.TransformToVisual(flight).Transform(new Point(0, 0));
        }
        catch
        {
            return;
        }

        // 若目标在歌单 ScrollViewer 内且已滚出可视区域，则平滑隐藏透镜，避免悬空溢出
        if (scrollHost != null && IsDescendantOf(target, scrollHost) && scrollHost.ActualHeight > 1)
        {
            var svTop = scrollHost.TransformToVisual(flight).Transform(new Point(0, 0)).Y;
            var svBottom = svTop + scrollHost.ActualHeight;
            if (pos.Y + target.ActualHeight < svTop + 4 || pos.Y > svBottom - 4)
            {
                lens.BeginAnimation(OpacityProperty, null);
                lens.Opacity = 0;
                return;
            }
        }

        double targetX = pos.X;
        double targetY = pos.Y;
        double targetW = target.ActualWidth;
        double targetH = target.ActualHeight;

        bool isCompact = ReferenceEquals(lens, CompactSidebarLens);
        if (!isCompact && _isSidebarAnimating)
        {
            targetW = SidebarLensWidth(targetW);
            animate = false;
        }
        if (isCompact) _compactLensInitialized = true;
        else _sidebarLensInitialized = true;

        if (!animate || lens.Opacity < 0.05)
        {
            travel.BeginAnimation(TranslateTransform.XProperty, null);
            travel.BeginAnimation(TranslateTransform.YProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            lens.BeginAnimation(HeightProperty, null);
            lens.BeginAnimation(WidthProperty, null);
            lens.BeginAnimation(OpacityProperty, null);

            travel.X = targetX;
            travel.Y = targetY;
            scale.ScaleY = 1.0;
            lens.Width = targetW;
            lens.Height = targetH;
            lens.Opacity = 1.0;
            return;
        }

        int fps = EffectiveAnimationFps;
        double dist = Math.Abs(travel.Y - targetY);
        double durMs = Math.Clamp(140.0 + dist * 0.38, 140.0, 280.0);
        var dur = TimeSpan.FromMilliseconds(durMs);
        var ease = SharedEaseOutQuart;

        double curX = travel.X;
        double curY = travel.Y;
        double curW = lens.Width > 0 ? lens.Width : targetW;
        double curH = lens.Height > 0 ? lens.Height : targetH;

        if (Math.Abs(curX - targetX) > 0.5)
        {
            var animX = new DoubleAnimation(curX, targetX, dur) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(animX, fps);
            travel.BeginAnimation(TranslateTransform.XProperty, animX);
        }
        else
        {
            travel.BeginAnimation(TranslateTransform.XProperty, null);
            travel.X = targetX;
        }

        var animY = new DoubleAnimation(curY, targetY, dur) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(animY, fps);
        travel.BeginAnimation(TranslateTransform.YProperty, animY);

        // 仅当目标宽高真正变化（如导航按钮 38px ↔ 歌单行 44px）时才动画化宽高，同高导航切换 100% 走纯 GPU 平移零布局重排
        if (Math.Abs(curW - targetW) > 0.5)
        {
            var animW = new DoubleAnimation(curW, targetW, dur) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(animW, fps);
            lens.BeginAnimation(WidthProperty, animW);
        }
        else
        {
            lens.BeginAnimation(WidthProperty, null);
            lens.Width = targetW;
        }

        if (Math.Abs(curH - targetH) > 0.5)
        {
            var animH = new DoubleAnimation(curH, targetH, dur) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(animH, fps);
            lens.BeginAnimation(HeightProperty, animH);
        }
        else
        {
            lens.BeginAnimation(HeightProperty, null);
            lens.Height = targetH;
        }

        // 按飞行距离等比弹性微拉伸 + 玻璃斜向高光扫光（Glint）
        if (dist > 4)
        {
            double peakScale = 1.0 + Math.Min(0.065, dist / 1500.0);
            var stretch = new DoubleAnimationUsingKeyFrames { Duration = dur };
            stretch.KeyFrames.Add(new EasingDoubleKeyFrame(peakScale, KeyTime.FromPercent(0.32), SharedEaseOutCubic));
            stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), SharedEaseOutQuart));
            Timeline.SetDesiredFrameRate(stretch, fps);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, stretch);

            var glint = isCompact ? CompactSidebarLensGlint : SidebarLensGlint;
            if (glint != null)
            {
                double startG = -targetW * 0.35;
                double endG = targetW * 1.15;
                var glintAnim = new DoubleAnimation(startG, endG, TimeSpan.FromMilliseconds(340)) { EasingFunction = SharedEaseOutCubic };
                Timeline.SetDesiredFrameRate(glintAnim, fps);
                glint.BeginAnimation(TranslateTransform.XProperty, glintAnim);
            }
        }

        if (lens.Opacity < 0.99)
            lens.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = SharedEaseOutCubic });
    }

    private static bool IsDescendantOf(DependencyObject? child, DependencyObject ancestor)
    {
        while (child != null)
        {
            if (ReferenceEquals(child, ancestor))
                return true;
            child = VisualTreeHelper.GetParent(child);
        }
        return false;
    }

    private static void SetNavActive(Button? btn, Border? indicator, TextBlock? label, bool active)
    {
        if (indicator != null)
            indicator.Opacity = 0;
        if (label != null)
            label.FontWeight = FontWeights.Normal;
        if (btn != null)
            btn.ClearValue(Control.BackgroundProperty);
    }

    private void SidebarDrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidebarCollapsed)
            SetSidebarCollapsed(true, animate: true);
    }

    private async Task LoadDiscoverAsync()
    {
        SearchSuggestPopup.IsOpen = false;
        PushNavAction(LoadDiscoverAsync);

        // 首页也是一个“视图”，必须声明自己的 key：否则返回首页后，
        // 仍在飞行中的歌单/歌手请求会通过 _activeViewKey 校验把首页的曲目集覆盖掉。
        _activeViewKey = "discover";
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        if (_activeSource == MusicSource.QQ)
        {
            ViewTitleText.Text = "QQ 音乐";
            ViewSubtitleText.Text = "为你精选 QQ 音乐的热歌与新碟";
        }
        else
        {
            ViewTitleText.Text = "探索推荐";
            ViewSubtitleText.Text = "为你精选网易云热门歌单";
        }

        DiscoverView.Visibility = Visibility.Visible;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        TrackListView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        HeroActionRow.Visibility = Visibility.Collapsed;
        HeroCoverBorder.Visibility = Visibility.Collapsed;
        AnimateContentSwitch();

        if (_discoverPlaylists.Count > 0 && _newSongs.Count > 0)
            return;

        await RefreshDiscoverInBackgroundAsync(showSpinner: _discoverPlaylists.Count == 0);
    }

    private void QuickTileLiked_Click(object sender, MouseButtonEventArgs e) => NavLiked_Click(this, new RoutedEventArgs());

    private async void QuickLikedPlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var liked = FindLikedPlaylist();
        if (liked == null)
        {
            NavLiked_Click(this, new RoutedEventArgs());
            return;
        }
        await OpenPlaylistAsync(liked);
        if (_activeViewKey == PlaylistCacheKey(liked) && _currentTracks.Count > 0)
        {
            _queueSourceName = liked.Name;
            SetPlaybackQueue(_allTracksInView, _currentTracks[0], likedPlaylistId: _viewLikedPlaylistId);
            await PlayTrackAsync(_currentTracks[0]);
        }
    }

    private void HeroCardClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid g && g.Clip is RectangleGeometry rg && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            rg.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateHomeQuickTiles()
    {
        try
        {
            var liked = FindLikedPlaylist();
            if (QuickLikedSubText != null)
                QuickLikedSubText.Text = liked != null && liked.TrackCount > 0
                    ? $"{liked.TrackCount} 首红心歌曲"
                    : "红心收藏 · 一键播放";
        }
        catch { }
    }

    private async void NewSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _queueSourceName = _activeSource == MusicSource.QQ ? "QQ 音乐新歌速递" : "新歌速递";
            SetPlaybackQueue(_newSongs, track);
            await PlayTrackAsync(track);
        }
    }

    private async void NavDiscover_Click(object sender, RoutedEventArgs e)
    {
        UserPlaylistsList.SelectedItem = null;
        await LoadDiscoverAsync();
    }

    private string AccountScope(MusicSource source) => source == MusicSource.QQ ? $"qq_{_qq.LibraryScope}" : $"ne_{_api.CurrentUser.UserId}";
    private string PlaylistCacheKey(PlaylistItem pl) => $"pl_{AccountScope(pl.Source)}_{pl.Id}";

    private async void NavStats_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
        await OpenListeningStatsAsync();
    }

    private async void NavRecent_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
        await OpenRecentAsync();
    }

    private Task OpenRecentAsync()
    {
        SearchSuggestPopup.IsOpen = false;
        PushNavAction(OpenRecentAsync);
        _activeViewKey = "recent";
        _currentSourcePlaylistId = 0;
        var list = _recentTracks.ToList();
        ShowTrackView("最近播放", list.Count > 0 ? $"最近播放过 {list.Count} 首歌曲" : "播放任意歌曲后，这里会自动记录你的最近播放");
        ReplaceCurrentTracks(list);
        UpdateNavIndicators();
        return Task.CompletedTask;
    }

    private PlaylistItem? FindLikedPlaylist() => FindLikedPlaylist(_activeSource);

    private PlaylistItem? FindLikedPlaylist(MusicSource source)
    {
        if (source == MusicSource.QQ)
            return _userPlaylists.FirstOrDefault(p => p.Source == source && p.IsMine &&
                (p.ExternalId == "liked" || p.ExternalKind == 201));
        if (source != MusicSource.Netease) return null;
        var official = _userPlaylists.FirstOrDefault(p => p.Source == source && p.IsMine && p.IsLikedPlaylist == true);
        if (official != null) return official;
        // Legacy cache entries lack specialType. Never fall back to an arbitrary created playlist.
        var first = _userPlaylists.FirstOrDefault(p => p.Source == source && p.IsMine);
        return first is { IsLikedPlaylist: null } && (first.Name == "我喜欢的音乐" ||
            first.Name == _api.CurrentUser.Nickname + "喜欢的音乐") ? first : null;
    }

    private async void NavLiked_Click(object sender, RoutedEventArgs e)
    {
        bool loggedIn = _activeSource == MusicSource.QQ ? _qq.HasCookie : _api.CurrentUser.IsLoggedIn;
        if (!loggedIn)
        {
            ShowToast(_activeSource == MusicSource.QQ ? "请先扫码登录 QQ 音乐查看「我喜欢的音乐」" : "请先扫码登录网易云音乐查看「我喜欢的音乐」");
            if (!await ShowLoginOverlayAsync(_activeSource))
                return;
        }

        var liked = FindLikedPlaylist();
        if (liked == null)
        {
            ShowToast("暂未找到「我喜欢的音乐」歌单，请稍候刷新");
            return;
        }
        await OpenPlaylistAsync(liked);
    }

    private async void NavLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        await OpenLocalMusicAsync();
    }

    private async Task OpenLocalMusicAsync()
    {
        PushNavAction(() => OpenLocalMusicAsync());
        _activeViewKey = "local_music";
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();
        ShowTrackView("本地音乐", "仅支持未加密开放格式（MP3 / FLAC / WAV / M4A / AAC / OGG / OPUS）");
        BeginTrackListSkeleton();
        try
        {
            var tracks = await Task.Run(() => _localMusic.BuildTrackList());
            if (_activeViewKey != "local_music") return;
            ViewSubtitleText.Text = tracks.Count > 0
                ? $"本地开放格式曲库 · 共 {tracks.Count} 首（零网络流量 · 支持同目录 .lrc 歌词）"
                : "点击上方「＋ 添加文件」或「＋ 添加文件夹」导入本地音频（不支持加密格式）";
            ReplaceCurrentTracks(tracks, animateReveal: true);
        }
        catch (Exception ex)
        {
            EndTrackListSkeleton(animateReveal: false);
            ShowToast($"加载本地音乐失败：{ex.Message}");
        }
    }

    private async void LocalAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地开放格式音频文件",
            Multiselect = true,
            Filter = "支持的标准音频|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.ogg;*.opus;*.wma"
        };
        if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0)
            return;

        var (added, skipped) = await Task.Run(() => _localMusic.AddFiles(dlg.FileNames));
        if (_activeViewKey == "local_music")
            await OpenLocalMusicAsync();
        ShowToast(skipped > 0
            ? $"已导入 {added} 首本地歌曲（已跳过 {skipped} 个不支持的格式）"
            : (added > 0 ? $"已导入 {added} 首本地歌曲" : "所选歌曲已在本地曲库中"));
    }

    private async void LocalAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择包含本地音频的文件夹（仅扫描开放未加密格式）"
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        ShowToast("正在扫描文件夹中的标准音频...");
        var (added, _) = await Task.Run(() => _localMusic.AddFolder(dlg.FolderName));
        if (_activeViewKey == "local_music")
            await OpenLocalMusicAsync();
        ShowToast(added > 0 ? $"已从文件夹导入 {added} 首本地歌曲" : "该文件夹下未发现新的支持格式音频");
    }

    private sealed class StatsRankRowItem
    {
        public int Rank { get; init; }
        public TrackItem Track { get; init; } = new();
        public string Name => Track.Name;
        public string Artists => Track.Artists;
        public string CoverUrl => Track.CoverUrl;
        public string CountText { get; init; } = string.Empty;
    }

    private sealed class StatsFriendRowItem
    {
        public int Rank { get; init; }
        public string Nickname { get; init; } = string.Empty;
        public string DurationText { get; init; } = string.Empty;
    }

    private string _statsNeteaseTab = "week";
    private List<TrackItem> _statsRankTracks = [];
    private int _statsLoadGen;

    private void UpdateStatsTabVisuals()
    {
        if (StatsTabWeekBtn == null || StatsTabAllBtn == null || StatsTabRecentBtn == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        (Button Btn, string Key)[] tabs =
        [
            (StatsTabWeekBtn, "week"),
            (StatsTabAllBtn, "all"),
            (StatsTabRecentBtn, "recent")
        ];
        foreach (var (btn, key) in tabs)
        {
            bool active = _statsNeteaseTab == key;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private async void StatsTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tab && tab != _statsNeteaseTab)
        {
            _statsNeteaseTab = tab;
            UpdateStatsTabVisuals();
            await LoadListeningStatsDataAsync(allowAutoFallback: false);
        }
    }

    private async void StatsRefresh_Click(object sender, RoutedEventArgs e) =>
        await LoadListeningStatsDataAsync(allowAutoFallback: false);

    private async void StatsPlayAll_Click(object sender, RoutedEventArgs e)
    {
        if (_statsRankTracks.Count == 0)
        {
            ShowToast("当前听歌排行暂无可播放歌曲");
            return;
        }
        _queueSourceName = _activeSource == MusicSource.QQ ? "QQ 音乐听歌排行" : "网易云听歌排行";
        SetPlaybackQueue(_statsRankTracks, _statsRankTracks[0]);
        await PlayTrackAsync(_statsRankTracks[0]);
    }

    /// <summary>官方听歌统计页：拉取网易云音乐或 QQ 音乐账号官方听歌数据与排行。</summary>
    private async Task OpenListeningStatsAsync()
    {
        SearchSuggestPopup.IsOpen = false;
        UserPlaylistsList.SelectedItem = null;

        bool isQQ = _activeSource == MusicSource.QQ;
        bool loggedIn = isQQ ? _qq.HasCookie : _api.CurrentUser.IsLoggedIn;
        if (!loggedIn)
        {
            ShowToast(isQQ ? "请先登录 QQ 音乐查看官方听歌统计" : "请先登录网易云音乐查看官方听歌统计");
            if (!await ShowLoginOverlayAsync(_activeSource))
                return;
        }

        PushNavAction(OpenListeningStatsAsync);
        _activeViewKey = "listening_stats";
        _currentSourcePlaylistId = 0;

        DiscoverView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ListeningStatsView.Visibility = Visibility.Visible;
        ListeningStatsView.ScrollToTop();
        UpdateNavIndicators();
        AnimateContentSwitch();

        await LoadListeningStatsDataAsync(allowAutoFallback: true);
    }

    private static string FormatRelativePlayTime(long playTimeMs)
    {
        if (playTimeMs <= 0) return "云端记录";
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(playTimeMs).ToLocalTime();
        var span = DateTimeOffset.Now - dt;
        if (span.TotalMinutes < 2) return "刚刚听过";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays} 天前";
        return dt.ToString("MM-dd");
    }

    private async Task LoadListeningStatsDataAsync(bool allowAutoFallback)
    {
        int gen = ++_statsLoadGen;
        _statsRankTracks = [];
        StatsRankList.ItemsSource = null;
        bool isQQ = _activeSource == MusicSource.QQ;
        int loadingGen = BeginLoading();

        try
        {
            if (StatsEmptyHint != null) StatsEmptyHint.Visibility = Visibility.Collapsed;
            if (StatsNeteaseTabs != null) StatsNeteaseTabs.Visibility = isQQ ? Visibility.Collapsed : Visibility.Visible;

            if (!isQQ)
            {
                if (StatsSourceBadge != null) StatsSourceBadge.Text = "网易云音乐 · 官方听歌数据";
                if (StatsTodayCaption != null) StatsTodayCaption.Text = "累计听歌";
                if (StatsTodaySubText != null) StatsTodaySubText.Text = "网易云官方账号累计听歌首数";
                if (StatsLevelCaption != null) StatsLevelCaption.Text = "网易云等级";
                if (StatsLevelSubText != null) StatsLevelSubText.Text = _api.CurrentUser.VipType > 0 ? "黑胶 VIP 账号" : "普通账号";
                if (StatsThirdCaption != null) StatsThirdCaption.Text = "当前榜单";
                if (StatsFriendsTitle != null) StatsFriendsTitle.Visibility = Visibility.Collapsed;
                if (StatsFriendList != null)
                {
                    StatsFriendList.Visibility = Visibility.Collapsed;
                    StatsFriendList.ItemsSource = null;
                }
                UpdateStatsTabVisuals();

                var statsTask = _api.GetListenStatsAsync();
                List<StatsRankRowItem> rows = [];
                List<TrackItem> tracks = [];

                async Task<List<StatsRankRowItem>> FetchNeteaseTabAsync(string tab)
                {
                    if (tab == "recent")
                    {
                        var recent = await _api.GetRecentPlayedSongsAsync(50);
                        return recent.Select((x, idx) => new StatsRankRowItem
                        {
                            Rank = idx + 1,
                            Track = x.Track,
                            CountText = FormatRelativePlayTime(x.PlayTimeMs)
                        }).ToList();
                    }

                    bool week = tab == "week";
                    var rank = await _api.GetListenRankAsync(50, week: week);
                    return rank.Select((x, idx) => new StatsRankRowItem
                    {
                        Rank = idx + 1,
                        Track = x.Track,
                        CountText = x.PlayCount > 0 ? $"播放 {x.PlayCount} 次" : "官方排行"
                    }).ToList();
                }

                rows = await FetchNeteaseTabAsync(_statsNeteaseTab);
                if (allowAutoFallback && rows.Count == 0 && _statsNeteaseTab == "week")
                {
                    var allRows = await FetchNeteaseTabAsync("all");
                    if (allRows.Count > 0)
                    {
                        _statsNeteaseTab = "all";
                        rows = allRows;
                    }
                    else
                    {
                        var recentRows = await FetchNeteaseTabAsync("recent");
                        if (recentRows.Count > 0)
                        {
                            _statsNeteaseTab = "recent";
                            rows = recentRows;
                        }
                    }
                }

                var (level, listenSongs) = await statsTask;
                if (gen != _statsLoadGen || _activeViewKey != "listening_stats") return;

                UpdateStatsTabVisuals();
                if (StatsTodayText != null) StatsTodayText.Text = listenSongs > 0 ? $"{listenSongs:N0} 首" : "—";
                if (StatsLevelText != null) StatsLevelText.Text = level > 0 ? $"Lv.{level}" : "—";
                if (StatsThirdText != null) StatsThirdText.Text = $"{rows.Count} 首";
                if (StatsRankCaption != null)
                {
                    StatsRankCaption.Text = _statsNeteaseTab switch
                    {
                        "week" => "网易云音乐官方最近一周听歌排行（按播放次数降序）",
                        "all" => "网易云音乐官方所有时间听歌排行（按累计播放次数降序）",
                        _ => "网易云音乐官方云端最近播放记录"
                    };
                }

                tracks = rows.Select(r => r.Track).ToList();
                SyncLikedFlags(tracks);
                SyncPlayingFlags(tracks);
                _statsRankTracks = tracks;
                StatsRankList.ItemsSource = rows;

                if (StatsEmptyHint != null)
                {
                    if (rows.Count == 0)
                    {
                        StatsEmptyHint.Text = _statsNeteaseTab == "recent"
                            ? "暂未获取到云端最近播放记录，请稍后刷新重试。"
                            : "当前分组暂无官方排行数据（若你在网易云设置了隐藏听歌排行，可点击右上角切换到「云端最近」查看）。";
                        StatsEmptyHint.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        StatsEmptyHint.Visibility = Visibility.Collapsed;
                    }
                }
            }
            else
            {
                if (StatsSourceBadge != null) StatsSourceBadge.Text = "QQ 音乐 · 官方听歌数据";
                if (StatsTodayCaption != null) StatsTodayCaption.Text = "今日听歌";
                if (StatsTodaySubText != null) StatsTodaySubText.Text = "QQ 音乐今日累计听歌时长";
                if (StatsLevelCaption != null) StatsLevelCaption.Text = "音响力等级";
                if (StatsThirdCaption != null) StatsThirdCaption.Text = "最近常听";

                var statTask = _qq.GetListeningStatAsync();
                var rankTask = _qq.GetListenRankAsync(30);
                var friendTask = _qq.GetFriendRankAsync(15);
                await Task.WhenAll(statTask, rankTask, friendTask);
                if (gen != _statsLoadGen || _activeViewKey != "listening_stats") return;

                var stat = statTask.Result;
                var rank = rankTask.Result;
                var friends = friendTask.Result;

                static string FormatQqDuration(int seconds) => seconds >= 60 ? $"{seconds / 60} 分钟" : $"{Math.Max(0, seconds)} 秒";

                if (StatsTodayText != null) StatsTodayText.Text = stat is { } s1 ? FormatQqDuration(s1.TodaySeconds) : "—";
                if (StatsLevelText != null) StatsLevelText.Text = stat is { } s2 ? $"Lv.{s2.Level}" : "—";
                if (StatsLevelSubText != null)
                    StatsLevelSubText.Text = stat is { } s3 && !string.IsNullOrWhiteSpace(s3.LevelName)
                        ? $"{s3.LevelName}（{s3.Value}/{s3.NextValue}）"
                        : "QQ 音乐音响力";
                if (StatsThirdText != null) StatsThirdText.Text = $"{rank.Count} 首";
                if (StatsRankCaption != null) StatsRankCaption.Text = "QQ 音乐官方最近播放（按累计听歌次数排序）";

                var rows = rank.Select((x, idx) => new StatsRankRowItem
                {
                    Rank = idx + 1,
                    Track = x.Track,
                    CountText = x.ListenCount > 0 ? $"播放 {x.ListenCount} 次" : "最近听过"
                }).ToList();

                var tracks = rows.Select(r => r.Track).ToList();
                SyncLikedFlags(tracks);
                SyncPlayingFlags(tracks);
                _statsRankTracks = tracks;
                StatsRankList.ItemsSource = rows;

                if (StatsEmptyHint != null)
                {
                    StatsEmptyHint.Text = "暂未获取到 QQ 音乐官方听歌排行，请确认账号登录态有效后重试。";
                    StatsEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                if (StatsFriendsTitle != null && StatsFriendList != null)
                {
                    bool hasFriends = friends.Count > 0;
                    StatsFriendsTitle.Visibility = hasFriends ? Visibility.Visible : Visibility.Collapsed;
                    StatsFriendList.Visibility = hasFriends ? Visibility.Visible : Visibility.Collapsed;
                    StatsFriendList.ItemsSource = hasFriends
                        ? friends.Select(f => new StatsFriendRowItem
                        {
                            Rank = f.Rank,
                            Nickname = f.Nickname,
                            DurationText = FormatQqDuration(f.Seconds)
                        }).ToList()
                        : null;
                }
            }
        }
        catch (Exception ex)
        {
            if (gen == _statsLoadGen && _activeViewKey == "listening_stats")
                ShowToast($"获取官方听歌统计失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }
    }

    private static List<TrackItem> LoadRecentTracksFromDisk()
        => LocalCacheService.Read<List<TrackItem>>(RecentTracksPath)?.Where(t => t != null).Take(100).ToList() ?? [];

    private void RecordRecentTrack(TrackItem track)
    {
        var key = TrackKey.From(track);
        _recentTracks.RemoveAll(t => TrackKey.From(t) == key);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > 100) _recentTracks.RemoveAt(_recentTracks.Count - 1);
        var snapshot = _recentTracks.ToList();
        if (_activeViewKey == "recent")
        {
            ViewSubtitleText.Text = $"最近播放过 {snapshot.Count} 首歌曲";
            ReplaceCurrentTracks(snapshot);
        }
        var revision = Interlocked.Increment(ref _recentSaveRevision);
        _ = Task.Run(() =>
        {
            lock (_recentSaveLock)
                if (revision == Volatile.Read(ref _recentSaveRevision)) LocalCacheService.Write(RecentTracksPath, snapshot);
        });
    }

    private async Task<List<TrackItem>?> GetCachedTracksAsync(string cacheKey)
    {
        if (_playlistMemoryCache.TryGetValue(cacheKey, out var mem))
            return mem;
        var disk = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(cacheKey));
        if (disk != null)
            CachePlaylistInMemory(cacheKey, disk);
        return disk;
    }

    private bool _syncingPlaylistSelection;

    private async void UserPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection || IsPlaylistBatchMode || UserPlaylistsList.SelectedItem is not PlaylistItem pl)
            return;
        _syncingPlaylistSelection = true;
        try
        {
            if (FavPlaylistsList != null) FavPlaylistsList.SelectedItem = null;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = null;
        }
        finally { _syncingPlaylistSelection = false; }
        await OpenPlaylistAsync(pl);
    }

    private async void DiscoverCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is PlaylistItem pl)
        {
            await OpenPlaylistAsync(pl);
        }
    }

    /// <summary>首页通透歌单封面悬停选中特效：平滑微浮 + 1.04x 轻缩放 + 毛玻璃播放按钮与光晕边框淡入（独立实例变换，绝不触发冻结异常）。</summary>
    private void CoverCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: true);
    }

    private void CoverCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: false);
    }

    private static void AnimateCoverCardHover(Panel root, bool hovered)
    {
        if (root.Children.Count == 0 || root.Children[0] is not Grid coverStage)
            return;

        // DataTemplate 内声明的 Transform 会被 WPF 自动 Freeze；在 C# 首次悬停时按需创建可变 TransformGroup，彻底杜绝冻结异常！
        if (coverStage.RenderTransform is not TransformGroup tg || tg.IsFrozen || tg.Children.Count < 2 ||
            tg.Children[0] is not ScaleTransform st || st.IsFrozen ||
            tg.Children[1] is not TranslateTransform tt || tt.IsFrozen)
        {
            st = new ScaleTransform(1.0, 1.0);
            tt = new TranslateTransform(0.0, 0.0);
            tg = new TransformGroup();
            tg.Children.Add(st);
            tg.Children.Add(tt);
            coverStage.RenderTransform = tg;
        }

        var dur = TimeSpan.FromMilliseconds(hovered ? 260 : 220);
        double s = hovered ? 1.04 : 1.0;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(hovered ? -5.0 : 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (coverStage.FindName("CoverHoverOverlay") is Border overlay)
        {
            overlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(hovered ? 180 : 160)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private int _playlistOpenGen;
    private long _viewLikedPlaylistId;

    private long GetLikedPlaylistId(PlaylistItem playlist)
    {
        if (!playlist.IsMine) return 0;
        if (playlist.Source == MusicSource.QQ)
            return playlist.ExternalId == "liked" || playlist.ExternalKind == 201 ? -1 : 0;
        if (playlist.Source != MusicSource.Netease || playlist.Id <= 0) return 0;
        return playlist.IsLikedPlaylist == true ||
            (playlist.IsLikedPlaylist == null && FindLikedPlaylist(playlist.Source)?.Id == playlist.Id)
            ? playlist.Id : 0;
    }

    private async Task OpenPlaylistAsync(PlaylistItem pl)
    {
        SearchSuggestPopup.IsOpen = false;
        PushNavAction(() => OpenPlaylistAsync(pl));
        var cacheKey = PlaylistCacheKey(pl);
        int myGen = ++_playlistOpenGen;
        long likedId = GetLikedPlaylistId(pl);
        _activeViewKey = cacheKey;
        _currentSourcePlaylistId = pl.Source == MusicSource.Netease ? pl.Id : 0;

        // 立即同步展开态与收起态的选中歌单（点一次即精准高亮，无需点两次）
        _syncingPlaylistSelection = true;
        try
        {
            var createdMatch = _createdPlaylists.FirstOrDefault(x => x.Source == pl.Source && x.Id == pl.Id);
            var favMatch = createdMatch == null ? _favPlaylists.FirstOrDefault(x => x.Source == pl.Source && x.Id == pl.Id) : null;
            if (UserPlaylistsList != null) UserPlaylistsList.SelectedItem = createdMatch;
            if (FavPlaylistsList != null) FavPlaylistsList.SelectedItem = favMatch;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = null;
        }
        finally { _syncingPlaylistSelection = false; }

        UpdateNavIndicators();
        ShowTrackView(pl.Name, $"共 {pl.TrackCount} 首歌曲", pl.CoverUrl);

        // 先让出 1 个渲染帧，让侧边栏选中透镜的滑动过渡与歌单头图立刻流畅起飞，再装载歌单曲目列表
        await Dispatcher.Yield(DispatcherPriority.Render);
        if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
            return;

        var cached = await GetCachedTracksAsync(cacheKey);
        // 快速连点多个歌单时，已过期的旧任务立即丢弃，绝不把旧歌单刷进 TracksListBox
        if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
            return;

        bool hasCache = cached is { Count: > 0 };
        int loadingGen = 0;
        if (hasCache)
        {
            // Instant 0ms switch with smooth upward reveal!
            pl.TrackCount = cached!.Count;
            ViewSubtitleText.Text = $"共 {cached.Count} 首歌曲";
            ReplaceCurrentTracks(cached, animateReveal: true, likedPlaylistId: likedId);
            SyncQqPlaylistCoverFromTracks(pl, cached!, cacheKey);

            // 有缓存时延迟 220ms 再发起后台网络校验：快速连续翻看多个歌单时跳过中间歌单的无效网络与磁盘开销
            await Task.Delay(220);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
                return;
        }
        else
        {
            BeginTrackListSkeleton();
            loadingGen = BeginLoading();
        }

        try
        {
            var tracks = pl.Source == MusicSource.QQ
                ? await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind)
                : await _api.GetPlaylistTracksAsync(pl.Id);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey)
                return;

            bool changed = !hasCache || HasPlaylistTracksChanged(cached, tracks);

            if (pl.TrackCount != tracks.Count)
            {
                pl.TrackCount = tracks.Count;
                SaveStartupCache();
            }

            CachePlaylistInMemory(cacheKey, tracks);
            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cacheKey, tracks));
            SyncQqPlaylistCoverFromTracks(pl, tracks, cacheKey);

            if (changed)
            {
                ViewSubtitleText.Text = $"共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: !hasCache, likedPlaylistId: likedId);
            }
        }
        catch (Exception ex)
        {
            if (!hasCache && myGen == _playlistOpenGen && _activeViewKey == cacheKey)
            {
                EndTrackListSkeleton(animateReveal: false);
                ShowToast($"加载歌单失败：{ex.Message}");
            }
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void SingleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is ArtistRef artist)
        {
            if (artist.Source == MusicSource.Netease)
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
            else if (artist.Source == MusicSource.QQ && !string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else ShowToast("暂无该歌手详情");
        }
    }

    private async void ImmersiveSingleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is ArtistRef artist)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());

            if (artist.Source == MusicSource.Netease)
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
            else if (artist.Source == MusicSource.QQ && !string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else ShowToast("暂无该歌手详情");
        }
    }

    private async void TrackAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async void CurrentAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async Task OpenAlbumFromTrackAsync(TrackItem track)
    {
        if (string.IsNullOrWhiteSpace(track.Album))
            return;

        if (track.Source != MusicSource.Netease)
        {
            if (track.Source == MusicSource.QQ && !string.IsNullOrWhiteSpace(track.ExternalAlbumId))
                await OpenAlbumAsync(new AlbumItem { Source = MusicSource.QQ, ExternalId = track.ExternalAlbumId,
                    Name = track.Album, ArtistName = track.PrimaryArtistName, CoverUrl = track.CoverUrl });
            else ShowToast("暂无该专辑详情");
            return;
        }
        long albumId = track.AlbumId;
        if (albumId <= 0)
        {
            int albumLoadingGen = BeginLoading();
            try
            {
                albumId = await _api.SearchAlbumIdByNameAsync(track.Album, track.PrimaryArtistName);
            }
            catch
            {
                albumId = 0;
            }
            finally
            {
                EndLoading(albumLoadingGen);
            }
        }

        if (albumId > 0)
        {
            await OpenAlbumAsync(new AlbumItem
            {
                Id = albumId,
                Name = track.Album,
                CoverUrl = track.CoverUrl
            });
        }
        else
        {
            ShowToast($"未找到专辑《{track.Album}》");
        }
    }

    private async void ArtistName_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenArtistProfileAsync(track);
        }
    }

    private async void CurrentArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenArtistProfileAsync(track);
        }
    }

    private static bool IsQqPlaceholderCover(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return true;
        return url.Contains("mediastyle/y/img/cover_", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("cover_love", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("default", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncQqPlaylistCoverFromTracks(PlaylistItem pl, IReadOnlyList<TrackItem> tracks, string? activeCacheKey = null)
    {
        if (pl.Source != MusicSource.QQ)
            return;
        if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
            return;

        var firstCover = tracks.FirstOrDefault(t => !string.IsNullOrEmpty(t.CoverUrl))?.CoverUrl;
        if (string.IsNullOrEmpty(firstCover))
            return;

        if (!string.Equals(pl.CoverUrl, firstCover, StringComparison.Ordinal))
            pl.CoverUrl = firstCover;

        if (!string.IsNullOrEmpty(activeCacheKey) && _activeViewKey == activeCacheKey)
            _ = LoadHeroCoverAsync(firstCover);
    }

    private async Task OpenArtistProfileAsync(TrackItem track)
    {
        var artistName = string.IsNullOrWhiteSpace(track.PrimaryArtistName)
            ? track.Artists.Split(" / ")[0].Trim()
            : track.PrimaryArtistName;
        if (string.IsNullOrWhiteSpace(artistName))
            return;

        if (track.Source == MusicSource.QQ)
        {
            if (string.IsNullOrEmpty(track.ExternalArtistId)) { ShowToast("该曲缺少 QQ 音乐歌手编号"); return; }
            await OpenQQArtistProfileAsync(track.ExternalArtistId, artistName, track.CoverUrl);
            return;
        }

        if (track.Source == MusicSource.Netease)
            await OpenArtistProfileByIdAsync(track.PrimaryArtistId, artistName, track.CoverUrl);
        else ShowToast("暂无该歌手详情");
    }

    /// <summary>QQ 音源的歌手主页：歌手详情 + 热门歌曲 + 专辑。</summary>
    private async Task OpenQQArtistProfileAsync(string singerMid, string artistName, string? fallbackAvatar = null)
    {
        if (string.IsNullOrWhiteSpace(singerMid))
            return;

        PushNavAction(() => OpenQQArtistProfileAsync(singerMid, artistName, fallbackAvatar));
        UserPlaylistsList.SelectedItem = null;
        SearchSuggestPopup.IsOpen = false;
        var cacheKey = $"qq_artist_{singerMid}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        DiscoverView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Visible;
        ArtistProfileView.ScrollToTop();
        ArtistHeroNameText.Text = artistName;
        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty, null);
        ArtistHeroAvatarEllipse.Opacity = 0;
        ArtistLatestCover.BeginAnimation(OpacityProperty, null);
        ArtistLatestCover.Source = null;
        ArtistLatestCover.Opacity = 0;
        ArtistLatestPanel.Visibility = Visibility.Collapsed;
        ArtistLatestPanel.Opacity = 0;
        ArtistTopSongsGrid.Opacity = 0;
        ArtistAlbumsGrid.Opacity = 0;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
        AnimateContentSwitch();

        int loadingGen = BeginLoading();

        try
        {
            var infoTask = _qq.GetArtistInfoAsync(singerMid, 50);
            var albumsTask = _qq.GetArtistAlbumsAsync(singerMid, 100);
            var info = await infoTask;

            if (_activeViewKey != cacheKey)
                return;

            if (info == null)
            {
                ShowToast("QQ 音乐没返回这位歌手的信息");
                return;
            }

            _currentArtistId = 0;
            _currentArtistMid = singerMid;
            _currentArtistIsQQ = true;
            _currentArtistFollowed = info.IsFollowed;
            _currentArtistName = string.IsNullOrWhiteSpace(info.Name) ? artistName : info.Name;
            _currentArtistAvatar = info.AvatarUrl;
            _currentArtistBrief = info.Brief;
            _currentArtistAllHotSongs = info.HotSongs;
            ArtistHeroNameText.Text = _currentArtistName;
            UpdateArtistFollowVisual();

            SyncLikedFlags(info.HotSongs);
            _artistTopSongs9.Clear();
            foreach (var s in info.HotSongs.Take(9)) _artistTopSongs9.Add(s);

            // 热门歌曲到位立刻收起加载遮罩，头像与全部专辑流式异步补齐
            EndLoading(loadingGen);
            loadingGen = 0;
            AnimateArtistSectionIn(ArtistTopSongsGrid, delayMs: 0);

            var avatarUrl = string.IsNullOrEmpty(info.AvatarUrl) ? fallbackAvatar : info.AvatarUrl;
            if (!string.IsNullOrEmpty(avatarUrl))
            {
                _ = _imageCache.GetImageAsync(avatarUrl, ScaleImageDecodeSize(220)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistHeroAvatarBrush.ImageSource = t.Result;
                                ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty,
                                    ImageFade300);
                            }
                        });
                });
            }

            var albums = await albumsTask;
            if (_activeViewKey != cacheKey)
                return;

            _artistAlbums.Clear();
            if (albums.Count > 0)
            {
                _currentArtistLatestAlbum = albums[0];
                ArtistLatestPanel.Visibility = Visibility.Visible;
                ArtistLatestDate.Text = albums[0].DateText;
                ArtistLatestName.Text = albums[0].Name;
                ArtistLatestMeta.Text = albums[0].Size > 0 ? $"{albums[0].Size} 首歌曲" : "最新发布";
                AnimateArtistSectionIn(ArtistLatestPanel, delayMs: 30);
                _ = _imageCache.GetImageAsync(albums[0].CoverUrl, ScaleImageDecodeSize(200)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistLatestCover.Source = t.Result;
                                ArtistLatestCover.BeginAnimation(OpacityProperty,
                                    ImageFade260);
                            }
                        });
                });

                PopulateArtistAlbumsPaged(albums);
                AnimateArtistSectionIn(ArtistAlbumsGrid, delayMs: 80);
            }
            else
            {
                _artistAlbums.Clear();
                ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
            }

            // 粉丝数塞到副标题里，和网易云页面观感一致
            if (info.Fans > 0)
                ViewSubtitleText.Text = $"{_currentArtistName} · {info.Fans:N0} 粉丝";
        }
        catch (Exception ex)
        {
            ShowToast($"加载 QQ 音乐歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async Task OpenArtistProfileByIdAsync(long artistId, string artistName, string? fallbackAvatar = null)
    {
        PushNavAction(() => OpenArtistProfileByIdAsync(artistId, artistName, fallbackAvatar));
        UserPlaylistsList.SelectedItem = null;
        SearchSuggestPopup.IsOpen = false;
        var cacheKey = artistId > 0 ? $"artist_{artistId}" : $"artist_name_{artistName}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        DiscoverView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Visible;
        ArtistProfileView.ScrollToTop();
        ArtistHeroNameText.Text = artistName;
        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty, null);
        ArtistHeroAvatarEllipse.Opacity = 0;
        ArtistLatestCover.BeginAnimation(OpacityProperty, null);
        ArtistLatestCover.Source = null;
        ArtistLatestCover.Opacity = 0;
        ArtistLatestPanel.Visibility = Visibility.Collapsed;
        ArtistLatestPanel.Opacity = 0;
        ArtistTopSongsGrid.Opacity = 0;
        ArtistAlbumsGrid.Opacity = 0;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
        AnimateContentSwitch();

        int loadingGen = BeginLoading();

        try
        {
            // 已知 artistId 时并行拉取歌手详情与全部专辑（最多 100 张），省掉串行等待！
            var detailTask = _api.GetArtistDetailAsync(artistId, artistName);
            Task<List<AlbumItem>>? albumsTask = artistId > 0 ? _api.GetArtistAlbumsAsync(artistId, 100) : null;

            var (resolvedId, name, avatarUrl, brief, isFollowed, hotSongs) = await detailTask;
            if (_activeViewKey != cacheKey)
                return;

            albumsTask ??= _api.GetArtistAlbumsAsync(resolvedId, 100);

            _currentArtistId = resolvedId;
            _currentArtistMid = string.Empty;
            _currentArtistIsQQ = false;
            _currentArtistFollowed = isFollowed;
            _currentArtistName = name;
            _currentArtistAvatar = avatarUrl;
            _currentArtistBrief = brief;
            _currentArtistAllHotSongs = hotSongs;
            ArtistHeroNameText.Text = name;
            UpdateArtistFollowVisual();

            SyncLikedFlags(hotSongs);
            _artistTopSongs9.Clear();
            foreach (var s in hotSongs.Take(9)) _artistTopSongs9.Add(s);

            // 热门歌曲渲染完成立刻撤掉加载遮罩，头像与专辑列表异步流式补齐
            EndLoading(loadingGen);
            loadingGen = 0;
            AnimateArtistSectionIn(ArtistTopSongsGrid, delayMs: 0);

            var finalAvatarUrl = !string.IsNullOrEmpty(avatarUrl) ? avatarUrl : fallbackAvatar;
            if (!string.IsNullOrEmpty(finalAvatarUrl))
            {
                _ = _imageCache.GetImageAsync(finalAvatarUrl, ScaleImageDecodeSize(220)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistHeroAvatarBrush.ImageSource = t.Result;
                                ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty,
                                    ImageFade300);
                            }
                        });
                });
            }

            var albums = await albumsTask;
            if (_activeViewKey != cacheKey)
                return;

            _artistAlbums.Clear();
            if (albums.Count > 0)
            {
                _currentArtistLatestAlbum = albums[0];
                ArtistLatestPanel.Visibility = Visibility.Visible;
                ArtistLatestDate.Text = albums[0].DateText;
                ArtistLatestName.Text = albums[0].Name;
                ArtistLatestMeta.Text = albums[0].Size > 0 ? $"{albums[0].Size} 首歌曲" : "最新发布";
                AnimateArtistSectionIn(ArtistLatestPanel, delayMs: 30);
                _ = _imageCache.GetImageAsync(albums[0].CoverUrl, ScaleImageDecodeSize(200)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null)
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_activeViewKey == cacheKey)
                            {
                                ArtistLatestCover.Source = t.Result;
                                ArtistLatestCover.BeginAnimation(OpacityProperty,
                                    ImageFade260);
                            }
                        });
                });

                PopulateArtistAlbumsPaged(albums);
                AnimateArtistSectionIn(ArtistAlbumsGrid, delayMs: 80);
            }
            else
            {
                _artistAlbums.Clear();
                ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"加载歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void ArtistInfoBtn_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioNameText.Text = _currentArtistName;
        ArtistBioTagText.Text = _currentArtistIsQQ
            ? $"QQ 音乐歌手 · 热门 {_currentArtistAllHotSongs.Count} 首"
            : $"网易云音乐人 · 热门 {_currentArtistAllHotSongs.Count} 首";
        ArtistBioHeroImage.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioBlurBg.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioDescText.Text = string.IsNullOrWhiteSpace(_currentArtistBrief)
            ? (_currentArtistIsQQ ? "QQ 音乐暂无这位歌手的简介" : "正在加载完整简介...")
            : _currentArtistBrief;

        ArtistBioOverlay.Visibility = Visibility.Visible;
        ArtistBioOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

        if (!_currentArtistIsQQ && _currentArtistId > 0)
        {
            var fullDesc = await _api.GetArtistFullDescAsync(_currentArtistId, _currentArtistBrief);
            if (!string.IsNullOrWhiteSpace(fullDesc))
                ArtistBioDescText.Text = fullDesc;
        }
    }

    private void CloseArtistBio_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private async void ArtistPlayTop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        _queueSourceName = string.IsNullOrWhiteSpace(_currentArtistName)
            ? "歌手热门歌曲"
            : $"{_currentArtistName} · 热门歌曲";
        SetPlaybackQueue(_currentArtistAllHotSongs, _currentArtistAllHotSongs[0]);
        await PlayTrackAsync(_currentArtistAllHotSongs[0]);
    }

    private async Task ToggleQQArtistFollowAsync()
    {
        if (string.IsNullOrEmpty(_currentArtistMid))
        {
            ShowToast("拿不到这位歌手的 QQ 音乐 ID，换个入口再试");
            return;
        }
        if (!_qq.HasCookie)
        {
            if (!await EnsureQQLoginAsync())
            {
                ShowToast("请先扫码登录 QQ 音乐后再关注歌手");
                return;
            }
        }

        bool target = !_currentArtistFollowed;
        _currentArtistFollowed = target;
        UpdateArtistFollowVisual();

        try
        {
            bool ok = await _qq.SetArtistFollowedAsync(_currentArtistMid, target);
            if (ok)
            {
                ShowToast(target ? $"已关注歌手 {_currentArtistName}" : $"已取消关注 {_currentArtistName}");
            }
            else
            {
                _currentArtistFollowed = !target;
                UpdateArtistFollowVisual();
                ShowToast("关注状态同步失败，请稍后重试");
            }
        }
        catch (Exception ex)
        {
            _currentArtistFollowed = !target;
            UpdateArtistFollowVisual();
            ShowToast($"关注操作失败：{ex.Message}");
        }
    }

    private void UpdateArtistFollowVisual()
    {
        if (_currentArtistFollowed)
        {
            ArtistFollowGlyph.Text = "★";
            ArtistFollowGlyph.Foreground = new SolidColorBrush(Color.FromRgb(255, 55, 95));
            ArtistFollowBtn.Background = new SolidColorBrush(Color.FromArgb(52, 255, 55, 95));
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "已关注该歌手（点击取消关注，同步到 QQ 音乐）" : "已关注该歌手（点击取消关注）";
        }
        else
        {
            ArtistFollowGlyph.Text = "☆";
            ArtistFollowGlyph.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextPrimary");
            ArtistFollowBtn.SetResourceReference(Control.BackgroundProperty, "ThemeSurfaceBrush");
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "关注歌手（同步到 QQ 音乐）" : "关注歌手（同步到网易云音乐）";
        }
    }

    private async void ArtistFollowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistIsQQ)
        {
            await ToggleQQArtistFollowAsync();
            return;
        }

        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云音乐后再关注歌手");
            return;
        }
        if (_currentArtistId <= 0)
            return;

        bool target = !_currentArtistFollowed;
        _currentArtistFollowed = target;
        UpdateArtistFollowVisual();

        try
        {
            bool ok = await _api.ToggleFollowArtistAsync(_currentArtistId, target);
            if (ok)
            {
                ShowToast(target ? $"已关注歌手 {_currentArtistName}" : $"已取消关注 {_currentArtistName}");
            }
            else
            {
                _currentArtistFollowed = !target;
                UpdateArtistFollowVisual();
                ShowToast("关注状态同步失败，请稍后重试");
            }
        }
        catch (Exception ex)
        {
            _currentArtistFollowed = !target;
            UpdateArtistFollowVisual();
            ShowToast($"关注操作失败：{ex.Message}");
        }
    }

    private async void ArtistTopSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _queueSourceName = string.IsNullOrWhiteSpace(_currentArtistName)
                ? "歌手热门歌曲"
                : $"{_currentArtistName} · 热门歌曲";
            SetPlaybackQueue(_currentArtistAllHotSongs, track);
            await PlayTrackAsync(track);
        }
    }

    private List<AlbumItem> _currentArtistAllAlbums = [];

    private void PopulateArtistAlbumsPaged(List<AlbumItem> albums)
    {
        _currentArtistAllAlbums = albums;
        _artistAlbums.Clear();
        const int initialBatch = 24;
        foreach (var al in albums.Take(initialBatch))
            _artistAlbums.Add(al);

        if (albums.Count > initialBatch)
        {
            ArtistShowMoreAlbumsBtn.Content = $"展开全部专辑（还有 {albums.Count - initialBatch} 张）";
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ArtistShowMoreAlbums_Click(object sender, RoutedEventArgs e)
    {
        ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        foreach (var al in _currentArtistAllAlbums.Skip(_artistAlbums.Count))
            _artistAlbums.Add(al);
    }

    private void AnimateArtistSectionIn(UIElement el, int delayMs = 0)
    {
        var dur = TimeSpan.FromMilliseconds(320);
        var delay = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;

        el.Opacity = 0;
        el.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });

        if (el.RenderTransform is TranslateTransform tt)
        {
            tt.Y = 16;
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(16.0, 0.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });
        }
    }

    private void ArtistShowAllTopSongs_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        var name = _currentArtistName;
        var avatar = _currentArtistAvatar;
        var songs = _currentArtistAllHotSongs.ToList();
        _ = ShowArtistAllTopSongsAsync(name, avatar, songs);
    }

    private Task ShowArtistAllTopSongsAsync(string artistName, string avatarUrl, List<TrackItem> songs)
    {
        // 入栈导航历史，确保点左上角返回 / 鼠标侧键时回到「歌手主页」而不是跳回搜索页
        PushNavAction(() => ShowArtistAllTopSongsAsync(artistName, avatarUrl, songs));
        _activeViewKey = $"artist_top_{artistName}";
        UpdateNavIndicators();
        ShowTrackView($"{artistName} · 热门歌曲", $"共 {songs.Count} 首歌曲", avatarUrl);
        ReplaceCurrentTracks(songs);
        return Task.CompletedTask;
    }

    private async void ArtistLatestAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        if (_currentArtistLatestAlbum != null)
            await OpenAlbumAsync(_currentArtistLatestAlbum);
    }

    private async void AlbumCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is AlbumItem album)
            await OpenAlbumAsync(album);
    }

    private async Task OpenAlbumAsync(AlbumItem album)
    {
        bool isQQAlbum = album.Source == MusicSource.QQ || !string.IsNullOrEmpty(album.ExternalId);
        if (!isQQAlbum && album.Id <= 0)
        {
            ShowToast("暂无该专辑详情");
            return;
        }

        PushNavAction(() => OpenAlbumAsync(album));
        var cacheKey = isQQAlbum ? $"qq_album_{album.ExternalId}" : $"album_{album.Id}";
        _activeViewKey = cacheKey;
        _currentSourcePlaylistId = 0;

        _syncingPlaylistSelection = true;
        try
        {
            var albumMatch = _collectedAlbums.FirstOrDefault(a =>
                isQQAlbum ? (!string.IsNullOrEmpty(a.ExternalId) && a.ExternalId == album.ExternalId) : (a.Id > 0 && a.Id == album.Id));
            if (UserPlaylistsList != null) UserPlaylistsList.SelectedItem = null;
            if (FavPlaylistsList != null) FavPlaylistsList.SelectedItem = null;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = albumMatch;
        }
        finally { _syncingPlaylistSelection = false; }

        UpdateNavIndicators();
        var subtitlePrefix = string.IsNullOrEmpty(album.ArtistName) ? album.DateText : $"{album.ArtistName} · {album.DateText}".Trim(' ', '·');
        ShowTrackView(album.Name, string.IsNullOrEmpty(subtitlePrefix) ? $"共 {album.Size} 首歌曲" : $"{subtitlePrefix} · {album.Size} 首歌曲", album.CoverUrl);
        if (!isQQAlbum && album.Id > 0)
        {
            _currentViewingAlbum = album;
            UpdateCollectAlbumButtonVisual();
            CollectAlbumBtn.Visibility = Visibility.Visible;
        }
        BeginTrackListSkeleton();
        int loadingGen = BeginLoading();
        try
        {
            if (isQQAlbum)
            {
                var tracks = await _qq.GetAlbumSongsAsync(album.ExternalId);
                if (_activeViewKey != cacheKey) return;
                ViewSubtitleText.Text = string.IsNullOrEmpty(album.ArtistName)
                    ? $"QQ 音乐专辑 · 共 {tracks.Count} 首歌曲"
                    : $"{album.ArtistName} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
            else
            {
                var (name, cover, artist, tracks) = await _api.GetAlbumTracksAsync(album.Id);
                if (_activeViewKey != cacheKey) return;
                if (!string.IsNullOrEmpty(name)) ViewTitleText.Text = name;
                ViewSubtitleText.Text = string.IsNullOrEmpty(artist)
                    ? $"{album.DateText} · 共 {tracks.Count} 首歌曲"
                    : $"{artist} · {album.DateText} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
        }
        catch (Exception ex)
        {
            EndTrackListSkeleton(animateReveal: false);
            ShowToast($"加载专辑失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }
    }

    private async Task TriggerSearchSuggestAsync(string keyword)
    {
        _suggestCts?.Cancel();

        // QQ 音乐源没有做补全接口，直接关掉弹层，避免把网易云的结果混进来
        if (_activeSource == MusicSource.QQ)
        {
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(keyword))
        {
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        _suggestCts?.Dispose();
        _suggestCts = new CancellationTokenSource();
        var ct = _suggestCts.Token;
        try
        {
            await Task.Delay(240, ct);
            if (_activeSource != MusicSource.Netease) return;
            var res = await _api.GetSearchSuggestAsync(keyword, ct);
            if (ct.IsCancellationRequested || _activeSource != MusicSource.Netease) return;

            bool hasAny = res.Keywords.Count > 0 || res.Artists.Count > 0 || res.Songs.Count > 0;
            if (!hasAny || !SearchBox.IsKeyboardFocusWithin)
            {
                SearchSuggestPopup.IsOpen = false;
                return;
            }

            SuggestKeywordsList.ItemsSource = res.Keywords;
            SuggestArtistsList.ItemsSource = res.Artists;
            SuggestSongsList.ItemsSource = res.Songs;

            bool wasOpen = SearchSuggestPopup.IsOpen;
            SearchSuggestPopup.IsOpen = true;
            if (!wasOpen)
            {
                var ease = SharedEaseOutCubic;
                var dur = TimeSpan.FromMilliseconds(170);
                SearchSuggestCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
                SearchSuggestTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8.0, 0.0, dur) { EasingFunction = ease });
            }
        }
        catch (OperationCanceledException) { }
    }

    private void SearchClearBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchSuggestPopup.IsOpen = false;
        SearchBox.Focus();
    }

    private async void SuggestKeyword_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is string kw)
        {
            SearchBox.Text = kw;
            await ExecuteSearchAsync();
        }
    }

    private async void SuggestArtist_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ)
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private async void SuggestSong_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem song)
        {
            _queueSourceName = "搜索联想";
            SetPlaybackQueue([song], song);
            await PlayTrackAsync(song);
        }
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchSuggestPopup.IsOpen = false;
            await ExecuteSearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            SearchSuggestPopup.IsOpen = false;
        }
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteSearchAsync();
    }

    private async void SourceNeteaseBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.Netease);

    private async void SourceQQBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.QQ);

    /// <summary>切换音源：两个音源不同时使用，切换后界面只服务于当前选中的那一个，全程平滑淡出/切换/上浮淡入。</summary>
    private async Task SwitchSourceAsync(MusicSource source)
    {
        if (_activeSource == source)
        {
            ShowToast(_activeSource == MusicSource.QQ ? "当前平台：QQ 音乐" : "当前平台：网易云音乐");
            return;
        }

        // 切到 QQ 源但还没登录时，先把扫码登录走完，避免切过去是一片空列表
        if (source == MusicSource.QQ && !await EnsureQQLoginAsync())
        {
            ShowToast("未登录 QQ 音乐，音源保持不变");
            return;
        }

        // 过渡：内容先平滑淡出并轻微下沉
        await FadeContentAsync(visible: false, offset: 12, milliseconds: 150);

        _suggestCts?.Cancel();
        SearchSuggestPopup.IsOpen = false;
        _activeSource = source;
        _settings.LastMusicSource = source == MusicSource.QQ ? "QQ" : "Netease";
        ScheduleDebouncedSettingsSave();
        _player.Quality = GetPreferredQuality(source);
        UpdateSourceVisuals();
        UpdateQualityBadgeTexts();
        SearchSuggestPopup.IsOpen = false;

        // 彻底清空上一音源的首页与侧边栏列表，避免切换后残留网易云/QQ 旧界面
        _discoverPlaylists.Clear();
        _discoverPlaylistsRow2.Clear();
        _topLists.Clear();
        _newSongs.Clear();
        _userPlaylists.Clear();
        _collectedAlbums.Clear();
        DiscoverRow2Section.Visibility = Visibility.Collapsed;
        TopListsSection.Visibility = Visibility.Collapsed;
        SyncSidebarPlaylistGroups();
        SyncSidebarAlbumGroup();
        ReplaceCurrentTracks([]);

        // 启动侧边栏自适应时长波浪骨架加载动画（加载多久动画就自然流畅播放多久，数据到位立刻平滑过渡）
        int sidebarGen = BeginSidebarLibraryLoading(
            source == MusicSource.QQ ? "正在同步 QQ 音乐歌单..." : "正在同步网易云歌单...");

        // 先切到首页容器（保持 Opacity=0，等数据拉完再整体丝滑上浮淡入）
        _activeViewKey = "discover";
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;
        DiscoverView.Visibility = Visibility.Visible;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        TrackListView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        HeroActionRow.Visibility = Visibility.Collapsed;
        HeroCoverBorder.Visibility = Visibility.Collapsed;
        ViewTitleText.Text = source == MusicSource.QQ ? "QQ 音乐" : "探索推荐";
        ViewSubtitleText.Text = source == MusicSource.QQ ? "为你精选 QQ 音乐的热歌与新碟" : "为你精选网易云热门歌单";
        PushNavAction(LoadDiscoverAsync);

        int loadingGen = BeginLoading(source == MusicSource.QQ ? "正在切换至 QQ 音乐..." : "正在切换至网易云音乐...");
        try
        {
            // 并行拉取新音源首页推荐 + 侧边栏账号歌单，缩短切换等待
            var discoverTask = RefreshDiscoverInBackgroundAsync(showSpinner: false);
            var accountTask = RefreshAccountPanelAsync(sidebarLoadingGen: sidebarGen);
            await Task.WhenAll(discoverTask, accountTask);
        }
        catch
        {
            EndSidebarLibraryLoading(sidebarGen, animateReveal: false);
        }
        finally
        {
            EndLoading(loadingGen);
            DiscoverView.ScrollToTop();
            await FadeContentAsync(visible: true, offset: 0, milliseconds: 260);
        }

        ShowToast(source == MusicSource.QQ ? "音源已切换为：QQ 音乐" : "音源已切换为：网易云音乐");
    }

    /// <summary>内容区淡入/淡出（配合 ContentSwitchTranslate 做上浮过渡）。</summary>
    private async Task FadeContentAsync(bool visible, double offset, int milliseconds)
    {
        var ease = SharedEaseOutCubic;
        var dur = TimeSpan.FromMilliseconds(milliseconds);

        MainContentContainer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(visible ? 1 : 0, dur) { EasingFunction = ease });
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(offset, dur) { EasingFunction = ease });

        await Task.Delay(milliseconds);
    }

    /// <summary>确保 QQ 音乐已登录，没有就在应用内面板里扫码。返回是否已登录。</summary>
    private async Task<bool> EnsureQQLoginAsync()
    {
        if (_qq.HasCookie)
            return true;

        if (!await ShowLoginOverlayAsync(MusicSource.QQ))
            return false;

        await RefreshAccountPanelAsync();
        ShowToast("QQ 音乐登录成功");
        return true;
    }

    // ---------- 应用内扫码登录面板（网易云 / QQ 共用） ----------

    private CancellationTokenSource? _loginCts;
    private TaskCompletionSource<bool>? _loginTcs;
    private MusicSource _loginSource = MusicSource.Netease;
    private bool _useWeChatForQQ;
    private bool _useCookieForNetease;

    private void UpdateLoginModeTabs()
    {
        if (QQLoginModeBar == null || NeteaseLoginModeBar == null) return;
        bool isQQ = _loginSource == MusicSource.QQ;
        QQLoginModeBar.Visibility = isQQ ? Visibility.Visible : Visibility.Collapsed;
        NeteaseLoginModeBar.Visibility = isQQ ? Visibility.Collapsed : Visibility.Visible;

        LoginModeQQBtn.Background = !_useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(250, 45, 72))
            : Brushes.Transparent;
        LoginModeQQBtn.Foreground = !_useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));
        LoginModeWeChatBtn.Background = _useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(28, 196, 102))
            : Brushes.Transparent;
        LoginModeWeChatBtn.Foreground = _useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));

        LoginModeNeteaseQrBtn.Background = !_useCookieForNetease
            ? new SolidColorBrush(Color.FromRgb(250, 45, 72))
            : Brushes.Transparent;
        LoginModeNeteaseQrBtn.Foreground = !_useCookieForNetease ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));
        LoginModeNeteaseCookieBtn.Background = _useCookieForNetease
            ? new SolidColorBrush(Color.FromRgb(250, 45, 72))
            : Brushes.Transparent;
        LoginModeNeteaseCookieBtn.Foreground = _useCookieForNetease ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));

        bool showCookiePanel = !isQQ && _useCookieForNetease;
        LoginQrContainer.Visibility = showCookiePanel ? Visibility.Collapsed : Visibility.Visible;
        LoginCookiePanel.Visibility = showCookiePanel ? Visibility.Visible : Visibility.Collapsed;

        if (isQQ)
        {
            LoginHintText.Text = _useWeChatForQQ
                ? "打开手机微信扫一扫；登录后可同步微信 QQ 音乐账号的歌单与收藏"
                : "打开手机 QQ 扫一扫；登录后可同步我的歌单与收藏";
        }
        else if (_useCookieForNetease)
        {
            LoginTitleText.Text = "Cookie 登录网易云音乐";
            LoginStatusText.Text = "支持粘贴完整 Cookie 或纯 MUSIC_U 值";
            LoginHintText.Text = "Cookie 仅保存在本机 session.json，绝不上传至第三方";
        }
        else
        {
            LoginTitleText.Text = "扫码登录网易云音乐";
            LoginHintText.Text = "PC 客户端模式 · 打开手机「网易云音乐」App 扫一扫登录";
        }
    }

    private void LoginModeQQ_Click(object sender, RoutedEventArgs e)
    {
        if (!_useWeChatForQQ) return;
        _useWeChatForQQ = false;
        UpdateLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    private void LoginModeWeChat_Click(object sender, RoutedEventArgs e)
    {
        if (_useWeChatForQQ) return;
        _useWeChatForQQ = true;
        UpdateLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    private void LoginModeNeteaseQr_Click(object sender, RoutedEventArgs e)
    {
        if (!_useCookieForNetease) return;
        _useCookieForNetease = false;
        UpdateLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    private void LoginModeNeteaseCookie_Click(object sender, RoutedEventArgs e)
    {
        if (_useCookieForNetease) return;
        _useCookieForNetease = true;
        _loginCts?.Cancel();
        LoginExpiredOverlay.Visibility = Visibility.Collapsed;
        NeteaseCookieSubmitBtn.IsEnabled = true;
        NeteaseCookieSubmitBtn.Content = "验证并登录";
        UpdateLoginModeTabs();
        NeteaseCookieInputBox.Focus();
    }

    private async void NeteaseCookieSubmit_Click(object sender, RoutedEventArgs e)
    {
        var raw = NeteaseCookieInputBox.Text;
        NeteaseCookieSubmitBtn.IsEnabled = false;
        NeteaseCookieSubmitBtn.Content = "验证中...";
        LoginStatusText.Text = "正在验证网易云账号...";

        _loginCts?.Cancel();
        _loginCts?.Dispose();
        var cts = _loginCts = new CancellationTokenSource();
        try
        {
            var (ok, message) = await _api.LoginWithCookieAsync(raw, cts.Token);
            if (cts.Token.IsCancellationRequested) return;
            if (ok)
            {
                NeteaseCookieInputBox.Text = string.Empty;
                FinishLogin(true);
                return;
            }
            LoginStatusText.Text = message;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.Token.IsCancellationRequested) return;
            LoginStatusText.Text = $"验证出错：{ex.Message}";
        }
        finally
        {
            NeteaseCookieSubmitBtn.IsEnabled = true;
            NeteaseCookieSubmitBtn.Content = "验证并登录";
        }
    }

    /// <summary>打开扫码登录面板并等待结果；关闭面板返回 false。</summary>
    private async Task<bool> ShowLoginOverlayAsync(MusicSource source)
    {
        SearchSuggestPopup.IsOpen = false;

        _loginTcs?.TrySetResult(false);
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        var cts = _loginCts = new CancellationTokenSource();
        var tcs = _loginTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _loginSource = source;
        _useCookieForNetease = false;
        if (NeteaseCookieInputBox != null) NeteaseCookieInputBox.Text = string.Empty;

        bool isQQ = source == MusicSource.QQ;
        LoginTitleText.Text = isQQ ? "扫码登录 QQ 音乐" : "扫码登录网易云音乐";
        UpdateLoginModeTabs();

        LoginOverlay.Visibility = Visibility.Visible;
        LoginOverlay.Focus();
        LoginOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutCubic });

        _ = RunLoginLoopAsync(source, cts.Token);

        var ok = await tcs.Task;
        if (_loginTcs != tcs) return false;
        _loginTcs = null;
        LoginOverlay.Visibility = Visibility.Collapsed;
        if (NeteaseCookieInputBox != null) NeteaseCookieInputBox.Text = string.Empty;
        try { _loginCts?.Cancel(); } catch (ObjectDisposedException) { }
        if (ok) InvalidatePlaybackForAccountChange(source);
        return ok;
    }

    private async Task RunLoginLoopAsync(MusicSource source, CancellationToken ct)
    {
        LoginQrImage.Source = null;
        LoginExpiredOverlay.Visibility = Visibility.Collapsed;
        LoginStatusText.Text = "正在获取二维码...";

        try
        {
            if (source == MusicSource.QQ)
            {
                bool useWeChat = _useWeChatForQQ;
                const int maxAutoRefreshes = 5;
                int autoRefreshCount = 0;

                while (!ct.IsCancellationRequested)
                {
                    LoginExpiredOverlay.Visibility = Visibility.Collapsed;
                    var png = useWeChat
                        ? await _qq.CreateWeChatLoginQrAsync(ct)
                        : await _qq.CreateLoginQrAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    if (png == null)
                        throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                    var qrCreatedUtc = DateTime.UtcNow;
                    bool hasScanned = false;
                    LoginQrImage.Source = QrCodeRenderer.FromBytes(png);
                    LoginStatusText.Text = autoRefreshCount > 0
                        ? (useWeChat ? "二维码已自动刷新，请使用手机微信扫码" : "二维码已自动刷新，请使用手机 QQ 扫码")
                        : (useWeChat ? "请使用手机微信扫码" : "请使用手机 QQ 扫码");

                    bool needAutoRefresh = false;
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(useWeChat ? 400 : 2000, ct);
                        var state = useWeChat
                            ? await _qq.PollWeChatQrLoginAsync(ct)
                            : await _qq.PollQrLoginAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        if (!string.IsNullOrWhiteSpace(state.Message))
                            LoginStatusText.Text = state.Message;

                        if (state.Status == QqQrStatus.Scanned)
                            hasScanned = true;

                        if (state.Status == QqQrStatus.Success)
                        {
                            QQCookieStatusText.Text = useWeChat ? "QQ 音乐（微信）：已登录" : "QQ 音乐：Cookie 已保存";
                            await _qq.LoadProfileAsync(ct);
                            ct.ThrowIfCancellationRequested();
                            FinishLogin(true);
                            return;
                        }

                        bool proactiveExpire = !hasScanned && (DateTime.UtcNow - qrCreatedUtc).TotalSeconds >= 110;
                        if (state.Status == QqQrStatus.Expired || proactiveExpire)
                        {
                            if (autoRefreshCount < maxAutoRefreshes)
                            {
                                autoRefreshCount++;
                                LoginStatusText.Text = "二维码已过期，正在自动刷新...";
                                needAutoRefresh = true;
                                break;
                            }

                            LoginStatusText.Text = "二维码已过期，请点击刷新重试";
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        }

                        if (state.Status == QqQrStatus.Failed)
                        {
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        }
                    }

                    if (!needAutoRefresh)
                        return;
                }
            }
            else
            {
                LoginHintText.Text = "PC 客户端模式 · 打开手机「网易云音乐」App 扫一扫登录";
                var key = await _api.CreateQrKeyAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                ct.ThrowIfCancellationRequested();
                LoginQrImage.Source = QrCodeRenderer.FromText(NeteaseApiClient.GetQrLoginUrl(key));
                LoginStatusText.Text = "请使用手机网易云扫码（PC 客户端）";

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(2000, ct);
                    var (code, message) = await _api.CheckQrStatusAsync(key, ct);
                    ct.ThrowIfCancellationRequested();
                    switch (code)
                    {
                        case 800:
                            LoginStatusText.Text = "二维码已过期";
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        case 801:
                            LoginStatusText.Text = "等待扫码...";
                            break;
                        case 8821:
                        case 462:
                        case -462:
                            LoginStatusText.Text = $"网易云触发安全风控（代码 {code}）";
                            LoginHintText.Text = "请点击刷新重试，或切换到上方「Cookie 登录」通过官网登录后导入。";
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        case 802:
                            LoginStatusText.Text = string.IsNullOrWhiteSpace(message) ? "已扫码，请在手机上确认登录" : message;
                            break;
                        case 803:
                            FinishLogin(true);
                            return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 面板已关闭或点了刷新
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoginStatusText.Text = $"登录出错：{ex.Message}";
            LoginExpiredOverlay.Visibility = Visibility.Visible;
        }
    }

    private void FinishLogin(bool ok) => _loginTcs?.TrySetResult(ok);

    private void LoginRefresh_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        _loginCts = new CancellationTokenSource();
        _ = RunLoginLoopAsync(_loginSource, _loginCts.Token);
    }

    private void LoginClose_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        FinishLogin(false);
    }

    /// <summary>点遮罩空白处等于取消登录（误点进来可以立刻退出，不影响当前音源）。</summary>
    private void LoginBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        LoginClose_Click(sender, e);
    }

    /// <summary>点卡片本体不关闭，避免拖动视角时误杀。</summary>
    private void LoginCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void LoginOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            LoginClose_Click(sender, e);
        }
    }

    private void UpdateSourceVisuals()
    {
        if (SourceNeteaseBtn == null || SourceQQBtn == null)
            return;

        bool isQQ = _activeSource == MusicSource.QQ;
        bool neteaseVip = _api.CurrentUser is { IsLoggedIn: true, VipType: > 0 };
        bool qqVip = _qq.HasCookie && _qq.IsVip;

        SourceNeteaseBtn.Opacity = isQQ ? 0.35 : 1.0;
        SourceQQBtn.Opacity = isQQ ? 1.0 : 0.35;
        SourceNeteaseVipBadge.Visibility = neteaseVip ? Visibility.Visible : Visibility.Collapsed;
        SourceQQVipBadge.Visibility = qqVip ? Visibility.Visible : Visibility.Collapsed;

        string neSuffix = neteaseVip ? "（黑胶 VIP）" : string.Empty;
        string qqSuffix = qqVip ? $"（{_qq.VipLabel}）" : string.Empty;
        SourceNeteaseBtn.ToolTip = isQQ ? $"平台：网易云音乐{neSuffix}（点击切换）" : $"当前平台：网易云音乐{neSuffix}";
        SourceQQBtn.ToolTip = isQQ ? $"当前平台：QQ 音乐{qqSuffix}" : $"平台：QQ 音乐{qqSuffix}（点击切换）";
    }

    /// <summary>按当前音源刷新左下角账号卡。</summary>
    private async Task RefreshAccountPanelAsync(int sidebarLoadingGen = 0)
    {
        if (_activeSource == MusicSource.Netease)
        {
            try
            {
                await ApplyUserProfileAsync(_api.CurrentUser);
                UpdateSourceVisuals();
            }
            finally
            {
                if (sidebarLoadingGen != 0)
                    EndSidebarLibraryLoading(sidebarLoadingGen);
            }
            return;
        }

        long revision = _qq.SessionRevision;
        bool logged = _qq.HasCookie;

        // 本会话首次切换到 QQ 音乐（或资料缺失）时拉一次最新昵称、头像、VIP 身份与加密 UIN
        if (logged && (!_qq.ProfileSyncedThisSession || string.IsNullOrEmpty(_qq.Nickname) || string.IsNullOrEmpty(_qq.AvatarUrl)))
            await _qq.LoadProfileAsync();
        if (_activeSource != MusicSource.QQ || _qq.SessionRevision != revision) return;

        UserNameText.Text = !logged
            ? "未登录 QQ 音乐"
            : string.IsNullOrEmpty(_qq.Nickname) ? "QQ 音乐" : _qq.Nickname;
        UserSubText.Text = logged
            ? (_qq.IsVip
                ? $"{_qq.VipLabel} · 已登录"
                : (string.IsNullOrEmpty(_qq.Nickname) ? "已登录 QQ 音乐" : "已登录 QQ 音乐 · 点头像可退出"))
            : "点击扫码登录 QQ 音乐";
        LogoutBtn.Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiscoverGreeting(logged ? _qq.Nickname : null);
        UpdateSourceVisuals();

        if (logged && !string.IsNullOrEmpty(_qq.AvatarUrl))
        {
            AvatarPlaceholder.Visibility = Visibility.Collapsed;
            await LoadUserAvatarAsync(_qq.AvatarUrl);
        }
        else
        {
            AvatarPlaceholder.Visibility = Visibility.Visible;
            UserAvatarBrush.ImageSource = null;
        }

        if (logged)
            _ = LoadQQLibraryAsync(quiet: false, sidebarLoadingGen: sidebarLoadingGen);
        else
        {
            ClearPlaylistSidebar();
            if (sidebarLoadingGen != 0)
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
        }
    }

    /// <summary>把当前账号的 QQ 歌单（含"我喜欢"）灌进左侧歌单栏。</summary>
    private async Task LoadQQLibraryAsync(bool quiet = false, int sidebarLoadingGen = 0)
    {
        if (!_qq.HasCookie)
        {
            if (sidebarLoadingGen != 0)
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
            return;
        }

        bool ownsGen = false;
        if (sidebarLoadingGen == 0 && !quiet && _userPlaylists.Count == 0)
        {
            sidebarLoadingGen = BeginSidebarLibraryLoading("正在同步 QQ 音乐歌单...");
            ownsGen = true;
        }

        try
        {
            var revision = _qq.SessionRevision;
            bool Current() => _activeSource == MusicSource.QQ && _qq.HasCookie && revision == _qq.SessionRevision;
            var plsTask = _qq.GetUserPlaylistsAsync();
            var albumsTask = _qq.GetCollectedAlbumsAsync(50);
            var playlists = await plsTask;
            if (!Current())
                return;

            _userPlaylists.Clear();
            foreach (var p in playlists)
                _userPlaylists.Add(p);
            SyncSidebarPlaylistGroups();

            // 歌单主体到位立刻结束波浪骨架，优雅上浮淡入，避免等收藏专辑拖慢展现
            if (sidebarLoadingGen != 0)
            {
                EndSidebarLibraryLoading(sidebarLoadingGen);
                sidebarLoadingGen = 0;
            }

            // 立刻用本地缓存或轻量首曲接口把 QQ 自建/我喜欢歌单封面同步为第一首歌曲的封面
            _ = HydrateQQPlaylistFirstSongCoversAsync(playlists);

            try
            {
                var albums = await albumsTask;
                if (Current())
                {
                    _collectedAlbums.Clear();
                    foreach (var a in albums) _collectedAlbums.Add(a);
                    SyncSidebarAlbumGroup();
                }
            }
            catch { }

            // 昵称/头像可能在拉歌单时才补上，顺手把账号卡刷新一下（不覆盖 VIP 标签）
            if (Current() && !string.IsNullOrEmpty(_qq.Nickname))
            {
                UserNameText.Text = _qq.Nickname;
                UserSubText.Text = _qq.IsVip
                    ? $"{_qq.VipLabel} · 已登录"
                    : "已登录 QQ 音乐 · 点头像可退出";
                UpdateDiscoverGreeting(_qq.Nickname);
                UpdateSourceVisuals();
                if (!string.IsNullOrEmpty(_qq.AvatarUrl) && UserAvatarBrush.ImageSource == null)
                {
                    AvatarPlaceholder.Visibility = Visibility.Collapsed;
                    _ = LoadUserAvatarAsync(_qq.AvatarUrl);
                }
            }

            _ = LoadQQLikedIdsAsync();
        }
        catch (Exception ex)
        {
            if (!quiet)
                ShowToast($"获取 QQ 歌单失败：{ex.Message}");
        }
        finally
        {
            if (sidebarLoadingGen != 0 && (ownsGen || _isSidebarLoading))
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
        }
    }

    private int BeginSidebarLibraryLoading(string label)
    {
        int gen = ++_sidebarLoadingGen;
        _isSidebarLoading = true;

        SidebarLoadingLabel.Text = label;

        // 现有侧边栏歌单柔和下沉淡出并禁止点击穿透
        SidebarLibraryScroll.IsHitTestVisible = false;
        SidebarLibraryScroll.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });
        SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });

        // 自适应时长波浪骨架顺滑上浮淡入并启动流光呼吸动画
        SidebarLibrarySkeleton.Visibility = Visibility.Visible;
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = SharedEaseOutCubic });
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic });

        if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndSidebarLibraryLoading(int gen, bool animateReveal = true)
    {
        if (gen != 0 && gen != _sidebarLoadingGen)
            return;

        _isSidebarLoading = false;

        // 骨架轻盈上浮淡出，结束后立即停止 Storyboard 释放全部动画时钟
        var skelFade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic };
        skelFade.Completed += (_, _) =>
        {
            if (!_isSidebarLoading && (gen == 0 || gen == _sidebarLoadingGen))
            {
                SidebarLibrarySkeleton.Visibility = Visibility.Collapsed;
                if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty, skelFade);
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-6.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });

        // 真实歌单列表以苹果级 Quartic 阻尼曲线丝滑上浮显现
        SidebarLibraryScroll.IsHitTestVisible = true;
        if (animateReveal)
        {
            SidebarLibraryScroll.ScrollToTop();
            SidebarLibraryScroll.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutQuart });
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = SharedEaseOutQuart });
        }
        else
        {
            SidebarLibraryScroll.BeginAnimation(OpacityProperty, null);
            SidebarLibraryScroll.Opacity = 1.0;
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SidebarLibraryTranslate.Y = 0;
        }
    }

    /// <summary>把 QQ "我喜欢" 的曲目 mid 抓进本地集合，收藏红心才能点亮。</summary>
    private async Task LoadQQLikedIdsAsync()
    {
        if (!_qq.HasCookie)
            return;

        try
        {
            var revision = _qq.SessionRevision;
            var liked = await _qq.GetPlaylistSongsAsync("liked", 0);
            if (!_qq.HasCookie || _qq.SessionRevision != revision)
                return;

            _qqLikedExternalIds.Clear();
            _qqHeartSeeds.Clear();
            foreach (var id in liked.Select(QqSongId).Where(id => id > 0).Take(20))
                _qqHeartSeeds.Add(id);
            foreach (var t in liked)
                if (!string.IsNullOrEmpty(t.ExternalId))
                    _qqLikedExternalIds.Add(t.ExternalId);

            // 把「我喜欢的音乐」封面同步为第一首歌曲的封面，并顺手写入缓存加速秒开
            var likedPl = _userPlaylists.FirstOrDefault(p =>
                p.Source == MusicSource.QQ && string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
            if (likedPl != null && liked.Count > 0)
            {
                var likedKey = PlaylistCacheKey(likedPl);
                SyncQqPlaylistCoverFromTracks(likedPl, liked, likedKey);
                CachePlaylistInMemory(likedKey, liked);
                _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(likedKey, liked));
            }

            // 已经显示出来的曲目与当前底栏/歌词页红心立刻刷新，不用切歌或切页
            SyncLikedFlags(_allTracksInView);
            SyncLikedFlags(_currentTracks);
            SyncLikedFlags(_player.Queue);
            RefreshCurrentTrackLikeAfterSync();
        }
        catch
        {
            // 收藏状态拉失败不该影响播放
        }
    }

    /// <summary>后台把 QQ 自建歌单（含"我喜欢"）或默认占位封面的歌单同步为首曲封面。</summary>
    private async Task HydrateQQPlaylistFirstSongCoversAsync(List<PlaylistItem> playlists)
    {
        foreach (var pl in playlists)
        {
            if (_activeSource != MusicSource.QQ)
                return;
            if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
                continue;

            var cacheKey = PlaylistCacheKey(pl);
            var cached = await GetCachedTracksAsync(cacheKey);
            if (_activeSource != MusicSource.QQ)
                return;

            if (cached is { Count: > 0 })
            {
                SyncQqPlaylistCoverFromTracks(pl, cached, cacheKey);
                continue;
            }

            // "liked" 会由 LoadQQLikedIdsAsync 紧接着拉全量并回填封面，避免重复请求
            if (string.Equals(pl.ExternalId, "liked", StringComparison.OrdinalIgnoreCase) || pl.TrackCount <= 0)
                continue;

            var cover = await _qq.GetPlaylistFirstSongCoverAsync(pl.ExternalId, pl.ExternalKind);
            if (_activeSource != MusicSource.QQ)
                return;

            if (!string.IsNullOrEmpty(cover))
            {
                pl.CoverUrl = cover;
                if (_activeViewKey == cacheKey)
                    _ = LoadHeroCoverAsync(cover);
            }
        }
    }

    /// <summary>切回网易云时先把 QQ 歌单清掉，避免两种 id 混在一起。</summary>
    private void ClearPlaylistSidebar()
    {
        if (_userPlaylists.Any(p => p.Source == MusicSource.QQ))
        {
            _userPlaylists.Clear();
            SyncSidebarPlaylistGroups();
        }
        if (_collectedAlbums.Any(a => a.Source == MusicSource.QQ))
        {
            _collectedAlbums.Clear();
            SyncSidebarAlbumGroup();
        }
    }

    private void QQSaveCookie_Click(object sender, RoutedEventArgs e)
    {
        var raw = (QQCookieBox.Text ?? string.Empty).Trim();
        if (raw.Length < 10)
        {
            ShowToast("请粘贴完整的 Cookie（至少包含 uin 和 qqmusic_key）");
            return;
        }

        if (_qq.SaveCookieString(raw))
        {
            InvalidatePlaybackForAccountChange(MusicSource.QQ);
            QQCookieStatusText.Text = "QQ 音乐：Cookie 已保存";
            QQCookieBox.Text = string.Empty;
            ShowToast("QQ 音乐 Cookie 已保存，可以切到 QQ 源搜索了");
        }
        else
        {
            ShowToast("没在 Cookie 里找到 qqmusic_key / qm_keyst，请重新复制");
        }
    }

    private async Task ExecuteSearchAsync()
    {
        var kw = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(kw))
            return;

        await ExecuteSearchKeywordAsync(kw);
    }

    private async Task ExecuteSearchKeywordAsync(string kw)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = _searchCts = new CancellationTokenSource();
        var ct = cts.Token;

        SearchSuggestPopup.IsOpen = false;
        PushNavAction(() => ExecuteSearchKeywordAsync(kw));
        UserPlaylistsList.SelectedItem = null;
        var viewKey = $"search_{_activeSource}_{kw}";
        _activeViewKey = viewKey;
        UpdateNavIndicators();
        bool isQQ = _activeSource == MusicSource.QQ;
        ShowTrackView($"搜索：{kw}", isQQ ? "正在检索 QQ 音乐曲库..." : "正在检索网易云曲库...");
        PlaylistFilterBorder.Visibility = Visibility.Collapsed;

        // 立刻切换为轻量骨架屏（含艺人条占位），杜绝旧歌单闪现和后续布局跳动
        BeginTrackListSkeleton(includeArtistStrip: true);
        int loadingGen = BeginLoading("正在搜索...");
        try
        {
            // 歌曲与艺人信息完全并行请求，缩短等待时间并保证同一帧落位无跳动
            var tracksTask = isQQ
                ? _qq.SearchSongsAsync(kw, 40)
                : _api.SearchSongsAsync(kw, 40);
            var suggestTask = isQQ
                ? Task.FromResult(new SearchSuggestResult())
                : _api.GetSearchSuggestAsync(kw, ct);
            var qqArtistsTask = isQQ
                ? _qq.SearchArtistsAsync(kw, null, limit: 6, ct)
                : Task.FromResult(new List<ArtistSuggestion>());

            var tracks = await tracksTask;
            if (ct.IsCancellationRequested || _activeViewKey != viewKey) return;

            // 最多额外宽限 240ms 等待艺人卡片，保证卡片与歌曲列表同一帧丝滑浮现
            List<ArtistSuggestion> matchedArtists;
            if (isQQ)
            {
                if (!qqArtistsTask.IsCompleted)
                    await Task.WhenAny(qqArtistsTask, Task.Delay(240, ct));

                matchedArtists = qqArtistsTask.IsCompletedSuccessfully
                    ? new List<ArtistSuggestion>(qqArtistsTask.Result)
                    : [];

                // 若 smartbox 尚未返回或不足 6 个，从命中歌曲里同步补齐，零额外网络等待
                if (matchedArtists.Count < 6)
                {
                    var seenExt = new HashSet<string>(matchedArtists.Select(a => a.ExternalId), StringComparer.Ordinal);
                    foreach (var t in tracks)
                    {
                        if (matchedArtists.Count >= 6) break;
                        if (!string.IsNullOrWhiteSpace(t.ExternalArtistId) &&
                            !string.IsNullOrWhiteSpace(t.PrimaryArtistName) &&
                            seenExt.Add(t.ExternalArtistId))
                        {
                            matchedArtists.Add(new ArtistSuggestion
                            {
                                Source = MusicSource.QQ,
                                ExternalId = t.ExternalArtistId,
                                Name = t.PrimaryArtistName,
                                AvatarUrl = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{t.ExternalArtistId}.jpg"
                            });
                        }
                    }
                }
            }
            else
            {
                if (!suggestTask.IsCompleted)
                    await Task.WhenAny(suggestTask, Task.Delay(240, ct));

                matchedArtists = [];
                var seenIds = new HashSet<long>();
                if (suggestTask.IsCompletedSuccessfully && suggestTask.Result?.Artists != null)
                {
                    foreach (var a in suggestTask.Result.Artists)
                    {
                        if (a.Id > 0 && seenIds.Add(a.Id))
                            matchedArtists.Add(a);
                    }
                }

                // 搜歌名时如果联想接口没返回歌手，从命中歌曲里提取主唱艺人补齐
                foreach (var t in tracks)
                {
                    if (matchedArtists.Count >= 6) break;
                    if (t.PrimaryArtistId > 0 && !string.IsNullOrWhiteSpace(t.PrimaryArtistName) && seenIds.Add(t.PrimaryArtistId))
                    {
                        matchedArtists.Add(new ArtistSuggestion
                        {
                            Id = t.PrimaryArtistId,
                            Source = MusicSource.Netease,
                            Name = t.PrimaryArtistName,
                            AvatarUrl = t.CoverUrl
                        });
                    }
                }
            }

            if (ct.IsCancellationRequested || _activeViewKey != viewKey) return;

            // 先设置艺人区可见性再一次性提交歌曲并统一触发浮现动画 -> 彻底消除列表下移跳动
            if (matchedArtists.Count > 0)
            {
                SearchArtistsList.ItemsSource = matchedArtists;
                SearchArtistsSection.Visibility = Visibility.Visible;
            }
            else
            {
                SearchArtistsSection.Visibility = Visibility.Collapsed;
                SearchArtistsList.ItemsSource = null;
            }

            ViewSubtitleText.Text = $"找到 {tracks.Count} 首相关歌曲";
            ReplaceCurrentTracks(tracks, animateReveal: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_activeViewKey == viewKey)
                EndTrackListSkeleton(animateReveal: false);
            ShowToast($"搜索失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }
    }

    private async void SearchArtistCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ)
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private void ShowTrackView(string title, string subtitle, string? heroCoverUrl = null)
    {
        ExitTrackBatchMode();
        DiscoverView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;
        TrackHeaderPanel.Visibility = Visibility.Visible;
        TrackListView.Visibility = Visibility.Visible;
        HeroActionRow.Visibility = Visibility.Visible;
        AddViewToMixBtn.Visibility = VisibleIf(!IsMixedView);
        _currentViewingAlbum = null;
        if (CollectAlbumBtn != null) CollectAlbumBtn.Visibility = Visibility.Collapsed;
        bool isLocal = _activeViewKey == "local_music";
        if (LocalAddFilesBtn != null) LocalAddFilesBtn.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
        if (LocalAddFolderBtn != null) LocalAddFolderBtn.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
        PlaylistFilterBorder.Visibility = Visibility.Visible;
        ViewTitleText.Text = title;
        ViewSubtitleText.Text = subtitle;
        if (ViewCategoryBadgeText != null)
        {
            string srcTag = _activeSource == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
            ViewCategoryBadgeText.Text = _activeViewKey switch
            {
                CloudViewKey => "音乐云盘 · 网易云音乐",
                "recent" => "最近播放",
                _ when IsMixedView => "混合歌单 · 本机",
                var k when k.StartsWith("search_", StringComparison.Ordinal) => $"搜索结果 · {srcTag}",
                var k when k.StartsWith("qq_album_", StringComparison.Ordinal) => "专辑 · QQ 音乐",
                var k when k.StartsWith("album_", StringComparison.Ordinal) => "专辑 · 网易云音乐",
                _ => $"歌单 · {srcTag}"
            };
        }
        // Drop delayed input and stale rows before the next page can be played.
        _filterCts?.Cancel();
        _viewLikedPlaylistId = 0;
        _allTracksInView = _currentTracks = [];
        _viewTrackIndex.Clear();
        _highlightedViewKey = null;
        TracksListBox.ItemsSource = _currentTracks;
        _suppressFilterRebuild = true;
        PlaylistFilterBox.Text = string.Empty;
        _suppressFilterRebuild = false;

        if (!string.IsNullOrWhiteSpace(heroCoverUrl))
        {
            HeroCoverBorder.Visibility = Visibility.Visible;
            if (TrackHeaderInfoGrid != null) TrackHeaderInfoGrid.MinHeight = 192;
            _ = LoadHeroCoverAsync(heroCoverUrl);
        }
        else
        {
            ++_heroCoverGen;
            _heroCoverUrl = null;
            HeroCoverBorder.Visibility = Visibility.Collapsed;
            HeroCoverImage.Source = null;
            if (TrackHeaderInfoGrid != null) TrackHeaderInfoGrid.MinHeight = 104;
            if (PlaylistHeaderAmbientStop != null)
                PlaylistHeaderAmbientStop.Color = Colors.Transparent;
        }

        ShowTrackViewResetSkeleton();
        AnimateTrackHeaderEntrance();
    }

    private void ShowTrackViewResetSkeleton()
    {
        if (_skeletonActive)
            EndTrackListSkeleton(animateReveal: false);
    }

    private void AnimateTrackHeaderEntrance()
    {
        int fps = EffectiveAnimationFps;

        // 重置外层容器避免与歌单内部阶梯动画双重叠加打架
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ContentSwitchTranslate.Y = 0;
        MainContentContainer.BeginAnimation(OpacityProperty, null);
        MainContentContainer.Opacity = 1.0;

        // Layer 1: 歌单封面 0.95 -> 1.0 轻盈缩放淡入
        if (HeroCoverBorder != null && HeroCoverBorder.Visibility == Visibility.Visible && HeroCoverScale != null)
        {
            var coverDur = TimeSpan.FromMilliseconds(260);
            var sAnim = new DoubleAnimation(0.95, 1.0, coverDur) { EasingFunction = SharedEaseOutQuart };
            var oAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic };
            Timeline.SetDesiredFrameRate(sAnim, fps);
            Timeline.SetDesiredFrameRate(oAnim, fps);
            HeroCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, sAnim);
            HeroCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, sAnim);
            HeroCoverBorder.BeginAnimation(OpacityProperty, oAnim);
        }

        // Layer 2 (+24ms 微错峰): 标题与操作按钮区轻盈上浮淡入
        if (TrackHeaderInfoGrid != null && TrackHeaderInfoTranslate != null)
        {
            var infoDur = TimeSpan.FromMilliseconds(250);
            var delay = TimeSpan.FromMilliseconds(24);
            var yAnim = new DoubleAnimation(10.0, 0.0, infoDur) { BeginTime = delay, EasingFunction = SharedEaseOutQuart };
            var oAnim = new DoubleAnimation(0.0, 1.0, infoDur) { BeginTime = delay, EasingFunction = SharedEaseOutQuart };
            Timeline.SetDesiredFrameRate(yAnim, fps);
            Timeline.SetDesiredFrameRate(oAnim, fps);
            TrackHeaderInfoGrid.Opacity = 0.0;
            TrackHeaderInfoTranslate.Y = 10.0;
            TrackHeaderInfoTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim);
            TrackHeaderInfoGrid.BeginAnimation(OpacityProperty, oAnim);
        }
    }

    private void AnimateContentSwitch()
    {
        int fps = EffectiveAnimationFps;
        // 位移 + 轻微淡入：统一使用冻结 QuarticEase，保留切换的丝滑过渡感，且不做 0→1 整屏重绘
        var yAnim = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutQuart };
        var oAnim = new DoubleAnimation(0.76, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart };
        Timeline.SetDesiredFrameRate(yAnim, fps);
        Timeline.SetDesiredFrameRate(oAnim, fps);
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, yAnim);
        MainContentContainer.BeginAnimation(OpacityProperty, oAnim);
    }

    private int _heroCoverGen;

    private string? _heroCoverUrl;

    private async Task LoadHeroCoverAsync(string url)
    {
        _heroCoverUrl = url;
        var viewKey = _activeViewKey;
        int gen = Interlocked.Increment(ref _heroCoverGen);
        int decodeSize = ScaleImageDecodeSize(220);
        var cached = _imageCache.TryGetCached(url, decodeSize);
        System.Windows.Media.Imaging.BitmapImage? bmp;
        if (cached != null)
        {
            bmp = cached;
            HeroCoverImage.BeginAnimation(OpacityProperty, null);
            HeroCoverImage.Opacity = 1.0;
            HeroCoverImage.Source = bmp;
        }
        else
        {
            bmp = await _imageCache.GetImageAsync(url, decodeSize);
            if (gen != _heroCoverGen || bmp == null)
                return;
            HeroCoverImage.Source = bmp;
            var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic };
            Timeline.SetDesiredFrameRate(fade, EffectiveAnimationFps);
            HeroCoverImage.BeginAnimation(OpacityProperty, fade);
        }

        // 提取歌单封面主色调，给头部区域铺一层极淡（~7.5%）柔和晕染的氛围底色
        try
        {
            await Task.Delay(120);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (gen != _heroCoverGen || viewKey != _activeViewKey || MainWindowHidden) return;
            var palette = await Task.Run(() => ColorExtractor.Extract(bmp));
            if (gen != _heroCoverGen || viewKey != _activeViewKey || PlaylistHeaderAmbientStop == null)
                return;
            var c = palette.Accent;
            var targetColor = Color.FromArgb(20, c.R, c.G, c.B);
            var colAnim = new ColorAnimation(targetColor, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutCubic };
            Timeline.SetDesiredFrameRate(colAnim, EffectiveAnimationFps);
            PlaylistHeaderAmbientStop.BeginAnimation(GradientStop.ColorProperty, colAnim);
        }
        catch { }
    }

    private void SyncLikedFlags(IEnumerable<TrackItem> tracks)
    {
        foreach (var t in tracks)
            t.IsLiked = t.Source == MusicSource.QQ
                ? _qqLikedExternalIds.Contains(t.ExternalId)
                : t.Source == MusicSource.Netease && _likedSongIds.Contains(t.Id);
    }

    private readonly Dictionary<TrackKey, List<TrackItem>> _viewTrackIndex = [];
    private TrackKey? _highlightedViewKey;

    private void IndexViewTracks(IReadOnlyCollection<TrackItem> tracks)
    {
        // Both full replacements and appended cloud pages retain their unfiltered row numbers.
        int index = _allTracksInView.Count - tracks.Count;
        foreach (var t in tracks)
        {
            t.Index = ++index;
            var key = TrackKey.From(t);
            if (!_viewTrackIndex.TryGetValue(key, out var list))
                _viewTrackIndex[key] = list = new List<TrackItem>(1);
            list.Add(t);
        }
    }

    private void ReplaceCurrentTracks(List<TrackItem> tracks, bool animateReveal = false, long likedPlaylistId = 0)
    {
        _viewLikedPlaylistId = likedPlaylistId;
        SyncLikedFlags(tracks);
        SyncPlayingFlags(tracks);
        _allTracksInView = tracks;
        _viewTrackIndex.Clear();
        IndexViewTracks(tracks);
        _highlightedViewKey = _player.CurrentTrack is { } cur ? TrackKey.From(cur) : null;
        AppendTotalDurationToSubtitle(tracks);
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        ResetTracksScrollToTop();
        EndTrackListSkeleton(animateReveal: animateReveal);
        _ = WarmTrackThumbnailsAsync(_currentTracks, _activeViewKey, ++_thumbnailGeneration);
    }

    private int _thumbnailGeneration;

    private async Task WarmTrackThumbnailsAsync(List<TrackItem> visible, string? viewKey, int generation)
    {
        await Task.Delay(120);
        for (int i = 0; i < Math.Min(12, visible.Count); i++)
        {
            if (i % 3 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
            if (MainWindowHidden || generation != _thumbnailGeneration || viewKey != _activeViewKey ||
                !ReferenceEquals(visible, _currentTracks)) return;
            string url = visible[i].CoverUrl;
            if (!string.IsNullOrEmpty(url)) _ = _imageCache.GetImageAsync(url, ScaleImageDecodeSize(64));
        }
    }

    private bool _suppressFilterRebuild;

    private void PlaylistFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var kw = PlaylistFilterBox.Text;
        PlaylistFilterPlaceholder.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Visible : Visibility.Collapsed;
        ClearFilterBtn.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Collapsed : Visibility.Visible;

        if (_suppressFilterRebuild)
            return;

        // 每敲一个字符都 Clear+Add 几百上千行会让输入框明显发涩，这里做 140ms 防抖，
        // 输入过程中只保留最后一次。取消上一次挂起的过滤。
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        var cts = _filterCts = new CancellationTokenSource();
        _ = DebouncedFilterAsync(kw, cts.Token);
    }

    private async Task DebouncedFilterAsync(string kw, CancellationToken ct)
    {
        try
        {
            await Task.Delay(140, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
            return;

        ApplyPlaylistFilter(kw);
    }

    /// <summary>
    /// 过滤框只应该改变“看得见的列表”，不该把播放队列裁成匹配子集，
    /// 否则过滤后再点下一首永远只在几十首子集里循环。
    /// </summary>
    private List<TrackItem> QueueSourceFor(List<TrackItem> visibleFallback)
        => _allTracksInView.Count > 0 ? _allTracksInView : visibleFallback;

    private void ClearFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        PlaylistFilterBox.Text = string.Empty;
        PlaylistFilterBox.Focus();
    }

    private static bool MatchesFilter(TrackItem t, string kw) =>
        t.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
        t.Artists.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
        t.Album.Contains(kw, StringComparison.OrdinalIgnoreCase);

    private void AppendTotalDurationToSubtitle(List<TrackItem> tracks)
    {
        if (tracks.Count == 0 || ViewSubtitleText == null) return;
        string cur = ViewSubtitleText.Text ?? string.Empty;
        if (cur.Contains("总时长", StringComparison.Ordinal)) return;

        long totalMs = 0;
        for (int i = 0; i < tracks.Count; i++)
            totalMs += Math.Max(0, tracks[i].DurationMs);
        if (totalMs <= 0) return;

        var ts = TimeSpan.FromMilliseconds(totalMs);
        string durText = ts.TotalHours >= 1
            ? $"总时长 {(int)ts.TotalHours} 小时 {ts.Minutes} 分"
            : $"总时长 {Math.Max(1, (int)Math.Round(ts.TotalMinutes))} 分钟";
        ViewSubtitleText.Text = string.IsNullOrWhiteSpace(cur) ? $"{tracks.Count} 首歌曲 · {durText}" : $"{cur} · {durText}";
    }

    private void ApplyPlaylistFilter(string? keyword)
    {
        var kw = keyword?.Trim();
        // 统一为当前歌单/专辑/云盘/搜索结果按从顶到底 1, 2, 3... 编号（跳过未变化项避免触发上千次属性通知）
        for (int i = 0; i < _allTracksInView.Count; i++)
        {
            int idx = i + 1;
            if (_allTracksInView[i].Index != idx)
                _allTracksInView[i].Index = idx;
        }

        List<TrackItem> visible;
        if (string.IsNullOrEmpty(kw))
        {
            visible = _allTracksInView;
        }
        else
        {
            visible = new List<TrackItem>(Math.Min(_allTracksInView.Count, 256));
            foreach (var t in _allTracksInView)
                if (MatchesFilter(t, kw)) visible.Add(t);
        }

        if (ReferenceEquals(TracksListBox.ItemsSource, visible)) return;
        _currentTracks = visible;
        // 一次 Reset，而不是 Clear+Add 上千次
        TracksListBox.ItemsSource = visible;
        TrackPlaybackButtons.IsEnabled = visible.Count != 0;
        if (IsTrackBatchMode) UpdateTrackBatchBar();
        if (_allTracksInView.Count > 0 && (IsMixedView || _activeViewKey == CloudViewKey)) SetLibraryNotice(null);
    }

    #endregion

    #region Playback & Lyrics Sync

    private async void TracksListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsTrackBatchMode) return;
        if (TracksListBox.SelectedItem is TrackItem track)
        {
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            SetPlaybackQueue(QueueSourceFor([track]), track, mixed: IsMixedView, likedPlaylistId: _viewLikedPlaylistId);
            await PlayTrackAsync(track);
        }
    }

    private AlbumItem? _currentViewingAlbum;
    private TrackItem? _pendingAddTrack;

    private void UpdateCollectAlbumButtonVisual()
    {
        if (CollectAlbumBtn == null || _currentViewingAlbum == null) return;
        bool collected = _collectedAlbums.Any(a => a.Id == _currentViewingAlbum.Id && a.Source == MusicSource.Netease);
        CollectAlbumStar.Text = collected ? "★" : "☆";
        CollectAlbumStar.Foreground = collected ? BrushNeteaseRed : (Application.Current.Resources["ThemeTextPrimary"] as Brush ?? Brushes.White);
        CollectAlbumText.Text = collected ? "已收藏专辑" : "收藏专辑";
    }

    private async void CollectAlbumBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentViewingAlbum == null || _currentViewingAlbum.Id <= 0)
            return;
        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云音乐后再收藏专辑");
            return;
        }

        var album = _currentViewingAlbum;
        bool currentlyCollected = _collectedAlbums.Any(a => a.Id == album.Id && a.Source == MusicSource.Netease);
        bool targetCollect = !currentlyCollected;

        bool ok = await _api.ToggleCollectAlbumAsync(album.Id, targetCollect);
        if (_activeSource != MusicSource.Netease) return;
        if (!ok)
        {
            ShowToast(targetCollect ? "收藏专辑失败，请稍后重试" : "取消收藏专辑失败，请稍后重试");
            return;
        }

        if (targetCollect)
        {
            if (!_collectedAlbums.Any(a => a.Id == album.Id && a.Source == MusicSource.Netease))
                _collectedAlbums.Insert(0, album);
            ShowToast($"已收藏专辑《{album.Name}》");
        }
        else
        {
            var existing = _collectedAlbums.FirstOrDefault(a => a.Id == album.Id && a.Source == MusicSource.Netease);
            if (existing != null) _collectedAlbums.Remove(existing);
            ShowToast($"已取消收藏专辑《{album.Name}》");
        }

        AlbumsCountText.Text = _collectedAlbums.Count > 0 ? $"({_collectedAlbums.Count})" : string.Empty;
        FavAlbumsSection.Visibility = _collectedAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncCompactSidebarGroups();
        UpdateCollectAlbumButtonVisual();
    }

    private async void RowPlayNextBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track })
            await EnqueueTracksNextAsync([track]);
    }

    private void CurrentTrackAddToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe)
            return;
        if (_player.CurrentTrack is not TrackItem track)
        {
            ShowToast("当前尚未播放歌曲");
            return;
        }
        OpenAddToPlaylistPopup(fe, track);
    }

    private void RowAddToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;
        OpenAddToPlaylistPopup(fe, track);
    }

    private bool RejectUnsupportedFavorite(TrackItem track)
    {
        if (track.Source == MusicSource.Local) ShowToast("本地音乐无需云端收藏");
        else if (track.CloudSongId > 0 && !track.HasCloudCatalogMatch) ShowToast("云盘歌曲尚未匹配官方曲库，无法收藏");
        else if (track.Source == MusicSource.QQ && QqSongId(track) == 0) ShowToast("缺少 QQ 音乐歌曲编号，无法收藏");
        else return false;
        return true;
    }

    private void OpenAddToPlaylistPopup(FrameworkElement anchor, TrackItem track)
    {
        _pendingAddTrack = null;
        if (RejectUnsupportedFavorite(track)) return;
        if (track.Source == MusicSource.QQ)
        {
            ShowToast("QQ 音乐暂不支持通过接口写入歌单");
            return;
        }

        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云音乐后再收藏到歌单");
            return;
        }

        _pendingAddTrack = track;
        AddToPlaylistSongText.Text = $"{track.Name} - {track.Artists}";
        var targets = _createdPlaylists.Where(p => p.Source == MusicSource.Netease && p.Id > 0).ToList();
        AddToPlaylistList.ItemsSource = targets;
        AddToPlaylistEmptyText.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddToPlaylistPopup.PlacementTarget = anchor;
        AddToPlaylistPopup.IsOpen = true;
    }

    private async void AddToPlaylistTarget_Click(object sender, RoutedEventArgs e)
    {
        AddToPlaylistPopup.IsOpen = false;
        if (sender is not FrameworkElement fe || fe.Tag is not PlaylistItem playlist || _pendingAddTrack == null)
            return;

        var track = _pendingAddTrack;
        _pendingAddTrack = null;
        if (track.Source != MusicSource.Netease || playlist.Source != MusicSource.Netease ||
            track.Id <= 0 || playlist.Id <= 0 || RejectUnsupportedFavorite(track)) return;
        var (ok, alreadyExists) = await _api.AddTrackToPlaylistAsync(playlist.Id, track.Id);
        if (ok)
        {
            playlist.TrackCount++;
            _playlistMemoryCache.Remove(PlaylistCacheKey(playlist));
            ShowToast($"已收藏《{track.Name}》到「{playlist.Name}」");
        }
        else if (alreadyExists)
        {
            ShowToast($"《{track.Name}》已在「{playlist.Name}」中");
        }
        else
        {
            ShowToast("收藏到歌单失败，请稍后重试");
        }
    }

    private void LocateCurrentTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        var current = _player.CurrentTrack;
        if (current == null)
        {
            ShowToast("当前尚未播放歌曲");
            return;
        }

        var key = TrackKey.From(current);
        var match = _currentTracks.FirstOrDefault(t => TrackKey.From(t) == key);
        if (match == null && !string.IsNullOrWhiteSpace(PlaylistFilterBox.Text))
        {
            var inAll = _allTracksInView.FirstOrDefault(t => TrackKey.From(t) == key);
            if (inAll != null)
            {
                PlaylistFilterBox.Text = string.Empty;
                _filterCts?.Cancel();
                ApplyPlaylistFilter(string.Empty);
                match = _currentTracks.FirstOrDefault(t => TrackKey.From(t) == key) ?? inAll;
            }
        }

        if (match == null)
        {
            ShowToast($"当前歌曲《{current.Name}》不在此列表中");
            return;
        }

        TracksListBox.SelectedItem = match;
        var viewer = FindDescendant<ScrollViewer>(TracksListBox);
        if (viewer != null && viewer.ViewportHeight > 0 && viewer.ExtentHeight > 0 && TracksListBox.Items.Count > 0)
        {
            // 像素滚动使用实际内容总高，包含 DPI 舍入和行间距。
            _globalSmoothScrolls.Remove(viewer);
            double pitch = viewer.ExtentHeight / TracksListBox.Items.Count;
            double offset = (TracksListBox.SelectedIndex + 0.5) * pitch - viewer.ViewportHeight / 2;
            viewer.ScrollToVerticalOffset(Math.Clamp(offset, 0, viewer.ScrollableHeight));
        }
        else TracksListBox.ScrollIntoView(match);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(TracksListBox.SelectedItem, match)) return;
            if (TracksListBox.ItemContainerGenerator.ContainerFromItem(match) is ListBoxItem item)
            {
                if (viewer != null && viewer.ViewportHeight > 0)
                {
                    double y = item.TranslatePoint(new Point(), viewer).Y;
                    double delta = y - (viewer.ViewportHeight - item.ActualHeight) * 0.5;
                    if (Math.Abs(delta) > 2)
                        viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight));
                }

                if (TracksListBox.ItemContainerGenerator.ContainerFromItem(match) is ListBoxItem centeredItem)
                {
                    var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(900) };
                    pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.35, KeyTime.FromPercent(0.25)));
                    pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0.55)));
                    pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.45, KeyTime.FromPercent(0.78)));
                    pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0)));
                    centeredItem.BeginAnimation(OpacityProperty, pulse);
                }
            }
        });
    }

    private async void RowPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            TracksListBox.SelectedItem = track;
            SetPlaybackQueue(QueueSourceFor([track]), track, mixed: IsMixedView, likedPlaylistId: _viewLikedPlaylistId);
            await PlayTrackAsync(track);
        }
    }

    private async void RowLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track })
            await ToggleTrackLikeWithSyncAsync(track, syncViewList: false);
    }

    private async Task ToggleTrackLikeWithSyncAsync(TrackItem track, bool syncViewList)
    {
        if (RejectUnsupportedFavorite(track)) return;
        if (track.Source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云音乐后再收藏歌曲");
            return;
        }
        if (track.Source == MusicSource.QQ && !_qq.HasCookie)
        {
            ShowToast("请先扫码登录 QQ 音乐");
            return;
        }

        var likeKey = TrackKey.From(track);
        var likeAccount = AccountEpoch(track.Source);
        if (!_likesInFlight.Add(likeKey)) return;

        bool targetLike = !track.IsLiked;
        ApplyLocalLikeState(track, targetLike, syncViewList);

        bool ok;
        try { ok = await ToggleTrackLikeAsync(track, targetLike); }
        catch { ok = false; }
        _likesInFlight.Remove(likeKey);
        if (likeAccount != AccountEpoch(track.Source)) return;

        if (ok)
        {
            if (track.Source == MusicSource.Netease)
                ApplyLikedPlaylistMetadataUpdate(track, targetLike);
            ShowToast(targetLike ? $"已喜欢《{track.Name}》" : $"已取消喜欢《{track.Name}》");
        }
        else
        {
            ApplyLocalLikeState(track, !targetLike, syncViewList);
            ShowToast("收藏状态同步失败，请稍后重试");
        }
    }

    private void ApplyLocalLikeState(TrackItem track, bool liked, bool syncViewList)
    {
        track.IsLiked = liked;
        if (track.Source == MusicSource.Netease)
        {
            if (liked) _likedSongIds.Add(track.Id);
            else _likedSongIds.Remove(track.Id);
            if (syncViewList) SyncLikedFlags(_allTracksInView);
        }
        if (_player.CurrentTrack is { } cur && TrackKey.From(cur) == TrackKey.From(track))
        {
            cur.IsLiked = liked;
            UpdateBigLikeVisual(cur);
        }
    }

    private readonly HashSet<TrackKey> _likesInFlight = [];

    /// <summary>收藏/取消收藏：按曲目来源分流到网易云或 QQ 音乐。</summary>
    private async Task<bool> ToggleTrackLikeAsync(TrackItem track, bool targetLike)
    {
        if (RejectUnsupportedFavorite(track)) return false;
        if (track.Source == MusicSource.Netease)
            return await _api.ToggleLikeSongAsync(track.Id, targetLike);

        if (track.Source != MusicSource.QQ) return false;
        var account = AccountEpoch(track.Source);
        bool ok = await _qq.SetSongLikedAsync(QqSongId(track), 0, targetLike);
        if (account != AccountEpoch(track.Source)) return false;
        if (ok)
        {
            // 本地缓存跟上，翻页/切歌后不会又变回未收藏
            if (targetLike && _qqHeartSeeds.Count < 20) _qqHeartSeeds.Add(QqSongId(track));
            if (!targetLike) _qqHeartSeeds.Remove(QqSongId(track));
            if (targetLike) _qqLikedExternalIds.Add(track.ExternalId);
            else _qqLikedExternalIds.Remove(track.ExternalId);
            track.IsLiked = targetLike;

            if (_activeSource == MusicSource.QQ)
            {
                var likedPl = _userPlaylists.FirstOrDefault(p =>
                    p.Source == MusicSource.QQ && string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
                if (likedPl != null)
                {
                    var likedKey = PlaylistCacheKey(likedPl);
                    _playlistMemoryCache.Remove(likedKey);
                    if (targetLike && !string.IsNullOrEmpty(track.CoverUrl))
                    {
                        likedPl.CoverUrl = track.CoverUrl;
                        if (_activeViewKey == likedKey)
                            _ = LoadHeroCoverAsync(track.CoverUrl);
                    }
                }
            }
            if (_activeSource == MusicSource.QQ) _ = LoadQQLibraryAsync(quiet: true);
        }
        return ok;
    }

    private void ApplyLikedPlaylistMetadataUpdate(TrackItem track, bool liked)
    {
        if (_activeSource == MusicSource.Netease && _userPlaylists.Count > 0 && _userPlaylists[0].Source == MusicSource.Netease && _userPlaylists[0].IsMine)
        {
            var likedPl = _userPlaylists[0];
            likedPl.TrackCount = Math.Max(0, likedPl.TrackCount + (liked ? 1 : -1));
            var likedKey = PlaylistCacheKey(likedPl);
            _playlistMemoryCache.Remove(likedKey);

            if (liked && !string.IsNullOrEmpty(track.CoverUrl))
            {
                // Immediately update Liked Songs cover in sidebar & hero header to the newly liked song
                likedPl.CoverUrl = track.CoverUrl;
                if (_activeViewKey == likedKey)
                    _ = LoadHeroCoverAsync(track.CoverUrl);
            }
            else if (!liked)
            {
                // Refresh latest cover from NetEase when unliking
                _ = RefreshLikedPlaylistCoverAsync(likedPl);
            }
        }
        SaveStartupCache();
    }

    private async Task RefreshLikedPlaylistCoverAsync(PlaylistItem likedPl)
    {
        try
        {
            var account = AccountEpoch(MusicSource.Netease);
            var pls = await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId);
            if (account != AccountEpoch(MusicSource.Netease)) return;
            var latest = pls.FirstOrDefault(p => p.Id == likedPl.Id);
            if (latest != null && !string.IsNullOrEmpty(latest.CoverUrl))
            {
                likedPl.CoverUrl = latest.CoverUrl;
                likedPl.TrackCount = latest.TrackCount;
                SaveStartupCache();
            }
        }
        catch { }
    }

    private async void BigLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack is { } track)
            await ToggleTrackLikeWithSyncAsync(track, syncViewList: true);
    }

    private void RefreshCurrentTrackLikeAfterSync()
    {
        if (_pendingResumeTrack != null)
            SyncLikedFlags([_pendingResumeTrack]);
        if (_player.CurrentTrack != null)
            SyncLikedFlags([_player.CurrentTrack]);
        UpdateBigLikeVisual(_player.CurrentTrack ?? _pendingResumeTrack);
    }

    private void UpdateBigLikeVisual(TrackItem? track)
    {
        bool liked = track != null && track.Source != MusicSource.Local &&
            (track.IsLiked || (track.Source == MusicSource.QQ
                ? !string.IsNullOrEmpty(track.ExternalId) && _qqLikedExternalIds.Contains(track.ExternalId)
                : _likedSongIds.Contains(track.Id)));
        var key = liked ? "IconHeartFilledGeometry" : "IconHeartOutlineGeometry";
        var geom = Application.Current.Resources[key] as Geometry;

        if (BigLikeIcon != null)
        {
            if (geom != null) BigLikeIcon.Data = geom;
            BigLikeIcon.Fill = liked ? BrushLikeRed : BrushLikeIdleWhite;
        }

        if (MiniLikeIcon != null)
        {
            if (geom != null) MiniLikeIcon.Data = geom;
            if (liked)
                MiniLikeIcon.Fill = BrushLikeRed;
            else
                MiniLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
        }
    }

    private async void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        // 列表被过滤时从“看得见的第一首”开始，但队列仍是完整列表
        var first = _currentTracks.Count > 0 ? _currentTracks[0] : source[0];
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        SetPlaybackQueue(source, first, mixed: IsMixedView, likedPlaylistId: _viewLikedPlaylistId);
        await PlayTrackAsync(first);
    }

    private async void ShuffleAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        CommitSettledMode();
        SelectRegularMode(PlayMode.Shuffle);
        var picked = source[Random.Shared.Next(source.Count)];
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        SetPlaybackQueue(source, picked, mixed: IsMixedView, likedPlaylistId: _viewLikedPlaylistId);
        await PlayTrackAsync(picked);
    }

    // A prefetch is good only for this track, provider session and requested quality.
    private PrefetchedPlayback? _prefetchedUrl;
    private long _actualQualityTrackId;
    private MusicSource _actualQualitySource;
    private AudioQuality? _actualTrackQuality;
    private bool _isMixedQueue;
    private long _neteaseAccountEpoch;
    private long _qqAccountEpoch;
    private long AccountEpoch(MusicSource source) => source == MusicSource.QQ ? _qqAccountEpoch : _neteaseAccountEpoch;

    private void SetPlaybackQueue(IEnumerable<TrackItem> tracks, TrackItem selected, bool mixed = false, long likedPlaylistId = 0)
    {
        _queuePlaylistId = !mixed && selected.Source == MusicSource.Netease && ReferenceEquals(tracks, _allTracksInView)
            && _activeViewKey.StartsWith("pl_ne_", StringComparison.Ordinal) ? _currentSourcePlaylistId : 0;
        _isMixedQueue = mixed;
        ResetHeartbeat();
        _prefetchedUrl = null;
        _player.SetQueueAndSelect(tracks, selected, likedPlaylistId);
    }

    private bool HasSourceAccount(MusicSource source) => source == MusicSource.QQ ? _qq.HasCookie : _api.CurrentUser.IsLoggedIn;

    private bool QueueRequiresSourceAccount => _isMixedQueue || _player.HasMixedSources;

    private void InvalidatePlaybackForAccountChange(MusicSource source)
    {
        if (source == MusicSource.QQ)
        {
            ++_qqAccountEpoch;
            _qqHeartSeeds.Clear();
            _qqLikedExternalIds.Clear();
            foreach (var k in _playlistMemoryCache.Keys.Where(k =>
                k.StartsWith("pl_qq_", StringComparison.Ordinal) || k.StartsWith("qq_", StringComparison.Ordinal)).ToArray())
                _playlistMemoryCache.Remove(k);
        }
        else { ++_neteaseAccountEpoch; _likedSongIds.Clear(); _api.ClearPlaybackUrlCache(); }
        _playbackRevisions.Advance(source);
        InvalidatePlaybackArtifacts(source);
        if (_isHeartbeatQueueActive && ((source == MusicSource.QQ) == (_qqHeartbeatPage > 0)))
            ResetHeartbeat();
        if (_player.CurrentTrack?.Source == source)
        {
            ++_qualityRevision;
            _actualTrackQuality = null;
            _qualityChangeCts?.Cancel();
            _playTrackCts?.Cancel();
            _player.StopImmediatelyForSwitch();
            UpdateQualityBadgeTexts();
        }
        OnLibraryAccountChanged(source);
    }

    private PlaybackCacheKey CapturePlaybackKey(TrackItem track) => new(track.Source, track.Id,
        GetPreferredQuality(track.Source), _playbackRevisions.Get(track.Source),
        track.Source == MusicSource.Netease ? _api.SessionRevision : -1) { LibraryTrack = TrackKey.From(track) };

    // 也会在 BASS 锁/原生回调中执行：只读取原子修订号，不进入 Dispatcher 或 API 会话锁。
    private bool IsPlaybackCurrent(PlaybackCacheKey key) => _playbackRevisions.IsCurrent(key, _api.SessionRevision);

    private void OnNeteaseSessionChanged(long revision)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            long current = _api.SessionRevision;
            if (_isReallyExiting || current == _observedNeteaseSessionRevision) return;
            _observedNeteaseSessionRevision = current;
            InvalidatePlaybackArtifacts(MusicSource.Netease, sessionOnly: true);
        });
    }

    private void OnPlaybackOrderChanged()
    {
        if (!_installingHeartbeat && _heartbeatQueue != null)
        {
            if (_player.Mode == PlayMode.Heartbeat) CheckHeartbeatTrack(_player.CurrentTrack);
            else ResetHeartbeat();
        }
        ++_prefetchRevision;
        _prefetchedUrl = null;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchKey = null;
    }

    private void InvalidatePlaybackArtifacts(MusicSource source, bool sessionOnly = false)
    {
        if (!sessionOnly && _player.CurrentTrack?.Source == source)
            _reconnectCts?.Cancel();
        bool Affected(PlaybackCacheKey key) => sessionOnly
            ? key.NeteaseSessionRevision >= 0 && !IsPlaybackCurrent(key)
            : key.Source == source;
        if (_prefetchedUrl is { } cached && Affected(cached.Resolution.Key)) _prefetchedUrl = null;
        if (_audioPrefetchKey is { } pending && Affected(pending))
        {
            _audioPrefetchCts?.Cancel();
            _audioPrefetchKey = null;
        }
        foreach (var key in _bufferedAudio.Keys.Where(Affected).ToArray()) _bufferedAudio.Remove(key);
        _player.InvalidateStalePreload();
    }

    private async Task<PlaybackResolution> ResolvePlayUrlAsync(TrackItem track, PlaybackCacheKey key, CancellationToken ct,
        bool forceRefresh = false)
    {
        ct.ThrowIfCancellationRequested();
        if (QueueRequiresSourceAccount && !HasSourceAccount(track.Source))
            return new(key, null, Error: track.Source == MusicSource.QQ
                ? "此歌单需要登录歌曲来源的 QQ 音乐账号" : "此歌单需要登录歌曲来源的网易云账号");
        if (track.CloudOwnerId > 0 && track.CloudOwnerId != _api.CurrentUser.UserId)
            return new(key, null, Error: "此云盘记录不属于当前登录账号，请切换到所属账号。");
        if (!forceRefresh && _prefetchedUrl is { } cached && cached.Resolution.Key.IsTrack(track)
            && cached.Resolution.Key.Quality == key.Quality && IsPlaybackCurrent(cached.Resolution.Key)
            && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5))
        {
            _prefetchedUrl = null;
            return cached.Resolution;
        }

        if (track.Source == MusicSource.Local)
        {
            if (!string.IsNullOrWhiteSpace(track.ExternalId) && File.Exists(track.ExternalId))
                return new(key, track.ExternalId, AudioQuality.Lossless);
            return new(key, null, Error: $"本地文件不存在或已移动：《{track.Name}》");
        }

        if (track.Source == MusicSource.QQ)
        {
            var (qqUrl, actual, error) = await _qq.GetSongUrlAsync(track.ExternalId, key.Quality, track.MediaMid, ct);
            ct.ThrowIfCancellationRequested();
            return new(key, qqUrl, actual, string.IsNullOrEmpty(qqUrl)
                ? error ?? "QQ 音乐未返回播放地址，请检查网络或歌曲权益" : null);
        }

        // Private uploads use the owner's original file, never a same-ID catalog track.
        if (track.CloudOwnerId > 0)
        {
            var (ownedUrl, ownedLevel, _) = await _api.GetCloudSongUrlAsync(track, ct);
            ct.ThrowIfCancellationRequested();
            return new(key, ownedUrl, AudioQualityExtensions.FromApiLevel(ownedLevel), string.IsNullOrEmpty(ownedUrl)
                ? $"云盘歌曲暂时无法播放：《{track.Name}》，请稍后重试或检查网易云登录" : null);
        }

        if (track.CloudSongId > 0)
        {
            var ids = new List<long>(2);
            if (track.CloudSongId > 0) ids.Add(track.CloudSongId);
            if (track.Id > 0 && track.Id != track.CloudSongId) ids.Add(track.Id);
            foreach (long id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var (cloudUrl, cloudLevel, _) = forceRefresh
                        ? await _api.RefreshSongUrlAsync(id, key.Quality, ct)
                        : await _api.GetSongUrlAsync(id, key.Quality, ct);
                    if (!string.IsNullOrEmpty(cloudUrl))
                        return new(key, cloudUrl, AudioQualityExtensions.FromApiLevel(cloudLevel));
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    DiagnosticLogger.Info("CloudDisk", $"Cloud url request failed for id={id} ('{track.Name}'): {error.Message}");
                }
            }
            DiagnosticLogger.Info("CloudDisk", $"Cloud url unavailable for '{track.Name}' (cloudId={track.CloudSongId}, id={track.Id})");
            return new(key, null, Error: $"云盘歌曲暂时无法播放：《{track.Name}》，请稍后重试或检查网易云登录");
        }

        var resolution = forceRefresh
            ? await _api.RefreshSongUrlDetailedAsync(track.Id, key.Quality, ct)
            : await _api.GetSongUrlDetailedAsync(track.Id, key.Quality, ct);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(resolution.Url))
            return new(key, resolution.Url, AudioQualityExtensions.FromApiLevel(resolution.Level),
                ReplayGainDb: resolution.ReplayGainDb, ReplayPeak: resolution.ReplayPeak);

        var errorMsg = resolution.FailureReason switch
        {
            NeteaseApiClient.SongUrlFailureReason.VipRequired => _api.CurrentUser.IsLoggedIn
                ? $"《{track.Name}》为会员/付费曲目，当前账号暂无完整版播放权限"
                : $"《{track.Name}》需要登录网易云音乐 VIP 账号后收听",
            NeteaseApiClient.SongUrlFailureReason.CopyrightOrUnavailable => $"《{track.Name}》暂无版权或官方已下架",
            NeteaseApiClient.SongUrlFailureReason.RateLimitedOrRisk => "网易云接口触发限流或安全风控，请稍后再试",
            NeteaseApiClient.SongUrlFailureReason.NetworkOrPolicyError => $"《{track.Name}》音频连接失败，请检查网络或代理设置",
            _ => $"《{track.Name}》暂无可用播放地址"
        };
        return new(key, null, Error: errorMsg);
    }

    private void SaveLastQueueIfChanged(TrackItem activeTrack, bool force = false)
    {
        try
        {
            var q = _player.Queue;
            if (q == null || q.Count == 0) return;
            long likedId = _player.LikedPlaylistId;
            var key = (_player.QueueRevision, TrackKey.From(activeTrack), _queueSourceName, likedId);
            if (!force && key == _lastSavedQueue) return;
            _lastSavedQueue = key;
            var snapshot = q.ToList();
            string srcName = _queueSourceName;
            _queueWriter.Post(() => AppSettingsService.SaveLastQueue(srcName, snapshot, activeTrack.Id, likedId));
        }
        catch { }
    }

    private void SaveLastPlaybackState(bool saveToDisk)
    {
        try
        {
            if (_player.CurrentTrack is TrackItem cur && _pendingResumeTrack == null)
            {
                _settings.LastTrack = SavedTrackSnapshot.FromTrack(cur);
                _settings.LastPositionSeconds = Math.Max(0.0, _player.Position.TotalSeconds);
            }
            else if (_pendingResumeTrack != null)
            {
                _settings.LastTrack = SavedTrackSnapshot.FromTrack(_pendingResumeTrack);
                _settings.LastPositionSeconds = Math.Max(0.0, _pendingResumeSeconds);
            }
            _settings.LastPlayMode = (int)_globalPlayMode;
            if (saveToDisk)
                AppSettingsService.SaveAsync(_settings);
        }
        catch { }
    }

    private void RestoreLastPlaybackState((string SourceName, List<TrackItem> Tracks, long LikedPlaylistId) queued, StartupCacheData? cached)
    {
        try
        {
            if (_settings.LastTrack == null || string.IsNullOrWhiteSpace(_settings.LastTrack.Name))
                return;

            var track = _settings.LastTrack.ToTrackItem();
            double totalSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0.0;
            double savedSec = totalSec > 2.0
                ? Math.Clamp(_settings.LastPositionSeconds, 0.0, totalSec - 1.0)
                : Math.Max(0.0, _settings.LastPositionSeconds);

            _pendingResumeTrack = track;
            _pendingResumeSeconds = savedSec;

            // 同时恢复上次播放队列（歌单/专辑/搜索/云盘等），切上一首/下一首和播完连播均无缝衔接
            var (savedQueueSource, savedQueueTracks, savedLikedId) = queued;
            if (savedQueueTracks.Count == 0 && cached?.LastQueue is { Count: > 0 } legacyQueue &&
                legacyQueue.Any(t => TrackKey.From(t) == TrackKey.From(track)))
            {
                savedQueueTracks = legacyQueue;
                savedQueueSource = cached.LastQueueSourceName;
                savedLikedId = cached.LastLikedPlaylistId;
            }
            var matched = savedQueueTracks.FirstOrDefault(t => TrackKey.From(t) == TrackKey.From(track));
            if (matched != null) _pendingResumeTrack = track = matched;
            else savedQueueTracks.Insert(0, track);
            _queueSourceName = savedQueueSource;
            SyncLikedFlags(savedQueueTracks);
            SetPlaybackQueue(savedQueueTracks, track,
                mixed: cached?.LastQueueIsMixed == true && cached.LastQueueSourceName == savedQueueSource,
                likedPlaylistId: matched == null ? 0 : savedLikedId);
            OnTrackChanged(track);

            // 还原上次精准进度条位置与时间显示（暂停态静默就绪，点击播放或按空格即可从上次位置无缝续播）
            if (totalSec > 0.0)
            {
                _currentProgressRatio = Math.Clamp(savedSec / totalSec, 0.0, 1.0);
                UpdateProgressBarVisuals(_currentProgressRatio);
                string curStr = FormatTime(TimeSpan.FromSeconds(savedSec));
                string totStr = FormatTime(TimeSpan.FromSeconds(totalSec));
                CurrentTimeText.Text = curStr;
                BigCurrentTimeText.Text = curStr;
                _lastDurationSecond = -1;
                TotalTimeText.Text = totStr;
                BigTotalTimeText.Text = totStr;
                _smtc?.UpdatePlaybackState(false);
                _smtc?.UpdateTimeline(TimeSpan.FromSeconds(savedSec), TimeSpan.FromSeconds(totalSec));
            }

            var restoreCts = _playTrackCts = new CancellationTokenSource();
            _ = LoadArtworkAndAmbientAsync(track, restoreCts.Token);
            _ = RestoreLastLyricsAsync(track, savedSec, restoreCts.Token);
        }
        catch { }
    }

    private async Task RestoreLastLyricsAsync(TrackItem track, double savedSec, CancellationToken ct)
    {
        try
        {
            await LoadLyricsAsync(track, ct);
            if (_pendingResumeTrack is { } pending && TrackKey.From(pending) == TrackKey.From(track) && _lyrics.Count > 0)
                UpdateActiveLyric(TimeSpan.FromSeconds(savedSec));
        }
        catch { }
    }

    private async Task PlayTrackAsync(TrackItem track, double startPositionSeconds = 0)
    {
        // 一旦开始播放任意曲目，清除启动恢复待播状态与旧断流重连任务
        _reconnectCts?.Cancel();
        _pendingResumeTrack = null;
        _pendingResumeSeconds = 0;

        // Report only actual listening time, not the seek position.
        _ = ReportCurrentTrackDurationIfNeeded();

        ++_prefetchRevision;
        _player.InvalidatePreload(track);
        _qualityChangeCts?.Cancel();
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var cts = _playTrackCts;
        _startingTrackCts = cts;
        var ct = cts.Token;
        _player.SelectTrack(track);
        ResetPlaytimeSession(track);
        if (track.Source == MusicSource.Netease && track.Id > 0 && track.CloudSongId <= 0 && track.CloudOwnerId <= 0)
            _ = _api.ReportStartPlayAsync(track.Id, _queuePlaylistId);

        try
        {
            // Immediately sync UI text; artwork/lyrics start here so they still run in parallel
            // with the audio-URL request, but they are inside try so nothing escapes to async void.
            OnTrackChanged(track);
            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);

            // 若下一首已预打开则直接等 PlayUrl 原子互换（省去同步 Close 阻塞）；否则立刻静音卸载旧曲。
            if (!_player.HasPreloadedTrack(track))
                _player.StopImmediatelyForSwitch();

            TimeSpan? startPos = startPositionSeconds > 0.5 ? TimeSpan.FromSeconds(startPositionSeconds) : null;
            if (_player.NetworkStreamingUnsupported && track.Source != MusicSource.Local)
            {
                if (!await PlayFromBufferAsync(track, cts, ct, startPos)) return;
            }
            else
            {
                bool openFailed = false;
                var resolved = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
                    (key, token) =>
                    {
                        openFailed = false;
                        return ResolvePlayUrlAsync(track, key, token);
                    },
                    async (value, token) =>
                    {
                        bool isDirectLocal = track.Source == MusicSource.Local;
                        bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: isDirectLocal,
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token, startPosition: startPos,
                            replayGainDb: value.ReplayGainDb, replayPeak: value.ReplayPeak);
                        token.ThrowIfCancellationRequested();
                        if (started || isDirectLocal || !IsPlaybackCurrent(value.Key)) return value;
                        // 网络开流失败的本地缓冲也属于同一请求，避免错误事件另起流程覆盖新流。
                        var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                        token.ThrowIfCancellationRequested();
                        if (!IsPlaybackCurrent(buffered.Key)) return buffered;
                        if (string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                            return buffered with { Url = null, Error = $"《{track.Name}》缓冲失败，请检查网络" };
                        started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                            isValid: () => IsPlaybackCurrent(buffered.Key), cancellationToken: token, startPosition: startPos,
                            replayGainDb: buffered.ReplayGainDb, replayPeak: buffered.ReplayPeak);
                        token.ThrowIfCancellationRequested();
                        openFailed = !started;
                        if (!started) return buffered with { Url = null };
                        _bufferedAudio[buffered.Key] = new(buffered.Url, buffered.ActualQuality, buffered.ReplayGainDb, buffered.ReplayPeak);
                        TrimBufferedAudio(buffered.Key);
                        return buffered;
                    }, IsPlaybackCurrent, ct);
                if (string.IsNullOrEmpty(resolved.Url))
                {
                    // 最终本地开流失败由 PlaybackError 处理；旧会话产物由准备流程重试。
                    if (!openFailed)
                        ShowToast(resolved.Error ?? $"《{track.Name}》暂无可用播放地址（可能需要 VIP 或版权受限）");
                    return;
                }
                _actualQualityTrackId = track.Id;
                _actualQualitySource = track.Source;
                _actualTrackQuality = resolved.ActualQuality;
                UpdateQualityBadgeTexts();
                if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
                    _ = FetchMoreHeartbeatTracksIfNeededAsync(track);
            }

            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(_startingTrackCts, cts)) _startingTrackCts = null;
            // 切歌时异步持久化最新曲目与歌单队列（不阻塞 UI 线程）
            _settings.LastTrack = SavedTrackSnapshot.FromTrack(track);
            _settings.LastPositionSeconds = startPos?.TotalSeconds ?? 0.0;
            _settings.LastPlayMode = (int)_globalPlayMode;
            _lastProgressSaveTickMs = Environment.TickCount64;
            AppSettingsService.SaveAsync(_settings);
            SaveLastQueueIfChanged(track);

            // 封面/歌词失败绝不该变成未处理异常
            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch (System.Net.Http.HttpRequestException)
        {
            if (!IsStaleFallback(track, cts)) ShowToast("网络连接失败，请检查网络后重试");
        }
        catch (Exception ex)
        {
            if (!IsStaleFallback(track, cts)) ShowToast($"播放出错：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_startingTrackCts, cts)) _startingTrackCts = null;
        }
    }

    /// <summary>
    /// 模块 2 & 3：当前曲目剩余 ~14 秒时按需延迟拉取下一首直链，并交由 GaplessAudioEngine 做
    /// 256KB HTTP Range 预取 + 0.5s PCM 预解码；若遇到无版权/VIP 空链自动顺延尝试再下一首，防止断流。
    /// </summary>
    private async Task PrefetchNextTrackWithSkipAsync(TrackItem initialNext)
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        var queueRevision = _player.QueueRevision;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (int offset = 1; offset <= 3; offset++)
            {
                var candidate = offset == 1 ? initialNext : _player.PeekNextTrack(offset);
                if (candidate == null || _player.HasPreloadedTrack(candidate)) return;
                var resolved = await ResolvePlayUrlAsync(candidate, CapturePlaybackKey(candidate), cts.Token);
                if (cts.IsCancellationRequested || revision != _prefetchRevision || queueRevision != _player.QueueRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key)) return;
                if (!string.IsNullOrEmpty(resolved.Url))
                {
                    _prefetchedUrl = new(resolved, DateTime.UtcNow);
                    _player.PreloadNextUrl(candidate, resolved.Url, isLocalFile: candidate.Source == MusicSource.Local,
                        isValid: () => IsPlaybackCurrent(resolved.Key),
                        replayGainDb: resolved.ReplayGainDb, replayPeak: resolved.ReplayPeak);
                    return;
                }
            }
        }
        catch { }
    }

    private async Task PrefetchNextTrackUrlAsync()
    {
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return;
        var key = CapturePlaybackKey(next);
        if (_prefetchedUrl is { } cached && cached.Resolution.Key.IsTrack(next) &&
            cached.Resolution.Key.Quality == key.Quality && IsPlaybackCurrent(cached.Resolution.Key) &&
            DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5)) return;
        int revision = _prefetchRevision;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var resolved = await ResolvePlayUrlAsync(next, key, cts.Token);
            if (string.IsNullOrEmpty(resolved.Url) || cts.IsCancellationRequested ||
                revision != _prefetchRevision || !ReferenceEquals(currentTrack, _player.CurrentTrack) ||
                !IsPlaybackCurrent(resolved.Key)) return;
            _prefetchedUrl = new(resolved, DateTime.UtcNow);
            await Task.Delay(600, cts.Token);
            if (!cts.IsCancellationRequested && revision == _prefetchRevision &&
                ReferenceEquals(currentTrack, _player.CurrentTrack) &&
                !_player.NetworkStreamingUnsupported && IsPlaybackCurrent(resolved.Key))
                _player.PreloadNextUrl(next, resolved.Url, isLocalFile: next.Source == MusicSource.Local,
                    isValid: () => IsPlaybackCurrent(resolved.Key),
                    replayGainDb: resolved.ReplayGainDb, replayPeak: resolved.ReplayPeak);
        }
        catch { }
    }

    /// <summary>
    /// 真·无缝切歌回调：音频已在 AudioPlayerService 内部零延迟切换并起播，
    /// 这里只负责同步封面、歌词、队列高亮并继续预加载再下一首。
    /// </summary>
    private async Task OnGaplessTrackAdvancedAsync(TrackItem track)
    {
        ++_prefetchRevision;
        _qualityChangeCts?.Cancel();
        _actualQualityTrackId = track.Id;
        _actualQualitySource = track.Source;
        _actualTrackQuality = _prefetchedUrl is { } prefetched && prefetched.Resolution.Key.IsTrack(track) &&
            IsPlaybackCurrent(prefetched.Resolution.Key) ? prefetched.Resolution.ActualQuality : null;
        _prefetchedUrl = null;
        UpdateQualityBadgeTexts();
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var ct = _playTrackCts.Token;
        ResetPlaytimeSession(track);
        if (track.Source == MusicSource.Netease && track.Id > 0 && track.CloudSongId <= 0 && track.CloudOwnerId <= 0)
            _ = _api.ReportStartPlayAsync(track.Id, _queuePlaylistId);

        try
        {
            if (_isQueueOpen)
                RefreshQueueList();

            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);
            if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
                _ = FetchMoreHeartbeatTracksIfNeededAsync(track);

            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>本地缓冲按来源、曲目、音质及会话修订隔离。</summary>
    private readonly Dictionary<PlaybackCacheKey, BufferedPlayback> _bufferedAudio = [];
    private Task? _audioPrefetchTask;
    private CancellationTokenSource? _audioPrefetchCts;
    private PlaybackCacheKey? _audioPrefetchKey;

    private async Task<PlaybackResolution> PrepareBufferedPlaybackAsync(TrackItem track, PlaybackResolution resolved, CancellationToken ct,
        bool forceRefresh = false)
    {
        if (track.Source == MusicSource.Local) return resolved;
        if (!forceRefresh && _bufferedAudio.TryGetValue(resolved.Key, out var cached) && File.Exists(cached.Path))
            return resolved with { Url = cached.Path, ActualQuality = cached.ActualQuality, ReplayGainDb = cached.ReplayGainDb ?? resolved.ReplayGainDb, ReplayPeak = cached.ReplayPeak ?? resolved.ReplayPeak };
        if (!forceRefresh && _audioPrefetchTask is { } pending && _audioPrefetchKey == resolved.Key)
        {
            await pending.WaitAsync(ct);
            if (_bufferedAudio.TryGetValue(resolved.Key, out var ready) && File.Exists(ready.Path))
                return resolved with { Url = ready.Path, ActualQuality = ready.ActualQuality, ReplayGainDb = ready.ReplayGainDb ?? resolved.ReplayGainDb, ReplayPeak = ready.ReplayPeak ?? resolved.ReplayPeak };
        }
        // Download only the file authorized by the track's provider (also for private uploads).
        var file = track.Source == MusicSource.QQ
            ? await _qq.DownloadAudioToTempFileAsync(resolved.Url!, track.Id, ct)
            : await _api.DownloadAudioToTempFileAsync(resolved.Url!, track.Id, ct);
        if (file != null && (ct.IsCancellationRequested || !IsPlaybackCurrent(resolved.Key)))
        {
            AudioCompatibilityBuffer.TryDelete(file);
            ct.ThrowIfCancellationRequested();
            return resolved with { Url = null };
        }
        return resolved with { Url = file };
    }

    private async Task<bool> PlayFromBufferAsync(TrackItem track, CancellationTokenSource? cts, CancellationToken ct, TimeSpan? startPosition = null)
    {
        bool openFailed = false;
        var prepared = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
            (key, token) =>
            {
                openFailed = false;
                return ResolvePlayUrlAsync(track, key, token);
            },
            async (value, token) =>
            {
                var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                token.ThrowIfCancellationRequested();
                if (!IsPlaybackCurrent(buffered.Key) || string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                    return buffered;
                bool started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                    isValid: () => IsPlaybackCurrent(buffered.Key), cancellationToken: token, startPosition: startPosition,
                    replayGainDb: buffered.ReplayGainDb, replayPeak: buffered.ReplayPeak);
                token.ThrowIfCancellationRequested();
                openFailed = !started;
                return started ? buffered : buffered with { Url = null };
            }, IsPlaybackCurrent, ct);
        if (ct.IsCancellationRequested || IsStaleFallback(track, cts) || !IsPlaybackCurrent(prepared.Key)) return false;
        if (string.IsNullOrEmpty(prepared.Url) || !File.Exists(prepared.Url))
        {
            if (!openFailed) ShowToast(prepared.Error ?? $"《{track.Name}》缓冲失败，请检查网络");
            return false;
        }
        _bufferedAudio[prepared.Key] = new(prepared.Url, prepared.ActualQuality, prepared.ReplayGainDb, prepared.ReplayPeak);
        TrimBufferedAudio(prepared.Key);
        _actualQualityTrackId = track.Id;
        _actualQualitySource = track.Source;
        _actualTrackQuality = prepared.ActualQuality;
        UpdateQualityBadgeTexts();
        _ = PrefetchNextTrackAudioAsync();
        if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
            _ = FetchMoreHeartbeatTracksIfNeededAsync(track);
        return true;
    }

    private void TrimBufferedAudio(PlaybackCacheKey keepKey)
    {
        foreach (var key in _bufferedAudio.Keys.ToArray())
        {
            if (key == keepKey || key == _audioPrefetchKey || key.Source == MusicSource.Local) continue;
            var path = _bufferedAudio[key].Path;
            _bufferedAudio.Remove(key);
            if (_bufferedAudio.Values.Any(value => value.Path == path)) continue;
            try { File.Delete(path); } catch { }
        }
    }

    private Task PrefetchNextTrackAudioAsync()
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return Task.CompletedTask;
        var key = CapturePlaybackKey(next);
        if (next.Source == MusicSource.Local)
        {
            if (File.Exists(next.ExternalId))
                _player.PreloadNextUrl(next, next.ExternalId, isLocalFile: true, isValid: () => IsPlaybackCurrent(key));
            return Task.CompletedTask;
        }
        var cached = _bufferedAudio.FirstOrDefault(pair => pair.Key.IsTrack(next) &&
            pair.Key.Quality == key.Quality && IsPlaybackCurrent(pair.Key) && File.Exists(pair.Value.Path));
        if (cached.Value != null)
        {
            _player.PreloadNextUrl(next, cached.Value.Path, isLocalFile: true,
                isValid: () => IsPlaybackCurrent(cached.Key),
                replayGainDb: cached.Value.ReplayGainDb, replayPeak: cached.Value.ReplayPeak);
            return Task.CompletedTask;
        }
        if (_audioPrefetchKey is { } pendingKey && pendingKey.IsTrack(next) &&
            IsPlaybackCurrent(pendingKey) && _audioPrefetchTask is { IsCompleted: false }) return _audioPrefetchTask;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchCts?.Dispose();
        _audioPrefetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = _audioPrefetchCts.Token;
        _audioPrefetchKey = key;
        return _audioPrefetchTask = DownloadNextAsync();

        async Task DownloadNextAsync()
        {
            try
            {
                await Task.Delay(2500, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(key)) return;
                var resolved = await ResolvePlayUrlAsync(next, key, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key) || string.IsNullOrEmpty(resolved.Url)) return;
                _audioPrefetchKey = resolved.Key;
                var file = next.Source == MusicSource.QQ
                    ? await _qq.DownloadAudioToTempFileAsync(resolved.Url, next.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(resolved.Url, next.Id, ct);
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key))
                {
                    AudioCompatibilityBuffer.TryDelete(file);
                    return;
                }
                _bufferedAudio[resolved.Key] = new(file, resolved.ActualQuality, resolved.ReplayGainDb, resolved.ReplayPeak);
                if (_player.PeekNextTrack() is { } candidate && resolved.Key.IsTrack(candidate))
                    _player.PreloadNextUrl(next, file, isLocalFile: true, isValid: () => IsPlaybackCurrent(resolved.Key),
                        replayGainDb: resolved.ReplayGainDb, replayPeak: resolved.ReplayPeak);
            }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    /// <summary>
    /// 判断一次降级播放是否已经过期：用户切歌、或新的播放请求已经取代了它。
    /// 不做过期校验的话，上一首的降级任务会在几十秒后把旧歌重新推回播放器。
    /// </summary>
    private bool IsStaleFallback(TrackItem track, CancellationTokenSource? cts)
    {
        if (!ReferenceEquals(cts, _playTrackCts))
            return true;
        if (cts?.IsCancellationRequested == true)
            return true;
        // CurrentTrack 已经换成别的歌（例如用户点了另一首）→ 本次降级作废
        return _player.CurrentTrack is not TrackItem current || TrackKey.From(current) != TrackKey.From(track);
    }

    private CancellationTokenSource? _reconnectCts;
    private int _transportRevision;

    /// <summary>弱网续连使用同一播放请求的准备与原生提交流程，保留断点并校验曲目、音质与会话。</summary>
    private async Task ReconnectCurrentTrackAsync(TrackItem track, TimeSpan resumePos)
    {
        if (track.Source == MusicSource.Local) return;
        var parentCts = _playTrackCts;
        if (parentCts == null || IsStaleFallback(track, parentCts) || !_player.PlayWhenReady)
            return;

        _reconnectCts?.Cancel();
        _reconnectCts?.Dispose();
        using var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(parentCts.Token);
        _reconnectCts = reconnectCts;
        var ct = reconnectCts.Token;
        int qualityRevision = _qualityRevision;
        int transportRevision = _transportRevision;
        bool IsCurrentRequest() => !ct.IsCancellationRequested && !IsStaleFallback(track, parentCts) &&
            qualityRevision == _qualityRevision && ReferenceEquals(_reconnectCts, reconnectCts);
        bool beganNativeOpen = false;
        void EnsureCurrentRequest()
        {
            if (!IsCurrentRequest() || (!beganNativeOpen && (transportRevision != _transportRevision || !_player.PlayWhenReady)))
                throw new OperationCanceledException(ct);
        }

        int[] backoffMs = [1500, 3000, 5000, 8000, 12000];
        string posText = FormatTime(resumePos);
        ShowToast($"网络波动，正在从 {posText} 自动续连…");
        try
        {
            for (int attempt = 0; attempt < backoffMs.Length; attempt++)
            {
                if (!IsCurrentRequest() || transportRevision != _transportRevision) return;
                await Task.Delay(backoffMs[attempt], ct);
                EnsureCurrentRequest();
                try
                {
                    // 续连重新取链；上一轮缓存和过期直链均不复用。
                    _prefetchedUrl = null;
                    TimeSpan? seekPos = resumePos.TotalSeconds > 0.5 ? resumePos : null;
                    var resolved = await PlaybackPreparation.PrepareAsync(() =>
                        {
                            EnsureCurrentRequest();
                            return CapturePlaybackKey(track);
                        }, ResolveReconnectUrlAsync, async (value, token) =>
                        {
                            EnsureCurrentRequest();
                            if (!IsPlaybackCurrent(value.Key)) return value;
                            beganNativeOpen = true;
                            bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: false,
                                isValid: () => IsCurrentRequest() && IsPlaybackCurrent(value.Key),
                                cancellationToken: token, startPosition: seekPos,
                                replayGainDb: value.ReplayGainDb, replayPeak: value.ReplayPeak);
                            token.ThrowIfCancellationRequested();
                            if (started || !IsPlaybackCurrent(value.Key)) return value;
                            EnsureCurrentRequest();
                            var buffered = await PrepareBufferedPlaybackAsync(track, value, token, forceRefresh: true);
                            token.ThrowIfCancellationRequested();
                            EnsureCurrentRequest();
                            if (!IsPlaybackCurrent(buffered.Key)) return buffered;
                            if (string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                                return buffered with { Url = null };
                            started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                                isValid: () => IsCurrentRequest() && IsPlaybackCurrent(buffered.Key),
                                cancellationToken: token, startPosition: seekPos,
                                replayGainDb: buffered.ReplayGainDb, replayPeak: buffered.ReplayPeak);
                            token.ThrowIfCancellationRequested();
                            if (!started) return buffered with { Url = null };
                            _bufferedAudio[buffered.Key] = new(buffered.Url, buffered.ActualQuality, buffered.ReplayGainDb, buffered.ReplayPeak);
                            TrimBufferedAudio(buffered.Key);
                            return buffered;
                        }, IsPlaybackCurrent, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision) return;
                    if (string.IsNullOrEmpty(resolved.Url)) continue;
                    _actualQualityTrackId = track.Id;
                    _actualQualitySource = track.Source;
                    _actualTrackQuality = resolved.ActualQuality;
                    UpdateQualityBadgeTexts();
                    if (!_player.IsPlaying) return;

                    double beforeSec = _player.Position.TotalSeconds;
                    await Task.Delay(2600, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision || !_player.IsPlaying) return;
                    double afterSec = _player.Position.TotalSeconds;
                    if (Math.Abs(afterSec - beforeSec) > 0.15 || afterSec > resumePos.TotalSeconds + 0.2)
                    {
                        DiagnosticLogger.Info("AudioPlayer", $"Auto-reconnect succeeded on attempt {attempt + 1} at {posText}: {track.Name}");
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    DiagnosticLogger.Warn("AudioPlayer", $"Auto-reconnect attempt {attempt + 1} failed: {ex.Message}");
                }
            }

            if (IsCurrentRequest() && transportRevision == _transportRevision)
            {
                _pendingResumeTrack = track;
                _pendingResumeSeconds = resumePos.TotalSeconds;
                _player.StopImmediatelyForSwitch();
                double totalSec = Math.Max(track.DurationMs / 1000.0, resumePos.TotalSeconds);
                if (totalSec > 0)
                {
                    _currentProgressRatio = Math.Clamp(resumePos.TotalSeconds / totalSec, 0.0, 1.0);
                    UpdateProgressBarVisuals(_currentProgressRatio);
                    CurrentTimeText.Text = posText;
                    BigCurrentTimeText.Text = posText;
                }
                ShowToast($"网络连接中断，恢复后点击播放即可从 {posText} 继续");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_reconnectCts, reconnectCts)) _reconnectCts = null;
        }

        Task<PlaybackResolution> ResolveReconnectUrlAsync(PlaybackCacheKey key, CancellationToken token)
        {
            EnsureCurrentRequest();
            return ResolvePlayUrlAsync(track, key, token, forceRefresh: true);
        }
    }

    private async Task LoadArtworkAndAmbientAsync(TrackItem track, CancellationToken ct)
    {
        var trackKey = TrackKey.From(track);
        if (_lyricsEntrance != null) await WaitForLyricsEntranceAsync(ct);
        if (ct.IsCancellationRequested || _lastUiTrackId != trackKey) return;
        int coverDecodeSize = GetMainCoverDecodeSize();
        // Fast path 1: 0ms switch if 800px HD cover is already in RAM
        var bmp = _imageCache.TryGetCached(track.CoverUrl, coverDecodeSize);
        if (bmp == null)
        {
            // Fast path 2: Immediately show already-loaded 64px list thumbnail on mini bar;
            // keep previous HD cover on BigCoverImage while lyrics view is open so crossfade is seamless!
            var thumb = _imageCache.TryGetCached(track.CoverUrl, ScaleImageDecodeSize(64));
            if (thumb != null)
            {
                MiniCoverImage.Source = thumb;
                _taskbarPreview.SetArtwork(track, thumb);
                if (!_isLyricsViewOpen && !MainWindowHidden)
                    BigCoverImage.Source = thumb;
            }
            bmp = await _imageCache.GetImageAsync(track.CoverUrl, coverDecodeSize, ct);
        }
        if (_lyricsEntrance != null) await WaitForLyricsEntranceAsync(ct);
        if (ct.IsCancellationRequested || _lastUiTrackId != trackKey) return;
        if (bmp == null)
        {
            var thumbnail = _imageCache.TryGetCached(track.CoverUrl, ScaleImageDecodeSize(64));
            MiniCoverImage.Source = BigCoverImage.Source = thumbnail;
            BigCoverPrevImage.Source = null;
            return;
        }

        // 主封面与播放栏共享同一张高清位图。
        int coverFps = EffectiveAnimationFps;
        var ease = SharedEaseOutCubic;
        MiniCoverImage.Source = bmp;
        _taskbarPreview.SetArtwork(track, bmp);
        _ = PushSmtcThumbnailAsync(track, bmp, ct);
        if (MainWindowHidden)
        {
            // 保留同分辨率的任务栏预览和系统媒体封面，恢复时再生成氛围背景。
            _lastCoverSourceForGlass = bmp;
            return;
        }
        var miniFade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(miniFade, coverFps);
        MiniCoverImage.BeginAnimation(OpacityProperty, miniFade);

        if (_isLyricsViewOpen && BigCoverImage.Source != null && !ReferenceEquals(BigCoverImage.Source, bmp))
        {
            // 严禁在子图动画期间对父容器保留 BitmapCache（否则每帧都会整块重绘 1.25x 缓存纹理导致严重掉帧）
            BigCoverContainer.CacheMode = null;
            // 切歌封面过渡期间暂缓每帧封面律动缩放，避免与切歌缩放动画打架掉帧
            _lyricScrollAnimUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.42);

            BigCoverPrevImage.Source = BigCoverImage.Source;
            var prevFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(prevFade, coverFps);
            prevFade.Completed += (_, _) =>
            {
                if (ReferenceEquals(BigCoverImage.Source, bmp))
                    BigCoverPrevImage.Source = null;
            };
            BigCoverPrevImage.BeginAnimation(OpacityProperty, prevFade);

            var prevShrink = new DoubleAnimation(1.0, 0.95, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(prevShrink, coverFps);
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleXProperty, prevShrink);
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleYProperty, prevShrink);

            BigCoverImage.Source = bmp;
            var nextFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(nextFade, coverFps);
            BigCoverImage.BeginAnimation(OpacityProperty, nextFade);

            var nextZoom = new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(380)) { EasingFunction = SharedEaseOutQuart };
            Timeline.SetDesiredFrameRate(nextZoom, coverFps);
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleXProperty, nextZoom);
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleYProperty, nextZoom);

            var nextGlide = new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = SharedEaseOutQuart };
            Timeline.SetDesiredFrameRate(nextGlide, coverFps);
            BigCoverNextTranslate.BeginAnimation(TranslateTransform.YProperty, nextGlide);
        }
        else
        {
            BigCoverPrevImage.Source = null;
            BigCoverPrevImage.Opacity = 0;
            BigCoverImage.Source = bmp;
            var simpleFade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
            Timeline.SetDesiredFrameRate(simpleFade, coverFps);
            BigCoverImage.BeginAnimation(OpacityProperty, simpleFade);
        }

        string bgStyle = NormalizedLyricsBgStyle;
        var (palette, softMesh) = await Task.Run(() => (ColorExtractor.Extract(bmp), CreateSoftMeshBitmap(bmp, bgStyle)), ct);
        if (_lyricsEntrance != null) await WaitForLyricsEntranceAsync(ct);
        if (!ct.IsCancellationRequested && _lastUiTrackId == trackKey)
        {
            _lastCoverSourceForGlass = bmp;
            if (MainWindowHidden) return;
            if (softMesh != null)
            {
                _lastSoftMeshBitmap = softMesh;
                ApplyLyricsMeshWithCrossfade(softMesh);
            }
            AnimateAmbientPalette(palette);
            PreloadNextTrackCover();
        }
    }

    private async void RefreshArtworkForDpi()
    {
        UpdateFullscreenProportions();
        QueueGlassLayout();
        if (HeroCoverImage.IsVisible && _heroCoverUrl is { } url &&
            HeroCoverImage.Source is System.Windows.Media.Imaging.BitmapSource hero &&
            hero.PixelWidth < ScaleImageDecodeSize(220))
            _ = LoadHeroCoverAsync(url);

        var track = _player.CurrentTrack;
        int size = GetMainCoverDecodeSize();
        if (track == null || BigCoverImage.Source is not System.Windows.Media.Imaging.BitmapSource current ||
            current.PixelWidth >= size) return;
        var bmp = await _imageCache.GetImageAsync(track.CoverUrl, size);
        if (bmp == null || !ReferenceEquals(track, _player.CurrentTrack) ||
            !ReferenceEquals(current, BigCoverImage.Source) || size != GetMainCoverDecodeSize()) return;
        BigCoverImage.Source = MiniCoverImage.Source = bmp;
        _taskbarPreview.SetArtwork(track, bmp);
        _ = PushSmtcThumbnailAsync(track, bmp, CancellationToken.None);
    }

    private double GetUiDpiScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        return double.IsFinite(scale) && scale > 0 ? Math.Max(1.0, scale) : 1.0;
    }

    private int ScaleImageDecodeSize(int logicalSize) =>
        Math.Min(ImageCacheService.MaxDecodeSize, Math.Max(1, (int)Math.Ceiling(logicalSize * GetUiDpiScale())));

    private int GetMainCoverDecodeSize() =>
        Math.Min(ImageCacheService.MaxDecodeSize, Math.Max(800, (int)Math.Ceiling(440 * GetUiDpiScale())));

    private async Task PushSmtcThumbnailAsync(TrackItem track, System.Windows.Media.Imaging.BitmapSource bmp, CancellationToken ct)
    {
        if (_smtc == null || ct.IsCancellationRequested) return;
        try
        {
            var bytes = await Task.Run(() =>
            {
                const int maxEdge = 1000;
                double scale = Math.Min((double)maxEdge / Math.Max(1, bmp.PixelWidth), (double)maxEdge / Math.Max(1, bmp.PixelHeight));
                var scaled = scale < 0.999
                    ? (System.Windows.Media.Imaging.BitmapSource)new System.Windows.Media.Imaging.TransformedBitmap(bmp, new ScaleTransform(scale, scale))
                    : bmp;
                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 92 };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(scaled));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }, ct);
            if (!ct.IsCancellationRequested && _lastUiTrackId == TrackKey.From(track) && _smtc != null)
                await _smtc.UpdateThumbnailAsync(bytes);
        }
        catch { }
    }

    private int _lyricsMeshGeneration;

    /// <summary>切歌时歌词页封面背景“底图常亮 + 顶层单向淡入（350ms）”，100% 不透底且防连点竞态。</summary>
    private void ApplyLyricsMeshWithCrossfade(System.Windows.Media.Imaging.BitmapSource newMesh)
    {
        int gen = Interlocked.Increment(ref _lyricsMeshGeneration);
        if (NormalizedLyricsBgStyle != "CinematicCover")
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            return;
        }

        var existing = (LyricsMeshImage1.Opacity > 0.5 && LyricsMeshImage1.Source != null)
            ? LyricsMeshImage1.Source
            : (LyricsMeshPrevImage.Source ?? LyricsMeshImage1.Source);
        if (existing != null && !ReferenceEquals(existing, newMesh) && _isLyricsViewOpen)
        {
            // 下层 Prev 始终保持 1.0 不透明垫底，严禁淡出
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = existing;
            LyricsMeshPrevImage.Opacity = 1.0;

            // 上层 Curr(Image1) 单向从 0 -> 1 淡入，完成后固化到 Prev 并重置 Curr 透明度为 0
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(760)) { EasingFunction = SharedEaseInOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _lyricsMeshGeneration)
                    return;
                LyricsMeshPrevImage.Source = newMesh;
                LyricsMeshPrevImage.Opacity = 1.0;
                LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
                LyricsMeshImage1.Opacity = 0.0;
            };
            LyricsMeshImage1.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;
        }
    }

    private void PreloadNextTrackCover()
    {
        var queue = _player.Queue;
        var cur = _player.CurrentTrack;
        if (queue.Count <= 1 || cur == null)
            return;

        int idx = -1;
        for (int i = 0; i < queue.Count; i++)
        {
            if (TrackKey.From(queue[i]) == TrackKey.From(cur)) { idx = i; break; }
        }
        if (idx >= 0)
        {
            // 仅预加载下一首的实际主封面尺寸（与播放时 decodeSize 一致，命中率 100%，不浪费重复解码）
            var nextTrack = queue[(idx + 1) % queue.Count];
            if (!string.IsNullOrEmpty(nextTrack.CoverUrl))
                _ = _imageCache.GetImageAsync(nextTrack.CoverUrl, GetMainCoverDecodeSize());
        }
    }

    private bool MainWindowHidden => WindowState == WindowState.Minimized || _isHiddenToTray;

    // 保留歌词数据供桌面歌词和恢复窗口使用，只卸载不可见的主窗口控件。
    private void UnbindMainLyrics()
    {
        ResetActiveLyricWordRuns();
        StopSmoothScroll();
        LyricsItemsControl.ItemsSource = null;
        BreathDots.Visibility = Visibility.Collapsed;
        _lyricsBound = false;
        _activeLyricIndex = -1;
    }

    private void BindLyricsToVisualTree()
    {
        ResetActiveLyricWordRuns();
        _lyricsBound = true;
        _activeLyricIndex = -1;

        StopSmoothScroll();
        LyricsScrollViewer.ScrollToVerticalOffset(0);

        if (_lyrics.Count == 0)
        {
            LyricsItemsControl.ItemsSource = null;
            NoLyricsText.Text = "暂无歌词";
            NoLyricsText.Visibility = Visibility.Visible;
        }
        else
        {
            NoLyricsText.Visibility = Visibility.Collapsed;
            // 一次性整表绑定，避免逐条 ObservableCollection.Add 触发上百次 UI 树重排
            LyricsItemsControl.ItemsSource = _lyrics;
        }
    }

    private async Task LoadLyricsAsync(TrackItem track, CancellationToken ct)
    {
        var targetKey = TrackKey.From(track);
        var lines = track.Source == MusicSource.Local
            ? await Task.Run(() => LocalMusicService.TryLoadLocalLyrics(track.ExternalId), ct)
            : track.Source == MusicSource.QQ
                ? await _qq.GetLyricsAsync(track.ExternalId, track.Id < 0 ? -track.Id : 0, ct)
                : (track.CloudSongId > 0 || track.CloudOwnerId > 0)
                    ? await CloudLyrics.ResolveAsync(track, _api.GetLyricsAsync, _api.SearchSongsAsync, ct)
                    : await _api.GetLyricsAsync(track.Id, ct);
        if (_lyricsEntrance != null) await WaitForLyricsEntranceAsync(ct);
        if (ct.IsCancellationRequested || _lastUiTrackId != targetKey) return;

        bool blur = _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode;
        foreach (var line in lines)
        {
            line.ShowTranslation = _settings.ShowLyricsTranslation;
            line.ShowRomaji = _settings.ShowLyricsRomaji;
            line.IsActive = false;
            line.BlurRadius = blur ? 3.2 : 0;
            line.LineOpacity = 0.18;
        }
        _lyrics = lines;
        _breaks = BuildBreaks(lines);
        BreathDots.Visibility = Visibility.Collapsed;
        if (CanAnimateLyrics) StartCoverRhythm();
        _lyricsBound = false;
        _activeLyricIndex = -1;
        UpdateLyricsTranslationVisual();

        // 只有在歌词页打开时才立即构建歌词 UI 树；未打开时零开销缓存，彻底消除切歌瞬间卡顿！
        if (_isLyricsViewOpen && !MainWindowHidden)
        {
            BindLyricsToVisualTree();
            PositionInitialLyric();
        }

        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: true);
    }

    private void LyricsTranslationBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsTranslation = !_settings.ShowLyricsTranslation;
        AppSettingsService.SaveAsync(_settings);

        bool show = _settings.ShowLyricsTranslation;
        foreach (var line in _lyrics)
            line.ShowTranslation = show;

        UpdateLyricsTranslationVisual();
        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: false);

        // 展开/收起译文会改变行高，布局完成后平滑把当前唱到的那一句重新居中
        if (_isLyricsViewOpen && _activeLyricIndex >= 0)
        {
            int idx = _activeLyricIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isLyricsViewOpen && idx >= 0 && idx < _lyrics.Count)
                    ScrollLyricToCenter(idx);
            });
        }
    }

    private void LyricsRomajiBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsRomaji = !_settings.ShowLyricsRomaji;
        AppSettingsService.SaveAsync(_settings);

        bool show = _settings.ShowLyricsRomaji;
        foreach (var line in _lyrics)
            line.ShowRomaji = show;

        UpdateLyricsTranslationVisual();
        SyncDesktopLyricsContent(reloadList: false);

        // 展开/收起音译会改变行高，布局完成后平滑把当前唱到的那一句重新居中
        if (_isLyricsViewOpen && _activeLyricIndex >= 0)
        {
            int idx = _activeLyricIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isLyricsViewOpen && idx >= 0 && idx < _lyrics.Count)
                    ScrollLyricToCenter(idx);
            });
        }
    }

    private void UpdateLyricsTranslationVisual()
    {
        if (LyricsTranslationBtn == null || LyricsTranslationBtnText == null)
            return;

        // Allow an extra line of text per verse without shrinking the type.
        LyricsScrollViewer.MaxHeight = _lyrics.Any(l => l.DisplayTranslation || l.DisplayRomaji) ? 1020 : 860;
        bool hasAnyTranslation = _lyrics.Any(l => l.HasTranslation);
        LyricsTranslationBtn.Visibility = hasAnyTranslation ? Visibility.Visible : Visibility.Collapsed;
        if (hasAnyTranslation)
        {
            bool show = _settings.ShowLyricsTranslation;
            LyricsTranslationBtnText.Text = "译";
            if (show)
            {
                LyricsTranslationBtn.Background = BrushGlassPillOnBg;
                LyricsTranslationBtn.BorderBrush = BrushGlassPillOnBorder;
                LyricsTranslationBtnText.Foreground = Brushes.White;
                LyricsTranslationBtn.ToolTip = "歌词翻译：已开启（点击关闭译文）";
            }
            else
            {
                LyricsTranslationBtn.Background = BrushGlassPillOffBg;
                LyricsTranslationBtn.BorderBrush = BrushGlassPillOffBorder;
                LyricsTranslationBtnText.Foreground = BrushGlassPillOffFg;
                LyricsTranslationBtn.ToolTip = "歌词翻译：已关闭（点击开启译文）";
            }
        }

        if (LyricsRomajiBtn != null && LyricsRomajiBtnText != null)
        {
            bool hasAnyRomaji = _lyrics.Any(l => l.HasRomaji);
            LyricsRomajiBtn.Visibility = hasAnyRomaji ? Visibility.Visible : Visibility.Collapsed;
            LyricsRomajiBtn.Margin = hasAnyTranslation ? new Thickness(0, 6, 0, 0) : new Thickness(0);
            if (hasAnyRomaji)
            {
                bool showRoma = _settings.ShowLyricsRomaji;
                LyricsRomajiBtnText.Text = "音";
                if (showRoma)
                {
                    LyricsRomajiBtn.Background = BrushGlassPillOnBg;
                    LyricsRomajiBtn.BorderBrush = BrushGlassPillOnBorder;
                    LyricsRomajiBtnText.Foreground = Brushes.White;
                    LyricsRomajiBtn.ToolTip = "歌词音译（罗马音 / 粤拼 / 注音）：已开启（点击关闭）";
                }
                else
                {
                    LyricsRomajiBtn.Background = BrushGlassPillOffBg;
                    LyricsRomajiBtn.BorderBrush = BrushGlassPillOffBorder;
                    LyricsRomajiBtnText.Foreground = BrushGlassPillOffFg;
                    LyricsRomajiBtn.ToolTip = "歌词音译（罗马音 / 粤拼 / 注音）：已关闭（点击开启）";
                }
            }
        }
    }

    private void SyncPlayingFlags(IEnumerable<TrackItem> tracks)
    {
        var currentKey = _player.CurrentTrack is { } current ? TrackKey.From(current) : (TrackKey?)null;
        foreach (var t in tracks)
            t.IsPlaying = currentKey.HasValue && TrackKey.From(t) == currentKey;
    }

    /// <summary>O(1) playing-row highlight transition using _viewTrackIndex instead of scanning all tracks.</summary>
    private void UpdateViewPlayingHighlight(TrackKey nextKey)
    {
        // A newly bound view may not have an index yet; synchronize it before incremental updates.
        if (_viewTrackIndex is not { Count: > 0 })
        {
            SyncPlayingFlags(_allTracksInView);
            return;
        }
        if (_highlightedViewKey is { } prev && _viewTrackIndex.TryGetValue(prev, out var prevRows))
            foreach (var r in prevRows) r.IsPlaying = false;
        if (_viewTrackIndex.TryGetValue(nextKey, out var nextRows))
            foreach (var r in nextRows) r.IsPlaying = true;
        _highlightedViewKey = nextKey;
    }

    private void OnTrackChanged(TrackItem track)
    {
        if (_sleepTarget != null && TrackKey.From(_sleepTarget) != TrackKey.From(track))
            SetSleep(0);
        CheckHeartbeatTrack(track);
        _taskbarPreview.SetTrack(track);
        var nextKey = TrackKey.From(track);
        if (_lastUiTrackId == nextKey)
        {
            UpdateQualityBadgeTexts();
            return;
        }
        _lastUiTrackId = nextKey;
        _actualTrackQuality = null; // The new cloud owner or QQ mid may share the previous numeric ID.
        UpdateViewPlayingHighlight(nextKey);
        SyncPlayingFlags(_statsRankTracks);
        if (_lyricsBound) UnbindMainLyrics();
        _lyrics = [];
        _breaks = [];
        BreathDots.Visibility = Visibility.Collapsed;
        MiniTitleText.Text = track.Name;
        MiniArtistPlaceholder.Visibility = Visibility.Collapsed;
        MiniArtistsControl.ItemsSource = track.ArtistList;
        BigTitleText.Text = track.Name;
        BigArtistsControl.ItemsSource = track.ArtistList;

        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);
        BigAlbumSeparator.Visibility = hasAlbum ? Visibility.Visible : Visibility.Collapsed;
        BigAlbumText.Visibility = hasAlbum ? Visibility.Visible : Visibility.Collapsed;
        BigAlbumText.Text = track.Album;
        UpdateBigLikeVisual(track);
        UpdateQualityBadgeTexts();
        LyricsTranslationBtn.Visibility = Visibility.Collapsed;
        if (LyricsRomajiBtn != null) LyricsRomajiBtn.Visibility = Visibility.Collapsed;

        Title = $"{track.Name} - {track.Artists} | PureTune";
        RefreshSleepStatus(track);
        _smtc?.UpdateMetadata(track.Name, track.Artists, track.Album);
        if (track.DurationMs > 0)
            _smtc?.UpdateTimeline(TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        ClearChorusMarker();
        _ = LoadChorusMarkerAsync(track);

        // Smooth text fade transition on track switch
        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260));
        MiniTitleText.BeginAnimation(OpacityProperty, fade);
        BigTitleText.BeginAnimation(OpacityProperty, fade);

        _desktopLyricIndex = -1;
        if (_desktopLyricsWindow?.IsVisible == true)
        {
            _desktopLyricsWindow.SetLyricsList([], track);
            _desktopLyricsWindow.UpdateActiveLine(-1, null);
        }
    }

    private void OnPlayStateChanged(bool isPlaying)
    {
        long nowTick = Environment.TickCount64;
        if (isPlaying)
        {
            if (_wallPlayRunningSinceMs == 0)
                _wallPlayRunningSinceMs = nowTick;
            _lastPlaySampleTickMs = nowTick;
            _lastPlayPosSample = _player.Position;
        }
        else if (_wallPlayRunningSinceMs > 0)
        {
            _wallPlayAccumulatedSeconds += Math.Max(0, (nowTick - _wallPlayRunningSinceMs) / 1000.0);
            _wallPlayRunningSinceMs = 0;
        }

        SyncWindowTimers();
        _taskbarPreview.SetPlaying(isPlaying);
        if (!isPlaying && _pendingResumeTrack == null && _player.CurrentTrack != null)
            SaveLastPlaybackState(saveToDisk: true);

        _smtc?.UpdatePlaybackState(isPlaying);
        if (_player.Duration > TimeSpan.Zero)
            _smtc?.UpdateTimeline(_player.Position, _player.Duration);

        _desktopLyricsWindow?.SetPlayState(isPlaying);
        PlayPauseIcon.SetPlaying(isPlaying);
        BigPlayPauseIcon.SetPlaying(isPlaying);
        if (!isPlaying) SuspendImmersiveMotion();
        else if (CanAnimateLyrics) ResumeAmbientMotion();

        // artwork spring scale on play/pause (skip hidden animation clock when lyrics view is closed)
        var targetScale = isPlaying ? 1.0 : 0.90;
        if (_isLyricsViewOpen)
        {
            var anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = SharedBackEaseOut
            };
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            if (isPlaying)
                StartCoverRhythm();
        }
        else
        {
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverScale.ScaleX = targetScale;
            BigCoverScale.ScaleY = targetScale;
        }
    }

    private void OnPositionUpdated(TimeSpan pos, TimeSpan dur)
    {
        if (_waitingToRecordRecent && pos > TimeSpan.Zero && _player.IsPlaying && _player.ListenSnapshot().Track is { } playing)
        {
            _waitingToRecordRecent = false;
            RecordRecentTrack(playing);
        }
        if (_player.IsPlaying && !_isDraggingSlider && _player.CurrentTrack is { } activeTrack &&
            activeTrack.Source == MusicSource.Netease && activeTrack.Id > 0 && activeTrack.CloudSongId <= 0)
        {
            long sampleNow = Environment.TickCount64;
            if (_playSampleTrack != (activeTrack.Source, activeTrack.Id))
            {
                _playSampleTrack = (activeTrack.Source, activeTrack.Id);
                _lastPlayPosSample = pos;
                _lastPlaySampleTickMs = sampleNow;
            }
            else
            {
                double elapsed = (sampleNow - _lastPlaySampleTickMs) / 1000.0;
                double delta = (pos - _lastPlayPosSample).TotalSeconds;
                _lastPlayPosSample = pos;
                _lastPlaySampleTickMs = sampleNow;
                // 仅在自然连续播放时累加真实听歌秒数，过滤拖动进度条跳跃
                if (elapsed > 0 && delta > 0 && delta <= elapsed + 0.8)
                    _currentPlayRealSeconds += Math.Min(delta, elapsed + 0.1);
            }
        }
        // 每 5 秒自动静默记录一次当前曲目与精准秒数（最小化/托盘播放期间同样生效，防异常退出丢进度）
        if (_player.IsPlaying && _pendingResumeTrack == null && pos.TotalSeconds >= 1.0)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastProgressSaveTickMs >= 5000)
            {
                _lastProgressSaveTickMs = nowMs;
                SaveLastPlaybackState(saveToDisk: true);
            }
        }

        if (MainWindowHidden || _isInLowPowerBackground)
        {
            if (_desktopLyricsWindow?.IsVisible == true)
                UpdateDesktopLyricPosition(pos);
            return;
        }

        if (!_isDraggingSlider && dur.TotalSeconds > 0)
        {
            _currentProgressRatio = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0);
            UpdateProgressBarVisuals(_currentProgressRatio);
        }

        // 20Hz tick 里只在“秒”变化时才写 Text：每 50ms 写 4 个 TextBlock 会让排版反复重算。
        long durationSecond = dur.Ticks / TimeSpan.TicksPerSecond;
        if (durationSecond != _lastDurationSecond)
        {
            _lastDurationSecond = durationSecond;
            var totStr = FormatTime(dur);
            TotalTimeText.Text = totStr;
            BigTotalTimeText.Text = totStr;
        }

        int sec = (int)pos.TotalSeconds;
        if (sec != _lastProgressSecond)
        {
            _lastProgressSecond = sec;
            var curStr = FormatTime(pos);
            CurrentTimeText.Text = curStr;
            if (_isLyricsViewOpen)
                BigCurrentTimeText.Text = curStr;
        }

        if (_isLyricsViewOpen && !MainWindowHidden && !_isDraggingSlider && !_isInLowPowerBackground)
        {
            UpdateActiveLyric(pos);
            if (!_isCoverRhythmHooked && _player.IsPlaying && CanAnimateLyrics)
                StartCoverRhythm();
            if (!_isCoverRhythmHooked)
                UpdateBreath(pos);
        }

        if (_desktopLyricsWindow?.IsVisible == true)
        {
            UpdateDesktopLyricPosition(pos);
        }
    }

    private void UpdateBigProgressFillPosition(double ratio)
    {
        if (BigProgressTranslate == null || BigProgressPillHost == null) return;
        double w = BigProgressPillHost.ActualWidth;
        if (w <= 0) return;
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        BigProgressTranslate.X = ratio <= 0.0005 ? -w - 1.0 : (ratio - 1.0) * w;
    }

    private void UpdateBigVolumeFillPosition(double ratio)
    {
        if (BigVolumeTranslate == null || BigVolumePillHost == null) return;
        double w = BigVolumePillHost.ActualWidth;
        if (w <= 0) return;
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        BigVolumeTranslate.X = ratio <= 0.0005 ? -w - 1.0 : (ratio - 1.0) * w;
    }

    private void UpdateProgressBarVisuals(double ratio)
    {
        // 用 RenderTransform 位移/缩放代替每帧改 Width：零布局开销且保留完整圆角胶囊右端帽。
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        if (MiniProgressScale != null) MiniProgressScale.ScaleX = ratio;
        if (_isLyricsViewOpen) UpdateBigProgressFillPosition(ratio);
    }

    private TrackKey? _currentChorusTrack;
    private long _currentChorusStartMs;
    private double _currentChorusRatio = -1;
    private CancellationTokenSource? _chorusCts;

    private void ClearChorusMarker()
    {
        _chorusCts?.Cancel();
        _currentChorusTrack = null;
        _currentChorusStartMs = 0;
        _currentChorusRatio = -1;
        _miniChorusHoverState = 0;
        if (MiniChorusMarker != null)
        {
            MiniChorusMarker.BeginAnimation(OpacityProperty, null);
            MiniChorusMarker.Opacity = 0.82;
            MiniChorusMarker.Visibility = Visibility.Collapsed;
        }
        if (MiniChorusScale != null)
        {
            MiniChorusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            MiniChorusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            MiniChorusScale.ScaleX = 0.82;
            MiniChorusScale.ScaleY = 0.82;
        }
    }

    private async Task LoadChorusMarkerAsync(TrackItem track)
    {
        if (track.Source != MusicSource.Netease || track.Id < 0 || _api == null)
            return;

        _chorusCts?.Cancel();
        _chorusCts?.Dispose();
        _chorusCts = new CancellationTokenSource();
        var ct = _chorusCts.Token;
        var identity = TrackKey.From(track);
        try
        {
            var chorus = await _api.GetSongChorusAsync(track.Id, ct);
            if (ct.IsCancellationRequested || _lastUiTrackId != identity || chorus == null)
                return;

            long durationMs = track.DurationMs > 0 ? track.DurationMs : (long)_player.Duration.TotalMilliseconds;
            for (int wait = 0; durationMs <= 0 && wait < 6 && !ct.IsCancellationRequested; wait++)
            {
                await Task.Delay(250, ct);
                if (_lastUiTrackId != identity) return;
                durationMs = track.DurationMs > 0 ? track.DurationMs : (long)_player.Duration.TotalMilliseconds;
            }
            if (durationMs <= 0 || chorus.Value.StartMs <= 1000 || chorus.Value.StartMs >= durationMs - 2000)
                return;

            _currentChorusTrack = identity;
            _currentChorusStartMs = chorus.Value.StartMs;
            _currentChorusRatio = Math.Clamp((double)_currentChorusStartMs / durationMs, 0.02, 0.98);
            string tip = $"副歌 {FormatTime(TimeSpan.FromMilliseconds(_currentChorusStartMs))}（点击跳转）";

            if (MiniChorusMarker != null)
            {
                MiniChorusMarker.ToolTip = tip;
                MiniChorusMarker.Visibility = Visibility.Visible;
            }
            UpdateChorusMarkerPositions();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void UpdateChorusMarkerPositions()
    {
        if (_currentChorusRatio < 0)
            return;
        if (MiniProgressTrack != null && MiniChorusTranslate != null && MiniProgressTrack.ActualWidth > 0)
            MiniChorusTranslate.X = Math.Clamp(MiniProgressTrack.ActualWidth * _currentChorusRatio - 3.5, 0, Math.Max(0, MiniProgressTrack.ActualWidth - 7.0));
    }

    private void ChorusMarker_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentChorusStartMs <= 0 || _player.CurrentTrack is not TrackItem track ||
            _currentChorusTrack != TrackKey.From(track))
            return;
        e.Handled = true;
        var target = TimeSpan.FromMilliseconds(_currentChorusStartMs);
        SeekCurrentTrack(target);
        if (_currentChorusRatio >= 0)
        {
            _currentProgressRatio = _currentChorusRatio;
            UpdateProgressBarVisuals(_currentProgressRatio);
        }
        ShowToast($"已跳转至副歌 {FormatTime(target)}");
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateProgressBarVisuals(_currentProgressRatio);
        UpdateChorusMarkerPositions();
    }

    private static double LyricBlurAt(int distance, bool enabled) =>
        !enabled ? 0 : distance switch { 0 => 0, 1 => 1.6, 2 => 3.2, 3 => 5.0, _ => 6.6 };

    private int FindLyricIndex(TimeSpan pos, int current)
    {
        var time = pos + TimeSpan.FromMilliseconds(120);
        // 正常播放多数时间停留在同一句。跳转时取最后一个不晚于目标的时间戳。
        if (current >= 0 && current < _lyrics.Count && _lyrics[current].Time <= time &&
            (current + 1 == _lyrics.Count || _lyrics[current + 1].Time > time))
            return current;
        int lo = 0, hi = _lyrics.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_lyrics[mid].Time <= time) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    private void UpdateActiveLyric(TimeSpan pos)
    {
        if (_lyrics.Count == 0)
            return;

        int newIndex = LyricTimeline.FindActiveIndex(_lyrics, pos, _activeLyricIndex);

        if (newIndex == _activeLyricIndex && !_initialLyricLayout)
        {
            if (_isLyricsViewOpen)
                UpdateActiveLyricWordProgress(pos);
            return;
        }

        int oldIndex = _activeLyricIndex;
        _activeLyricIndex = newIndex;

        bool useBlur = _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode;
        Span<LyricUpdateRange> ranges = stackalloc LyricUpdateRange[5];
        int rangeCount = _lyricDisplayState.GetUpdateRanges(_lyrics, _lyrics.Count, oldIndex, newIndex, ranges);
        // Initialize newly reached rows once; subsequent seeks update only the two halos.
        // IsPast has no C# or XAML consumers, so it needs no per-intermediate-row writes.
        for (int r = 0; r < rangeCount; r++)
        for (int i = ranges[r].From; i <= ranges[r].To; i++)
        {
            int dist = newIndex < 0 ? 99 : Math.Abs(i - newIndex);
            _lyrics[i].IsActive = (i == newIndex);

            _lyrics[i].BlurRadius = LyricBlurAt(dist, useBlur);

            _lyrics[i].LineOpacity = newIndex < 0 ? 0.56 : (i - newIndex) switch
            {
                0 => 1.0,
                1 => 0.55, -1 => 0.36,
                2 => 0.42, -2 => 0.20,
                3 => 0.32, -3 => 0.12,
                4 => 0.23,
                5 => 0.16,
                _ => i > newIndex ? 0.11 : 0.08
            };
        }
        if (_isLyricsViewOpen && !_browseTimer.IsEnabled && oldIndex >= 0 && Math.Abs(newIndex - oldIndex) <= 3)
            FadePreviousLine(oldIndex);

        if (_isLyricsViewOpen && newIndex >= 0)
        {
            if (_initialLyricLayout) return;
            PrepareActiveLyricWordRuns(newIndex);
            UpdateActiveLyricWordProgress(pos);
            if (!_browseTimer.IsEnabled)
                ScrollLyricToCenter(newIndex);
        }
        else
        {
            ResetActiveLyricWordRuns();
            if (_isLyricsViewOpen && newIndex < 0 && !_browseTimer.IsEnabled)
            {
                ClearLyricWaveTransforms();
                LyricsScrollViewer.ScrollToTop();
            }
        }
    }

    // 逐词共享冻结渐变，保持文字锐利。
    private static readonly Brush[] WordHighlightBrushes = CreateWordHighlightBrushes();
    private int _wordRunLineIndex = -1;
    private TextBlock? _wordRunTextBlock;
    private LyricLine? _wordRunLine;
    private Syllable[]? _wordRuns;
    private byte[]? _wordRunSteps;

    private void UpdateWordByWordButtonVisual()
    {
        bool on = _settings.EnableWordByWordLyrics;
        if (WordByWordLyricsBtnText != null)
            WordByWordLyricsBtnText.Text = on ? "逐词 · 开" : "逐词 · 关";
        if (WordByWordLyricsBtn != null)
        {
            WordByWordLyricsBtn.Background = FreezeBrush(on ? Color.FromArgb(0x3A, 255, 255, 255) : Color.FromArgb(0x1C, 255, 255, 255));
            WordByWordLyricsBtn.BorderBrush = FreezeBrush(on ? Color.FromArgb(0x5A, 255, 255, 255) : Color.FromArgb(0x2C, 255, 255, 255));
        }
    }

    private void WordByWordLyricsBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableWordByWordLyrics = !_settings.EnableWordByWordLyrics;
        if (ChkWordByWordLyrics != null)
        {
            bool prevInit = _initializingSettings;
            _initializingSettings = true;
            ChkWordByWordLyrics.IsChecked = _settings.EnableWordByWordLyrics;
            _initializingSettings = prevInit;
        }
        UpdateWordByWordButtonVisual();
        ScheduleDebouncedSettingsSave();
        if (_settings.EnableWordByWordLyrics && _isLyricsViewOpen)
        {
            StartCoverRhythm();
            if (_activeLyricIndex >= 0)
            {
                PrepareActiveLyricWordRuns(_activeLyricIndex);
                UpdateActiveLyricWordProgress(_player.Position);
            }
        }
        else if (!_settings.EnableWordByWordLyrics)
        {
            ResetActiveLyricWordRuns();
        }
        ShowToast(_settings.EnableWordByWordLyrics ? "已开启逐词高亮歌词" : "已关闭逐词高亮歌词");
    }

    private void ResetActiveLyricWordRuns()
    {
        if (_wordRunTextBlock != null && _wordRunLine != null)
        {
            try
            {
                _wordRunTextBlock.Inlines.Clear();
                _wordRunTextBlock.Text = _wordRunLine.Text;
            }
            catch { }
        }
        _wordRunLineIndex = -1;
        _wordRunTextBlock = null;
        _wordRunLine = null;
        _wordRuns = null;
        _wordRunSteps = null;
    }

    private void PrepareActiveLyricWordRuns(int index)
    {
        if (!_settings.EnableWordByWordLyrics || index < 0 || index >= _lyrics.Count)
        {
            ResetActiveLyricWordRuns();
            return;
        }

        var line = _lyrics[index];
        if (line.Words.Count == 0)
        {
            ResetActiveLyricWordRuns();
            return;
        }

        if (_wordRunLineIndex == index && ReferenceEquals(_wordRunLine, line) && _wordRuns != null)
            return;

        ResetActiveLyricWordRuns();

        if (LyricsItemsControl == null)
            return;
        if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not DependencyObject container)
            return;

        var tb = FindDescendant<TextBlock>(container);
        if (tb == null)
            return;

        var words = line.Words;
        var runs = new Syllable[words.Count];
        var steps = new byte[words.Count];
        tb.Inlines.Clear();
        for (int i = 0; i < words.Count; i++)
            runs[i] = new Syllable(tb, words[i], line.HasTimedWords);

        _wordRunLineIndex = index;
        _wordRunTextBlock = tb;
        _wordRunLine = line;
        _wordRuns = runs;
        _wordRunSteps = steps;
    }

    private void UpdateActiveLyricWordProgress(TimeSpan pos)
    {
        if (!_settings.EnableWordByWordLyrics || !_isLyricsViewOpen)
            return;

        if (_activeLyricIndex >= 0 && _activeLyricIndex < _lyrics.Count &&
            (_wordRunLineIndex != _activeLyricIndex || _wordRuns == null))
        {
            PrepareActiveLyricWordRuns(_activeLyricIndex);
        }

        if (_wordRunLine == null || _wordRuns == null || _wordRunSteps == null)
            return;

        var words = _wordRunLine.Words;
        int count = Math.Min(words.Count, _wordRuns.Length);
        double posMs = pos.TotalMilliseconds;
        for (int i = 0; i < count; i++)
        {
            double startMs = words[i].Start.TotalMilliseconds;
            double durMs = Math.Max(40.0, words[i].Duration.TotalMilliseconds);
            double t = Math.Clamp((posMs - startMs) / durMs, 0, 1);
            if (durMs >= 600) t = EaseUnit(t);
            byte step = (byte)Math.Round(t * (WordHighlightBrushes.Length - 1));
            if (_wordRunSteps[i] != step)
            {
                _wordRunSteps[i] = step;
                _wordRuns[i].Paint(step);
            }
        }
    }


    private static (ScaleTransform? Scale, TranslateTransform? Translate) GetLyricRowTransforms(FrameworkElement container)
    {
        if (FindDescendant<Border>(container) is not Border bd)
            return (null, null);

        if (bd.RenderTransform is TransformGroup tg && !tg.IsFrozen &&
            tg.Children.Count > 1 &&
            tg.Children[0] is ScaleTransform sc && !sc.IsFrozen &&
            tg.Children[1] is TranslateTransform tr && !tr.IsFrozen)
        {
            return (sc, tr);
        }

        // DataTemplate 内联创建的 TransformGroup 在 WPF 中默认可能被冻结，按需替换为可动画的新实例
        double curScale = bd.RenderTransform is TransformGroup oldTg && oldTg.Children.Count > 0 && oldTg.Children[0] is ScaleTransform oldSc
            ? oldSc.ScaleX : RestScale;
        var freshScale = new ScaleTransform(curScale, curScale);
        var freshTranslate = new TranslateTransform(0, 0);
        var freshGroup = new TransformGroup();
        freshGroup.Children.Add(freshScale);
        freshGroup.Children.Add(freshTranslate);
        bd.RenderTransform = freshGroup;
        return (freshScale, freshTranslate);
    }


    private double _lyricWheelTargetOffset;
    private double _lyricWheelCurrentOffset;
    private long _lyricWheelLastTick;

    private void StartSmoothScroll()
    {
        if (_isRenderHooked)
            return;
        _isRenderHooked = true;
        _lyricWheelLastTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void StopSmoothScroll()
    {
        EndLyricBrowse(false);
        StopWheelRendering();
        _pendingLyricOffset = null;
        ClearLyricWaveTransforms();
    }

    private void StopWheelRendering()
    {
        if (!_isRenderHooked) return;
        _isRenderHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_isLyricsViewOpen || LyricsScrollViewer == null)
        {
            StopSmoothScroll();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lyricWheelLastTick) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lyricWheelLastTick = now;

        // 帧率无关的指数阻尼积分器：60Hz / 120Hz / 165Hz 下手感完全一致的丝滑惯性滚轮
        double alpha = 1.0 - Math.Exp(-11.5 * dt);
        _lyricWheelCurrentOffset += (_lyricWheelTargetOffset - _lyricWheelCurrentOffset) * alpha;

        if (Math.Abs(_lyricWheelTargetOffset - _lyricWheelCurrentOffset) < 0.4)
        {
            _lyricWheelCurrentOffset = _lyricWheelTargetOffset;
            LyricsScrollViewer.ScrollToVerticalOffset(_lyricWheelCurrentOffset);
            StopWheelRendering();
            return;
        }

        LyricsScrollViewer.ScrollToVerticalOffset(_lyricWheelCurrentOffset);
    }

    private void LyricsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (LyricsScrollViewer == null) return;
        e.Handled = true;

        _pendingLyricOffset = null;
        _browseTimer.Stop();
        _browseTimer.Start();
        _lyricViewport.Browsing = true;

        if (!_isRenderHooked)
        {
            _lyricWheelCurrentOffset = LyricsScrollViewer.VerticalOffset;
            _lyricWheelTargetOffset = _lyricWheelCurrentOffset;
        }

        _lyricWheelTargetOffset = Math.Clamp(_lyricWheelTargetOffset - e.Delta * 0.9, 0.0, LyricsScrollViewer.ScrollableHeight);
        BreathDots.Visibility = Visibility.Collapsed;
        if (CanAnimateLyrics) StartSmoothScroll();
        else LyricsScrollViewer.ScrollToVerticalOffset(_lyricWheelTargetOffset);
    }

    private void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is LyricLine line)
        {
            EndLyricBrowse(false);
            SeekCurrentTrack(line.Time);
        }
    }

    #endregion

    #region Immersive Lyrics View & Ambient Animations

    private int _openLyricsAnimGen;
    private TaskCompletionSource? _lyricsEntrance;
    private bool _initialLyricLayout;

    private void EndLyricsEntrance()
    {
        _lyricsEntrance?.TrySetResult();
        _lyricsEntrance = null;
    }

    private async Task WaitForLyricsEntranceAsync(CancellationToken ct)
    {
        while (_lyricsEntrance is { } entrance)
            await entrance.Task.WaitAsync(ct);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    private void PositionInitialLyric()
    {
        _initialLyricLayout = true;
        UpdateActiveLyric(_player.Position);
        int generation = _openLyricsAnimGen;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _initialLyricLayout = false;
            if (generation != _openLyricsAnimGen || !_isLyricsViewOpen) return;
            UpdateBreath(_player.Position);
            if (_activeLyricIndex < 0 || !_lyricsBound) return;
            PrepareActiveLyricWordRuns(_activeLyricIndex);
            UpdateActiveLyricWordProgress(_player.Position);
            ScrollLyricToCenter(_activeLyricIndex, immediate: true);
        });
    }

    private void OpenLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (_isLyricsViewOpen) return;
        _isLyricsViewOpen = true;
        SetLiveVisualBrushActive(false);
        int animGen = ++_openLyricsAnimGen;
        _lyricsEntrance = new(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateNavIndicators();

        // 首次布局时定位当前行，避免进场结束时再次滚动。
        if (!_lyricsBound)
            BindLyricsToVisualTree();

        BigCurrentTimeText.Text = CurrentTimeText.Text;
        UpdateBigProgressFillPosition(_currentProgressRatio);
        UpdateBigVolumeFillPosition(_volumeVisualRatio);
        BigCoverContainer.CacheMode = null;

        // 进场暂缓动态背景与频谱，前景保持原生分辨率，避免分配全屏纹理。
        PauseAmbientMotion();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = Visibility.Collapsed;
        ImmersiveLyricsLayer.CacheMode = null;
        ImmersiveLyricsLayer.Opacity = 0;
        ImmersiveLyricsLayer.Visibility = Visibility.Visible;

        PositionInitialLyric();
        int openFps = EffectiveAnimationFps;
        var openFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutCubic };
        Timeline.SetDesiredFrameRate(openFade, openFps);
        var openSlide = new DoubleAnimation(36, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = SharedEaseOutExpo };
        Timeline.SetDesiredFrameRate(openSlide, openFps);
        openSlide.Completed += (_, _) =>
        {
            if (!_isLyricsViewOpen || animGen != _openLyricsAnimGen) return;
            EndLyricsEntrance();
            if (!_isInLowPowerBackground)
                MainShellGrid.Visibility = Visibility.Hidden;

            UpdateChorusMarkerPositions();

            if (LyricsVisualizerHost != null)
                LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

            _ambientPaused = true;
            ResumeAmbientMotion();
            StartCoverRhythm();
        };

        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, openFade);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, openSlide);

        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private bool _isCoverFocusMode;

    private bool ShouldAutoHideImmersiveControlsNow =>
        _settings.AutoHideImmersiveControls &&
        !HasOpenOverlayOrPopup() &&
        (_isCoverFocusMode ? _settings.AutoHideOnCoverFocusPage : _settings.AutoHideOnLyricsPage);

    private bool HasOpenOverlayOrPopup() =>
        QualityPopup?.IsOpen == true ||
        AddToPlaylistPopup?.IsOpen == true ||
        AudioDevicePopup?.IsOpen == true ||
        EqOverlay?.Visibility == Visibility.Visible ||
        SettingsOverlay?.Visibility == Visibility.Visible ||
        QueueOverlay?.Visibility == Visibility.Visible ||
        ArtistBioOverlay?.Visibility == Visibility.Visible ||
        LoginOverlay?.Visibility == Visibility.Visible ||
        WhatsNewOverlay?.Visibility == Visibility.Visible;

    private void SyncImmersiveAutoHideTimer()
    {
        if (!_isLyricsViewOpen) return;
        if (!ShouldAutoHideImmersiveControlsNow)
            SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void BigCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isLyricsViewOpen)
            return;
        SetCoverFocusMode(!_isCoverFocusMode, animate: true);
        SyncImmersiveAutoHideTimer();
    }

    private int _coverFocusAnimGen;
    private long _coverFocusAnimUntilTicks;
    private long _lyricScrollAnimUntilTicks;

    /// <summary>纯享封面模式：过渡期间将全屏 7 层流光背景压成 1 张 0.5x GPU 纹理、右侧歌词免重排单纹理淡入淡出，彻底消除全屏来回切换掉帧。</summary>
    private void SetCoverFocusMode(bool enabled, bool animate)
    {
        _isCoverFocusMode = enabled;
        int animGen = ++_coverFocusAnimGen;
        double targetX = enabled ? ImmersiveContentGrid.ActualWidth * 0.27 : 0.0;
        double targetScale = enabled ? 1.18 : 1.0;
        double targetCtrlY = enabled ? 32.0 : 0.0;

        ImmersiveRightLyricsColumn.IsHitTestVisible = !enabled;
        LyricsAuxButtonsPanel.IsHitTestVisible = !enabled;

        if (!animate)
        {
            _coverFocusAnimUntilTicks = 0;
            ImmersiveBackdropHost.CacheMode = null;
            ImmersiveRightLyricsColumn.CacheMode = null;
            ImmersiveControlsPanel.CacheMode = null;
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = targetX;
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverFocusScale.ScaleX = targetScale;
            BigCoverFocusScale.ScaleY = targetScale;
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverAuraFocusScale.ScaleX = targetScale;
            BigCoverAuraFocusScale.ScaleY = targetScale;
            ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ImmersiveControlsTranslate.Y = targetCtrlY;
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, null);
            ImmersiveRightLyricsColumn.Opacity = enabled ? 0.0 : 1.0;
            ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLyricsTranslate.X = enabled ? 28.0 : 0.0;
            LyricsAuxButtonsPanel.BeginAnimation(OpacityProperty, null);
            LyricsAuxButtonsPanel.Opacity = enabled ? 0.0 : 1.0;
            return;
        }

        int fps = EffectiveAnimationFps;
        int durMs = enabled ? 420 : 400;
        var dur = TimeSpan.FromMilliseconds(durMs);

        // 过渡期间暂缓背景漂移 + 律动，并仅在此 400ms 内把背景临时压为 1 张 0.5x GPU 纹理（动画结束立即摘掉避免动态重绘抖动）
        _coverFocusAnimUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * ((durMs + 40) / 1000.0));
        PauseAmbientMotion();
        ImmersiveBackdropHost.CacheMode = new BitmapCache { RenderAtScale = 0.5 };
        ImmersiveControlsPanel.CacheMode = new BitmapCache { EnableClearType = true };
        ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
        ImmersiveRightLyricsColumn.CacheMode = new BitmapCache();

        DoubleAnimation MakeAnim(double to, TimeSpan d, IEasingFunction ease, TimeSpan? begin = null)
        {
            var a = new DoubleAnimation(to, d) { EasingFunction = ease };
            if (begin.HasValue) a.BeginTime = begin.Value;
            Timeline.SetDesiredFrameRate(a, fps);
            return a;
        }

        var moveX = MakeAnim(targetX, dur, SharedEaseOutExpo);
        moveX.Completed += (_, _) =>
        {
            if (animGen == _coverFocusAnimGen)
            {
                ImmersiveBackdropHost.CacheMode = null;
                ImmersiveControlsPanel.CacheMode = null;
                ImmersiveRightLyricsColumn.CacheMode = null;
                ResumeAmbientMotion();
            }
        };
        ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, moveX);
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, MakeAnim(targetCtrlY, dur, SharedEaseOutExpo));

        if (enabled)
        {
            var hideDur = TimeSpan.FromMilliseconds(150);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, MakeAnim(0.0, hideDur, SharedEaseOutCubic));
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, MakeAnim(24.0, hideDur, SharedEaseOutCubic));
            LyricsAuxButtonsPanel.BeginAnimation(OpacityProperty, MakeAnim(0.0, TimeSpan.FromMilliseconds(120), SharedEaseOutCubic));
        }
        else
        {
            var showDur = TimeSpan.FromMilliseconds(260);
            var delay = TimeSpan.FromMilliseconds(80);
            var showFade = new DoubleAnimation(0.0, 1.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showFade, fps);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, showFade);
            var showSlide = new DoubleAnimation(24.0, 0.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showSlide, fps);
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, showSlide);
            LyricsAuxButtonsPanel.BeginAnimation(OpacityProperty, MakeAnim(1.0, TimeSpan.FromMilliseconds(200), SharedEaseOutCubic, delay));
        }
    }

    private void CloseLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        if (_isLyricsFullscreen)
            SetLyricsFullscreen(false);
        _isLyricsViewOpen = false;
        SuspendImmersiveMotion();
        BreathDots.Visibility = Visibility.Collapsed;
        ResetActiveLyricWordRuns();
        SetLiveVisualBrushActive(true);
        QueueGlassLayout();
        _initialLyricLayout = false;
        EndLyricsEntrance();
        if (!_isInLowPowerBackground)
            MainShellGrid.Visibility = Visibility.Visible;
        if (_isCoverFocusMode)
            SetCoverFocusMode(false, animate: false);
        UpdateNavIndicators();
        StopSmoothScroll();
        StopCoverRhythm();
        _idleHideTimer.Stop();
        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);

        // 收起时掉帧的主因：整层透明度动画会让每一帧都对「多行模糊歌词 + 环境光」重新合成。
        // 只在这 200ms 里挂一张位图缓存（退场期间内容是静止的），合成从"逐行重算模糊"降成一次位图混合，
        // 动画结束立刻摘掉，不会长期占那张全窗纹理。
        if (Resources["AmbientGlowStoryboard"] is Storyboard stopSb)
            stopSb.Stop(this);
        ImmersiveLyricsLayer.CacheMode = new BitmapCache();

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isLyricsViewOpen)
            {
                ImmersiveLyricsLayer.CacheMode = null;
                BigCoverContainer.CacheMode = null;
                BigCoverPrevImage.Source = null;
                ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
                // 歌词页收起后卸载隐藏的歌词行可视化容器（保留纯文本 _lyrics，再打开 <2ms 瞬时重建）
                UnbindMainLyrics();
            }
        };
        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, fadeOut);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 48, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic });
    }

    private void AnimateAmbientPalette(AmbientPalette p)
    {
        _lastCoverPalette = p;
        var activePalette = ResolveEffectivePalette(p);
        ApplyPaletteToVisuals(activePalette);
    }

    private AmbientPalette ResolveEffectivePalette(AmbientPalette coverPalette)
    {
        return _settings.ThemePreset switch
        {
            "Porcelain" or "PureWhite" => new AmbientPalette
            {
                Primary = Color.FromRgb(51, 94, 234),
                Secondary = Color.FromRgb(79, 117, 255),
                Accent = Color.FromRgb(51, 94, 234),
                DeepBase = Color.FromRgb(20, 22, 28)
            },
            "RosePaper" => new AmbientPalette
            {
                Primary = Color.FromRgb(250, 45, 72),
                Secondary = Color.FromRgb(230, 50, 78),
                Accent = Color.FromRgb(250, 45, 72),
                DeepBase = Color.FromRgb(26, 16, 20)
            },
            "WarmSand" => new AmbientPalette
            {
                Primary = Color.FromRgb(184, 107, 53),
                Secondary = Color.FromRgb(166, 94, 46),
                Accent = Color.FromRgb(184, 107, 53),
                DeepBase = Color.FromRgb(24, 20, 16)
            },
            "Carbon" or "Obsidian" or "Ocean" or "Velvet" => new AmbientPalette
            {
                Primary = Color.FromRgb(79, 117, 255),
                Secondary = Color.FromRgb(52, 82, 196),
                Accent = Color.FromRgb(79, 117, 255),
                DeepBase = Color.FromRgb(28, 28, 30)
            },
            "PureBlack" or "MidnightTeal" or "Emerald" => new AmbientPalette
            {
                Primary = Color.FromRgb(250, 45, 72),
                Secondary = Color.FromRgb(180, 32, 54),
                Accent = Color.FromRgb(250, 45, 72),
                DeepBase = Color.FromRgb(0, 0, 0)
            },
            _ => coverPalette
        };
    }

    private void ApplyPaletteToVisuals(AmbientPalette p)
    {
        var dur = TimeSpan.FromMilliseconds(460);
        // 沉浸歌词页背景始终跟随歌曲封面真实主色（与主界面配色解耦）
        var cover = _lastCoverPalette;
        AmbientBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(cover.DeepBase, dur));
        Blob1Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(205, cover.Primary.R, cover.Primary.G, cover.Primary.B), dur));
        Blob2Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(185, cover.Secondary.R, cover.Secondary.G, cover.Secondary.B), dur));
        Blob3Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(170, cover.Accent.R, cover.Accent.G, cover.Accent.B), dur));
        Blob4Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(155, cover.Accent.R, cover.Primary.G, cover.Secondary.B), dur));
        BigCoverAuraColor1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(215, cover.Primary.R, cover.Primary.G, cover.Primary.B), dur));
        BigCoverAuraColor2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(115, cover.Accent.R, cover.Accent.G, cover.Accent.B), dur));

        bool isMatte = NormalizedGlassIntensity == "Off";

        switch (_settings.ThemePreset)
        {
            case "Porcelain":
                // 极简纯白：无玻璃模式采用纯正中性纯白画布，玻璃模式保留淡冰蓝柔和层次
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(255, 255, 255) : Color.FromRgb(225, 236, 254), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(255, 255, 255) : Color.FromRgb(248, 250, 255), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(252, 252, 254) : Color.FromRgb(229, 230, 246), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 255, 255, 255));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(248, 255, 255, 255));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(232, 255, 255, 255));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 0, 0, 0));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(0, 94, 205), isPureNeutral: true);
                break;

            case "RosePaper":
                // 雅致红白：无玻璃模式去除大面积粉蓝底色，采用纯白画布 + 浅灰侧栏 + 苹果红点缀
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(255, 255, 255) : Color.FromRgb(255, 224, 232), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(255, 255, 255) : Color.FromRgb(252, 248, 251), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(253, 253, 254) : Color.FromRgb(225, 232, 250), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 255, 255, 255));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(248, 255, 255, 255));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(232, 255, 255, 255));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 0, 0, 0));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(250, 45, 72), isPureNeutral: true);
                break;

            case "WarmSand":
                // 暖纸素白：无玻璃模式采用温润素白画布，干净克制
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(250, 248, 245) : Color.FromRgb(252, 240, 226), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(250, 248, 245) : Color.FromRgb(249, 246, 241), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(247, 244, 239) : Color.FromRgb(237, 231, 222), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(228, 250, 249, 246));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(248, 250, 249, 246));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(234, 252, 251, 248));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(24, 28, 24, 20));
                ApplyShellTextContrast(isLight: true, accent: Color.FromRgb(184, 107, 53), isPureNeutral: false);
                break;

            case "Carbon":
                // 石墨深灰：无玻璃模式采用纯正深空炭灰（#1C1C1E），呈现经典桌面深色层级质感
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(28, 28, 30) : Color.FromRgb(38, 38, 42), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(28, 28, 30) : Color.FromRgb(23, 23, 26), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(25, 25, 27) : Color.FromRgb(14, 14, 16), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(216, 34, 34, 37));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(244, 30, 30, 33));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(222, 36, 36, 39));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(32, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(82, 161, 255), isPureNeutral: true);
                break;

            case "PureBlack":
                // 纯粹极黑：OLED 纯黑底板 + 微亮黑曜石水晶玻璃 + 绯红强调
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(0, 0, 0), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(218, 16, 16, 18));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(246, 14, 14, 16));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(224, 18, 18, 20));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(36, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(250, 45, 72), isPureNeutral: true);
                break;

            default:
                var shellTop = isMatte
                    ? Color.FromRgb(28, 28, 30)
                    : (_settings.CoverAmbientOnHome
                        ? Color.FromRgb(
                            (byte)Math.Clamp(p.Primary.R * 0.36 + 10, 12, 72),
                            (byte)Math.Clamp(p.Primary.G * 0.36 + 10, 12, 72),
                            (byte)Math.Clamp(p.Primary.B * 0.36 + 12, 12, 78))
                        : Color.FromRgb(32, 28, 40));
                var shellMid = isMatte
                    ? Color.FromRgb(28, 28, 30)
                    : (_settings.CoverAmbientOnHome
                        ? Color.FromRgb(
                            (byte)Math.Clamp(p.Secondary.R * 0.22 + 8, 10, 44),
                            (byte)Math.Clamp(p.Secondary.G * 0.22 + 8, 10, 44),
                            (byte)Math.Clamp(p.Secondary.B * 0.22 + 10, 10, 48))
                        : Color.FromRgb(20, 19, 26));
                ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellTop, dur));
                ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellMid, dur));
                ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(isMatte ? Color.FromRgb(25, 25, 27) : Color.FromRgb(13, 13, 17), dur));
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(182, 22, 22, 26));
                QueueGlassTint.Background = FreezeBrush(Color.FromArgb(236, 20, 20, 24));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(178, 24, 24, 28));
                TopPlayerBarBorder.BorderBrush = FreezeBrush(Color.FromArgb(52, 255, 255, 255));
                ApplyShellTextContrast(isLight: false, accent: Color.FromRgb(250, 45, 72), isPureNeutral: false);
                break;
        }
        ApplyGlassMaterialStyling();
        _ = RefreshLiquidGlassSnapshotsAsync();
    }

    private void ApplyShellTextContrast(bool isLight, Color accent, bool isPureNeutral = true)
    {
        var res = Application.Current.Resources;
        res["ThemeAccentBrush"] = FreezeBrush(accent);
        res["ThemeAccentEdgeBrush"] = FreezeBrush(Color.FromArgb(isLight ? (byte)48 : (byte)72, accent.R, accent.G, accent.B));
        res["ThemeAccentSoftBrush"] = FreezeBrush(Color.FromArgb(isLight ? (byte)20 : (byte)36, accent.R, accent.G, accent.B));

        if (isLight)
        {
            res["ThemeSettingsBgBrush"] = FreezeBrush(isPureNeutral ? Color.FromArgb(252, 255, 255, 255) : Color.FromArgb(252, 250, 249, 246));
            res["ThemeSettingsCardBrush"] = FreezeBrush(isPureNeutral ? Color.FromRgb(245, 245, 247) : Color.FromRgb(242, 240, 235));
            res["ThemeTextPrimary"] = FreezeBrush(isPureNeutral ? Color.FromRgb(26, 26, 32) : Color.FromRgb(28, 27, 25));
            res["ThemeTextSecondary"] = FreezeBrush(isPureNeutral ? Color.FromRgb(83, 84, 97) : Color.FromRgb(104, 101, 96));
            res["ThemeIconFill"] = FreezeBrush(isPureNeutral ? Color.FromRgb(24, 24, 27) : Color.FromRgb(38, 36, 33));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromArgb(13, 0, 0, 0));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromArgb(18, 0, 0, 0));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromArgb(14, 0, 0, 0));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(28, 0, 0, 0));
            res["ThemeTrackFillBrush"] = FreezeBrush(accent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(14, 0, 0, 0));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(118, 0, 0, 0));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(178, 0, 0, 0));
            ShellDitherLayer.Opacity = 0.0;
        }
        else
        {
            bool isOled = _settings.ThemePreset == "PureBlack";
            res["ThemeSettingsBgBrush"] = FreezeBrush(isOled ? Color.FromArgb(252, 14, 14, 16) : Color.FromArgb(250, 28, 28, 30));
            res["ThemeSettingsCardBrush"] = FreezeBrush(isOled ? Color.FromRgb(22, 22, 25) : Color.FromRgb(38, 38, 41));
            res["ThemeTextPrimary"] = FreezeBrush(Color.FromRgb(255, 255, 255));
            res["ThemeTextSecondary"] = FreezeBrush(Color.FromRgb(191, 192, 204));
            res["ThemeIconFill"] = FreezeBrush(Color.FromRgb(235, 235, 240));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromArgb(18, 255, 255, 255));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromArgb(22, 255, 255, 255));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromArgb(20, 255, 255, 255));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(38, 255, 255, 255));
            res["ThemeTrackFillBrush"] = FreezeBrush(accent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(18, 255, 255, 255));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(128, 255, 255, 255));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(196, 255, 255, 255));
            ShellDitherLayer.Opacity = 0.016;
        }

        var primary = (Brush)res["ThemeTextPrimary"];
        var secondary = (Brush)res["ThemeTextSecondary"];
        res["TextPrimaryBrush"] = primary;
        res["TextSecondaryBrush"] = secondary;
        Foreground = primary;
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFpsPresetVisuals();
    }

    #endregion

    #region Transport, Sliders & Window Controls

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        ++_transportRevision;
        if (_pendingResumeTrack != null)
        {
            var resumeTrack = _pendingResumeTrack;
            double resumeSec = _pendingResumeSeconds;
            _pendingResumeTrack = null;
            _pendingResumeSeconds = 0;
            _ = PlayTrackAsync(resumeTrack, resumeSec);
            return;
        }
        _player.TogglePlayPause();
    }

    private async void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _player.GetNextTrack(manual: true);
        if (next != null) await PlayTrackAsync(next);
    }

    private async void PrevBtn_Click(object sender, RoutedEventArgs e)
    {
        var prev = _player.GetPreviousTrack();
        if (prev != null) await PlayTrackAsync(prev);
    }

    private void UpdatePlayModeVisual()
    {
        var (iconKey, tip) = _player.Mode switch
        {
            PlayMode.SingleLoop => ("IconRepeatOneGeometry", "单曲循环"),
            PlayMode.Shuffle => ("IconShuffleGeometry", "随机播放"),
            PlayMode.Heartbeat => ("IconHeartbeatGeometry", "心动模式"),
            _ => ("IconRepeatGeometry", "顺序播放")
        };
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            BigPlayModeIcon.Data = geom;
            if (_player.Mode == PlayMode.Heartbeat)
            {
                PlayModeIcon.Fill = BrushNeteaseRed;
                BigPlayModeIcon.Fill = BrushNeteaseRed;
            }
            else
            {
                PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
                BigPlayModeIcon.Fill = Brushes.White;
            }
        }
        PlayModeBtn.ToolTip = tip;
        BigPlayModeBtn.ToolTip = tip;
    }

    private void PlayModeBtn_Click(object sender, RoutedEventArgs e)
    {
        CommitSettledMode();
        var mode = _player.NextPlayMode(CanUseHeartbeatMode(_player.CurrentTrack));
        if (mode == PlayMode.Heartbeat)
        {
            _ = ActivateHeartbeatModeAsync();
            return;
        }

        SelectRegularMode(mode);
        string tip = mode switch
        {
            PlayMode.SingleLoop => "单曲循环",
            PlayMode.Shuffle => "随机播放",
            _ => "顺序播放"
        };
        ShowToast($"已切换：{tip}");
    }

    /// <summary>
    /// 按当前歌曲选择 QQ 雷达或网易云官方心动推荐，
    /// 拉取官方智能推荐队列并无缝拼接在当前歌曲之后（不中断正在播放的音乐）。
    /// </summary>
    private async Task ActivateHeartbeatModeAsync()
    {
        var current = _player.CurrentTrack;
        if (current == null || !CanUseHeartbeatMode(current) || _isHeartbeatQueueActive) return;

        CommitSettledMode();
        _modeSaveTimer.Stop();
        ResetHeartbeat();
        // Leaving shuffle can restore the original list. Capture the queue after the switch.
        _player.Mode = PlayMode.Heartbeat;
        UpdatePlayModeVisual();
        _heartbeatQueue = _player.Queue;
        int generation = _heartbeatGeneration;
        bool StillCurrent() => generation == _heartbeatGeneration && _player.Mode == PlayMode.Heartbeat &&
            ReferenceEquals(_heartbeatQueue, _player.Queue) && ReferenceEquals(current, _player.CurrentTrack);

        try
        {
            bool qq = current.Source == MusicSource.QQ;
            long likedId = _player.LikedPlaylistId;
            long seedId = current.Id > 0 ? current.Id : _likedSongIds.FirstOrDefault();
            List<TrackItem> recommendations;
            if (qq)
            {
                var batch = await GetQqHeartbeatPageAsync(1, current);
                if (!StillCurrent()) return;
                recommendations = UniqueQqRecommendations(batch, [current]);
            }
            else
            {
                if (!_api.CurrentUser.IsLoggedIn || likedId <= 0 || seedId <= 0)
                {
                    ShowToast("请先登录网易云音乐并播放喜欢的歌曲");
                    return;
                }
                ShowToast("正在同步网易云心动模式…");
                var batch = await _api.GetHeartbeatListAsync(seedId, likedId);
                if (!StillCurrent()) return;
                recommendations = batch.Where(t => t.Source == MusicSource.Netease && t.CloudSongId <= 0 &&
                    t.CloudOwnerId <= 0 && t.Id > 0 && t.Id != current.Id).DistinctBy(t => t.Id).ToList();
                SyncLikedFlags(recommendations);
            }

            int count = recommendations.Count;
            if (count == 0)
            {
                ShowToast(qq ? "暂未获取到 QQ 音乐相似推荐" : "暂未获取到更多心动推荐");
                return;
            }

            recommendations.Insert(0, current);
            _installingHeartbeat = true;
            try
            {
                _isMixedQueue = false;
                _prefetchedUrl = null;
                _player.SetQueueAndSelect(recommendations, current);
                _heartbeatQueue = _player.Queue;
                _qqHeartbeatPage = qq ? 1 : 0;
                _heartbeatPlaylistId = qq ? 0 : likedId;
                _heartbeatLastSeedSongId = qq ? 0 : seedId;
                _isHeartbeatQueueActive = true;
            }
            finally { _installingHeartbeat = false; }

            _queueSourceName = qq ? "心动模式 · QQ 音乐相似推荐" : "心动模式 · 网易云智能推荐";
            current.IsPlaying = true;
            SyncPlayingFlags(_allTracksInView);
            if (_isQueueOpen) RefreshQueueList();
            SaveLastQueueIfChanged(current, force: true);
            ShowToast(qq ? $"心动模式 · 已同步 {count} 首 QQ 音乐相似推荐" : $"心动模式 · 已同步 {count} 首心动推荐");
        }
        catch (Exception ex)
        {
            if (StillCurrent()) ShowToast("同步心动推荐失败，请稍后重试");
            DiagnosticLogger.Warn("Heartbeat", ex.Message);
        }
        finally
        {
            if (generation == _heartbeatGeneration && !_isHeartbeatQueueActive)
                RestoreGlobalMode();
        }
    }

    /// <summary>
    /// 心动模式自动续杯：切歌时若剩余待播 < 15 首且未在请求中，后台以当前曲目（或随机红心曲）为种子、
    /// 上次种子为 sid 再次拉取官方心动列表，按 SongId 去重后无缝追加到队尾，突破单次上限。
    /// </summary>
    private async Task FetchMoreHeartbeatTracksIfNeededAsync(TrackItem? currentTrack)
    {
        if (!_isHeartbeatQueueActive || _player.Mode != PlayMode.Heartbeat || _isFetchingHeartbeatBatch)
            return;
        if (!ReferenceEquals(_heartbeatQueue, _player.Queue) || currentTrack == null ||
            currentTrack.Source == MusicSource.Local || currentTrack.CloudSongId > 0) return;
        bool qq = _qqHeartbeatPage > 0;
        if (qq != (currentTrack.Source == MusicSource.QQ)) return;
        if (!qq && (_heartbeatPlaylistId <= 0 || !_api.CurrentUser.IsLoggedIn))
            return;
        if (_player.RemainingCount >= 15)
            return;

        int generation = _heartbeatGeneration;
        bool Valid() => generation == _heartbeatGeneration && _isHeartbeatQueueActive &&
            _player.Mode == PlayMode.Heartbeat && ReferenceEquals(_heartbeatQueue, _player.Queue);
        _isFetchingHeartbeatBatch = true;
        try
        {
            if (qq)
            {
                int page = _qqHeartbeatPage + 1;
                var radar = await GetQqHeartbeatPageAsync(page, currentTrack);
                if (!Valid()) return;
                _qqHeartbeatPage = page;
                var additions = UniqueQqRecommendations(radar, _player.Queue);
                if (additions.Count == 0) return;
                _player.AppendToQueue(additions);
                if (_isQueueOpen) RefreshQueueList();
                if (_player.CurrentTrack is TrackItem playing) SaveLastQueueIfChanged(playing, force: true);
                return;
            }
            long seedSongId = (currentTrack != null && currentTrack.Source == MusicSource.Netease && currentTrack.Id > 0)
                ? currentTrack.Id
                : 0;
            if (seedSongId <= 0 && _likedSongIds.Count > 0)
                seedSongId = _likedSongIds.ElementAt(Random.Shared.Next(_likedSongIds.Count));
            if (seedSongId <= 0)
                return;

            long sid = _heartbeatLastSeedSongId > 0 ? _heartbeatLastSeedSongId : seedSongId;
            var batch = await _api.GetHeartbeatListAsync(seedSongId, _heartbeatPlaylistId, startSongId: sid);
            if (!Valid() || batch.Count == 0)
                return;

            var existingIds = _player.Queue.Select(TrackKey.From).ToHashSet();
            var fresh = new List<TrackItem>(batch.Count);
            foreach (var t in batch)
            {
                if (t.Source == MusicSource.Netease && t.CloudSongId <= 0 && t.CloudOwnerId <= 0 && t.Id > 0 && existingIds.Add(TrackKey.From(t)))
                {
                    t.IsLiked = _likedSongIds.Contains(t.Id);
                    fresh.Add(t);
                }
            }

            if (fresh.Count > 0)
            {
                _heartbeatLastSeedSongId = seedSongId;
                _player.AppendToQueue(fresh);
                if (_isQueueOpen)
                    RefreshQueueList();
                if (_player.CurrentTrack is TrackItem cur)
                    SaveLastQueueIfChanged(cur, force: true);
                DiagnosticLogger.Info("Heartbeat", $"Auto-refilled {fresh.Count} tracks (queue={_player.Queue.Count}, remaining={_player.RemainingCount})");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Heartbeat", $"Auto-refill failed: {ex.Message}");
        }
        finally
        {
            if (generation == _heartbeatGeneration) _isFetchingHeartbeatBatch = false;
        }
    }

    private Task<List<TrackItem>> GetQqHeartbeatPageAsync(int page, TrackItem? current)
    {
        long id = current == null ? 0 : QqSongId(current);
        return _qq.GetRadarSongsAsync(page, id > 0 ? [id] : [], _qq.HasCookie ? _qqHeartSeeds.ToArray() : []);
    }

    private List<TrackItem> UniqueQqRecommendations(IEnumerable<TrackItem> batch, IEnumerable<TrackItem> queued)
    {
        var seen = queued.Select(t => t.ExternalId).ToHashSet(StringComparer.Ordinal);
        var unique = batch.Where(t => t.Source == MusicSource.QQ && t.CloudSongId <= 0 && !string.IsNullOrWhiteSpace(t.ExternalId)
            && seen.Add(t.ExternalId)).ToList();
        SyncLikedFlags(unique);
        return unique;
    }

    private MusicSource _qualityPopupSource = MusicSource.Netease;

    private AudioQuality GetPreferredQuality(MusicSource source)
    {
        var q = source == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;
        if (source == MusicSource.QQ && q == AudioQuality.Higher)
            return AudioQuality.ExHigh;
        return Enum.IsDefined(q) ? q : AudioQuality.ExHigh;
    }

    private void UpdateQualityBadgeTexts()
    {
        var curTrack = _player.CurrentTrack;
        BigQualityBadge.IsEnabled = !FixedQuality(curTrack);
        if (FixedQuality(curTrack))
        {
            if (ReferenceEquals(QualityPopup.PlacementTarget, BigQualityBadge)) QualityPopup.IsOpen = false;
            BigQualityBadge.Content = curTrack!.Source == MusicSource.Local ? "本地音乐" : (curTrack.CloudOwnerId > 0 ? "云盘原文件" : "云盘");
            BigQualityBadge.ToolTip = null;
            RefreshQualitySettings();
            return;
        }
        var badgeSource = curTrack?.Source ?? _activeSource;
        var targetQuality = GetPreferredQuality(badgeSource);
        var displayQuality = (curTrack != null && _actualQualityTrackId == curTrack.Id && _actualQualitySource == curTrack.Source && _actualTrackQuality is { } actual)
            ? actual
            : targetQuality;

        bool known = curTrack != null && _actualQualityTrackId == curTrack.Id && _actualQualitySource == curTrack.Source && _actualTrackQuality.HasValue;
        bool waitingStartupTrack = curTrack != null && !known && !_player.IsPlaying;
        BigQualityBadge.Content = FormatBigQualityBadgeContent(curTrack, badgeSource, displayQuality, known);
        var engineStatus = _player.GetAudioEngineStatus();
        string baseTip = curTrack?.CloudOwnerId > 0 ? "播放上传的原始音频文件" : waitingStartupTrack
            ? $"已记住目标音质：{targetQuality.ToBadgeText(badgeSource)}，播放后自动生效（点击切换）"
            : displayQuality < targetQuality
                ? $"目标音质：{targetQuality.ToBadgeText(badgeSource)} · 当前曲目实际播放：{displayQuality.ToBadgeText(badgeSource)}（点击切换）"
                : $"目标音质：{targetQuality.ToBadgeText(badgeSource)} · 实际：{(known ? displayQuality.ToBadgeText(badgeSource) : "待音源确认")}（点击切换）";
        BigQualityBadge.ToolTip = $"{baseTip}\n音频管线：{engineStatus.FormatSummary()}";
        RefreshQualitySettings();
    }

    private string FormatBigQualityBadgeContent(TrackItem? curTrack, MusicSource badgeSource, AudioQuality displayQuality, bool known)
    {
        string baseText = curTrack?.CloudOwnerId > 0 ? "云盘原文件" : (curTrack != null && !known && _player.IsPlaying)
            ? "音质待确认"
            : displayQuality.ToBadgeText(badgeSource);
        var st = _player.GetAudioEngineStatus();
        var tags = new List<string>(2);
        if (st.IsExclusiveActive)
            tags.Add("独占");
        if (st.TrackSampleRate > 0)
            tags.Add($"{st.TrackSampleRate / 1000.0:0.#}kHz");
        else if (st.IsExclusiveActive && st.OutputSampleRate > 0)
            tags.Add($"{st.OutputSampleRate / 1000.0:0.#}kHz");
        return tags.Count > 0 ? $"{baseText} · {string.Join(" ", tags)}" : baseText;
    }

    private void UpdateBigQualityBadgeLiveText()
    {
        if (BigQualityBadge == null) return;
        var curTrack = _player.CurrentTrack;
        if (FixedQuality(curTrack))
        {
            var st = _player.GetAudioEngineStatus();
            string srcLabel = curTrack!.Source == MusicSource.Local ? "本地音乐" : "云盘";
            var tags = new List<string>(2);
            if (st.IsExclusiveActive) tags.Add("独占");
            if (st.TrackSampleRate > 0) tags.Add($"{st.TrackSampleRate / 1000.0:0.#}kHz");
            BigQualityBadge.Content = tags.Count > 0 ? $"{srcLabel} · {string.Join(" ", tags)}" : srcLabel;
            BigQualityBadge.ToolTip = $"音频管线：{st.FormatSummary()}";
            return;
        }
        var badgeSource = curTrack?.Source ?? _activeSource;
        var targetQuality = GetPreferredQuality(badgeSource);
        bool known = curTrack != null && _actualQualityTrackId == curTrack.Id && _actualQualitySource == curTrack.Source && _actualTrackQuality.HasValue;
        bool waitingStartupTrack = curTrack != null && !known && !_player.IsPlaying;
        var displayQuality = known ? _actualTrackQuality!.Value : targetQuality;
        BigQualityBadge.Content = FormatBigQualityBadgeContent(curTrack, badgeSource, displayQuality, known);
        var engineStatus = _player.GetAudioEngineStatus();
        string baseTip = waitingStartupTrack
            ? $"已记住目标音质：{targetQuality.ToBadgeText(badgeSource)}，播放后自动生效（点击切换）"
            : displayQuality < targetQuality
                ? $"目标音质：{targetQuality.ToBadgeText(badgeSource)} · 当前曲目实际播放：{displayQuality.ToBadgeText(badgeSource)}（点击切换）"
                : $"目标音质：{targetQuality.ToBadgeText(badgeSource)} · 实际：{(known ? displayQuality.ToBadgeText(badgeSource) : "待音源确认")}（点击切换）";
        BigQualityBadge.ToolTip = $"{baseTip}\n音频管线：{engineStatus.FormatSummary()}";
    }

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FixedQuality(_player.CurrentTrack)) return;
        SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        if (sender is UIElement target)
        {
            QualityPopup.PlacementTarget = target;
            bool fromLyrics = ReferenceEquals(target, BigQualityBadge);
            QualityPopup.Placement = fromLyrics
                ? System.Windows.Controls.Primitives.PlacementMode.Top
                : System.Windows.Controls.Primitives.PlacementMode.Bottom;
            _qualityPopupSource = fromLyrics && _player.CurrentTrack != null
                ? _player.CurrentTrack.Source
                : _activeSource;
        }
        else
        {
            _qualityPopupSource = _activeSource;
        }
        UpdateQualityPopupForSource(_qualityPopupSource);
        QualityPopup.IsOpen = !QualityPopup.IsOpen;
        if (!QualityPopup.IsOpen)
            SyncImmersiveAutoHideTimer();
    }

    private static string GetRequiredMembershipName(MusicSource source, AudioQuality q)
    {
        if (source == MusicSource.QQ)
        {
            return q is AudioQuality.Master or AudioQuality.Spatial or AudioQuality.HiRes
                ? "QQ 音乐超级会员"
                : "QQ 音乐绿钻 VIP";
        }

        return q is AudioQuality.Master or AudioQuality.Sky
            ? "网易云 SVIP"
            : "网易云黑胶 VIP";
    }

    /// <summary>
    /// 音质切换立刻作用在当前歌曲上：重新取一次播放地址，就地换源并保留播放进度与暂停状态。
    /// </summary>
    private bool HasMembershipForQuality(MusicSource source, AudioQuality q)
    {
        if (source == MusicSource.QQ)
        {
            if (q <= AudioQuality.Standard) return true;
            if (!_qq.HasCookie || !_qq.IsVip) return false;
            bool isSvip = _qq.VipLabel.Contains("超级", StringComparison.OrdinalIgnoreCase) ||
                          _qq.VipLabel.Contains("黑钻", StringComparison.OrdinalIgnoreCase);
            if (q is AudioQuality.Master or AudioQuality.Spatial or AudioQuality.HiRes)
                return isSvip;
            return true; // 绿钻支持 SQ 无损 / HQ 高品质
        }
        else
        {
            if (q <= AudioQuality.Higher) return true;
            var u = _api.CurrentUser;
            if (u is not { IsLoggedIn: true }) return false;
            if (q is AudioQuality.Master or AudioQuality.Sky)
                return u.IsSvip || (!u.VipInfoLoaded && u.VipType > 0);
            return u.VipType > 0 || u.IsSvip;
        }
    }

    private void UpdateQualityPopupForSource(MusicSource source)
    {
        bool isQQ = source == MusicSource.QQ;
        var activeQ = GetPreferredQuality(source);

        var accent = isQQ ? BrushQQGreen : BrushNeteaseRed;
        var accentBg = isQQ ? BrushQQGreenBg : BrushNeteaseRedBg;
        var gold = BrushVipGold;
        var goldBg = BrushVipGoldBg;

        if (isQQ)
        {
            QualityPopupHeaderText.Text = (_qq.HasCookie && _qq.IsVip)
                ? $"QQ 音乐官方音质 · {_qq.VipLabel}"
                : "QQ 音乐官方音质 · 未开通会员";
        }
        else
        {
            QualityPopupHeaderText.Text = (_api.CurrentUser is { IsLoggedIn: true, VipType: > 0 })
                ? $"网易云音乐官方音质 · {_api.CurrentUser.VipDisplayLabel}"
                : "网易云音乐官方音质 · 未开通 VIP";
        }

        if (isQQ)
        {
            QualOptSky.Visibility = Visibility.Collapsed;
            QualOptDolby.Visibility = Visibility.Collapsed;

            QualTitleMaster.Text = "臻品母带 2.0";
            QualSubMaster.Text = "神经网络重构 · 192kHz/24bit";
            QualBadgeTextMaster.Text = "超级会员";
            QualBadgeMaster.Background = goldBg;
            QualBadgeTextMaster.Foreground = gold;

            QualTitleSpatial.Text = "臻品全景声";
            QualSubSpatial.Text = "全景空间环绕音效";
            QualBadgeTextSpatial.Text = "超级会员";
            QualBadgeSpatial.Background = goldBg;
            QualBadgeTextSpatial.Foreground = gold;

            QualTitleHiRes.Text = "Hi-Res 品质";
            QualSubHiRes.Text = "高解析度无损 · 96kHz/24bit";
            QualBadgeTextHiRes.Text = "超级会员";
            QualBadgeHiRes.Background = goldBg;
            QualBadgeTextHiRes.Foreground = gold;

            QualTitleLossless.Text = "SQ 无损品质";
            QualSubLossless.Text = "CD 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "绿钻";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "HQ 高品质";
            QualSubExHigh.Text = "320kbps MP3 / 192k OGG";
            QualBadgeTextExHigh.Text = "绿钻";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Collapsed;

            QualTitleStandard.Text = "标准品质";
            QualSubStandard.Text = "128kbps 流畅省流";
        }
        else
        {
            QualTitleMaster.Text = "超清母带";
            QualSubMaster.Text = "至高 192kHz/24bit 母带级还原";
            QualBadgeTextMaster.Text = "SVIP";
            QualBadgeMaster.Background = goldBg;
            QualBadgeTextMaster.Foreground = gold;

            QualOptSky.Visibility = Visibility.Visible;
            QualTitleSky.Text = "沉浸环绕声";
            QualSubSky.Text = "空间沉浸式环绕音效";
            QualBadgeTextSky.Text = "SVIP";
            QualBadgeSky.Background = goldBg;
            QualBadgeTextSky.Foreground = gold;

            QualOptDolby.Visibility = Visibility.Visible;
            QualTitleDolby.Text = "臻音全景";
            QualSubDolby.Text = "全景环绕声场体验";
            QualBadgeTextDolby.Text = "VIP";
            QualBadgeDolby.Background = accentBg;
            QualBadgeTextDolby.Foreground = accent;

            QualTitleSpatial.Text = "高清臻音";
            QualSubSpatial.Text = "高清空间立体声";
            QualBadgeTextSpatial.Text = "VIP";
            QualBadgeSpatial.Background = accentBg;
            QualBadgeTextSpatial.Foreground = accent;

            QualTitleHiRes.Text = "Hi-Res";
            QualSubHiRes.Text = "高解析度无损 · 96kHz/24bit";
            QualBadgeTextHiRes.Text = "VIP";
            QualBadgeHiRes.Background = accentBg;
            QualBadgeTextHiRes.Foreground = accent;

            QualTitleLossless.Text = "无损";
            QualSubLossless.Text = "SQ 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "VIP";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "极高";
            QualSubExHigh.Text = "320kbps 高品质";
            QualBadgeTextExHigh.Text = "VIP";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Visible;
            QualTitleHigher.Text = "较高";
            QualSubHigher.Text = "192kbps 清晰流畅";

            QualTitleStandard.Text = "标准";
            QualSubStandard.Text = "128kbps 流畅省流";
        }

        CheckMaster.Foreground = accent;
        CheckSky.Foreground = accent;
        CheckDolby.Foreground = accent;
        CheckSpatial.Foreground = accent;
        CheckHiRes.Foreground = accent;
        CheckLossless.Foreground = accent;
        CheckExHigh.Foreground = accent;
        CheckHigher.Foreground = accent;
        CheckStandard.Foreground = accent;

        CheckMaster.Visibility = activeQ == AudioQuality.Master ? Visibility.Visible : Visibility.Collapsed;
        CheckSky.Visibility = !isQQ && activeQ == AudioQuality.Sky ? Visibility.Visible : Visibility.Collapsed;
        CheckDolby.Visibility = !isQQ && activeQ == AudioQuality.Dolby ? Visibility.Visible : Visibility.Collapsed;
        CheckSpatial.Visibility = activeQ == AudioQuality.Spatial ? Visibility.Visible : Visibility.Collapsed;
        CheckHiRes.Visibility = activeQ == AudioQuality.HiRes ? Visibility.Visible : Visibility.Collapsed;
        CheckLossless.Visibility = activeQ == AudioQuality.Lossless ? Visibility.Visible : Visibility.Collapsed;
        CheckExHigh.Visibility = activeQ == AudioQuality.ExHigh ? Visibility.Visible : Visibility.Collapsed;
        CheckHigher.Visibility = !isQQ && activeQ == AudioQuality.Higher ? Visibility.Visible : Visibility.Collapsed;
        CheckStandard.Visibility = activeQ == AudioQuality.Standard ? Visibility.Visible : Visibility.Collapsed;

        // 未开通对应会员的档位轻微降低不透明度提示，但不锁死点击（选了会自动降级到最高可播音质）
        QualOptMaster.Opacity = HasMembershipForQuality(source, AudioQuality.Master) ? 1.0 : 0.62;
        QualOptSky.Opacity = HasMembershipForQuality(source, AudioQuality.Sky) ? 1.0 : 0.62;
        QualOptDolby.Opacity = HasMembershipForQuality(source, AudioQuality.Dolby) ? 1.0 : 0.62;
        QualOptSpatial.Opacity = HasMembershipForQuality(source, AudioQuality.Spatial) ? 1.0 : 0.62;
        QualOptHiRes.Opacity = HasMembershipForQuality(source, AudioQuality.HiRes) ? 1.0 : 0.62;
        QualOptLossless.Opacity = HasMembershipForQuality(source, AudioQuality.Lossless) ? 1.0 : 0.62;
        QualOptExHigh.Opacity = HasMembershipForQuality(source, AudioQuality.ExHigh) ? 1.0 : 0.62;
        QualOptHigher.Opacity = 1.0;
        QualOptStandard.Opacity = 1.0;
    }

    private bool _hasDraggedTrack;
    private double _pressStartX;

    private void ProgressTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement track || track.ActualWidth <= 0)
            return;

        double clickX = e.GetPosition(track).X;
        if (ReferenceEquals(track, MiniProgressTrack) && _currentChorusRatio >= 0 && _currentChorusStartMs > 0 &&
            _player.CurrentTrack is TrackItem activeTrack && _currentChorusTrack == TrackKey.From(activeTrack))
        {
            double markerCenterX = track.ActualWidth * _currentChorusRatio;
            if (Math.Abs(clickX - markerCenterX) <= 10.0)
            {
                ChorusMarker_MouseDown(sender, e);
                return;
            }
        }

        _isDraggingSlider = true;
        _hasDraggedTrack = false;
        _pressStartX = clickX;
        track.CaptureMouse();
        double ratio = Math.Clamp(_pressStartX / track.ActualWidth, 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: true);
        e.Handled = true;
    }

    private int _miniChorusHoverState; // 0=rest, 1=onTrack, 2=nearMarker

    private void SetChorusMarkerHoverState(bool isBig, int state)
    {
        if (isBig) return;
        if (_miniChorusHoverState == state || MiniChorusMarker == null || MiniChorusScale == null) return;
        _miniChorusHoverState = state;
        AnimateChorusMarker(MiniChorusMarker, MiniChorusScale, state);
    }

    private static void AnimateChorusMarker(Border marker, ScaleTransform scale, int state)
    {
        double targetOpacity = state switch { 2 => 1.0, 1 => 0.94, _ => 0.82 };
        double targetScale = state switch { 2 => 1.32, 1 => 1.0, _ => 0.82 };
        var dur = TimeSpan.FromMilliseconds(140);
        marker.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
    }

    private void ProgressTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement track)
            return;

        double x = e.GetPosition(track).X;

        if (_currentChorusRatio >= 0 && track.ActualWidth > 0)
        {
            bool isBig = ReferenceEquals(track, BigProgressTrack);
            double markerCenterX = track.ActualWidth * _currentChorusRatio;
            double dist = Math.Abs(x - markerCenterX);
            SetChorusMarkerHoverState(isBig, dist <= 18.0 ? 2 : 1);
        }

        if (!_isDraggingSlider || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (Math.Abs(x - _pressStartX) > 2)
            _hasDraggedTrack = true;

        double ratio = Math.Clamp(x / Math.Max(1, track.ActualWidth), 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: false);
    }

    private bool _isBigProgressExpanded;

    private void UpdateBigProgressPillClip()
    {
        if (BigProgressPillHost == null) return;
        double w = BigProgressPillHost.ActualWidth;
        double h = BigProgressPillHost.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = h * 0.5;
        BigProgressPillHost.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        if (BigProgressFill != null) BigProgressFill.CornerRadius = new CornerRadius(r);
        UpdateBigProgressFillPosition(_currentProgressRatio);
    }

    private void BigProgressPillHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateBigProgressPillClip();
    }

    private void SetBigProgressExpanded(bool expanded)
    {
        if (_isBigProgressExpanded == expanded || BigProgressPillHost == null) return;
        _isBigProgressExpanded = expanded;
        var dur = TimeSpan.FromMilliseconds(expanded ? 150 : 185);
        BigProgressPillHost.BeginAnimation(HeightProperty,
            new DoubleAnimation(expanded ? 9.5 : 7.0, dur) { EasingFunction = SharedEaseOutCubic });
        BigProgressFillBrush?.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(expanded ? Color.FromArgb(248, 255, 255, 255) : Color.FromArgb(222, 255, 255, 255), dur)
            { EasingFunction = SharedEaseOutCubic });
    }

    private void BigProgressTrack_MouseEnter(object sender, MouseEventArgs e)
    {
        SetBigProgressExpanded(true);
    }

    private void ProgressTrack_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement track)
        {
            bool isBig = ReferenceEquals(track, BigProgressTrack);
            SetChorusMarkerHoverState(isBig, 0);
            if (isBig && !_isDraggingSlider)
                SetBigProgressExpanded(false);
        }
    }

    private void ProgressTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSlider || sender is not FrameworkElement track)
            return;

        if (_hasDraggedTrack)
        {
            double ratio = Math.Clamp(e.GetPosition(track).X / Math.Max(1, track.ActualWidth), 0.0, 1.0);
            ApplyProgressRatio(ratio, seekNow: true);
        }
        _isDraggingSlider = false;
        if (track.IsMouseCaptured)
            track.ReleaseMouseCapture();
        if (ReferenceEquals(track, BigProgressTrack) && !track.IsMouseOver)
            SetBigProgressExpanded(false);
        e.Handled = true;
    }

    private void ProgressTrack_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDraggingSlider = false;
        if (BigProgressTrack != null && !BigProgressTrack.IsMouseOver)
            SetBigProgressExpanded(false);
    }

    private void ApplyProgressRatio(double ratio, bool seekNow)
    {
        _currentProgressRatio = Math.Clamp(ratio, 0.0, 1.0);
        UpdateProgressBarVisuals(_currentProgressRatio);

        if (_pendingResumeTrack != null && _pendingResumeTrack.DurationMs > 0)
        {
            double targetSec = (_pendingResumeTrack.DurationMs / 1000.0) * _currentProgressRatio;
            var formatted = FormatTime(TimeSpan.FromSeconds(targetSec));
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                var resumeTrack = _pendingResumeTrack;
                _pendingResumeTrack = null;
                _pendingResumeSeconds = 0;
                EndLyricBrowse(false);
                _ = PlayTrackAsync(resumeTrack, targetSec);
            }
            return;
        }

        if (_player.Duration.TotalSeconds > 0)
        {
            var target = TimeSpan.FromSeconds(_player.Duration.TotalSeconds * _currentProgressRatio);
            if (_isLyricsViewOpen && _lyricsBound && !seekNow)
            {
                UpdateActiveLyric(target);
                UpdateBreath(target);
            }
            var formatted = FormatTime(target);
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                EndLyricBrowse(false);
                SeekCurrentTrack(target);
                _smtc?.UpdateTimeline(target, _player.Duration);
            }
        }
    }

    private void SeekCurrentTrack(TimeSpan position)
    {
        bool reconnecting = _reconnectCts != null;
        if (reconnecting)
        {
            ++_transportRevision;
            _reconnectCts?.Cancel();
        }
        _player.Seek(position);
        if (_isLyricsViewOpen && _lyricsBound)
        {
            int previous = _activeLyricIndex;
            UpdateActiveLyric(position);
            UpdateBreath(position);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isLyricsViewOpen && !_isDraggingSlider) UpdateBreath(_player.Position);
            });
            if (previous >= 0 && previous == _activeLyricIndex) ScrollLyricToCenter(previous);
        }
        if (reconnecting && _player.PlayWhenReady && _player.CurrentTrack is TrackItem track)
            _ = ReconnectCurrentTrackAsync(track, _player.GetResumePosition(track) ?? position);
    }

    private bool _syncingVolume;
    private bool _isHoveringMiniVolume;
    private bool _isHoveringBigVolume;
    private bool _isDraggingBigVolume;
    private bool _isBigVolumeExpanded;
    private bool _miniVolumeBadgeShown;
    private bool _bigVolumeBadgeShown;
    private double _volumeVisualRatio = 0.75;
    private double _volumeTargetRatio = 0.75;
    private double _volumeSmoothTauSec = 0.018;
    private bool _volumeSmoothApplyToPlayer = true;
    private bool _volumeSmoothLoopActive;
    private long _volumeSmoothLastTicks;
    private DispatcherTimer? _volumeSaveTimer;
    private DispatcherTimer? _volumeBadgeHideTimer;

    private void UpdateBigVolumePillClip()
    {
        if (BigVolumePillHost == null) return;
        double w = BigVolumePillHost.ActualWidth;
        double h = BigVolumePillHost.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = h * 0.5;
        BigVolumePillHost.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        if (BigVolumeFill != null) BigVolumeFill.CornerRadius = new CornerRadius(r);
        UpdateBigVolumeFillPosition(_volumeVisualRatio);
    }

    private void BigVolumePillHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateBigVolumePillClip();
    }

    private void BigVolumeTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateBigVolumePillClip();
        UpdateVolumeBadgeContentAndPosition(_volumeVisualRatio);
    }

    private void SetBigVolumeExpanded(bool expanded)
    {
        if (_isBigVolumeExpanded == expanded || BigVolumePillHost == null) return;
        _isBigVolumeExpanded = expanded;
        var dur = TimeSpan.FromMilliseconds(expanded ? 150 : 185);
        BigVolumePillHost.BeginAnimation(HeightProperty,
            new DoubleAnimation(expanded ? 9.0 : 6.5, dur) { EasingFunction = SharedEaseOutCubic });
        BigVolumeFillBrush?.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(expanded ? Color.FromArgb(248, 255, 255, 255) : Color.FromArgb(222, 255, 255, 255), dur)
            { EasingFunction = SharedEaseOutCubic });
        BigVolumeMuteIconView?.BeginAnimation(OpacityProperty,
            new DoubleAnimation(expanded ? 0.86 : 0.62, dur) { EasingFunction = SharedEaseOutCubic });
        BigVolumeMaxIconView?.BeginAnimation(OpacityProperty,
            new DoubleAnimation(expanded ? 0.96 : 0.76, dur) { EasingFunction = SharedEaseOutCubic });
    }

    private void StopVolumeSmoothLoop()
    {
        if (!_volumeSmoothLoopActive) return;
        _volumeSmoothLoopActive = false;
        CompositionTarget.Rendering -= OnVolumeSmoothRendering;
    }

    private void SetVolumeVisualImmediate(double ratio)
    {
        StopVolumeSmoothLoop();
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        _volumeVisualRatio = ratio;
        _volumeTargetRatio = ratio;
        UpdateBigVolumeFillPosition(ratio);
        _syncingVolume = true;
        if (VolumeSlider != null) VolumeSlider.Value = ratio;
        _syncingVolume = false;
        UpdateVolumeBadgeContentAndPosition(ratio);
    }

    private void StartVolumeSmoothTo(double targetRatio, double tauSec, bool applyToPlayer)
    {
        targetRatio = Math.Clamp(targetRatio, 0.0, 1.0);
        _volumeTargetRatio = targetRatio;
        _volumeSmoothTauSec = Math.Max(0.008, tauSec);
        _volumeSmoothApplyToPlayer = applyToPlayer;

        if (_isInLowPowerBackground || Math.Abs(_volumeTargetRatio - _volumeVisualRatio) <= 0.0005)
        {
            StopVolumeSmoothLoop();
            _volumeVisualRatio = _volumeTargetRatio;
            UpdateBigVolumeFillPosition(_volumeVisualRatio);
            _syncingVolume = true;
            if (VolumeSlider != null) VolumeSlider.Value = _volumeVisualRatio;
            _syncingVolume = false;
            if (applyToPlayer && !_player.IsMuted)
                _player.Volume = _volumeVisualRatio;
            UpdateMuteGlyph();
            UpdateVolumeBadgeContentAndPosition(_volumeVisualRatio);
            return;
        }

        if (!_volumeSmoothLoopActive)
        {
            _volumeSmoothLoopActive = true;
            _volumeSmoothLastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnVolumeSmoothRendering;
        }
    }

    private void OnVolumeSmoothRendering(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _volumeSmoothLastTicks) / (double)Stopwatch.Frequency, 0.001, 0.050);
        _volumeSmoothLastTicks = now;

        double alpha = 1.0 - Math.Exp(-dt / _volumeSmoothTauSec);
        _volumeVisualRatio += (_volumeTargetRatio - _volumeVisualRatio) * alpha;

        bool settled = Math.Abs(_volumeTargetRatio - _volumeVisualRatio) <= 0.0008;
        if (settled)
            _volumeVisualRatio = _volumeTargetRatio;

        UpdateBigVolumeFillPosition(_volumeVisualRatio);
        _syncingVolume = true;
        if (VolumeSlider != null) VolumeSlider.Value = _volumeVisualRatio;
        _syncingVolume = false;

        if (_volumeSmoothApplyToPlayer && !_player.IsMuted)
            _player.Volume = _volumeVisualRatio;

        UpdateMuteGlyph();
        UpdateVolumeBadgeContentAndPosition(_volumeVisualRatio);

        if (settled)
            StopVolumeSmoothLoop();
    }

    private double ComputeBigVolumeRatioFromX(double x)
    {
        double w = BigVolumeTrack != null && BigVolumeTrack.ActualWidth > 0 ? BigVolumeTrack.ActualWidth : 300.0;
        if (x <= 1.5) return 0.0;
        if (x >= w - 1.5) return 1.0;
        return Math.Clamp(x / w, 0.0, 1.0);
    }

    private void BigVolumeTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (BigVolumeTrack == null) return;
        BigVolumeTrack.CaptureMouse();
        _isDraggingBigVolume = true;
        SetBigVolumeExpanded(true);

        double ratio = ComputeBigVolumeRatioFromX(e.GetPosition(BigVolumeTrack).X);
        if (_player.IsMuted && ratio > 0.002)
        {
            _player.Volume = _volumeVisualRatio;
            _player.IsMuted = false;
        }

        double tau = Math.Abs(ratio - _volumeVisualRatio) > 0.03 ? 0.045 : 0.016;
        StartVolumeSmoothTo(ratio, tau, applyToPlayer: true);
        ShowTransientVolumeBadge();
        ScheduleSaveVolume(ratio);
        e.Handled = true;
    }

    private void BigVolumeTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingBigVolume || BigVolumeTrack == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndBigVolumeDrag();
            return;
        }

        double ratio = ComputeBigVolumeRatioFromX(e.GetPosition(BigVolumeTrack).X);
        if (_player.IsMuted && ratio > 0.002)
        {
            _player.Volume = _volumeVisualRatio;
            _player.IsMuted = false;
        }

        StartVolumeSmoothTo(ratio, tauSec: 0.016, applyToPlayer: true);
        ShowTransientVolumeBadge();
        ScheduleSaveVolume(ratio);
    }

    private void BigVolumeTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingBigVolume) return;
        EndBigVolumeDrag();
        e.Handled = true;
    }

    private void BigVolumeTrack_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndBigVolumeDrag();
    }

    private void EndBigVolumeDrag()
    {
        if (!_isDraggingBigVolume) return;
        _isDraggingBigVolume = false;
        if (BigVolumeTrack != null && BigVolumeTrack.IsMouseCaptured)
            BigVolumeTrack.ReleaseMouseCapture();
        if (!_isHoveringBigVolume)
        {
            SetBigVolumeExpanded(false);
            HideVolumeBadge(isBig: true);
        }
    }

    private void BigVolumeMuteIcon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        MuteBtn_Click(this, new RoutedEventArgs());
        e.Handled = true;
    }

    private void BigVolumeMaxIcon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        AdjustVolumeByDelta(+5);
        e.Handled = true;
    }

    private void UpdateVolumeBadgeContentAndPosition(double? overrideRatio = null)
    {
        double ratio = overrideRatio ?? (_player.IsMuted ? 0.0 : Math.Clamp(_volumeVisualRatio, 0.0, 1.0));
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        int pct = (int)Math.Round(ratio * 100.0);
        string text = pct.ToString();

        if (MiniVolumeBadge != null)
        {
            MiniVolumeBadge.Text = text;
            double w = VolumeSlider != null && VolumeSlider.ActualWidth > 0 ? VolumeSlider.ActualWidth : 68.0;
            const double thumbR = 5.5;
            double thumbCenter = thumbR + ratio * Math.Max(0, w - thumbR * 2);
            if (MiniVolumeBadgeTranslate != null)
                MiniVolumeBadgeTranslate.X = thumbCenter - (MiniVolumeBadge.Width * 0.5);
        }

        if (BigVolumeBadge != null)
        {
            BigVolumeBadge.Text = text;
            double w = BigVolumeTrack != null && BigVolumeTrack.ActualWidth > 0 ? BigVolumeTrack.ActualWidth : 300.0;
            double tipX = ratio * w;
            double clampedX = Math.Clamp(tipX - (BigVolumeBadge.Width * 0.5), -2.0, Math.Max(0, w - BigVolumeBadge.Width + 2.0));
            if (BigVolumeBadgeTranslate != null)
                BigVolumeBadgeTranslate.X = clampedX;
        }
    }

    private void ShowVolumeBadgeVisual(bool isBig)
    {
        if (isBig)
        {
            if (_bigVolumeBadgeShown || BigVolumeBadge == null) return;
            _bigVolumeBadgeShown = true;
            BigVolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, TimeSpan.FromMilliseconds(110)) { EasingFunction = SharedEaseOutCubic });
        }
        else
        {
            if (_miniVolumeBadgeShown || MiniVolumeBadge == null) return;
            _miniVolumeBadgeShown = true;
            MiniVolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(110)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void HideVolumeBadge(bool isBig)
    {
        if (isBig)
        {
            if (!_bigVolumeBadgeShown || BigVolumeBadge == null) return;
            _bigVolumeBadgeShown = false;
            BigVolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });
        }
        else
        {
            if (!_miniVolumeBadgeShown || MiniVolumeBadge == null) return;
            _miniVolumeBadgeShown = false;
            MiniVolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void VolumeArea_MouseEnter(object sender, MouseEventArgs e)
    {
        bool isBig = ReferenceEquals(sender, BigVolumeArea);
        if (isBig)
        {
            _isHoveringBigVolume = true;
            SetBigVolumeExpanded(true);
        }
        else
        {
            _isHoveringMiniVolume = true;
        }

        _volumeBadgeHideTimer?.Stop();
        UpdateVolumeBadgeContentAndPosition();
        ShowVolumeBadgeVisual(isBig);
    }

    private void VolumeArea_MouseLeave(object sender, MouseEventArgs e)
    {
        bool isBig = ReferenceEquals(sender, BigVolumeArea);
        if (isBig)
        {
            _isHoveringBigVolume = false;
            if (_isDraggingBigVolume) return;
            SetBigVolumeExpanded(false);
            HideVolumeBadge(isBig: true);
        }
        else
        {
            _isHoveringMiniVolume = false;
            HideVolumeBadge(isBig: false);
        }
    }

    private void ShowTransientVolumeBadge(double? targetRatio = null)
    {
        if (_initializingSettings) return;
        UpdateVolumeBadgeContentAndPosition(targetRatio);

        if (_isHoveringMiniVolume || !_isLyricsViewOpen)
            ShowVolumeBadgeVisual(isBig: false);
        if (_isLyricsViewOpen)
            ShowVolumeBadgeVisual(isBig: true);

        if (_isHoveringMiniVolume || _isHoveringBigVolume || _isDraggingBigVolume)
        {
            _volumeBadgeHideTimer?.Stop();
            return;
        }

        if (_volumeBadgeHideTimer == null)
        {
            _volumeBadgeHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _volumeBadgeHideTimer.Tick += (_, _) =>
            {
                _volumeBadgeHideTimer.Stop();
                if (!_isHoveringMiniVolume)
                    HideVolumeBadge(isBig: false);
                if (!_isHoveringBigVolume && !_isDraggingBigVolume)
                    HideVolumeBadge(isBig: true);
            };
        }
        _volumeBadgeHideTimer.Stop();
        _volumeBadgeHideTimer.Start();
    }

    private void ScheduleSaveVolume(double? targetVolume = null)
    {
        if (_initializingSettings) return;
        _settings.Volume = Math.Clamp(targetVolume ?? _player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        if (_volumeSaveTimer == null)
        {
            _volumeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _volumeSaveTimer.Tick += (_, _) =>
            {
                _volumeSaveTimer.Stop();
                AppSettingsService.SaveAsync(_settings);
            };
        }
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        StopVolumeSmoothLoop();
        double next = Math.Clamp(e.NewValue, 0.0, 1.0);
        _volumeVisualRatio = next;
        _volumeTargetRatio = next;
        if (_player.IsMuted && next > 0.005)
            _player.IsMuted = false;
        _player.Volume = next;
        UpdateBigVolumeFillPosition(next);
        UpdateMuteGlyph();
        ShowTransientVolumeBadge(next);
        ScheduleSaveVolume(next);
    }

    private void VolumeArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 2 : -2;
        double baseVol = _player.IsMuted ? 0.0 : _volumeTargetRatio;
        if (_player.IsMuted && delta > 0)
        {
            _player.Volume = _volumeVisualRatio;
            _player.IsMuted = false;
        }

        int curPct = (int)Math.Round(Math.Clamp(baseVol, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + delta, 0, 100);
        double next = nextPct / 100.0;

        StartVolumeSmoothTo(next, tauSec: 0.048, applyToPlayer: true);
        ShowTransientVolumeBadge();
        ScheduleSaveVolume(next);
        e.Handled = true;
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _player.IsMuted = !_player.IsMuted;
        double visualVol = _player.IsMuted ? 0.0 : Math.Clamp(_player.Volume, 0.0, 1.0);
        StartVolumeSmoothTo(visualVol, tauSec: 0.048, applyToPlayer: false);

        UpdateMuteGlyph();
        ShowTransientVolumeBadge();

        // 点静音立即落盘（不等防抖）
        _volumeSaveTimer?.Stop();
        _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        AppSettingsService.SaveAsync(_settings);
    }

    private void UpdateMuteGlyph()
    {
        if (MuteIcon == null) return;
        var key = (_player.IsMuted || _player.Volume <= 0.01) ? "IconMuteGeometry" : "IconVolumeGeometry";
        if (Application.Current.Resources[key] is Geometry geom)
            MuteIcon.Data = geom;
    }

    // 侧栏抽屉盖在内容上时，点窗口按钮（最小化/最大化/关闭）应当先把抽屉收掉，
// 否则最小化回来会看到抽屉还开着、内容仍是旧的。
    private void CollapseSidebarBeforeWindowAction()
    {
        SearchSuggestPopup.IsOpen = false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        WindowState = WindowState.Minimized;
    }

    private bool _isPseudoMaximized;
    private Rect _pseudoRestoreBounds = new(120, 80, 1160, 740);
    private Rect _lastNormalBounds = new(120, 80, 1160, 740);
    private bool _hasValidNormalBounds;

    private void RecordNormalWindowBoundsIfValid()
    {
        if (!IsLoaded || _isPseudoMaximized || WindowState != WindowState.Normal)
            return;
        if (ActualWidth > 200 && ActualHeight > 200 && !double.IsNaN(Left) && !double.IsNaN(Top))
        {
            // 排除已经铺满整个工作区的误记录
            var wa = SystemParameters.WorkArea;
            if (ActualWidth >= wa.Width - 8 && ActualHeight >= wa.Height - 8)
                return;
            _lastNormalBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            _hasValidNormalBounds = true;
        }
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        SetPseudoMaximized(!_isPseudoMaximized);
    }

    /// <summary>
    /// 使用无边框工作区铺满（保持 WindowState.Normal + GlassFrameThickness=0）替代系统 WindowState.Maximized：
    /// 彻底绕开 Windows 11 + 高刷/VRR/双屏下 WPF WindowChrome 最大化触发的 DWM D3D9 掉帧 Bug，
    /// 让全屏与窗口模式保持 100% 相同的原生满帧流畅度！
    /// </summary>
    private void SetPseudoMaximized(bool maximize)
    {
        if (_isPseudoMaximized == maximize)
            return;

        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (maximize)
        {
            // 优先使用实时追踪的 _lastNormalBounds，防止双击/拖顶 Aero Snap 时 Left/Width 已被系统改成全屏尺寸
            RecordNormalWindowBoundsIfValid();
            if (_hasValidNormalBounds)
                _pseudoRestoreBounds = _lastNormalBounds;
            else if (RestoreBounds.Width > 200 && RestoreBounds.Height > 200)
                _pseudoRestoreBounds = RestoreBounds;

            _isPseudoMaximized = true;
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            if (chrome != null)
            {
                chrome.GlassFrameThickness = new Thickness(0);
                chrome.CornerRadius = new CornerRadius(0);
            }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var dpi = VisualTreeHelper.GetDpi(this);
            if (AppSettingsService.TryGetMonitorWorkAreaPixels(hwnd, out int pxL, out int pxT, out int pxW, out int pxH))
            {
                Left = pxL / dpi.DpiScaleX;
                Top = pxT / dpi.DpiScaleY;
                Width = pxW / dpi.DpiScaleX;
                Height = pxH / dpi.DpiScaleY;
            }
            else
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Left;
                Top = wa.Top;
                Width = wa.Width;
                Height = wa.Height;
            }
        }
        else
        {
            _isPseudoMaximized = false;
            if (chrome != null)
            {
                chrome.GlassFrameThickness = new Thickness(1);
                chrome.CornerRadius = new CornerRadius(12);
                chrome.ResizeBorderThickness = new Thickness(6);
            }

            if (_pseudoRestoreBounds.Width > 200 && _pseudoRestoreBounds.Height > 200)
            {
                Left = _pseudoRestoreBounds.Left;
                Top = _pseudoRestoreBounds.Top;
                Width = _pseudoRestoreBounds.Width;
                Height = _pseudoRestoreBounds.Height;
            }
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        UpdateGlassBackdropRects();
    }

    private void UpdateMaximizeIcons()
    {
        bool isMax = _isPseudoMaximized || WindowState == WindowState.Maximized;
        var maxGeom = Geometry.Parse(isMax
            ? "M 2,4.2 L 7.8,4.2 L 7.8,10 L 2,10 Z M 4.2,4.2 L 4.2,2 L 10,2 L 10,7.8 L 7.8,7.8"
            : "M 2,2.8 A 1,1 0 0 1 3,1.8 L 9,1.8 A 1,1 0 0 1 10,2.8 L 10,9.2 A 1,1 0 0 1 9,10.2 L 3,10.2 A 1,1 0 0 1 2,9.2 Z");
        maxGeom.Freeze();
        if (MaxBtnIcon != null) MaxBtnIcon.Data = maxGeom;
        if (LyricsMaxBtnIcon != null) LyricsMaxBtnIcon.Data = maxGeom;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        Close(); // Window_Closing applies the same preference to the title button and Alt+F4.
    }

    private void HideToTray()
    {
        if (_isReallyExiting || !IsVisible) return;
        SaveLastPlaybackState(saveToDisk: true);
        _isHiddenToTray = true;
        _trayIcon?.Show();
        Hide();
        UpdateLowPowerBackgroundState();
    }

    private void RestoreFromTray()
    {
        if (_isReallyExiting) return;
        _isHiddenToTray = false;
        _isOccludedByFullscreenApp = false;
        ShowInTaskbar = true;
        Opacity = 1;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        UpdateLowPowerBackgroundState();
        EnsureMainShellVisibleIfForeground();
    }

    private void EnsureMainShellVisibleIfForeground()
    {
        if (!_isInLowPowerBackground && !_isLyricsViewOpen && MainShellGrid != null && MainShellGrid.Visibility != Visibility.Visible)
        {
            MainShellGrid.Visibility = Visibility.Visible;
            UpdateGlassBackdropRects();
        }
    }

    private void ExitFromTray()
    {
        _isReallyExiting = true;
        Close();
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_showInstanceMsg != 0 && (uint)msg == _showInstanceMsg)
        {
            Dispatcher.BeginInvoke(RestoreFromTray);
            handled = true;
            return IntPtr.Zero;
        }
        if (_trayIcon?.ProcessMessage(msg, lParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (_globalHotkeys?.ProcessMessage(msg, wParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }

        const int WM_SETCURSOR = 0x0020;
        const int WM_SYSCOMMAND = 0x0112;
        const int SC_MOVE = 0xF010;
        const int SC_MAXIMIZE = 0xF030;
        const int SC_RESTORE = 0xF120;
        const int WM_ENTERSIZEMOVE = 0x0231;
        const int WM_EXITSIZEMOVE = 0x0232;

        if (msg == WM_SETCURSOR && _isImmersiveCursorHidden && _isLyricsViewOpen)
        {
            // 与 PotPlayer / VLC 看视频同款 Win32 底层隐藏指针，覆盖标题栏与所有子控件，静止不闪烁
            SetCursor(IntPtr.Zero);
            handled = true;
            return new IntPtr(1);
        }

        if (msg == WM_SYSCOMMAND)
        {
            long cmd = wParam.ToInt64() & 0xFFF0;
            if (cmd == SC_MOVE && _isPseudoMaximized)
            {
                // 关键：在 Win32 DefWindowProc 进入模态拖拽循环并锁定初始 RECT 之前，先用原生 SetWindowPos 还原为原窗口大小并锚定在鼠标下！
                _isPseudoMaximized = false;
                var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
                if (chrome != null)
                {
                    chrome.GlassFrameThickness = new Thickness(1);
                    chrome.CornerRadius = new CornerRadius(12);
                    chrome.ResizeBorderThickness = new Thickness(6);
                }

                if (_pseudoRestoreBounds.Width > 200 && _pseudoRestoreBounds.Height > 200)
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    if (GetCursorPos(out POINT pt))
                    {
                        double curW = Math.Max(1.0, ActualWidth);
                        double relX = Math.Clamp((pt.X / dpi.DpiScaleX - Left) / curW, 0.15, 0.85);
                        int pxW = (int)Math.Round(_pseudoRestoreBounds.Width * dpi.DpiScaleX);
                        int pxH = (int)Math.Round(_pseudoRestoreBounds.Height * dpi.DpiScaleY);
                        int pxL = (int)Math.Round(pt.X - pxW * relX);
                        int pxT = Math.Max(0, pt.Y - (int)Math.Round(18 * dpi.DpiScaleY));
                        SetWindowPos(hwnd, IntPtr.Zero, pxL, pxT, pxW, pxH, 0x0004 | 0x0010); // SWP_NOZORDER | SWP_NOACTIVATE
                    }
                }
                UpdateMaximizeIcons();
                UpdateGlassBackdropRects();
            }
            if (cmd == SC_MAXIMIZE)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(!_isPseudoMaximized));
                handled = true;
                return IntPtr.Zero;
            }
            if (cmd == SC_RESTORE && _isPseudoMaximized && WindowState != WindowState.Minimized)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(false));
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (msg == WM_ENTERSIZEMOVE)
        {
            if (_isPseudoMaximized)
            {
                _isPseudoMaximized = false;
                var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
                if (chrome != null)
                {
                    chrome.GlassFrameThickness = new Thickness(1);
                    chrome.CornerRadius = new CornerRadius(12);
                    chrome.ResizeBorderThickness = new Thickness(6);
                }
                UpdateMaximizeIcons();
            }
            // Keep the selected line at full size during a window move.
            SettleLyricMotion();
            PauseAmbientMotion();
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            RecordNormalWindowBoundsIfValid();
            ResumeAmbientMotion();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 环境光 Storyboard 的暂停/恢复必须成对，以前是“无条件 Pause、有条件 Resume”，
    /// 拖动几次之后动画就再也不动了。
    /// </summary>
    private void PauseAmbientMotion()
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
            sb.Pause(this);
        _ambientPaused = true;
    }

    private void ResumeAmbientMotion()
    {
        if (!_ambientPaused || !CanAnimateLyrics || !_settings.EnableAmbientMotion || _settings.UltraLowMemoryMode) return;
        _ambientPaused = false;
        if (!IsCoverBlurBackdrop && Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            if (sb.GetCurrentState(this) == ClockState.Stopped) sb.Begin(this, true);
            else sb.Resume(this);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // 拦截标题栏双击 / Aero 拖顶触发的系统 Maximized，自动转成无掉帧的 WorkArea 伪最大化
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            SetPseudoMaximized(true);
            return;
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        if (WindowState != WindowState.Minimized)
        {
            _isHiddenToTray = false;
            _isOccludedByFullscreenApp = false;
        }
        UpdateLowPowerBackgroundState();
        if (WindowState != WindowState.Minimized)
            EnsureMainShellVisibleIfForeground();
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        _isHiddenToTray = false;
        if (_isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = false;
            UpdateLowPowerBackgroundState();
        }
        EnsureMainShellVisibleIfForeground();
        if (CanAnimateLyrics)
        {
            UpdateActiveLyric(_player.Position);
            ResumeAmbientMotion();
            StartCoverRhythm();
        }
        SetLiveVisualBrushActive(true);
        QueueGlassLayout();
    }

    /// <summary>检测前台是否有游戏（独占 D3D/无边框全屏）或浏览器（如 Chrome F11/全屏视频）覆盖了本窗口所在显示器。</summary>
    private void CheckFullscreenOcclusion()
    {
        if (MainWindowHidden || !IsLoaded)
            return;

        if (IsActive)
        {
            if (_isOccludedByFullscreenApp)
            {
                _isOccludedByFullscreenApp = false;
                UpdateLowPowerBackgroundState();
            }
            EnsureMainShellVisibleIfForeground();
            return;
        }

        bool occluded = DetectOtherAppFullscreen();
        if (occluded != _isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = occluded;
            UpdateLowPowerBackgroundState();
        }
    }

    private bool DetectOtherAppFullscreen()
    {
        try
        {
            IntPtr myHwnd = new WindowInteropHelper(this).Handle;
            if (myHwnd == IntPtr.Zero)
                return false;

            IntPtr fgHwnd = GetForegroundWindow();
            if (fgHwnd == IntPtr.Zero || fgHwnd == myHwnd)
                return false;

            // 忽略本进程自身的子窗口/弹窗/桌面歌词窗口
            _ = GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid == (uint)Environment.ProcessId)
                return false;

            // 忽略桌面与任务栏窗口
            int clsLen = GetClassName(fgHwnd, _fgClassBuf, _fgClassBuf.Length);
            if (clsLen > 0)
            {
                var cls = _fgClassBuf.AsSpan(0, clsLen);
                if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") || cls.SequenceEqual("Shell_TrayWnd"))
                    return false;
            }

            // 1. 系统原生通知状态：3 = 独占 D3D 全屏游戏，2 = 全屏应用/浏览器 F11/无边框全屏，4 = 演示模式
            int quns = 0;
            bool hasQuns = SHQueryUserNotificationState(out quns) == 0;

            // 2. 判断前景窗口是否和本播放器在同一个显示器上（双屏用户把播放器放副屏时绝不误伤）
            const uint MONITOR_DEFAULTTONEAREST = 2;
            IntPtr myMon = MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST);
            IntPtr fgMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            if (myMon == IntPtr.Zero || myMon != fgMon)
                return false;
            if (hasQuns && quns == 3)
                return true;

            // 最大化、演示模式或普通窗口遮挡不代表前台窗口占满同一块显示器。
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetWindowRect(fgHwnd, out RECT fgRect) && GetMonitorInfo(myMon, ref mi))
            {
                var screen = mi.rcMonitor;
                return fgRect.Left <= screen.Left + 1 && fgRect.Top <= screen.Top + 1 &&
                       fgRect.Right >= screen.Right - 1 && fgRect.Bottom >= screen.Bottom - 1;
            }
        }
        catch { }
        return false;
    }

    private bool _mainVisualsSuspended;
    private bool _wasOccludedByFullscreen;

    private void UpdateLowPowerBackgroundState()
    {
        SyncWindowTimers();
        bool isActuallyHidden = MainWindowHidden;
        bool shouldSleep = isActuallyHidden || _isOccludedByFullscreenApp;
        bool exitedFullscreenOcclusion = _wasOccludedByFullscreen && !_isOccludedByFullscreenApp;
        _wasOccludedByFullscreen = _isOccludedByFullscreenApp;

        if (exitedFullscreenOcclusion && IsDesktopLyricsEnabled && _desktopLyricsWindow?.IsVisible == true)
            _desktopLyricsWindow.EnsureTopmostNoActivate(forceReassert: true);

        if (shouldSleep == _isInLowPowerBackground && _mainVisualsSuspended == isActuallyHidden)
            return;

        bool restoring = _mainVisualsSuspended && !isActuallyHidden;
        _mainVisualsSuspended = isActuallyHidden;
        _isInLowPowerBackground = shouldSleep;
        if (shouldSleep) SetLiveVisualBrushActive(false);
        _imageCache.SetBackgroundMode(isActuallyHidden, MiniCoverImage.Source as System.Windows.Media.Imaging.BitmapImage);
        if (restoring)
        {
            MainShellGrid.Visibility = _isLyricsViewOpen ? Visibility.Hidden : Visibility.Visible;
            if (_isLyricsViewOpen && !_lyricsBound)
            {
                BindLyricsToVisualTree();
                PositionInitialLyric();
            }
        }
        bool showDesktopLyrics = IsDesktopLyricsEnabled;

        // 统一游戏/全屏/最小化后台低功耗模式：挂起 50ms UI tick、停止全部渲染与动效、释放闲置内存，音频无缝继续播放
        _player.SetBackgroundMode(shouldSleep, keepLyricTicks: shouldSleep && showDesktopLyrics);

        if (shouldSleep)
        {
            if (!showDesktopLyrics)
                _playSawBackgroundSuspend = true;
            SuspendImmersiveMotion();

            // 仅在窗口真正最小化或隐藏到托盘时才隐藏主壳体与释放视觉资源；
            // 若只是失焦或被其他窗口遮挡（_isOccludedByFullscreenApp），严禁隐藏 MainShellGrid 或清空快照，
            // 彻底根治失焦/遮挡/Alt+Tab 切换时主窗口内容区间歇性白屏的问题！
            if (isActuallyHidden)
            {
                MainShellGrid.Visibility = Visibility.Hidden;

                _playlistMemoryCache.Clear();
                ReleaseHiddenArtistVisuals();
                UnbindMainLyrics();
                _lastSoftMeshBitmap = null;
                SetLiveVisualBrushActive(false);
                ReleaseLiquidGlassSnapshots();
                BigCoverPrevImage.Source = null;
                BigCoverImage.Source = null;
                LyricsMeshPrevImage.Source = null;
                LyricsMeshImage1.Source = null;
                LyricsMeshImage2.Source = null;
                if (showDesktopLyrics)
                    ShowDesktopLyricsWindow();
            }

            if (isActuallyHidden)
            {
                _memoryTrimTimer.Interval = TimeSpan.FromSeconds(18);
                TrimIdleMemory(trimWorkingSet: true);
            }
        }
        else
        {
            _memoryTrimTimer.Interval = TimeSpan.FromSeconds(45);
            MainShellGrid.Visibility = _isLyricsViewOpen ? Visibility.Hidden : Visibility.Visible;
            if (showDesktopLyrics && _desktopLyricsWindow?.IsVisible == true)
                _desktopLyricsWindow.EnsureTopmostNoActivate();
            UpdateFullscreenProportions();
            SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");
            QueueGlassLayout();
            _ = RefreshLiquidGlassSnapshotsAsync();
            ResumeAmbientMotion();
            if (_isLyricsViewOpen)
                StartCoverRhythm();
            if (_player.CurrentTrack is TrackItem currentTrack && BigCoverImage.Source == null)
                _ = LoadArtworkAndAmbientAsync(currentTrack, _playTrackCts?.Token ?? CancellationToken.None);
        }
    }

    private bool IsDesktopLyricsEnabled => _settings.DesktopLyricsOnMinimize == true;

    private void DesktopLyricsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsEnabled(!IsDesktopLyricsEnabled, showToast: true);
    }

    private void SetDesktopLyricsEnabled(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsOnMinimize = enabled;
        AppSettingsService.SaveAsync(_settings);

        if (enabled)
        {
            ShowDesktopLyricsWindow();
            if (_isInLowPowerBackground || MainWindowHidden)
                _player.SetBackgroundMode(true, keepLyricTicks: true);
        }
        else
        {
            HideDesktopLyricsWindow();
            if (_isInLowPowerBackground || MainWindowHidden)
                _player.SetBackgroundMode(true, keepLyricTicks: false);
        }

        UpdateDesktopLyricsToggleVisual();
        if (showToast)
        {
            ShowToast(enabled
                ? "已开启桌面顶层歌词（不最小化也可悬浮显示）"
                : "已关闭桌面顶层歌词");
        }
    }

    private void DesktopLyricsLockBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsClickThrough(!_settings.DesktopLyricsClickThrough, showToast: true);
    }

    private void SetDesktopLyricsClickThrough(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsClickThrough = enabled;
        AppSettingsService.SaveAsync(_settings);

        _desktopLyricsWindow?.SetClickThrough(enabled);
        UpdateDesktopLyricsToggleVisual();

        if (showToast)
        {
            ShowToast(enabled
                ? "已开启桌面歌词鼠标穿透（仅悬浮显示，可直接点击后方应用）"
                : "已关闭鼠标穿透（悬停歌词可拖动、缩放和调透明度）");
        }
    }

    private void UpdateDesktopLyricsToggleVisual()
    {
        if (DesktopLyricsToggleBtn == null || DesktopLyricsToggleBtnText == null)
            return;

        bool on = IsDesktopLyricsEnabled;
        DesktopLyricsToggleBtnText.Text = on ? "桌面歌词 · 开" : "桌面歌词 · 关";
        if (on)
        {
            DesktopLyricsToggleBtn.Background = BrushGlassPillOnBg;
            DesktopLyricsToggleBtn.BorderBrush = BrushGlassPillOnBorder;
            DesktopLyricsToggleBtnText.Foreground = Brushes.White;
            DesktopLyricsToggleBtn.ToolTip = "桌面顶层歌词：已开启（支持随时悬浮显示，点击关闭）";
        }
        else
        {
            DesktopLyricsToggleBtn.Background = BrushGlassPillOffBg;
            DesktopLyricsToggleBtn.BorderBrush = BrushGlassPillOffBorder;
            DesktopLyricsToggleBtnText.Foreground = BrushGlassPillOffFg;
            DesktopLyricsToggleBtn.ToolTip = "桌面顶层歌词：已关闭（点击开启，不最小化也可悬浮显示）";
        }

        if (DesktopLyricsLockBtn != null && DesktopLyricsLockBtnText != null)
        {
            DesktopLyricsLockBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            bool lockOn = _settings.DesktopLyricsClickThrough;
            DesktopLyricsLockBtnText.Text = lockOn ? "鼠标穿透 · 开" : "鼠标穿透 · 关";
            if (lockOn)
            {
                DesktopLyricsLockBtn.Background = BrushGlassPillOnBg;
                DesktopLyricsLockBtn.BorderBrush = BrushGlassPillOnBorder;
                DesktopLyricsLockBtnText.Foreground = Brushes.White;
                DesktopLyricsLockBtn.ToolTip = "鼠标穿透已开启：歌词纯悬浮显示，鼠标可直接操作后方应用（点击关闭以调整位置/大小）";
            }
            else
            {
                DesktopLyricsLockBtn.Background = BrushGlassPillOffBg;
                DesktopLyricsLockBtn.BorderBrush = BrushGlassPillOffBorder;
                DesktopLyricsLockBtnText.Foreground = BrushGlassPillOffFg;
                DesktopLyricsLockBtn.ToolTip = "鼠标穿透已关闭：悬停歌词可调整大小/透明度/翻译（点击开启纯悬浮穿透）";
            }
        }
    }

    private void ShowDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
        {
            _desktopLyricsWindow.EnsureTopmostNoActivate();
            return;
        }

        if (_desktopLyricsWindow == null)
        {
            _desktopLyricsWindow = new DesktopLyricsWindow();
            _desktopLyricsWindow.PrevRequested += () => PrevBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.PlayPauseRequested += () => PlayPauseBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.NextRequested += () => NextBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.TranslateToggleRequested += () => LyricsTranslationBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.RomajiToggleRequested += () => LyricsRomajiBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.ClickThroughRequested += () => SetDesktopLyricsClickThrough(true, showToast: false);
            _desktopLyricsWindow.TopmostToggleRequested += () =>
            {
                _settings.DesktopLyricsTopmost = !_settings.DesktopLyricsTopmost;
                AppSettingsService.SaveAsync(_settings);
                _desktopLyricsWindow?.SetTopmost(_settings.DesktopLyricsTopmost);
                ShowToast(_settings.DesktopLyricsTopmost
                    ? "桌面歌词：已开启全局置顶"
                    : "桌面歌词：已关闭全局置顶（不再覆盖其他窗口）");
            };
            _desktopLyricsWindow.RestoreMainRequested += () =>
            {
                RestoreFromTray();
                _desktopLyricsWindow?.EnsureTopmostNoActivate();
            };
            _desktopLyricsWindow.HideRequested += () =>
            {
                SetDesktopLyricsEnabled(false, showToast: false);
            };
            _desktopLyricsWindow.DisplayRecovered += () =>
            {
                SyncDesktopLyricsContent(reloadList: true);
            };
            _desktopLyricsWindow.ConfigChanged += cfg =>
            {
                _settings.DesktopLyricsStyle = cfg.Style;
                _settings.DesktopLyricsFontSize = cfg.ClassicFontSize;
                _settings.DesktopLyricsImmersiveFontSize = cfg.ImmersiveFontSize;
                _settings.DesktopLyricsOpacity = cfg.Opacity;
                _settings.DesktopLyricsWidth = cfg.ClassicWidth;
                _settings.DesktopLyricsHeight = cfg.ClassicHeight;
                _settings.DesktopLyricsImmersiveWidth = cfg.ImmersiveWidth;
                _settings.DesktopLyricsImmersiveHeight = cfg.ImmersiveHeight;
                _settings.DesktopLyricsLeft = cfg.Left;
                _settings.DesktopLyricsTop = cfg.Top;
                AppSettingsService.SaveAsync(_settings);
            };
        }

        _desktopLyricsWindow.ApplySavedConfig(
            _settings.DesktopLyricsStyle,
            _settings.DesktopLyricsFontSize,
            _settings.DesktopLyricsImmersiveFontSize,
            _settings.DesktopLyricsOpacity,
            _settings.DesktopLyricsWidth,
            _settings.DesktopLyricsHeight,
            _settings.DesktopLyricsImmersiveWidth,
            _settings.DesktopLyricsImmersiveHeight,
            _settings.DesktopLyricsLeft,
            _settings.DesktopLyricsTop,
            _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsClickThrough);

        _desktopLyricsWindow.SetTopmost(_settings.DesktopLyricsTopmost);
        _desktopLyricsWindow.SetPlayState(_player.IsPlaying);
        if (_lyrics.Count == 0 && _player.CurrentTrack is TrackItem curTrack)
            _ = LoadLyricsAsync(curTrack, _playTrackCts?.Token ?? CancellationToken.None);

        _desktopLyricsWindow.Show();
        _desktopLyricsWindow.EnsureTopmostNoActivate();
        SyncDesktopLyricsContent(reloadList: true);
    }

    private void HideDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
            _desktopLyricsWindow.Hide();
    }

    private void SyncDesktopLyricsContent(bool reloadList)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (reloadList)
            _desktopLyricsWindow.SetLyricsList(_lyrics, _player.CurrentTrack);

        bool hasTrans = _lyrics.Any(l => l.HasTranslation);
        bool hasRomaji = _lyrics.Any(l => l.HasRomaji);
        _desktopLyricsWindow.SetTrackFallback(_player.CurrentTrack, hasTrans, hasRomaji);
        _desktopLyricsWindow.SetTranslationState(_settings.ShowLyricsTranslation, hasTrans);
        _desktopLyricsWindow.SetRomajiState(_settings.ShowLyricsRomaji, hasRomaji);
        _desktopLyricIndex = -2;
        UpdateDesktopLyricPosition(_player.Position);
    }

    private void UpdateDesktopLyricPosition(TimeSpan pos)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (_lyrics.Count == 0)
        {
            if (_desktopLyricIndex != -1)
            {
                _desktopLyricIndex = -1;
                _desktopLyricsWindow.UpdateActiveLine(-1, null);
            }
            return;
        }

        int newIndex = LyricTimeline.FindActiveIndex(_lyrics, pos, _desktopLyricIndex);

        if (newIndex == _desktopLyricIndex)
            return;

        _desktopLyricIndex = newIndex;
        _desktopLyricsWindow.UpdateActiveLine(newIndex, newIndex >= 0 ? _lyrics[newIndex] : null);
    }

    private void SyncSidebarPlaylistGroups()
    {
        _createdPlaylists.Clear();
        _favPlaylists.Clear();
        var liked = FindLikedPlaylist();
        foreach (var p in _userPlaylists)
        {
            if (p.IsMine)
            {
                // 「我喜欢的音乐」已独立置顶到侧边栏快捷入口，不再在「创建的歌单」中重复显示
                if (liked != null && p.Id == liked.Id && p.Source == liked.Source)
                    continue;
                _createdPlaylists.Add(p);
            }
            else
            {
                _favPlaylists.Add(p);
            }
        }
        CreatedCountText.Text = _createdPlaylists.Count > 0 ? $"({_createdPlaylists.Count})" : string.Empty;
        FavCountText.Text = _favPlaylists.Count > 0 ? $"({_favPlaylists.Count})" : string.Empty;
        FavPlaylistsSection.Visibility = _favPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncCompactSidebarGroups();
        UpdateHomeQuickTiles();
    }

    private void SyncSidebarAlbumGroup()
    {
        AlbumsCountText.Text = _collectedAlbums.Count > 0 ? $"({_collectedAlbums.Count})" : string.Empty;
        FavAlbumsSection.Visibility = _collectedAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncCompactSidebarGroups();
    }

    private void SyncCompactSidebarGroups()
    {
        if (CompactPlaylistsList != null)
            CompactPlaylistsList.Visibility = _createdGroupOpen ? Visibility.Visible : Visibility.Collapsed;
        if (CompactFavPlaylistsSection != null)
            CompactFavPlaylistsSection.Visibility = _favPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (CompactFavPlaylistsList != null)
            CompactFavPlaylistsList.Visibility = _favGroupOpen ? Visibility.Visible : Visibility.Collapsed;
        if (CompactFavAlbumsSection != null)
            CompactFavAlbumsSection.Visibility = _collectedAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (CompactFavAlbumsList != null)
            CompactFavAlbumsList.Visibility = _albumsGroupOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _createdGroupOpen = true;
    private bool _favGroupOpen = true;
    private bool _albumsGroupOpen = true;

    private void ToggleCreatedHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(CreatedPlaylistsHost, CreatedChevronRotate, ref _createdGroupOpen);

    private void ToggleFavHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavPlaylistsHost, FavChevronRotate, ref _favGroupOpen);

    private void ToggleAlbumsHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavAlbumsHost, AlbumsChevronRotate, ref _albumsGroupOpen);

    // 一组共用一条文字动画。平时跟随上方导航，折叠分组时临时覆盖绑定值。
    public static readonly DependencyProperty LibraryTextOpacityProperty =
        DependencyProperty.RegisterAttached("LibraryTextOpacity", typeof(double), typeof(MainWindow),
            new PropertyMetadata(1.0));

    public static double GetLibraryTextOpacity(DependencyObject target) =>
        (double)target.GetValue(LibraryTextOpacityProperty);

    public static void SetLibraryTextOpacity(DependencyObject target, double value) =>
        target.SetValue(LibraryTextOpacityProperty, value);

    private readonly Dictionary<Border, int> _groupAnimationVersions = [];

    private void ToggleSidebarGroup(Border host, RotateTransform chevronRotate, ref bool isOpen)
    {
        isOpen = !isOpen;
        SyncCompactSidebarGroups();
        bool opening = isOpen;
        if (!opening && IsDescendantOf(_activeExpandedLensTarget, host))
            HideSidebarLens(SidebarLens);

        var list = (ListBox)host.Child;
        bool hidden = host.Visibility == Visibility.Collapsed;
        double startHeight = hidden ? 0 : host.ActualHeight;
        double startOpacity = hidden ? 0 : host.Opacity;
        double startText = hidden ? 0 : GetLibraryTextOpacity(list);
        double targetHeight = 0;
        if (opening)
        {
            host.BeginAnimation(MaxHeightProperty, null);
            host.MaxHeight = double.PositiveInfinity;
            host.Visibility = Visibility.Visible;
            host.Measure(new Size(host.ActualWidth > 10 ? host.ActualWidth : 236, double.PositiveInfinity));
            targetHeight = Math.Max(host.DesiredSize.Height, 1);
        }

        // 延迟段保持当前值，快速反向点击时从正在显示的状态继续。
        int fps = EffectiveAnimationFps;
        DoubleAnimationUsingKeyFrames Transition(double from, double to, int delay, int duration)
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.FromMilliseconds(delay)));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(to, TimeSpan.FromMilliseconds(delay + duration),
                new SineEase { EasingMode = EasingMode.EaseInOut }));
            Timeline.SetDesiredFrameRate(animation, fps);
            return animation;
        }

        int lead = opening ? 0 : (int)Math.Round(105 * startText);
        var height = Transition(startHeight, targetHeight, lead, opening ? 260 : 195);
        int version = _groupAnimationVersions[host] = _groupAnimationVersions.GetValueOrDefault(host) + 1;
        height.Completed += (_, _) =>
        {
            // 已被反向动画替换的时钟仍可能发出完成事件。
            if (_groupAnimationVersions[host] != version) return;
            if (!opening) host.Visibility = Visibility.Collapsed;
            host.BeginAnimation(MaxHeightProperty, null);
            host.BeginAnimation(OpacityProperty, null);
            list.BeginAnimation(LibraryTextOpacityProperty, null);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, SyncLibraryLens);
        };

        chevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            Transition(chevronRotate.Angle, opening ? 0 : -90, 0, 200));
        list.BeginAnimation(LibraryTextOpacityProperty,
            Transition(startText, opening ? 1 : 0, opening ? 65 : 0, opening ? 180 : Math.Max(1, lead)));
        host.BeginAnimation(OpacityProperty,
            Transition(startOpacity, opening ? 1 : 0, lead, opening ? 180 : 165));
        host.BeginAnimation(MaxHeightProperty, height);
    }

    private async void FavPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection || IsPlaylistBatchMode) return;
        if (FavPlaylistsList.SelectedItem is PlaylistItem pl)
        {
            _syncingPlaylistSelection = true;
            try
            {
                UserPlaylistsList.SelectedItem = null;
                FavAlbumsList.SelectedItem = null;
            }
            finally { _syncingPlaylistSelection = false; }
            await OpenPlaylistAsync(pl);
        }
    }

    private async void FavAlbumsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection) return;
        if (FavAlbumsList.SelectedItem is AlbumItem album)
        {
            _syncingPlaylistSelection = true;
            try
            {
                UserPlaylistsList.SelectedItem = null;
                FavPlaylistsList.SelectedItem = null;
            }
            finally { _syncingPlaylistSelection = false; }
            await OpenAlbumAsync(album);
        }
    }

    private bool _glassLayoutQueued;

    private void QueueGlassLayout()
    {
        if (_glassLayoutQueued) return;
        _glassLayoutQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _glassLayoutQueued = false;
            UpdateGlassBackdropRects();
        });
    }

    private void FloatingGlass_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isSidebarAnimating)
        {
            // SizeChanged 在布局完成后触发，只在尺寸实际变化时同步取景，避免持续请求渲染。
            double w = RootGrid.ActualWidth;
            double h = RootGrid.ActualHeight;
            if (w <= 1 || h <= 1) return;
            if (sender == UnifiedSidebar)
            {
                if (_activeExpandedLensTarget is { ActualWidth: > 1 } selected)
                    SidebarLens.Width = SidebarLensWidth(selected.ActualWidth);
                SyncPanelGlassViewbox(UnifiedSidebar, SidebarGlassClipHost, SidebarGlassClip, SidebarGlassPrevBrush, SidebarGlassCurrBrush, w, h);
                SyncLiveViewportGlassBrush(UnifiedSidebar, SidebarLiveBackdrop, SidebarLiveBrush);
            }
            else
            {
                SyncPanelGlassViewbox(TopPlayerBarBorder, PlayerPillGlassClipHost, PlayerPillGlassClip, PlayerPillAmbientPrevBrush, PlayerPillAmbientCurrBrush, w, h);
                SyncLiveViewportGlassBrush(PlayerPillLiveRefractHost, PlayerPillLiveBackdrop, PlayerPillLiveBrush, pad: 20.0);
            }
            return;
        }
        QueueGlassLayout();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RecordNormalWindowBoundsIfValid();
        UpdateFullscreenProportions();
        UpdateTopBarCompactLayout();
        QueueGlassLayout();
    }

    private LiquidGlassSnapshots? _currentGlassSnapshots;
    private System.Windows.Media.Imaging.BitmapSource? _lastCoverSourceForGlass;
    private LiquidGlassRefractionEffect? _pillRefractionEffect;
    private bool _pillHover;

    private void SyncPillOpticsSize()
    {
        if (_pillRefractionEffect is not { } fx || PlayerPillLiveRefractHost is not { } host ||
            host.ActualWidth <= 1 || host.ActualHeight <= 1) return;
        var dpi = VisualTreeHelper.GetDpi(host);
        var size = new Point(host.ActualWidth * dpi.DpiScaleX, host.ActualHeight * dpi.DpiScaleY);
        if (fx.ControlSize != size) fx.ControlSize = size;
        fx.CornerRadius = Math.Min(size.Y * 0.5, PlayerPillGlassClip.RadiusY * dpi.DpiScaleY);
        fx.BevelWidth = (_settings.CrystalGlassMode ? 19.5 : 18.0) * dpi.DpiScaleY;
    }

    private void ApplyPillOptics()
    {
        if (!RenderCapability.IsPixelShaderVersionSupported(3, 0)) return;
        if (_pillRefractionEffect == null)
        {
            _pillRefractionEffect = new LiquidGlassRefractionEffect();
            TopPlayerBarBorder.AddHandler(Mouse.MouseMoveEvent, new MouseEventHandler(PillPointerMoved), true);
            TopPlayerBarBorder.MouseLeave += PillPointerLeft;
        }
        var fx = _pillRefractionEffect;
        bool crystal = _settings.CrystalGlassMode;
        var (bend, split, rim, color) = _settings.ThemePreset switch
        {
            "PureBlack" => (0.046, 0.008, 0.20, 1.09),
            "Carbon" => (0.049, 0.009, 0.26, 1.12),
            _ when IsCurrentThemeLight => (0.052, 0.011, 0.38, 1.14),
            _ => (0.051, 0.010, 0.28, 1.11)
        };
        fx.RefractionStrength = bend * (crystal ? 1.12 : 1);
        fx.ChromaticAberration = split * (crystal ? 1.09 : 1);
        fx.RimHighlightStrength = rim * (crystal ? 1.08 : 1);
        fx.VibrancyBoost = color + (crystal ? 0.025 : 0);
        SyncPillOpticsSize();
        PlayerPillLiveRefractHost.Effect = fx;
        if (TopPlayerBarBorder.IsMouseOver) UpdatePillPointer(Mouse.GetPosition(PlayerPillLiveRefractHost));
    }

    private void PillPointerMoved(object sender, MouseEventArgs e)
    {
        if (TopPlayerBarBorder.IsMouseOver) UpdatePillPointer(e.GetPosition(PlayerPillLiveRefractHost));
    }

    private void UpdatePillPointer(Point position)
    {
        var host = PlayerPillLiveRefractHost;
        if (_pillRefractionEffect is not { } fx || host.ActualWidth <= 1 || host.ActualHeight <= 1) return;
        var uv = new Point(Math.Clamp(position.X / host.ActualWidth, 0, 1),
                           Math.Clamp(position.Y / host.ActualHeight, 0, 1));
        if (fx.MouseUv != uv) fx.MouseUv = uv;
        FadePillGlow(true);
    }

    private void PillPointerLeft(object sender, MouseEventArgs e) => FadePillGlow(false);

    private void FadePillGlow(bool hover)
    {
        if (_pillHover == hover || _pillRefractionEffect is not { } fx) return;
        _pillHover = hover;
        double start = fx.HoverGlowStrength;
        double end = hover ? 1 : 0;
        fx.HoverGlowStrength = end;
        fx.BeginAnimation(LiquidGlassRefractionEffect.HoverGlowStrengthProperty,
            new DoubleAnimation(start, end, TimeSpan.FromMilliseconds(hover ? 145 : 245))
            {
                EasingFunction = SharedEaseOutCubic,
                FillBehavior = FillBehavior.Stop
            });
    }

    private void DetachPillOptics()
    {
        if (_pillRefractionEffect is not { } fx) return;
        TopPlayerBarBorder.RemoveHandler(Mouse.MouseMoveEvent, new MouseEventHandler(PillPointerMoved));
        TopPlayerBarBorder.MouseLeave -= PillPointerLeft;
        PlayerPillLiveRefractHost.Effect = null;
        fx.BeginAnimation(LiquidGlassRefractionEffect.HoverGlowStrengthProperty, null);
        _pillHover = false;
        _pillRefractionEffect = null;
    }

    private int _glassRenderGeneration;

    private bool IsCurrentThemeLight => _settings.ThemePreset is "Porcelain" or "RosePaper" or "WarmSand";
    private string NormalizedGlassIntensity => _settings.GlassIntensity switch
    {
        "Standard" => "Standard",
        "High" or "Strong" => "High",
        _ => "Off"
    };

    private System.Windows.Media.Effects.BlurEffect? _pillLiveBlurEffect;
    private System.Windows.Media.Effects.BlurEffect? _sidebarLiveBlurEffect;
    private System.Windows.Media.Effects.BlurEffect? _railLiveBlurEffect;

    /// <summary>
    /// 统一管理实时 VisualBrush + BlurEffect + 边缘折射 ShaderEffect 的挂载与彻底释放：
    /// High（强）档在侧边栏伸缩时也保持实时采样；Standard / Off 档全部置空 Visual 与 Effect，零滚动 GPU 开销。
    /// </summary>
    private void SetLiveVisualBrushActive(bool active)
    {
        if (active && IsActive && !_isReallyExiting && !_isLyricsViewOpen &&
            !_mainVisualsSuspended && !_isInLowPowerBackground && NormalizedGlassIntensity == "High")
        {
            _pillLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = 11.5, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            _sidebarLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = 15.0, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            _railLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = 15.0, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            if (PlayerPillLiveBrush != null) PlayerPillLiveBrush.Visual = MainViewportLayer;
            if (PlayerPillLiveBackdrop != null)
            {
                PlayerPillLiveBackdrop.Effect = _pillLiveBlurEffect;
                PlayerPillLiveBackdrop.Visibility = Visibility.Visible;
            }
            ApplyPillOptics();

            bool rail = _isSidebarCollapsed && !_isSidebarAnimating;
            if (SidebarLiveBrush != null) SidebarLiveBrush.Visual = rail ? null : MainViewportLayer;
            if (SidebarLiveBackdrop != null)
            {
                SidebarLiveBackdrop.Effect = _sidebarLiveBlurEffect;
                SidebarLiveBackdrop.Visibility = Visibility.Visible;
            }

            if (CollapsedRailLiveBrush != null) CollapsedRailLiveBrush.Visual = rail ? MainViewportLayer : null;
            if (CollapsedRailLiveBackdrop != null)
            {
                CollapsedRailLiveBackdrop.Effect = _railLiveBlurEffect;
                CollapsedRailLiveBackdrop.Visibility = Visibility.Visible;
            }
        }
        else
        {
            if (PlayerPillLiveBrush != null) PlayerPillLiveBrush.Visual = null;
            if (PlayerPillLiveBackdrop != null)
            {
                PlayerPillLiveBackdrop.Effect = null;
                PlayerPillLiveBackdrop.Visibility = Visibility.Collapsed;
            }
            DetachPillOptics();

            if (SidebarLiveBrush != null) SidebarLiveBrush.Visual = null;
            if (SidebarLiveBackdrop != null)
            {
                SidebarLiveBackdrop.Effect = null;
                SidebarLiveBackdrop.Visibility = Visibility.Collapsed;
            }

            if (CollapsedRailLiveBrush != null) CollapsedRailLiveBrush.Visual = null;
            if (CollapsedRailLiveBackdrop != null)
            {
                CollapsedRailLiveBackdrop.Effect = null;
                CollapsedRailLiveBackdrop.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// 同步所有液态毛玻璃面板坐标：
    /// 1) 侧边栏、窄栏、底栏、搜索框、待播清单与设置弹窗使用相对 RootGrid 的归一化 Viewbox 裁剪（零实时模糊）；
    /// 2) 底部悬浮播放胶囊与侧边栏同步实时采样背后 MainViewportLayer 滚动内容。
    /// </summary>
    private void UpdateGlassBackdropRects()
    {
        try
        {
            double rootW = RootGrid?.ActualWidth ?? 0;
            double rootH = RootGrid?.ActualHeight ?? 0;
            if (rootW <= 1 || rootH <= 1)
                return;

            SyncPanelGlassViewbox(UnifiedSidebar, SidebarGlassClipHost, SidebarGlassClip, SidebarGlassPrevBrush, SidebarGlassCurrBrush, rootW, rootH);
            SyncPanelGlassViewbox(CollapsedRailBorder, CollapsedRailGlassClipHost, CollapsedRailGlassClip, CollapsedRailGlassPrevBrush, CollapsedRailGlassCurrBrush, rootW, rootH);
            SyncPanelGlassViewbox(TopPlayerBarBorder, PlayerPillGlassClipHost, PlayerPillGlassClip, PlayerPillAmbientPrevBrush, PlayerPillAmbientCurrBrush, rootW, rootH);
            SyncPanelGlassViewbox(SearchBarBorder, SearchGlassClipHost, SearchGlassClip, SearchGlassPrevBrush, SearchGlassCurrBrush, rootW, rootH);
            SyncPanelGlassViewbox(SettingsCardBorder, SettingsGlassClipHost, SettingsGlassClip, SettingsGlassPrevBrush, SettingsGlassCurrBrush, rootW, rootH);
            SyncPanelGlassViewbox(QueuePanel, QueueGlassClipHost, QueueGlassClip, QueueGlassPrevBrush, QueueGlassCurrBrush, rootW, rootH);

            // 侧边栏、折叠窄栏与底部播放栏：统一实时采样背后 MainViewportLayer（滑动卡片/歌单封面实时虚化透出）
            SyncLiveViewportGlassBrush(UnifiedSidebar, SidebarLiveBackdrop, SidebarLiveBrush, pad: 24.0);
            SyncLiveViewportGlassBrush(CollapsedRailBorder, CollapsedRailLiveBackdrop, CollapsedRailLiveBrush, pad: 24.0);
            SyncLiveViewportGlassBrush(PlayerPillLiveRefractHost, PlayerPillLiveBackdrop, PlayerPillLiveBrush, pad: 20.0);

            SyncPillOpticsSize();
        }
        catch { }
    }

    private void SyncLiveViewportGlassBrush(FrameworkElement? panel, UIElement? liveBackdrop, VisualBrush? liveBrush, double pad = 24.0)
    {
        if (panel == null || !panel.IsVisible)
            return;
        double pw = panel.ActualWidth;
        double ph = panel.ActualHeight;
        if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 1 ||
            double.IsNaN(ph) || double.IsInfinity(ph) || ph <= 1)
            return;
        if (liveBackdrop == null || liveBackdrop.Visibility != Visibility.Visible || liveBrush == null)
            return;
        if (MainViewportLayer == null)
            return;
        double vw = MainViewportLayer.ActualWidth;
        double vh = MainViewportLayer.ActualHeight;
        if (double.IsNaN(vw) || double.IsInfinity(vw) || vw <= 1 ||
            double.IsNaN(vh) || double.IsInfinity(vh) || vh <= 1)
            return;

        Point p = panel.TranslatePoint(new Point(0, 0), MainViewportLayer);
        if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y))
            return;

        var vb = new Rect(p.X - pad, p.Y - pad, pw + pad * 2, ph + pad * 2);
        if (vb.Width <= 0 || vb.Height <= 0 || double.IsNaN(vb.Width) || double.IsNaN(vb.Height))
            return;

        if (liveBrush.Viewbox != vb)
            liveBrush.Viewbox = vb;
    }

    private void SyncPanelGlassViewbox(
        FrameworkElement? panel,
        FrameworkElement? clipHost,
        RectangleGeometry? clipRect,
        ImageBrush? prevBrush,
        ImageBrush? currBrush,
        double rootW,
        double rootH)
    {
        if (panel == null || !panel.IsVisible)
            return;
        double pw = panel.ActualWidth;
        double ph = panel.ActualHeight;
        if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 1 ||
            double.IsNaN(ph) || double.IsInfinity(ph) || ph <= 1 ||
            double.IsNaN(rootW) || double.IsInfinity(rootW) || rootW <= 1 ||
            double.IsNaN(rootH) || double.IsInfinity(rootH) || rootH <= 1)
            return;

        if (clipHost != null && clipRect != null &&
            !double.IsNaN(clipHost.ActualWidth) && clipHost.ActualWidth > 0 &&
            !double.IsNaN(clipHost.ActualHeight) && clipHost.ActualHeight > 0)
        {
            var rect = new Rect(0, 0, clipHost.ActualWidth, clipHost.ActualHeight);
            if (clipRect.Rect != rect)
                clipRect.Rect = rect;
        }

        if (prevBrush == null || currBrush == null)
            return;

        Point topLeft = panel.TranslatePoint(new Point(0, 0), RootGrid);
        if (double.IsNaN(topLeft.X) || double.IsInfinity(topLeft.X) ||
            double.IsNaN(topLeft.Y) || double.IsInfinity(topLeft.Y))
            return;

        double x = Math.Clamp(topLeft.X / rootW, 0.0, 0.99);
        double y = Math.Clamp(topLeft.Y / rootH, 0.0, 0.99);
        double w = Math.Clamp(pw / rootW, 0.01, 1.0 - x);
        double h = Math.Clamp(ph / rootH, 0.01, 1.0 - y);
        var vb = new Rect(x, y, w, h);

        if (prevBrush.Viewbox != vb) prevBrush.Viewbox = vb;
        if (currBrush.Viewbox != vb) currBrush.Viewbox = vb;
    }

    /// <summary>
    /// 玻璃材质三件套（深浅主题差异化适配）：
    /// - 深色系：低不透明度暗底 + 1px 纵向三段式白色发丝/顶部 Inset 高光边框（22% -> 10%@5% -> 4%）；
    /// - 浅色系：高明度柔白底（#C8FFFFFF 等）+ 极淡深色发丝边框，防止浅色模式下玻璃发灰、黑字发虚。
    /// </summary>
    private void ApplyGlassMaterialStyling()
    {
        if (SidebarGlassTint == null || PlayerPillGlassTint == null)
            return;

        string intensity = NormalizedGlassIntensity;
        bool isOff = intensity == "Off";
        bool isStrong = intensity == "High";
        bool isLight = IsCurrentThemeLight;
        bool isWarmSand = _settings.ThemePreset == "WarmSand";
        bool isPureBlack = _settings.ThemePreset == "PureBlack";
        bool isCarbon = _settings.ThemePreset == "Carbon";
        bool isCrystal = _settings.CrystalGlassMode;

        // 按三档画质挂载或彻底卸载实时 VisualBrush / BlurEffect / 折射 ShaderEffect
        SetLiveVisualBrushActive(isStrong);
        // 标准档没有实时模糊，适度保留主题底板遮蔽，防止底层未模糊的列表文字透上来干扰阅读；
        // 强档由实时 BlurEffect 柔和虚化底层内容，底板仅作边缘防渗色。
        if (isOff)
        {
            SidebarBaseLayer.Visibility = CollapsedRailBaseLayer.Visibility = Visibility.Collapsed;
            PillBaseLayer.Opacity = 0.0;
        }
        else if (isStrong)
        {
            SidebarBaseLayer.Visibility = CollapsedRailBaseLayer.Visibility = Visibility.Visible;
            SidebarBaseLayer.Opacity = CollapsedRailBaseLayer.Opacity = 1.0;
            PillBaseLayer.Opacity = 1.0;
        }
        else
        {
            // 标准档：底板柔和遮蔽未模糊文字，既保留顶部封面氛围/柔光，又确保任何主题下字迹 100% 清晰
            double stdBaseOp = isCrystal ? 0.80 : 0.90;
            SidebarBaseLayer.Visibility = CollapsedRailBaseLayer.Visibility = Visibility.Visible;
            SidebarBaseLayer.Opacity = CollapsedRailBaseLayer.Opacity = stdBaseOp;
            PillBaseLayer.Opacity = isCrystal ? 0.84 : 0.92;
        }

        // 彻底关闭面板内部顶部白块覆盖层，避免左上角出现突兀发白块
        if (PlayerPillTopHighlight != null) PlayerPillTopHighlight.Visibility = Visibility.Collapsed;
        if (SidebarTopHighlight != null) SidebarTopHighlight.Visibility = Visibility.Collapsed;
        if (CollapsedRailTopHighlight != null) CollapsedRailTopHighlight.Visibility = Visibility.Collapsed;

        // 无玻璃（纯质苹果风）专属分支：纯色层级 + 极细 1px 发丝边界 + 柔和中性投影，彻底去除假玻璃内高光与紫调阴影
        if (isOff)
        {
            SetGlassLayersVisible(false);
            if (PlayerPillInnerSpecular != null) PlayerPillInnerSpecular.Visibility = Visibility.Collapsed;
            if (SearchBarInnerSpecular != null) SearchBarInnerSpecular.Visibility = Visibility.Collapsed;
            if (TopRightControlsInnerSpecular != null) TopRightControlsInnerSpecular.Visibility = Visibility.Collapsed;

            if (isLight)
            {
                Color sidebarCol = isWarmSand ? Color.FromRgb(242, 239, 233) : Color.FromRgb(245, 245, 247);
                Color pillCol = isWarmSand ? Color.FromRgb(252, 251, 248) : Color.FromRgb(255, 255, 255);
                Color searchCol = isWarmSand ? Color.FromRgb(239, 236, 229) : Color.FromRgb(242, 242, 245);
                Color queueCol = isWarmSand ? Color.FromRgb(250, 248, 245) : Color.FromRgb(255, 255, 255);
                var hairline = FreezeBrush(isWarmSand ? Color.FromArgb(24, 48, 36, 24) : Color.FromArgb(20, 0, 0, 0));
                var pillBorder = FreezeBrush(isWarmSand ? Color.FromArgb(28, 48, 36, 24) : Color.FromArgb(24, 0, 0, 0));

                SidebarGlassTint.Background = FreezeBrush(sidebarCol);
                PlayerPillGlassTint.Background = FreezeBrush(pillCol);
                if (SearchGlassTint != null) SearchGlassTint.Background = FreezeBrush(searchCol);
                if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(queueCol);
                if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(queueCol);

                if (UnifiedSidebar != null) UnifiedSidebar.BorderBrush = hairline;
                if (CollapsedRailBorder != null) CollapsedRailBorder.BorderBrush = hairline;
                if (TopPlayerBarBorder != null) TopPlayerBarBorder.BorderBrush = pillBorder;
                if (SearchBarBorder != null) SearchBarBorder.BorderBrush = hairline;
                if (QueuePanel != null) QueuePanel.BorderBrush = hairline;
                if (SettingsCardBorder != null) SettingsCardBorder.BorderBrush = hairline;
                if (TopRightControlsBorder != null)
                {
                    TopRightControlsBorder.Background = FreezeBrush(sidebarCol);
                    TopRightControlsBorder.BorderBrush = hairline;
                }

                if (PlayerPillShadowBorder != null) PlayerPillShadowBorder.Background = FreezeBrush(pillCol);
                if (PlayerPillShadowEffect != null) { PlayerPillShadowEffect.BlurRadius = 22; PlayerPillShadowEffect.ShadowDepth = 4; PlayerPillShadowEffect.Direction = 270; PlayerPillShadowEffect.Opacity = 0.08; PlayerPillShadowEffect.Color = Colors.Black; }
                if (SearchBarShadowBorder != null) SearchBarShadowBorder.Visibility = Visibility.Collapsed;
                if (TopRightControlsShadowBorder != null) TopRightControlsShadowBorder.Visibility = Visibility.Collapsed;
            }
            else
            {
                Color sidebarCol = isPureBlack ? Color.FromRgb(17, 17, 19) : Color.FromRgb(36, 36, 38);
                Color pillCol = isPureBlack ? Color.FromRgb(24, 24, 27) : Color.FromRgb(44, 44, 46);
                Color searchCol = isPureBlack ? Color.FromRgb(22, 22, 25) : Color.FromRgb(42, 42, 45);
                Color queueCol = isPureBlack ? Color.FromRgb(18, 18, 20) : Color.FromRgb(34, 34, 37);
                var hairline = FreezeBrush(Color.FromArgb(26, 255, 255, 255));
                var pillBorder = FreezeBrush(Color.FromArgb(32, 255, 255, 255));

                SidebarGlassTint.Background = FreezeBrush(sidebarCol);
                PlayerPillGlassTint.Background = FreezeBrush(pillCol);
                if (SearchGlassTint != null) SearchGlassTint.Background = FreezeBrush(searchCol);
                if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(queueCol);
                if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(queueCol);

                if (UnifiedSidebar != null) UnifiedSidebar.BorderBrush = hairline;
                if (CollapsedRailBorder != null) CollapsedRailBorder.BorderBrush = hairline;
                if (TopPlayerBarBorder != null) TopPlayerBarBorder.BorderBrush = pillBorder;
                if (SearchBarBorder != null) SearchBarBorder.BorderBrush = hairline;
                if (QueuePanel != null) QueuePanel.BorderBrush = hairline;
                if (SettingsCardBorder != null) SettingsCardBorder.BorderBrush = hairline;
                if (TopRightControlsBorder != null)
                {
                    TopRightControlsBorder.Background = FreezeBrush(searchCol);
                    TopRightControlsBorder.BorderBrush = hairline;
                }

                if (PlayerPillShadowBorder != null) PlayerPillShadowBorder.Background = FreezeBrush(isPureBlack ? Color.FromRgb(6, 6, 8) : Color.FromRgb(14, 14, 16));
                if (PlayerPillShadowEffect != null) { PlayerPillShadowEffect.BlurRadius = 24; PlayerPillShadowEffect.ShadowDepth = 6; PlayerPillShadowEffect.Direction = 270; PlayerPillShadowEffect.Opacity = 0.36; PlayerPillShadowEffect.Color = Colors.Black; }
                if (SearchBarShadowBorder != null) SearchBarShadowBorder.Visibility = Visibility.Collapsed;
                if (TopRightControlsShadowBorder != null) TopRightControlsShadowBorder.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // 浅色模式专属：极细腻 1px 玻璃边缘轮廓（外细灰 #14000000 + 内柔白菲涅尔细框，绝不泛白成块）
        if (isLight)
        {
            var outerCrisp = FreezeBrush(Color.FromArgb(0x20, 46, 48, 76));
            var innerSpecular = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0xCE, 255, 255, 255), 0.00),
                    new(Color.FromArgb(0x22, 255, 255, 255), 0.45),
                    new(Color.FromArgb(0x84, 255, 255, 255), 1.00)
                },
                new Point(0, 0), new Point(1, 1));
            innerSpecular.Freeze();

            Color topCol = isWarmSand ? Color.FromArgb(0xCC, 252, 251, 248) : Color.FromArgb(0xCC, 255, 255, 255);
            Color botCol = isWarmSand ? Color.FromArgb(0xAD, 252, 251, 248) : Color.FromArgb(0xAD, 255, 255, 255);
            var creamyWhiteGrad = new LinearGradientBrush(topCol, botCol, new Point(0, 0), new Point(0, 1));
            creamyWhiteGrad.Freeze();

            if (TopPlayerBarBorder != null) TopPlayerBarBorder.BorderBrush = outerCrisp;
            if (SearchBarBorder != null) SearchBarBorder.BorderBrush = outerCrisp;
            if (TopRightControlsBorder != null)
            {
                TopRightControlsBorder.BorderBrush = outerCrisp;
                TopRightControlsBorder.Background = creamyWhiteGrad;
            }

            if (PlayerPillInnerSpecular != null) { PlayerPillInnerSpecular.BorderBrush = innerSpecular; PlayerPillInnerSpecular.Visibility = Visibility.Visible; }
            if (SearchBarInnerSpecular != null) { SearchBarInnerSpecular.BorderBrush = innerSpecular; SearchBarInnerSpecular.Visibility = Visibility.Visible; }
            if (TopRightControlsInnerSpecular != null) { TopRightControlsInnerSpecular.BorderBrush = innerSpecular; TopRightControlsInnerSpecular.Visibility = Visibility.Visible; }

            if (PlayerPillShadowBorder != null)
                PlayerPillShadowBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSurfaceBrush");
            if (PlayerPillShadowEffect != null) { PlayerPillShadowEffect.BlurRadius = 26; PlayerPillShadowEffect.ShadowDepth = 6; PlayerPillShadowEffect.Direction = 270; PlayerPillShadowEffect.Opacity = 0.14; PlayerPillShadowEffect.Color = Color.FromRgb(46, 44, 81); }
            if (SearchBarShadowBorder != null) SearchBarShadowBorder.Visibility = Visibility.Visible;
            if (SearchBarShadowEffect != null) { SearchBarShadowEffect.BlurRadius = 26; SearchBarShadowEffect.ShadowDepth = 6; SearchBarShadowEffect.Direction = 270; SearchBarShadowEffect.Opacity = 0.14; SearchBarShadowEffect.Color = Color.FromRgb(46, 44, 81); }
            if (TopRightControlsShadowBorder != null) TopRightControlsShadowBorder.Visibility = Visibility.Visible;
            if (TopRightControlsShadowEffect != null) { TopRightControlsShadowEffect.BlurRadius = 26; TopRightControlsShadowEffect.ShadowDepth = 6; TopRightControlsShadowEffect.Direction = 270; TopRightControlsShadowEffect.Opacity = 0.14; TopRightControlsShadowEffect.Color = Color.FromRgb(46, 44, 81); }
        }
        else
        {
            if (PlayerPillInnerSpecular != null) PlayerPillInnerSpecular.Visibility = Visibility.Collapsed;
            if (SearchBarInnerSpecular != null) SearchBarInnerSpecular.Visibility = Visibility.Collapsed;
            if (TopRightControlsInnerSpecular != null) TopRightControlsInnerSpecular.Visibility = Visibility.Collapsed;
            if (SearchBarShadowBorder != null) SearchBarShadowBorder.Visibility = Visibility.Collapsed;
            if (TopRightControlsShadowBorder != null) TopRightControlsShadowBorder.Visibility = Visibility.Collapsed;
            if (TopRightControlsBorder != null)
            {
                TopRightControlsBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSettingsBgBrush");
                TopRightControlsBorder.SetResourceReference(Border.BorderBrushProperty, "ThemeBorderBrush");
            }
            if (PlayerPillShadowBorder != null)
            {
                PlayerPillShadowBorder.Background = FreezeBrush(isPureBlack ? Color.FromRgb(4, 4, 6) : Color.FromRgb(16, 16, 18));
            }
            if (PlayerPillShadowEffect != null) { PlayerPillShadowEffect.BlurRadius = 26; PlayerPillShadowEffect.ShadowDepth = 7; PlayerPillShadowEffect.Direction = 270; PlayerPillShadowEffect.Opacity = isPureBlack ? 0.42 : 0.34; PlayerPillShadowEffect.Color = Colors.Black; }
        }

        // 1) 1px 丝滑抗锯齿玻璃发丝棱边
        LinearGradientBrush borderBrush;
        if (isLight)
        {
            byte topA = isStrong ? (byte)36 : (byte)28;
            byte midA = isStrong ? (byte)18 : (byte)14;
            byte botA = isStrong ? (byte)24 : (byte)18;
            Color c = isWarmSand ? Color.FromRgb(75, 48, 25) : Color.FromRgb(52, 54, 89);
            borderBrush = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(topA, c.R, c.G, c.B), 0.00),
                    new(Color.FromArgb(midA, c.R, c.G, c.B), 0.05),
                    new(Color.FromArgb(botA, c.R, c.G, c.B), 1.00)
                },
                new Point(0, 0), new Point(0, 1));
        }
        else
        {
            byte rimTop = isCrystal ? (isPureBlack ? (byte)56 : (byte)68) : (isPureBlack ? (byte)46 : (byte)56);
            byte rimShoulder = isPureBlack ? (byte)20 : (byte)26;
            byte rimMid = isPureBlack ? (byte)14 : (byte)18;
            byte rimLower = isPureBlack ? (byte)17 : (byte)22;
            byte rimBot = isPureBlack ? (byte)26 : (byte)32;
            var rim = new GradientStopCollection
            {
                new(Color.FromArgb(rimTop, 255, 255, 255), 0.00),
                new(Color.FromArgb(rimShoulder, 255, 255, 255), 0.16),
                new(Color.FromArgb(rimMid, 255, 255, 255), 0.54),
                new(Color.FromArgb(rimLower, 255, 255, 255), 0.85),
                new(Color.FromArgb(rimBot, 255, 255, 255), 1.00)
            };
            borderBrush = new LinearGradientBrush(rim, new Point(0, 0), new Point(0, 1))
                { Opacity = isOff ? 0.48 : isStrong ? 1.0 : 0.88 };
            if (!isOff)
            {
                byte innerTop = isCrystal ? (isPureBlack ? (byte)20 : (byte)24) : (isPureBlack ? (byte)14 : (byte)18);
                var inner = new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(innerTop, 255, 255, 255), 0.00),
                    new(Color.FromArgb(0, 255, 255, 255), 0.24),
                    new(Color.FromArgb(0, 255, 255, 255), 1.00)
                }, new Point(0, 0), new Point(0, 1));
                inner.Freeze();
                foreach (var edge in new[] { PlayerPillInnerSpecular, SearchBarInnerSpecular, TopRightControlsInnerSpecular })
                {
                    if (edge == null) continue;
                    edge.BorderBrush = inner;
                    edge.Visibility = Visibility.Visible;
                }
                if (TopRightControlsBorder != null) TopRightControlsBorder.BorderBrush = borderBrush;
            }
        }
        borderBrush.Freeze();

        if (UnifiedSidebar != null) UnifiedSidebar.BorderBrush = borderBrush;
        if (CollapsedRailBorder != null) CollapsedRailBorder.BorderBrush = borderBrush;
        if (!isLight && TopPlayerBarBorder != null) TopPlayerBarBorder.BorderBrush = borderBrush;
        bool opticalRim = isStrong && RenderCapability.IsPixelShaderVersionSupported(3, 0);
        if (PlayerPillInnerSpecular != null) PlayerPillInnerSpecular.Opacity = opticalRim ? 0.58 : 1.0;
        if (opticalRim && TopPlayerBarBorder?.BorderBrush is Brush outline)
        {
            var softer = outline.CloneCurrentValue();
            softer.Opacity *= 0.72;
            softer.Freeze();
            TopPlayerBarBorder.BorderBrush = softer;
        }
        if (!isLight && SearchBarBorder != null) SearchBarBorder.BorderBrush = borderBrush;
        if (QueuePanel != null) QueuePanel.BorderBrush = borderBrush;
        if (SettingsCardBorder != null) SettingsCardBorder.BorderBrush = borderBrush;

        // 2) 各面板玻璃底色（支持高透水晶玻璃开关与标准/强档差异化可读性优化）
        if (isOff)
        {
            SetGlassLayersVisible(false);
            if (isLight)
            {
                Color baseCol = isWarmSand ? Color.FromRgb(250, 249, 246) : Color.FromRgb(255, 255, 255);
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(242, baseCol.R, baseCol.G, baseCol.B));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(245, baseCol.R, baseCol.G, baseCol.B));
                if (SearchGlassTint != null) SearchGlassTint.Background = FreezeBrush(Color.FromArgb(228, baseCol.R, baseCol.G, baseCol.B));
                if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(250, baseCol.R, baseCol.G, baseCol.B));
                if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(252, baseCol.R, baseCol.G, baseCol.B));
            }
            else
            {
                Color baseCol = isPureBlack ? Color.FromRgb(14, 14, 16) : isCarbon ? Color.FromRgb(30, 30, 33) : Color.FromRgb(28, 28, 32);
                SidebarGlassTint.Background = FreezeBrush(Color.FromArgb(236, baseCol.R, baseCol.G, baseCol.B));
                PlayerPillGlassTint.Background = FreezeBrush(Color.FromArgb(240, baseCol.R, baseCol.G, baseCol.B));
                if (SearchGlassTint != null) SearchGlassTint.Background = FreezeBrush(Color.FromArgb(210, baseCol.R, baseCol.G, baseCol.B));
                if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(248, baseCol.R, baseCol.G, baseCol.B));
                if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(250, baseCol.R, baseCol.G, baseCol.B));
            }
            return;
        }

        SetGlassLayersVisible(_settings.CoverAmbientOnHome);
        double opScale = Math.Clamp(_settings.GlassOpacity, 0.20, 1.0);
        static byte ScaleAlpha(byte a, double scale) => (byte)Math.Clamp((int)Math.Round(a * scale), 10, 255);

        LinearGradientBrush Material(Color tint, byte alpha)
        {
            Color Stop(int delta, int lift)
            {
                byte Channel(byte c) => (byte)Math.Clamp(c + lift, 0, 255);
                return Color.FromArgb(ScaleAlpha((byte)Math.Clamp(alpha + delta, 0, 255), opScale),
                    Channel(tint.R), Channel(tint.G), Channel(tint.B));
            }
            var stops = isLight ? new GradientStopCollection
            {
                new(Stop(20, 3), 0.00),
                new(Stop(2, 1), 0.28),
                new(Stop(-8, 0), 0.68),
                new(Stop(10, 2), 1.00)
            } : isCrystal ? new GradientStopCollection
            {
                // 高透水晶玻璃：微亮烟熏水晶膜（不压暗背后彩色封面）
                new(Stop(12, 22), 0.00),
                new(Stop(2, 6), 0.22),
                new(Stop(-8, -4), 0.60),
                new(Stop(6, 12), 1.00)
            } : new GradientStopCollection
            {
                // 稳重雾面玻璃：克制垂向微反光，文字对比清晰锐利
                new(Stop(10, 10), 0.00),
                new(Stop(2, 3), 0.24),
                new(Stop(-6, 0), 0.64),
                new(Stop(4, 4), 1.00)
            };
            var endPoint = isLight ? new Point(0.85, 1) : new Point(0, 1);
            var brush = new LinearGradientBrush(stops, new Point(0, 0), endPoint);
            brush.Freeze();
            return brush;
        }

        if (isLight)
        {
            Color baseCol = isWarmSand ? Color.FromRgb(253, 251, 248) : Color.FromRgb(252, 253, 255);
            byte sideA = isCrystal ? (isStrong ? (byte)68 : (byte)138) : (isStrong ? (byte)112 : (byte)166);
            byte pillA = isCrystal ? (isStrong ? (byte)78 : (byte)146) : (isStrong ? (byte)128 : (byte)176);
            byte srchA = isCrystal ? (isStrong ? (byte)88 : (byte)148) : (isStrong ? (byte)136 : (byte)178);
            SidebarGlassTint.Background = Material(baseCol, sideA);
            PlayerPillGlassTint.Background = Material(baseCol, pillA);
            if (SearchGlassTint != null) SearchGlassTint.Background = Material(baseCol, srchA);
            if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)112 : (byte)158, opScale), baseCol.R, baseCol.G, baseCol.B));
            if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)154 : (byte)184, opScale), baseCol.R, baseCol.G, baseCol.B));
        }
        else if (isPureBlack)
        {
            // 纯粹极黑：高透开启走微亮钛灰水晶膜；关闭走深邃高对比黑曜石雾面
            Color baseCol = isCrystal ? Color.FromRgb(42, 42, 46) : Color.FromRgb(14, 14, 16);
            byte sideA = isCrystal ? (isStrong ? (byte)68 : (byte)128) : (isStrong ? (byte)124 : (byte)168);
            byte pillA = isCrystal ? (isStrong ? (byte)66 : (byte)134) : (isStrong ? (byte)130 : (byte)176);
            byte srchA = isCrystal ? (isStrong ? (byte)64 : (byte)118) : (isStrong ? (byte)116 : (byte)154);
            SidebarGlassTint.Background = Material(baseCol, sideA);
            PlayerPillGlassTint.Background = Material(baseCol, pillA);
            if (SearchGlassTint != null) SearchGlassTint.Background = Material(baseCol, srchA);
            if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)128 : (byte)176, opScale), 16, 16, 18));
            if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)170 : (byte)206, opScale), 14, 14, 16));
        }
        else if (isCarbon)
        {
            Color baseCol = isCrystal ? Color.FromRgb(54, 54, 60) : Color.FromRgb(26, 26, 30);
            byte sideA = isCrystal ? (isStrong ? (byte)66 : (byte)126) : (isStrong ? (byte)118 : (byte)164);
            byte pillA = isCrystal ? (isStrong ? (byte)64 : (byte)132) : (isStrong ? (byte)124 : (byte)172);
            byte srchA = isCrystal ? (isStrong ? (byte)60 : (byte)114) : (isStrong ? (byte)110 : (byte)148);
            SidebarGlassTint.Background = Material(baseCol, sideA);
            PlayerPillGlassTint.Background = Material(baseCol, pillA);
            if (SearchGlassTint != null) SearchGlassTint.Background = Material(baseCol, srchA);
            if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)124 : (byte)172, opScale), 26, 26, 30));
            if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)164 : (byte)200, opScale), 24, 24, 28));
        }
        else
        {
            Color baseCol = isCrystal ? Color.FromRgb(48, 48, 56) : Color.FromRgb(20, 20, 26);
            byte sideA = isCrystal ? (isStrong ? (byte)62 : (byte)122) : (isStrong ? (byte)112 : (byte)158);
            byte pillA = isCrystal ? (isStrong ? (byte)62 : (byte)128) : (isStrong ? (byte)118 : (byte)168);
            byte srchA = isCrystal ? (isStrong ? (byte)58 : (byte)110) : (isStrong ? (byte)104 : (byte)144);
            SidebarGlassTint.Background = Material(baseCol, sideA);
            PlayerPillGlassTint.Background = Material(baseCol, pillA);
            if (SearchGlassTint != null) SearchGlassTint.Background = Material(baseCol, srchA);
            if (QueueGlassTint != null) QueueGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)118 : (byte)166, opScale), 22, 22, 28));
            if (SettingsGlassTint != null) SettingsGlassTint.Background = FreezeBrush(Color.FromArgb(ScaleAlpha(isStrong ? (byte)158 : (byte)196, opScale), 20, 20, 26));
        }
    }
    private void SetGlassLayersVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (ShellAmbientSurfaceHost != null) ShellAmbientSurfaceHost.Visibility = vis;
        if (ShellAmbientGlassPrev != null) ShellAmbientGlassPrev.Visibility = vis;
        if (ShellAmbientGlassCurr != null) ShellAmbientGlassCurr.Visibility = vis;
        if (SidebarGlassPrev != null) SidebarGlassPrev.Visibility = vis;
        if (SidebarGlassCurr != null) SidebarGlassCurr.Visibility = vis;
        if (CollapsedRailGlassPrev != null) CollapsedRailGlassPrev.Visibility = vis;
        if (CollapsedRailGlassCurr != null) CollapsedRailGlassCurr.Visibility = vis;
        if (PlayerPillAmbientPrev != null) PlayerPillAmbientPrev.Visibility = vis;
        if (PlayerPillAmbientCurr != null) PlayerPillAmbientCurr.Visibility = vis;
        if (SearchGlassPrev != null) SearchGlassPrev.Visibility = vis;
        if (SearchGlassCurr != null) SearchGlassCurr.Visibility = vis;
        if (QueueGlassPrev != null) QueueGlassPrev.Visibility = vis;
        if (QueueGlassCurr != null) QueueGlassCurr.Visibility = vis;
        if (SettingsGlassPrev != null) SettingsGlassPrev.Visibility = vis;
        if (SettingsGlassCurr != null) SettingsGlassCurr.Visibility = vis;
    }

    private void ReleaseLiquidGlassSnapshots()
    {
        Interlocked.Increment(ref _glassRenderGeneration);
        _currentGlassSnapshots = null;
        if (ShellAmbientGlassPrev != null) ShellAmbientGlassPrev.Source = null;
        if (ShellAmbientGlassCurr != null) ShellAmbientGlassCurr.Source = null;
        if (SidebarGlassPrevBrush != null) SidebarGlassPrevBrush.ImageSource = null;
        if (SidebarGlassCurrBrush != null) SidebarGlassCurrBrush.ImageSource = null;
        if (CollapsedRailGlassPrevBrush != null) CollapsedRailGlassPrevBrush.ImageSource = null;
        if (CollapsedRailGlassCurrBrush != null) CollapsedRailGlassCurrBrush.ImageSource = null;
        if (PlayerPillAmbientPrevBrush != null) PlayerPillAmbientPrevBrush.ImageSource = null;
        if (PlayerPillAmbientCurrBrush != null) PlayerPillAmbientCurrBrush.ImageSource = null;
        if (SearchGlassPrevBrush != null) SearchGlassPrevBrush.ImageSource = null;
        if (SearchGlassCurrBrush != null) SearchGlassCurrBrush.ImageSource = null;
        if (QueueGlassPrevBrush != null) QueueGlassPrevBrush.ImageSource = null;
        if (QueueGlassCurrBrush != null) QueueGlassCurrBrush.ImageSource = null;
        if (SettingsGlassPrevBrush != null) SettingsGlassPrevBrush.ImageSource = null;
        if (SettingsGlassCurrBrush != null) SettingsGlassCurrBrush.ImageSource = null;
    }

    /// <summary>切歌或切换主题/玻璃强度时后台异步生成 3 档 480×270 冻结快照，并执行 350ms 双图层交叉淡入淡出。</summary>
    private async Task RefreshLiquidGlassSnapshotsAsync(CancellationToken ct = default)
    {
        if (_isInLowPowerBackground)
            return;

        string intensity = NormalizedGlassIntensity;
        if (intensity == "Off" || !_settings.CoverAmbientOnHome)
        {
            ReleaseLiquidGlassSnapshots();
            return;
        }

        int gen = Interlocked.Increment(ref _glassRenderGeneration);
        var cover = _lastCoverSourceForGlass;
        var palette = _lastCoverPalette;
        bool isLight = IsCurrentThemeLight;
        bool isStrong = intensity == "High";

        LiquidGlassSnapshots? snapshots;
        try
        {
            snapshots = await Task.Run(() => LiquidGlassService.GenerateSnapshots(cover, palette, isLight, intensity), ct);
        }
        catch (OperationCanceledException) { return; }
        catch { return; }

        if (snapshots == null || ct.IsCancellationRequested || gen != _glassRenderGeneration || _isInLowPowerBackground)
            return;

        _currentGlassSnapshots = snapshots;

        // 1) 主壳体大表面流光氛围（Surface 档 40-46px 模糊；底图常亮 + 顶层单向淡入）
        double shellOpacity = isLight
            ? (isStrong ? 0.62 : 0.44)
            : (_settings.ThemePreset == "Dynamic" ? (isStrong ? 0.80 : 0.60) : (isStrong ? 0.56 : 0.38));
        CrossfadeShellAmbientImage(snapshots.Surface, shellOpacity, gen);

        // 2) 小控件档（12-20px 模糊 + 略提亮度）：底部播放栏底层专辑氛围色（与实时滚动层叠加）+ 搜索框
        CrossfadeGlassPair(TopPlayerBarBorder, PlayerPillAmbientPrev, PlayerPillAmbientPrevBrush, PlayerPillAmbientCurr, PlayerPillAmbientCurrBrush, snapshots.SmallControl, 1.0, gen);
        CrossfadeGlassPair(SearchBarBorder, SearchGlassPrev, SearchGlassPrevBrush, SearchGlassCurr, SearchGlassCurrBrush, snapshots.SmallControl, 1.0, gen);

        // 3) 大面板档（24-30px 模糊）：侧边栏、折叠窄栏、待播清单、设置弹窗
        CrossfadeGlassPair(UnifiedSidebar, SidebarGlassPrev, SidebarGlassPrevBrush, SidebarGlassCurr, SidebarGlassCurrBrush, snapshots.Panel, 1.0, gen);
        CrossfadeGlassPair(CollapsedRailBorder, CollapsedRailGlassPrev, CollapsedRailGlassPrevBrush, CollapsedRailGlassCurr, CollapsedRailGlassCurrBrush, snapshots.Panel, 1.0, gen);
        CrossfadeGlassPair(QueuePanel, QueueGlassPrev, QueueGlassPrevBrush, QueueGlassCurr, QueueGlassCurrBrush, snapshots.Panel, 1.0, gen);
        CrossfadeGlassPair(SettingsCardBorder, SettingsGlassPrev, SettingsGlassPrevBrush, SettingsGlassCurr, SettingsGlassCurrBrush, snapshots.Panel, 1.0, gen);

        UpdateGlassBackdropRects();
    }

    private void CrossfadeShellAmbientImage(System.Windows.Media.Imaging.BitmapSource newBmp, double targetOpacity, int gen)
    {
        if (ShellAmbientSurfaceHost == null || ShellAmbientGlassPrev == null || ShellAmbientGlassCurr == null) return;

        // 外层容器统一承载目标不透明度；内部 Prev 永远为 1.0，Curr 仅单向 0.0 -> 1.0 淡入，数学上 0% 透底闪烁！
        ShellAmbientSurfaceHost.Opacity = targetOpacity;

        var baseSource = (ShellAmbientGlassCurr.Opacity > 0.5 && ShellAmbientGlassCurr.Source != null)
            ? ShellAmbientGlassCurr.Source
            : (ShellAmbientGlassPrev.Source ?? ShellAmbientGlassCurr.Source);
        ShellAmbientGlassPrev.BeginAnimation(OpacityProperty, null);
        ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);

        if (baseSource != null)
        {
            ShellAmbientGlassPrev.Source = baseSource;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Source = newBmp;
            ShellAmbientGlassCurr.Opacity = 0.0;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(350)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _glassRenderGeneration)
                    return;
                ShellAmbientGlassPrev.Source = newBmp;
                ShellAmbientGlassPrev.Opacity = 1.0;
                ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);
                ShellAmbientGlassCurr.Opacity = 0.0;
            };
            ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            ShellAmbientGlassPrev.Source = newBmp;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Opacity = 0.0;
            ShellAmbientSurfaceHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void CrossfadeGlassPair(
        FrameworkElement? host,
        Border? prevLayer,
        ImageBrush? prevBrush,
        Border? currLayer,
        ImageBrush? currBrush,
        System.Windows.Media.Imaging.BitmapSource newBmp,
        double targetOpacity,
        int gen)
    {
        if (prevLayer == null || prevBrush == null || currLayer == null || currBrush == null)
            return;

        prevLayer.BeginAnimation(OpacityProperty, null);
        currLayer.BeginAnimation(OpacityProperty, null);

        // 隐藏态面板直接固化到底层 Prev，零动画开销
        if (host == null || !host.IsVisible)
        {
            prevBrush.ImageSource = newBmp;
            prevLayer.Opacity = targetOpacity;
            currLayer.Opacity = 0.0;
            return;
        }

        var existing = (currLayer.Opacity > 0.5 && currBrush.ImageSource != null)
            ? currBrush.ImageSource
            : (prevBrush.ImageSource ?? currBrush.ImageSource);
        if (existing != null)
        {
            // 底图 Prev 常亮 1.0 垫底，顶层 Curr 单向 0 -> targetOpacity 淡入，完成后固化到 Prev 并重置 Curr=0
            prevBrush.ImageSource = existing;
            prevLayer.Opacity = targetOpacity;
            currBrush.ImageSource = newBmp;
            currLayer.Opacity = 0.0;

            var fadeIn = new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(350)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _glassRenderGeneration)
                    return;
                prevBrush.ImageSource = newBmp;
                prevLayer.Opacity = targetOpacity;
                currLayer.BeginAnimation(OpacityProperty, null);
                currLayer.Opacity = 0.0;
            };
            currLayer.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            prevBrush.ImageSource = newBmp;
            prevLayer.Opacity = 0.0;
            currLayer.Opacity = 0.0;
            prevLayer.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(300)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void UpdateGlassIntensityVisuals()
    {
        if (GlassOptOff == null || GlassOptStandard == null || GlassOptStrong == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        string mode = NormalizedGlassIntensity;

        (Button Btn, string Key)[] opts =
        [
            (GlassOptOff, "Off"),
            (GlassOptStandard, "Standard"),
            (GlassOptStrong, "High")
        ];
        foreach (var (btn, key) in opts)
        {
            bool active = mode == key;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        bool isOff = mode == "Off";
        string? offHint = isOff ? "当前为无玻璃模式，开启标准/强玻璃后可用" : null;

        if (GlassOpacitySlider != null && GlassOpacityValueText != null)
        {
            int pct = (int)Math.Round(Math.Clamp(_settings.GlassOpacity, 0.20, 1.0) * 100);
            bool prevInit = _initializingSettings;
            _initializingSettings = true;
            GlassOpacitySlider.Value = pct;
            GlassOpacitySlider.IsEnabled = !isOff;
            GlassOpacitySlider.Opacity = isOff ? 0.42 : 1.0;
            GlassOpacityValueText.Text = $"{pct}%";
            if (GlassOpacityRow != null)
            {
                GlassOpacityRow.Opacity = isOff ? 0.50 : 1.0;
                GlassOpacityRow.ToolTip = offHint;
            }
            _initializingSettings = prevInit;
        }

        if (ChkCrystalGlassMode != null)
            ChkCrystalGlassMode.IsEnabled = !isOff;
        if (CrystalGlassModeRow != null)
        {
            CrystalGlassModeRow.Opacity = isOff ? 0.50 : 1.0;
            CrystalGlassModeRow.ToolTip = offHint;
        }

        if (ChkCoverAmbientOnHome != null)
            ChkCoverAmbientOnHome.IsEnabled = !isOff;
        if (CoverAmbientOnHomeRow != null)
        {
            CoverAmbientOnHomeRow.Opacity = isOff ? 0.50 : 1.0;
            CoverAmbientOnHomeRow.ToolTip = offHint;
        }
    }

    private void GlassOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingSettings || GlassOpacityValueText == null)
            return;
        int pct = (int)Math.Clamp(Math.Round(e.NewValue), 20, 100);
        GlassOpacityValueText.Text = $"{pct}%";
        _settings.GlassOpacity = pct / 100.0;
        AppSettingsService.SaveAsync(_settings);
        ApplyGlassMaterialStyling();
    }

    private void GlassIntensity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string intensity)
        {
            string normalized = intensity is "Off" or "High" ? intensity : "Standard";
            if (string.Equals(NormalizedGlassIntensity, normalized, StringComparison.OrdinalIgnoreCase) && _settings.GlassQualityUserCustomized)
                return;

            _settings.GlassIntensity = normalized;
            _settings.GlassQualityUserCustomized = true;
            AppSettingsService.SaveAsync(_settings);
            UpdateGlassIntensityVisuals();
            ApplyPaletteToVisuals(ResolveEffectivePalette(_lastCoverPalette));
            UpdateGlassBackdropRects();
        }
    }

    // 窄窗口时先收掉音量滑杆，给中间的 LCD 胶囊留出空间，避免它压到两边的按钮。
    // 静音按钮保留，窄窗下仍然能一键静音。
    private void UpdateTopBarCompactLayout()
    {
        VolumeSlider.Visibility = ActualWidth < 1060 ? Visibility.Collapsed : Visibility.Visible;
        if (TopPlayerBarHost != null && ActualWidth > 200)
        {
            // 按窗口宽度锁定底栏固定宽度，绝不随歌名长短伸缩或导致按钮跳位
            double sidebarReserved = _isSidebarCollapsed ? 120.0 : 304.0;
            double targetW = Math.Clamp(ActualWidth - sidebarReserved - 32.0, 560.0, 720.0);
            if (Math.Abs(TopPlayerBarHost.Width - targetW) > 0.5)
                TopPlayerBarHost.Width = targetW;
        }
    }

    private void UpdateFullscreenProportions()
    {
        // Scale immersive lyrics artwork proportionally with refined gallery framing
        double dpi = GetUiDpiScale();
        double coverSize = Math.Round(Math.Clamp(Math.Min(ActualWidth * 0.305, ActualHeight * 0.50), 300, 468) * dpi) / dpi;
        BigCoverContainer.Width = coverSize;
        BigCoverContainer.Height = coverSize;
        double coverRadius = Math.Clamp(Math.Round(coverSize * 0.032), 10, 15);
        BigCoverContainer.CornerRadius = new CornerRadius(coverRadius);
        if (BigCoverShadowBorder != null) BigCoverShadowBorder.CornerRadius = new CornerRadius(coverRadius);
        if (BigCoverRimBorder != null) BigCoverRimBorder.CornerRadius = new CornerRadius(coverRadius);
        BigCoverClip.Rect = new Rect(0, 0, coverSize, coverSize);
        BigCoverClip.RadiusX = coverRadius;
        BigCoverClip.RadiusY = coverRadius;
        ImmersiveLeftColumn.Width = coverSize + 10;
        if (_isCoverFocusMode && ImmersiveContentGrid.ActualWidth > 0)
        {
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = Math.Round(ImmersiveContentGrid.ActualWidth * 0.27);
        }
    }

    #region Settings Drawer

    private bool _isSettingsOpen;

    private DispatcherTimer? _whatsNewCountdownTimer;
    private int _whatsNewCountdownRemaining;

    private void MaybeShowWhatsNewModal()
    {
        if (string.Equals(_settings.LastSeenVersion, AppSettings.CurrentAppVersion, StringComparison.OrdinalIgnoreCase))
            return;

        if (WhatsNewOverlay == null) return;

        // 每次版本更新首次打开强制 5 秒阅读倒计时，防止误触跳过重要更新说明
        _whatsNewCountdownRemaining = 5;
        UpdateWhatsNewCountdownUi();

        _whatsNewCountdownTimer?.Stop();
        _whatsNewCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _whatsNewCountdownTimer.Tick += (_, _) =>
        {
            _whatsNewCountdownRemaining = Math.Max(0, _whatsNewCountdownRemaining - 1);
            UpdateWhatsNewCountdownUi();
            if (_whatsNewCountdownRemaining <= 0)
                _whatsNewCountdownTimer?.Stop();
        };
        _whatsNewCountdownTimer.Start();

        WhatsNewOverlay.Visibility = Visibility.Visible;
        WhatsNewOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutCubic });
        WhatsNewCardTranslate?.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutExpo });
    }

    private void UpdateWhatsNewCountdownUi()
    {
        bool locked = _whatsNewCountdownRemaining > 0;
        if (WhatsNewConfirmBtn != null)
        {
            WhatsNewConfirmBtn.IsEnabled = !locked;
            WhatsNewConfirmBtn.Opacity = locked ? 0.58 : 1.0;
        }
        if (WhatsNewConfirmBtnText != null)
            WhatsNewConfirmBtnText.Text = locked ? $"请先阅读 ({_whatsNewCountdownRemaining}s)" : "开始体验";
        if (WhatsNewCloseBtn != null)
        {
            WhatsNewCloseBtn.IsEnabled = !locked;
            WhatsNewCloseBtn.Opacity = locked ? 0.35 : 1.0;
        }
    }

    private void CloseWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        if (WhatsNewOverlay == null || WhatsNewOverlay.Visibility != Visibility.Visible)
            return;
        if (_whatsNewCountdownRemaining > 0)
            return;

        _whatsNewCountdownTimer?.Stop();
        _settings.LastSeenVersion = AppSettings.CurrentAppVersion;
        AppSettingsService.SaveAsync(_settings);

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutCubic };
        fadeOut.Completed += (_, _) => WhatsNewOverlay.Visibility = Visibility.Collapsed;
        WhatsNewOverlay.BeginAnimation(OpacityProperty, fadeOut);
        WhatsNewCardTranslate?.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, 12, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutCubic });
    }

    private void WhatsNewBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseWhatsNew_Click(sender, e);
    private void WhatsNewCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void CopyQQGroup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("1137872891");
            ShowToast("已复制 QQ 交流群号：1137872891");
        }
        catch
        {
            ShowToast("QQ 交流群号：1137872891");
        }
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSettingsOpen)
            return;
        _isSettingsOpen = true;

        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsCard.CacheMode = new BitmapCache { EnableClearType = true };
        QueueGlassLayout();

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart };
        fadeIn.Completed += (_, _) =>
        {
            if (_isSettingsOpen)
                SettingsCard.CacheMode = null;
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeIn);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutQuart });

        RefreshSettingsDynamicInfo();
        SyncLaunchAtStartupToggles();
        // 延迟到首帧动画启动后再读进程内存与磁盘缓存快照，避免阻塞首帧掉帧
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            RefreshLiveMemoryLabel();
            RefreshLiveDiskCacheLabel();
        });
    }

    private void SyncLaunchAtStartupToggles()
    {
        if (ChkLaunchAtStartup == null)
            return;
        bool enabled = AppSettingsService.IsLaunchAtStartupEnabled();
        bool silent = enabled && AppSettingsService.IsLaunchAtStartupSilent();
        bool prevInit = _initializingSettings;
        _initializingSettings = true;
        ChkLaunchAtStartup.IsChecked = enabled;
        if (ChkLaunchAtStartupSilent != null)
            ChkLaunchAtStartupSilent.IsChecked = silent;
        if (LaunchAtStartupSilentPanel != null)
            LaunchAtStartupSilentPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _initializingSettings = prevInit;
    }

    private void LaunchAtStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || ChkLaunchAtStartup == null)
            return;

        bool wantEnable = ChkLaunchAtStartup.IsChecked == true;
        bool wantSilent = wantEnable && (ChkLaunchAtStartupSilent?.IsChecked == true);
        bool ok = AppSettingsService.SetLaunchAtStartup(wantEnable, wantSilent);
        if (!ok)
        {
            SyncLaunchAtStartupToggles();
            ShowToast(wantEnable ? "开启开机自启失败，请检查系统权限" : "关闭开机自启失败，请检查系统权限");
            return;
        }
        if (LaunchAtStartupSilentPanel != null)
            LaunchAtStartupSilentPanel.Visibility = wantEnable ? Visibility.Visible : Visibility.Collapsed;
        ShowToast(wantEnable
            ? (wantSilent ? "已开启开机静默自启（直接驻留托盘）" : "已开启开机自动启动")
            : "已关闭开机自动启动并清除自启项");
    }

    private void LaunchAtStartupSilent_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || ChkLaunchAtStartupSilent == null || ChkLaunchAtStartup?.IsChecked != true)
            return;

        bool wantSilent = ChkLaunchAtStartupSilent.IsChecked == true;
        bool ok = AppSettingsService.SetLaunchAtStartup(true, wantSilent);
        if (!ok)
        {
            SyncLaunchAtStartupToggles();
            ShowToast("更新静默自启设置失败，请检查系统权限");
            return;
        }
        ShowToast(wantSilent ? "已设为开机静默启动到托盘" : "已设为开机正常显示主窗口");
    }

    private bool _isCheckingOrDownloadingUpdate;
    private CancellationTokenSource? _updateDownloadCts;

    private void UpdateCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _updateDownloadCts?.Cancel(); } catch { }
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(silentIfUpToDateOrError: false, initialDelayMs: 0);
    }

    private async Task CheckForUpdatesAsync(bool silentIfUpToDateOrError, int initialDelayMs)
    {
        if (initialDelayMs > 0)
        {
            try { await Task.Delay(initialDelayMs); } catch { return; }
        }
        if (_isCheckingOrDownloadingUpdate || _isReallyExiting)
            return;

        _isCheckingOrDownloadingUpdate = true;
        if (!silentIfUpToDateOrError)
        {
            if (CheckUpdateBtn != null)
            {
                CheckUpdateBtn.IsEnabled = false;
                CheckUpdateBtn.Content = "检查中...";
            }
            if (CheckUpdateStatusText != null)
                CheckUpdateStatusText.Text = "正在连接 GitHub 检查最新版本...";
        }

        try
        {
            var info = await AppUpdateService.CheckLatestReleaseAsync();
            if (!info.HasUpdate)
            {
                if (TopUpdateAvailableBtn != null) TopUpdateAvailableBtn.Visibility = Visibility.Collapsed;
                if (TopUpdateDivider != null) TopUpdateDivider.Visibility = Visibility.Collapsed;
                if (CheckUpdateStatusText != null)
                    CheckUpdateStatusText.Text = $"已是最新版本（v{info.CurrentVersion}）";
                if (!silentIfUpToDateOrError)
                    ShowToast($"当前已是最新版本 v{info.CurrentVersion}");
                return;
            }

            // 发现新版本：立刻在窗口右上角控制栏左侧显示「↑ 更新」按钮
            if (TopUpdateBtnText != null) TopUpdateBtnText.Text = $"更新 v{info.LatestVersion}";
            if (TopUpdateAvailableBtn != null)
            {
                TopUpdateAvailableBtn.ToolTip = $"发现新版本 v{info.LatestVersion}，点击从 GitHub 下载并更新";
                TopUpdateAvailableBtn.Visibility = Visibility.Visible;
            }
            if (TopUpdateDivider != null) TopUpdateDivider.Visibility = Visibility.Visible;

            // 启动后台自动检查只点亮顶栏更新按钮，不弹打扰性弹窗；用户点击顶栏「更新」或设置页「检查更新」时再弹确认并下载
            if (silentIfUpToDateOrError)
            {
                if (CheckUpdateStatusText != null)
                    CheckUpdateStatusText.Text = $"发现新版本 v{info.LatestVersion}，点击即可下载更新";
                return;
            }

            string sizeHint = info.AssetSizeBytes > 0
                ? $"（约 {info.AssetSizeBytes / 1048576.0:F1} MB）"
                : string.Empty;
            string notesPreview = string.IsNullOrWhiteSpace(info.ReleaseNotes)
                ? "无更新说明"
                : (info.ReleaseNotes.Length > 320 ? info.ReleaseNotes[..320] + "..." : info.ReleaseNotes);

            if (CheckUpdateStatusText != null)
                CheckUpdateStatusText.Text = $"发现新版本 v{info.LatestVersion}{sizeHint}";

            var confirm = MessageBox.Show(
                this,
                $"发现新版本：v{info.LatestVersion}（当前版本 v{info.CurrentVersion}）{sizeHint}\n\n更新内容：\n{notesPreview}\n\n是否立即从 GitHub 下载并更新？",
                "PureTune 发现新版本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (confirm != MessageBoxResult.Yes)
                return;

            if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            {
                Process.Start(new ProcessStartInfo(info.ReleasePageUrl) { UseShellExecute = true });
                return;
            }

            if (CheckUpdateBtn != null)
            {
                CheckUpdateBtn.IsEnabled = false;
                CheckUpdateBtn.Content = "下载中...";
            }

            _updateDownloadCts?.Cancel();
            _updateDownloadCts?.Dispose();
            _updateDownloadCts = new CancellationTokenSource();

            if (UpdateOverlayVersionText != null) UpdateOverlayVersionText.Text = $"v{info.LatestVersion}";
            if (UpdateOverlaySourceText != null) UpdateOverlaySourceText.Text = "连接国内加速镜像...";
            if (UpdateOverlayPercentText != null) UpdateOverlayPercentText.Text = "0%";
            if (UpdateOverlaySizeSpeedText != null) UpdateOverlaySizeSpeedText.Text = "准备下载...";
            if (UpdateOverlayProgressScale != null) UpdateOverlayProgressScale.ScaleX = 0;
            if (UpdateDownloadOverlay != null) UpdateDownloadOverlay.Visibility = Visibility.Visible;

            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                string speedStr = p.SpeedBytesPerSec >= 1048576
                    ? $"{p.SpeedBytesPerSec / 1048576.0:F2} MB/s"
                    : (p.SpeedBytesPerSec > 0 ? $"{p.SpeedBytesPerSec / 1024.0:F0} KB/s" : "连接中...");

                if (UpdateOverlaySourceText != null)
                    UpdateOverlaySourceText.Text = p.SourceLabel;

                if (p.TotalBytes > 0)
                {
                    double ratio = Math.Clamp((double)p.DownloadedBytes / p.TotalBytes, 0.0, 1.0);
                    double pct = ratio * 100.0;
                    if (UpdateOverlayProgressScale != null) UpdateOverlayProgressScale.ScaleX = ratio;
                    if (UpdateOverlayPercentText != null) UpdateOverlayPercentText.Text = $"{pct:F0}%";
                    if (UpdateOverlaySizeSpeedText != null)
                        UpdateOverlaySizeSpeedText.Text = $"{p.DownloadedBytes / 1048576.0:F1} / {p.TotalBytes / 1048576.0:F1} MB  ·  {speedStr}";
                    if (CheckUpdateStatusText != null)
                        CheckUpdateStatusText.Text = $"正在下载 v{info.LatestVersion}（{p.SourceLabel}）... {pct:F0}% ({speedStr})";
                }
                else
                {
                    if (UpdateOverlayPercentText != null) UpdateOverlayPercentText.Text = "下载中";
                    if (UpdateOverlaySizeSpeedText != null)
                        UpdateOverlaySizeSpeedText.Text = $"{p.DownloadedBytes / 1048576.0:F1} MB  ·  {speedStr}";
                    if (CheckUpdateStatusText != null)
                        CheckUpdateStatusText.Text = $"正在下载 v{info.LatestVersion}（{p.SourceLabel}）... {p.DownloadedBytes / 1048576.0:F1} MB";
                }
            });

            string downloadedPath = await AppUpdateService.DownloadAssetAsync(
                info.DownloadUrl,
                info.AssetFileName ?? $"PureTune_v{info.LatestVersion}.exe",
                progress,
                info.AssetSizeBytes,
                _updateDownloadCts.Token);

            if (downloadedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (CheckUpdateStatusText != null)
                    CheckUpdateStatusText.Text = $"v{info.LatestVersion} 下载完成，正在自动更新重启...";
                if (AppUpdateService.LaunchSelfReplaceAndRestart(downloadedPath))
                {
                    ExitFromTray();
                    return;
                }
            }

            // 若下载的是 .zip 或无法自替换，直接打开所在文件夹方便手动解压
            if (CheckUpdateStatusText != null)
                CheckUpdateStatusText.Text = $"已下载到：{downloadedPath}";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{downloadedPath}\"") { UseShellExecute = true });
        }
        catch (OperationCanceledException)
        {
            if (CheckUpdateStatusText != null)
                CheckUpdateStatusText.Text = "已取消更新下载";
            ShowToast("已取消更新下载");
        }
        catch (Exception ex)
        {
            if (silentIfUpToDateOrError)
                return;

            if (CheckUpdateStatusText != null)
                CheckUpdateStatusText.Text = $"检查/下载失败：{ex.Message}";
            var openWeb = MessageBox.Show(
                this,
                $"自动检查或下载更新失败：{ex.Message}\n\n是否打开 GitHub Releases 页面手动下载？",
                "检查更新失败",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (openWeb == MessageBoxResult.Yes)
            {
                try
                {
                    Process.Start(new ProcessStartInfo($"https://github.com/{AppUpdateService.RepoOwner}/{AppUpdateService.RepoName}/releases")
                    {
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }
        finally
        {
            _isCheckingOrDownloadingUpdate = false;
            if (UpdateDownloadOverlay != null)
                UpdateDownloadOverlay.Visibility = Visibility.Collapsed;
            _updateDownloadCts?.Dispose();
            _updateDownloadCts = null;
            if (CheckUpdateBtn != null)
            {
                CheckUpdateBtn.IsEnabled = true;
                CheckUpdateBtn.Content = "检查更新";
            }
        }
    }

    private void LyricsFullscreenBtn_Click(object sender, RoutedEventArgs e)
    {
        SetLyricsFullscreen(!_isLyricsFullscreen);
    }

    private void SetLyricsFullscreen(bool enable)
    {
        if (_isLyricsFullscreen == enable)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (enable)
        {
            _preFullscreenWindowState = WindowState;
            if (WindowState == WindowState.Normal && Width > 0 && Height > 0)
                _preFullscreenBounds = new Rect(Left, Top, Width, Height);
            else if (!_lastNormalBounds.IsEmpty)
                _preFullscreenBounds = _lastNormalBounds;

            _isLyricsFullscreen = true;
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            if (hwnd != IntPtr.Zero)
            {
                IntPtr monitor = NativeMonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                var mi = new FULLSCREEN_MONITORINFO { cbSize = Marshal.SizeOf<FULLSCREEN_MONITORINFO>() };
                if (NativeGetMonitorInfo(monitor, ref mi))
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                    double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                    Left = mi.rcMonitor.Left / sx;
                    Top = mi.rcMonitor.Top / sy;
                    Width = (mi.rcMonitor.Right - mi.rcMonitor.Left) / sx;
                    Height = (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / sy;
                }
            }
            if (LyricsBottomFullscreenBtnText != null) LyricsBottomFullscreenBtnText.Text = "退出全屏";
            if (LyricsBottomFullscreenIcon != null)
                LyricsBottomFullscreenIcon.Data = Geometry.Parse("M 4.5,1 L 4.5,4.5 L 1,4.5 M 8.5,1 L 8.5,4.5 L 12,4.5 M 12,8.5 L 8.5,8.5 L 8.5,12 M 1,8.5 L 4.5,8.5 L 4.5,12");
        }
        else
        {
            _isLyricsFullscreen = false;
            if (!_preFullscreenBounds.IsEmpty)
            {
                WindowState = WindowState.Normal;
                Left = _preFullscreenBounds.Left;
                Top = _preFullscreenBounds.Top;
                Width = _preFullscreenBounds.Width;
                Height = _preFullscreenBounds.Height;
            }
            if (_preFullscreenWindowState == WindowState.Maximized)
                WindowState = WindowState.Maximized;
            if (LyricsBottomFullscreenBtnText != null) LyricsBottomFullscreenBtnText.Text = "全屏";
            if (LyricsBottomFullscreenIcon != null)
                LyricsBottomFullscreenIcon.Data = Geometry.Parse("M 1,4.5 L 1,1 L 4.5,1 M 8.5,1 L 12,1 L 12,4.5 M 12,8.5 L 12,12 L 8.5,12 M 4.5,12 L 1,12 L 1,8.5");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FULLSCREEN_RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FULLSCREEN_MONITORINFO
    {
        public int cbSize;
        public FULLSCREEN_RECT rcMonitor;
        public FULLSCREEN_RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    private static extern IntPtr NativeMonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool NativeGetMonitorInfo(IntPtr hMonitor, ref FULLSCREEN_MONITORINFO lpmi);

    private void CloseSettingsPanel()
    {
        if (!_isSettingsOpen && SettingsOverlay.Visibility != Visibility.Visible)
            return;
        _isSettingsOpen = false;

        SettingsCard.CacheMode = new BitmapCache { EnableClearType = true };
        var fadeOut = new DoubleAnimation(SettingsOverlay.Opacity, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isSettingsOpen)
            {
                SettingsCard.CacheMode = null;
                SettingsOverlay.Visibility = Visibility.Collapsed;
            }
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeOut);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0.0, 14.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic });
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsPanel();

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseSettingsPanel();

    private void SettingsCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void ThemePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string preset)
        {
            ApplyThemePreset(preset, save: true);
        }
    }

    private void ApplyThemePreset(string preset, bool save)
    {
        // 兼容旧配置名称平滑映射到纯中性高对比配色方案
        preset = preset switch
        {
            "PureWhite" => "RosePaper",
            "Obsidian" or "Ocean" or "Velvet" => "Carbon",
            "MidnightTeal" or "Emerald" => "PureBlack",
            "Porcelain" or "RosePaper" or "WarmSand" or "Carbon" or "PureBlack" or "Dynamic" => preset,
            _ => "RosePaper"
        };

        _settings.ThemePreset = preset;
        CurrentThemeText.Text = preset switch
        {
            "Porcelain" => "当前方案：极简纯白（纯白 · 克制蓝）",
            "RosePaper" => "当前方案：雅致红白（纯白 · 绯红）",
            "WarmSand" => "当前方案：暖纸素白（素白 · 琥珀）",
            "Carbon" => "当前方案：石墨深灰（纯灰 · 亮蓝）",
            "PureBlack" => "当前方案：纯粹极黑（纯黑 · 绯红）",
            _ => "当前方案：流光沉浸（随当前封面动态取色）"
        };
        ApplyPaletteToVisuals(ResolveEffectivePalette(_lastCoverPalette));
        UpdateThemeCardHighlights();
        if (save) AppSettingsService.SaveAsync(_settings);
    }

    private void UpdateThemeCardHighlights()
    {
        if (ThemeCardPorcelain == null) return;
        var accent = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var border = Application.Current.Resources["ThemeBorderBrush"] as Brush ?? BrushGlassPillOffBorder;

        (Button Btn, string Key)[] cards =
        [
            (ThemeCardPorcelain, "Porcelain"),
            (ThemeCardRosePaper, "RosePaper"),
            (ThemeCardWarmSand, "WarmSand"),
            (ThemeCardCarbon, "Carbon"),
            (ThemeCardPureBlack, "PureBlack"),
            (ThemeCardDynamic, "Dynamic")
        ];
        foreach (var (btn, key) in cards)
        {
            bool active = string.Equals(_settings.ThemePreset, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = active ? accent : border;
            btn.BorderThickness = active ? new Thickness(1.8) : new Thickness(1.0);
        }
    }

    private void UpdateOptionPresetVisuals(int current, params (Button Btn, int Value)[] options)
    {
        var activeStyle = (Style)FindResource("AccentButtonStyle");
        var idleStyle = (Style)FindResource("IconButtonStyle");
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        foreach (var (btn, val) in options)
        {
            bool active = current == val;
            btn.Style = active ? activeStyle : idleStyle;
            btn.ClearValue(BackgroundProperty);
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateFadePresetVisuals()
    {
        if (FadeOpt0 == null) return;
        UpdateOptionPresetVisuals(_settings.PauseFadeMs, (FadeOpt0, 0), (FadeOpt400, 400), (FadeOpt650, 650), (FadeOpt1000, 1000));
    }

    private void UpdateFpsPresetVisuals()
    {
        if (FpsOpt30 == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        int fps = _settings.TargetFps is 30 or 60 or 120 ? _settings.TargetFps : 0;

        (Button Btn, int Value)[] opts =
        [
            (FpsOpt30, 30),
            (FpsOpt60, 60),
            (FpsOpt120, 120),
            (FpsOptVsync, 0)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = fps == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? Brushes.White : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshSettingsDynamicInfo()
    {
        UpdateQualityBadgeTexts();
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateFpsPresetVisuals();

        if (_api.CurrentUser.IsLoggedIn)
        {
            string vip = (_api.CurrentUser.IsSvip || _api.CurrentUser.VipType > 0) ? $"{_api.CurrentUser.VipDisplayLabel} · " : string.Empty;
            SettingsNeteaseAccountText.Text = $"{vip}{_api.CurrentUser.Nickname}";
            SettingsNeteaseAuthBtn.Content = "退出登录";
        }
        else
        {
            SettingsNeteaseAccountText.Text = "未登录网易云账号";
            SettingsNeteaseAuthBtn.Content = "扫码登录";
        }

        if (_qq.HasCookie)
        {
            string nick = string.IsNullOrEmpty(_qq.Nickname) ? "已登录" : _qq.Nickname;
            string vip = _qq.IsVip ? $"{_qq.VipLabel} · " : string.Empty;
            QQCookieStatusText.Text = $"{vip}{nick}";
            SettingsQQAuthBtn.Content = "退出登录";
        }
        else
        {
            QQCookieStatusText.Text = "未登录 QQ 音乐账号";
            SettingsQQAuthBtn.Content = "扫码登录";
        }
    }

    private void RefreshLiveDiskCacheLabel()
    {
        if (LiveDiskCacheText == null) return;
        _ = Task.Run(() => _imageCache.GetDiskCacheStats()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var (bytes, count) = t.Result;
            double mb = bytes / (1024.0 * 1024.0);
            Dispatcher.BeginInvoke(() =>
            {
                if (LiveDiskCacheText != null)
                    LiveDiskCacheText.Text = $"封面磁盘缓存：{mb:0.1} MB（{count} 张）";
            });
        });
    }

    private void UpdateTempCacheDirUi()
    {
        if (TempCacheDirText == null) return;
        bool isCustom = !string.IsNullOrWhiteSpace(_settings.CustomTempCacheDir);
        string active = AppSettingsService.ActiveAudioTempCacheDir;
        TempCacheDirText.Text = isCustom ? active : $"默认：{active}";
        TempCacheDirText.ToolTip = active;
    }

    private void ChangeTempCacheDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择临时音频缓冲目录（仅存放临时缓冲，退出自动清理）",
                InitialDirectory = Directory.Exists(AppSettingsService.ActiveAudioTempCacheDir)
                    ? AppSettingsService.ActiveAudioTempCacheDir
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                string prevDir = _settings.CustomTempCacheDir;
                _settings.CustomTempCacheDir = dlg.FolderName;
                AppSettingsService.SetActiveAudioTempCacheDir(_settings.CustomTempCacheDir);
                AppSettingsService.SaveAsync(_settings);
                UpdateTempCacheDirUi();
                _ = Task.Run(() => AppSettingsService.CleanupAllStreamTempFiles(prevDir));
                ShowToast($"临时缓冲目录已更新：{dlg.FolderName}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"更改目录失败：{ex.Message}");
        }
    }

    private void ResetTempCacheDir_Click(object sender, RoutedEventArgs e)
    {
        string prevDir = _settings.CustomTempCacheDir;
        _settings.CustomTempCacheDir = string.Empty;
        AppSettingsService.SetActiveAudioTempCacheDir(null);
        AppSettingsService.SaveAsync(_settings);
        UpdateTempCacheDirUi();
        _ = Task.Run(() => AppSettingsService.CleanupAllStreamTempFiles(prevDir));
        ShowToast("已恢复默认临时缓冲目录");
    }

    private void ClearCoverCache_Click(object sender, RoutedEventArgs e)
    {
        string customDir = _settings.CustomTempCacheDir;
        _ = Task.Run(() =>
        {
            int covers = _imageCache.ClearDiskCache();
            int tempStreams = AppSettingsService.CleanupAllStreamTempFiles(customDir);
            return (covers, tempStreams);
        }).ContinueWith(t =>
        {
            var (covers, tempStreams) = t.IsCompletedSuccessfully ? t.Result : (0, 0);
            Dispatcher.BeginInvoke(() =>
            {
                RefreshLiveDiskCacheLabel();
                RefreshLiveMemoryLabel();
                if (covers > 0 || tempStreams > 0)
                    ShowToast($"已清理 {covers} 张封面缓存、{tempStreams} 个临时音频缓冲");
                else
                    ShowToast("缓存已清空");
            });
        });
    }

    private void OpenAppDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = AppPaths.DataDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开目录：{ex.Message}");
        }
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/suma-bot/PureTune") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开链接：{ex.Message}");
        }
    }

    private async void SettingsNeteaseAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_api.CurrentUser.IsLoggedIn)
        {
            SignOut(MusicSource.Netease);
            await ApplyUserProfileAsync(_api.CurrentUser);
            SaveStartupCache();
            RefreshSettingsDynamicInfo();
        if (ChkLaunchAtStartup != null)
        {
            bool prevInit = _initializingSettings;
            _initializingSettings = true;
            ChkLaunchAtStartup.IsChecked = AppSettingsService.IsLaunchAtStartupEnabled();
            _initializingSettings = prevInit;
        }
            ShowToast("已退出网易云账号");
        }
        else
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.Netease);
            if (ok)
            {
                await ApplyUserProfileAsync(_api.CurrentUser);
                SaveStartupCache();
                ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
            }
        }
    }

    private async void SettingsQQAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_qq.HasCookie)
        {
            SignOut(MusicSource.QQ);
            if (_activeSource == MusicSource.QQ)
                await RefreshAccountPanelAsync();
            UpdateSourceVisuals();
            RefreshSettingsDynamicInfo();
        if (ChkLaunchAtStartup != null)
        {
            bool prevInit = _initializingSettings;
            _initializingSettings = true;
            ChkLaunchAtStartup.IsChecked = AppSettingsService.IsLaunchAtStartupEnabled();
            _initializingSettings = prevInit;
        }
            ShowToast("已退出 QQ 音乐账号");
        }
        else
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.QQ);
            if (ok)
            {
                if (_activeSource == MusicSource.QQ)
                    await RefreshAccountPanelAsync();
                UpdateSourceVisuals();
                ShowToast("QQ 音乐登录成功");
            }
        }
    }

    private void CloseToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.CloseToTray = ChkCloseToTray.IsChecked == true;
        AppSettingsService.Save(_settings);
    }

    private void CoverAmbientOnHome_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || ChkCoverAmbientOnHome == null) return;
        _settings.CoverAmbientOnHome = ChkCoverAmbientOnHome.IsChecked == true;
        ScheduleDebouncedSettingsSave();
        ApplyGlassMaterialStyling();
        if (_settings.ThemePreset == "Dynamic")
            ApplyThemePreset(_settings.ThemePreset, save: false);
        if (_settings.CoverAmbientOnHome && NormalizedGlassIntensity != "Off")
            _ = RefreshLiquidGlassSnapshotsAsync(CancellationToken.None);
        else
            ReleaseLiquidGlassSnapshots();
        UpdateGlassBackdropRects();
    }

    private void CrystalGlassMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || ChkCrystalGlassMode == null) return;
        _settings.CrystalGlassMode = ChkCrystalGlassMode.IsChecked == true;
        ScheduleDebouncedSettingsSave();
        ApplyGlassMaterialStyling();
        UpdateGlassBackdropRects();
    }
    private void PerformanceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;

        _settings.UltraLowMemoryMode = false;
        if (ChkAutoHideMaster != null)
            _settings.AutoHideImmersiveControls = ChkAutoHideMaster.IsChecked == true;
        if (ChkAutoHideLyrics != null)
            _settings.AutoHideOnLyricsPage = ChkAutoHideLyrics.IsChecked == true;
        if (ChkAutoHideCoverFocus != null)
            _settings.AutoHideOnCoverFocusPage = ChkAutoHideCoverFocus.IsChecked == true;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.Visibility = _settings.AutoHideImmersiveControls ? Visibility.Visible : Visibility.Collapsed;
        SyncImmersiveAutoHideTimer();
        bool blurChanged = _settings.EnableLyricBlur != (ChkLyricBlur.IsChecked == true);
        _settings.EnableLyricBlur = ChkLyricBlur.IsChecked == true;
        if (ChkWordByWordLyrics != null)
        {
            _settings.EnableWordByWordLyrics = ChkWordByWordLyrics.IsChecked == true;
            UpdateWordByWordButtonVisual();
            if (_settings.EnableWordByWordLyrics && _isLyricsViewOpen)
            {
                StartCoverRhythm();
                if (_activeLyricIndex >= 0)
                {
                    PrepareActiveLyricWordRuns(_activeLyricIndex);
                    UpdateActiveLyricWordProgress(_player.Position);
                }
            }
            else if (!_settings.EnableWordByWordLyrics)
            {
                ResetActiveLyricWordRuns();
            }
        }
        if (ChkCoverRhythm != null)
            _settings.EnableCoverRhythm = ChkCoverRhythm.IsChecked == true;
        if (ChkLyricsVisualizer != null)
            _settings.EnableLyricsVisualizer = ChkLyricsVisualizer.IsChecked == true;
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

        if (!_settings.EnableAmbientMotion)
            PauseAmbientMotion();
        else if (_isLyricsViewOpen)
            ResumeAmbientMotion();

        if (blurChanged)
        {
            for (int i = 0; i < _lyrics.Count; i++)
            {
                int distance = _activeLyricIndex < 0 ? 99 : Math.Abs(i - _activeLyricIndex);
                _lyrics[i].BlurRadius = LyricBlurAt(distance, _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode);
            }
        }
        if (!_settings.EnableCoverRhythm)
        {
            if (BigCoverBeatScale != null) { BigCoverBeatScale.ScaleX = 1.0; BigCoverBeatScale.ScaleY = 1.0; }
            if (BigCoverBeatRotate != null) BigCoverBeatRotate.Angle = 0.0;
            if (BigCoverAuraScale != null) { BigCoverAuraScale.ScaleX = 1.0; BigCoverAuraScale.ScaleY = 1.0; }
            if (BigCoverAura != null) BigCoverAura.Opacity = 0.24;
        }

        if (_isLyricsViewOpen)
        {
            StartCoverRhythm();
        }

        AppSettingsService.SaveAsync(_settings);
        RefreshLiveMemoryLabel();
    }

    private string NormalizedLyricsBgStyle =>
        string.Equals(_settings.LyricsBackgroundStyle, "DominantBlur", StringComparison.OrdinalIgnoreCase)
        || string.Equals(_settings.LyricsBackgroundStyle, "FluidGlow", StringComparison.OrdinalIgnoreCase)
            ? "DominantBlur"
            : "CinematicCover";

    private bool IsCoverBlurBackdrop => NormalizedLyricsBgStyle == "CinematicCover";

    private static readonly Brush CinematicSideFeatherMask = CreateCinematicSideFeatherMask();

    private static Brush CreateCinematicSideFeatherMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.16));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.84));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
        mask.Freeze();
        return mask;
    }

    private void ApplyLyricsBackgroundStyleVisuals()
    {
        bool isCinematic = NormalizedLyricsBgStyle == "CinematicCover";
        if (_isLyricsViewOpen)
        {
            PauseAmbientMotion();
            if (!isCinematic) ResumeAmbientMotion();
        }

        if (AmbientBaseBrush != null && isCinematic)
            AmbientBaseBrush.Color = Color.FromRgb(5, 5, 8);

        if (LyricsMeshImage1 != null)
        {
            LyricsMeshImage1.Visibility = isCinematic ? Visibility.Visible : Visibility.Collapsed;
            LyricsMeshImage1.Stretch = Stretch.UniformToFill;
            LyricsMeshImage1.OpacityMask = null;
            LyricsMeshImage1.Opacity = 0.0;
        }
        if (LyricsMeshPrevImage != null)
        {
            LyricsMeshPrevImage.Visibility = isCinematic ? Visibility.Visible : Visibility.Collapsed;
            LyricsMeshPrevImage.Stretch = Stretch.UniformToFill;
            LyricsMeshPrevImage.OpacityMask = null;
            LyricsMeshPrevImage.Opacity = isCinematic ? 1.0 : 0.0;
        }
        if (Mesh1Scale != null)
        {
            Mesh1Scale.ScaleX = 1.10;
            Mesh1Scale.ScaleY = 1.10;
        }
        if (Mesh1Rotate != null)
            Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null)
        {
            Mesh1Translate.X = 0;
            Mesh1Translate.Y = 0;
        }
        if (LyricsMeshImage2 != null)
        {
            LyricsMeshImage2.Visibility = Visibility.Collapsed;
            LyricsMeshImage2.Opacity = 0.0;
        }
        if (AmbientBlobsLayer != null)
        {
            AmbientBlobsLayer.Visibility = isCinematic ? Visibility.Collapsed : Visibility.Visible;
            AmbientBlobsLayer.Opacity = isCinematic ? 0.0 : 0.88;
        }
        // 流光氛围模式下关闭多余的全屏渐变叠层（色彩、暗角与动态压暗已预烘焙进纹理），仅保留 1:1 原像素微弱防色带噪点层
        if (LyricsCoverScrimLayer != null)
        {
            LyricsCoverScrimLayer.Visibility = isCinematic ? Visibility.Collapsed : Visibility.Visible;
            LyricsCoverScrimLayer.Opacity = isCinematic ? 0.0 : 0.42;
        }
        if (LyricsCoverVignetteLayer != null)
            LyricsCoverVignetteLayer.Visibility = Visibility.Collapsed;
        if (LyricsDitherLayer != null)
        {
            LyricsDitherLayer.Visibility = Visibility.Visible;
            LyricsDitherLayer.Opacity = 0.009;
        }
    }

    private void UpdateLyricsBgStyleVisuals()
    {
        if (LyricsBgOptCinematic == null || LyricsBgOptDominant == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        bool isCinematic = NormalizedLyricsBgStyle == "CinematicCover";

        LyricsBgOptCinematic.Background = isCinematic ? activeBg : Brushes.Transparent;
        LyricsBgOptCinematic.Foreground = isCinematic ? Brushes.White : normalFg;
        LyricsBgOptDominant.Background = !isCinematic ? activeBg : Brushes.Transparent;
        LyricsBgOptDominant.Foreground = !isCinematic ? Brushes.White : normalFg;
    }

    private async void LyricsBgStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string style)
        {
            if (string.Equals(_settings.LyricsBackgroundStyle, style, StringComparison.OrdinalIgnoreCase))
                return;

            _settings.LyricsBackgroundStyle = style;
            AppSettingsService.SaveAsync(_settings);
            UpdateLyricsBgStyleVisuals();
            ApplyLyricsBackgroundStyleVisuals();

            string normalized = NormalizedLyricsBgStyle;
            if (BigCoverImage?.Source is System.Windows.Media.Imaging.BitmapSource bmp)
            {
                if (normalized == "CinematicCover")
                {
                    var mesh = await Task.Run(() => CreateSoftMeshBitmap(bmp, normalized));
                    if (mesh != null)
                    {
                        _lastSoftMeshBitmap = mesh;
                        ApplyLyricsMeshWithCrossfade(mesh);
                    }
                }
                else
                {
                    var palette = await Task.Run(() => ColorExtractor.Extract(bmp));
                    AnimateAmbientPalette(palette);
                }
            }

            ShowToast(normalized == "CinematicCover" ? "歌词页背景已切换为：流光氛围" : "歌词页背景已切换为：主色弥散");
        }
    }

    private void FpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int fps))
        {
            _settings.TargetFps = fps;
            CurrentFpsText.Text = FormatFpsStatusText(fps);
            UpdateFpsPresetVisuals();
            ApplyAmbientFrameRate(fps);
            AppSettingsService.SaveAsync(_settings);
            ShowToast(fps <= 0
                ? $"已切换为垂直同步（自动匹配显示器 {_monitorRefreshHz} Hz，重启生效）"
                : $"刷新率已设为 {fps} Hz（重启应用后全界面生效）");
        }
    }

    private void FadePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int ms))
        {
            _settings.PauseFadeMs = ms;
            _player.PauseFadeMs = ms;
            UpdateFadePresetVisuals();
            AppSettingsService.SaveAsync(_settings);
            ShowToast(ms <= 0 ? "已关闭暂停淡出" : $"暂停淡出已设为 {ms / 1000.0:0.##} 秒");
        }
    }

    private void FreeMemoryNow_Click(object sender, RoutedEventArgs e)
    {
        _playlistMemoryCache.Clear();
        TrimIdleMemory(manual: true);
        RefreshLiveMemoryLabel();
        ShowToast("已释放闲置内存");
    }

    private void RefreshLiveMemoryLabel()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            double mb = Math.Round(proc.WorkingSet64 / 1048576.0, 1);
            LiveMemoryText.Text = $"当前物理内存：{mb} MB";
        }
        catch { }
    }

    #endregion

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    private bool _isImmersiveCursorHidden;

    private void SetImmersiveCursorHidden(bool hidden)
    {
        if (_isImmersiveCursorHidden == hidden)
            return;
        _isImmersiveCursorHidden = hidden;
        Mouse.OverrideCursor = hidden ? Cursors.None : null;
        if (ImmersiveLyricsLayer != null)
        {
            ImmersiveLyricsLayer.ForceCursor = hidden;
            ImmersiveLyricsLayer.Cursor = hidden ? Cursors.None : null;
        }
        if (hidden)
            SetCursor(IntPtr.Zero);
        else
            Mouse.UpdateCursor();
    }

    private void ImmersiveLyricsLayer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        var pos = e.GetPosition(ImmersiveLyricsLayer);
        if (Math.Abs(pos.X - _lastMousePos.X) < 3 && Math.Abs(pos.Y - _lastMousePos.Y) < 3)
            return;
        _lastMousePos = pos;

        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isImmersiveIdle)
            SetImmersiveIdleState(false);

        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void ImmersiveLyricsLayer_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isLyricsViewOpen && !_isDraggingSlider && ShouldAutoHideImmersiveControlsNow)
        {
            _idleHideTimer.Stop();
            _idleHideTimer.Start();
        }
    }

    private void SetImmersiveIdleState(bool idle)
    {
        if (_isImmersiveIdle == idle)
            return;
        _isImmersiveIdle = idle;

        var dur = TimeSpan.FromMilliseconds(idle ? 550 : 240);
        var ease = SharedEaseOutCubic;

        ImmersiveTopBar.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
        ImmersiveTopBar.IsHitTestVisible = !idle;
        if (LyricsBottomFullscreenBtn != null)
        {
            LyricsBottomFullscreenBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
            LyricsBottomFullscreenBtn.IsHitTestVisible = !idle;
        }

        // 仅隐去进度条、切歌/暂停按钮与音量条；歌名、歌手、专辑与音质/音效徽章常驻保留并随封面一起柔和居中。
        // 进场退场同步下移淡出控制区（240ms 快速避让），彻底杜绝下滑过程中的文字重叠。
        var transportFadeDur = TimeSpan.FromMilliseconds(idle ? 240 : 260);
        ImmersiveTransportPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, transportFadeDur) { EasingFunction = ease });
        ImmersiveTransportPanel.IsHitTestVisible = !idle;
        ImmersiveTransportTranslate?.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(idle ? 54.0 : 0.0, TimeSpan.FromMilliseconds(idle ? 360 : 280)) { EasingFunction = ease });

        // 始终保持系统鼠标指针正常可见，仅隐去顶栏与底部控制条
        SetImmersiveCursorHidden(false);

        var slideDur = TimeSpan.FromMilliseconds(idle ? 560 : 300);
        var coverYAnim = new DoubleAnimation(idle ? 42.0 : 0.0, slideDur) { EasingFunction = ease };
        // 控制台隐去后，歌名/歌手/专辑/音质徽章随封面整体平滑居中，轻微多下移 6px 拉开舒适画廊留白
        var infoYAnim = new DoubleAnimation(idle ? 48.0 : 0.0, slideDur) { EasingFunction = ease };
        BigCoverTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        BigCoverAuraTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        ImmersiveTrackInfoTranslate.BeginAnimation(TranslateTransform.YProperty, infoYAnim);
    }

    private int GetScrobbleThresholdSeconds(TrackItem track)
    {
        double durSec = Math.Max(_player.Duration.TotalSeconds, track.DurationMs / 1000.0);
        if (durSec <= 0)
            return 30;
        // 听满半首或 240 秒（取较小值，下限 10 秒）即达到网易云有效收听阈值
        return Math.Min(240, Math.Max(10, (int)Math.Floor(durSec * 0.5)));
    }

    private void OnTrackFinished(TrackItem track, int playedSeconds)
    {
        int durationSecs = (int)Math.Round(Math.Max(_player.Duration.TotalSeconds, track.DurationMs / 1000.0));
        int realSecs = (int)Math.Round(GetEffectivePlayedSeconds());
        if (realSecs < 10)
            return;

        int reportSecs = durationSecs > 0 ? Math.Min(realSecs, durationSecs) : realSecs;
        _ = ReportListening(track, reportSecs, endReason: "playend", durationSeconds: durationSecs);
    }

    private Task? ReportListening(TrackItem? track, int seconds, string endReason = "ui", int durationSeconds = 0, CancellationToken ct = default)
    {
        var owner = _listeningOwner;
        if (track == null || !CanScrobbleNeteaseTrack(track) || owner <= 0 || owner != _api.CurrentUser.UserId ||
            seconds < 10) return null;
        var key = TrackKey.From(track);
        if (_currentPlaySessionScrobbled || _scrobbledTrackId == key) return null;
        _scrobbledTrackId = key;
        _currentPlaySessionScrobbled = true;
        var sourceId = _listeningPlaylistId;
        int dur = durationSeconds > 0 ? durationSeconds : (int)Math.Round(Math.Max(_player.Duration.TotalSeconds, track.DurationMs / 1000.0));
        return Task.Run(() => _api.CurrentUser.UserId == owner
            ? _api.ScrobbleTrackAsync(track.Id, sourceId, seconds, endReason: endReason, durationSeconds: dur, ct: ct) : Task.FromResult(false));
    }

    private Task? ReportCurrentTrackDurationIfNeeded(string endReason = "ui", CancellationToken ct = default)
    {
        // Selection may already refer to the next row; use the decoder's identity.
        var (track, _) = _player.ListenSnapshot();
        if (track == null) return null;
        int secs = (int)Math.Round(GetEffectivePlayedSeconds());
        if (secs < GetScrobbleThresholdSeconds(track)) return null;
        int durationSecs = (int)Math.Round(Math.Max(_player.Duration.TotalSeconds, track.DurationMs / 1000.0));
        int reportSecs = durationSecs > 0 ? Math.Min(secs, durationSecs) : secs;
        bool completed = (durationSecs > 0 && reportSecs >= durationSecs * 0.8) || reportSecs >= 240;
        return ReportListening(track, reportSecs, completed ? "playend" : endReason, durationSecs, ct);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => _isReallyExiting = true;

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isReallyExiting || !_settings.CloseToTray || !IsVisible || _trayIcon == null) return;
        e.Cancel = true;
        // WPF cannot hide a window inside Closing. Hide only after this close has been cancelled.
        Dispatcher.InvokeAsync(HideToTray);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _isReallyExiting = true;
        if (Application.Current != null) Application.Current.SessionEnding -= OnSessionEnding;
        CancelLibraryRequest();
        _cloudUpload?.Cancel();
        _loginTcs?.TrySetResult(false);
        StopSleepClock();
        StopVolumeSmoothLoop();
        _queueWriter.Finish();
        _player.SleepTrackFinished -= SleepTrackFinished;
        _settingsSaveDebounceCts?.Cancel();
        _settingsSaveDebounceCts?.Dispose();
        _settingsSaveDebounceCts = null;
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = null;
        _suggestCts?.Cancel();
        _suggestCts?.Dispose();
        _suggestCts = null;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        CommitSettledMode();
        _modeSaveTimer.Stop();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _globalHotkeys?.Dispose();
        _globalHotkeys = null;
        _smtc?.Dispose();
        _smtc = null;

        // 关窗前的最后一次“收听上报”立即在后台发出（与本地设置落盘并行），总等待上限压缩至 280ms，避免退出拖慢
        Task? exitScrobbleFlush = null;
        using var exitScrobbleCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(280));
        long exitStartTick = Environment.TickCount64;
        try { exitScrobbleFlush = ReportCurrentTrackDurationIfNeeded("interrupt", exitScrobbleCts.Token); }
        catch { }

        try
        {
            _volumeSaveTimer?.Stop();
            _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
            _settings.IsMuted = _player.IsMuted;
            SaveLastPlaybackState(saveToDisk: false);
            AppSettingsService.Save(_settings);
            if (_player.Queue.Count > 0)
            {
                long activeId = _player.CurrentTrack?.Id ?? _pendingResumeTrack?.Id ?? _player.Queue[0].Id;
                AppSettingsService.SaveLastQueue(_queueSourceName, _player.Queue, activeId, _player.LikedPlaylistId);
            }
        }
        catch { }

        try { SaveStartupCache(); _startupWriter.Finish(); } catch { }

        // 与上方本地保存重叠计时，最多再补等剩余窗口（总计不超过 280ms）
        if (exitScrobbleFlush != null)
        {
            try
            {
                int remainingMs = (int)Math.Max(0, 280 - (Environment.TickCount64 - exitStartTick));
                if (remainingMs > 0)
                    exitScrobbleFlush.Wait(TimeSpan.FromMilliseconds(remainingMs));
            }
            catch { }
        }

        _api.SessionChanged -= OnNeteaseSessionChanged;
        _reconnectCts?.Cancel();
        _reconnectCts?.Dispose();
        _chorusCts?.Cancel();
        _chorusCts?.Dispose();
        _qualityChangeCts?.Cancel();
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        _loginCts = null;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchCts?.Dispose();
        _audioPrefetchCts = null;
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _memoryTrimTimer.Stop();
        _fullscreenWatchTimer.Stop();
        _idleHideTimer.Stop();
        _whatsNewCountdownTimer?.Stop();
        try { _desktopLyricsWindow?.Close(); } catch { }
        _desktopLyricsWindow = null;
        StopSmoothScroll();
        StopCoverRhythm();
        ShutdownAudioDeviceWatcher();
        _peakMeter.Dispose();
        _taskbarPreview.Dispose();
        _player.Dispose();
        // 退出时彻底清理全部 stream_* 临时音频缓冲文件（在 _player.Dispose 释放句柄后执行，确保 0 残留）
        AppSettingsService.CleanupAllStreamTempFiles(_settings.CustomTempCacheDir);
        _api.Dispose();
        _imageCache.Dispose();
        _qq.Dispose();
    }

    /// <summary>
    /// 供 App 的全局异常兜底调用。只提示、不抛出、不阻塞。
    /// </summary>
    public void NotifyUnhandledError()
        => ShowToast("操作出错了，已写入日志（%APPDATA%\\CloudLitePlayer\\crash.log）");

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = new CancellationTokenSource();
        var ct = _toastCts.Token;

        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(2600, ct);
            ToastBanner.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private static string FormatTime(TimeSpan ts)
        => ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

    #endregion

    #region Cover Rhythm Effect

    private readonly AudioPeakMeter _peakMeter = new();
    private bool _isCoverRhythmHooked;
    private long _lastBeatTicks;
    private double _beatEnvelope;
    private double _beatEnergyAvg;
    private double _beatPunch;
    private double _rhythmPhase;
    private double _fluidPhase;
    private System.Windows.Media.Imaging.BitmapSource? _lastSoftMeshBitmap;

    /// <summary>
    /// 根据所选背景风格生成低开销预模糊纹理：
    /// - "CinematicCover"（电影焦外）：截取封面视觉中心 78%，320x320 2 遍 r=3 电影镜头浅景深柔焦 + 影院暗房压光，清晰保留封面主体氛围；
    /// - "BlurredCover"（封面高斯）：截取封面视觉中心 72%，128x128 3 遍 r=9 深度柔化 + 深丝绒色调映射；
    /// - "FluidGlow"（流光渐变）：初版 v1.0.0 经典 64x64 2 遍 r=2 液态流光网格（配合双层放大旋转 + 4 团色斑）。
    /// </summary>
    private static System.Windows.Media.Imaging.BitmapSource? CreateSoftMeshBitmap(System.Windows.Media.Imaging.BitmapSource source, string style)
    {
        try
        {
            if (style == "FluidGlow")
            {
                // 还原 v1.0.0 初版经典液态流光网格：64x64 两次 radius=2 柔和模糊（配合双层放大旋转 + 4 团色斑）
                const int fluidSize = 64;
                var fluidScaled = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(
                    (double)fluidSize / Math.Max(1, source.PixelWidth),
                    (double)fluidSize / Math.Max(1, source.PixelHeight)));
                var fluidFmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(fluidScaled, PixelFormats.Bgra32, null, 0);
                int fluidStride = fluidSize * 4;
                var fluidBuf = new byte[fluidSize * fluidStride];
                var fluidTmp = new byte[fluidSize * fluidStride];
                fluidFmt.CopyPixels(fluidBuf, fluidStride, 0);

                const int fr = 2;
                const int fdiv = fr * 2 + 1;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int y = 0; y < fluidSize; y++)
                    {
                        int row = y * fluidStride;
                        for (int x = 0; x < fluidSize; x++)
                        {
                            int b = 0, g = 0, rr = 0;
                            for (int k = -fr; k <= fr; k++)
                            {
                                int sx = Math.Clamp(x + k, 0, fluidSize - 1) * 4;
                                b += fluidBuf[row + sx];
                                g += fluidBuf[row + sx + 1];
                                rr += fluidBuf[row + sx + 2];
                            }
                            int dst = row + x * 4;
                            fluidTmp[dst] = (byte)(b / fdiv);
                            fluidTmp[dst + 1] = (byte)(g / fdiv);
                            fluidTmp[dst + 2] = (byte)(rr / fdiv);
                            fluidTmp[dst + 3] = 255;
                        }
                    }
                    for (int x = 0; x < fluidSize; x++)
                    {
                        int col = x * 4;
                        for (int y = 0; y < fluidSize; y++)
                        {
                            int b = 0, g = 0, rr = 0;
                            for (int k = -fr; k <= fr; k++)
                            {
                                int sy = Math.Clamp(y + k, 0, fluidSize - 1) * fluidStride + col;
                                b += fluidTmp[sy];
                                g += fluidTmp[sy + 1];
                                rr += fluidTmp[sy + 2];
                            }
                            int dst = y * fluidStride + col;
                            fluidBuf[dst] = (byte)(b / fdiv);
                            fluidBuf[dst + 1] = (byte)(g / fdiv);
                            fluidBuf[dst + 2] = (byte)(rr / fdiv);
                            fluidBuf[dst + 3] = 255;
                        }
                    }
                }

                var fluidWb = System.Windows.Media.Imaging.BitmapSource.Create(fluidSize, fluidSize, 96, 96, PixelFormats.Bgra32, null, fluidBuf, fluidStride);
                fluidWb.Freeze();
                return fluidWb;
            }

            if (style == "CinematicCover")
            {
                // 高级哑光丝绸氛围背景（克制莫兰迪影院色域、同色相压光不掺冷黑、零荧光廉价感）：
                // 1) 在 160x160 上做 3 遍 r=18 超宽柔焦，化开封面为极其均匀的丝绸氛围色域；
                // 2) 自适应色度约束：淡雅封面轻提 1.08x 保留气息，高饱和封面柔和回压至克制色域，杜绝塑料荧光色；
                // 3) 同色相柔光映射：将整体平均亮度柔和规整到 ~0.27~0.37 的高级哑光区间，不掺冷蓝黑，微暗角仅 0.10。
                const int blurSize = 160;
                var bScaled = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(
                    (double)blurSize / Math.Max(1, source.PixelWidth),
                    (double)blurSize / Math.Max(1, source.PixelHeight)));
                var bFmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(bScaled, PixelFormats.Bgra32, null, 0);
                int bStride = blurSize * 4;
                var bBuf = new byte[blurSize * bStride];
                var bTmp = new byte[blurSize * bStride];
                bFmt.CopyPixels(bBuf, bStride, 0);

                const int br = 18;
                const int bdiv = br * 2 + 1;
                for (int pass = 0; pass < 3; pass++)
                {
                    for (int y = 0; y < blurSize; y++)
                    {
                        int row = y * bStride;
                        int b = 0, g = 0, rr = 0;
                        for (int k = -br; k <= br; k++)
                        {
                            int sx = Math.Clamp(k, 0, blurSize - 1) * 4;
                            b += bBuf[row + sx];
                            g += bBuf[row + sx + 1];
                            rr += bBuf[row + sx + 2];
                        }
                        for (int x = 0; x < blurSize; x++)
                        {
                            int dst = row + x * 4;
                            bTmp[dst] = (byte)(b / bdiv);
                            bTmp[dst + 1] = (byte)(g / bdiv);
                            bTmp[dst + 2] = (byte)(rr / bdiv);
                            bTmp[dst + 3] = 255;

                            int remX = Math.Clamp(x - br, 0, blurSize - 1) * 4;
                            int addX = Math.Clamp(x + br + 1, 0, blurSize - 1) * 4;
                            b += bBuf[row + addX] - bBuf[row + remX];
                            g += bBuf[row + addX + 1] - bBuf[row + remX + 1];
                            rr += bBuf[row + addX + 2] - bBuf[row + remX + 2];
                        }
                    }
                    for (int x = 0; x < blurSize; x++)
                    {
                        int col = x * 4;
                        int b = 0, g = 0, rr = 0;
                        for (int k = -br; k <= br; k++)
                        {
                            int sy = Math.Clamp(k, 0, blurSize - 1) * bStride + col;
                            b += bTmp[sy];
                            g += bTmp[sy + 1];
                            rr += bTmp[sy + 2];
                        }
                        for (int y = 0; y < blurSize; y++)
                        {
                            int dst = y * bStride + col;
                            bBuf[dst] = (byte)(b / bdiv);
                            bBuf[dst + 1] = (byte)(g / bdiv);
                            bBuf[dst + 2] = (byte)(rr / bdiv);
                            bBuf[dst + 3] = 255;

                            int remY = Math.Clamp(y - br, 0, blurSize - 1) * bStride + col;
                            int addY = Math.Clamp(y + br + 1, 0, blurSize - 1) * bStride + col;
                            b += bTmp[addY] - bTmp[remY];
                            g += bTmp[addY + 1] - bTmp[remY + 1];
                            rr += bTmp[addY + 2] - bTmp[remY + 2];
                        }
                    }
                }

                // 统计封面平均亮度，按同色相柔和压光到高级哑光阅读区间（深色封面不过黑、亮色/白底封面不刺眼发灰）
                double lumSum = 0.0;
                int lumCount = 0;
                for (int i = 0; i < bBuf.Length; i += 16)
                {
                    lumSum += (0.299 * bBuf[i + 2] + 0.587 * bBuf[i + 1] + 0.114 * bBuf[i]) / 255.0;
                    lumCount++;
                }
                double avgLum = lumCount > 0 ? lumSum / lumCount : 0.4;
                double targetLum = Math.Clamp(0.24 + avgLum * 0.20, 0.24, 0.39);
                double exposure = avgLum > 0.05 ? Math.Clamp(targetLum / avgLum, 0.46, 1.12) : 1.0;

                const int outSize = 512;
                int outStride = outSize * 4;
                var outBuf = new byte[outSize * outStride];
                const double scale = (blurSize - 1) / (double)(outSize - 1);

                for (int y = 0; y < outSize; y++)
                {
                    double sy = y * scale;
                    int y0 = (int)sy;
                    int y1 = Math.Min(blurSize - 1, y0 + 1);
                    double fy = sy - y0;
                    double v = y / (double)(outSize - 1);
                    double dy = (v - 0.5) * 1.25;
                    int row0 = y0 * bStride;
                    int row1 = y1 * bStride;
                    int outRow = y * outStride;

                    for (int x = 0; x < outSize; x++)
                    {
                        double sx = x * scale;
                        int x0 = (int)sx;
                        int x1 = Math.Min(blurSize - 1, x0 + 1);
                        double fx = sx - x0;

                        int i00 = row0 + x0 * 4;
                        int i10 = row0 + x1 * 4;
                        int i01 = row1 + x0 * 4;
                        int i11 = row1 + x1 * 4;

                        double w00 = (1.0 - fx) * (1.0 - fy);
                        double w10 = fx * (1.0 - fy);
                        double w01 = (1.0 - fx) * fy;
                        double w11 = fx * fy;

                        double b = (bBuf[i00] * w00 + bBuf[i10] * w10 + bBuf[i01] * w01 + bBuf[i11] * w11) / 255.0;
                        double g = (bBuf[i00 + 1] * w00 + bBuf[i10 + 1] * w10 + bBuf[i01 + 1] * w01 + bBuf[i11 + 1] * w11) / 255.0;
                        double red = (bBuf[i00 + 2] * w00 + bBuf[i10 + 2] * w10 + bBuf[i01 + 2] * w01 + bBuf[i11 + 2] * w11) / 255.0;

                        // 同色相柔和曝光调节 + 极轻微胶片肩部压缩（高光不过曝、暗部保有温润底色）
                        red = Math.Clamp(red * exposure, 0.0, 1.0);
                        g = Math.Clamp(g * exposure, 0.0, 1.0);
                        b = Math.Clamp(b * exposure, 0.0, 1.0);

                        // 自适应克制色度：中低饱和微提纯 1.08x，高饱和自动柔化防荧光塑料感
                        double maxC = Math.Max(red, Math.Max(g, b));
                        double minC = Math.Min(red, Math.Min(g, b));
                        double chroma = maxC > 0.001 ? (maxC - minC) / maxC : 0.0;
                        double sat = chroma > 0.52 ? (0.52 / chroma) * 0.96 : 1.08;
                        double lum = 0.299 * red + 0.587 * g + 0.114 * b;
                        red = Math.Clamp(lum + (red - lum) * sat, 0.0, 1.0);
                        g = Math.Clamp(lum + (g - lum) * sat, 0.0, 1.0);
                        b = Math.Clamp(lum + (b - lum) * sat, 0.0, 1.0);

                        // 极轻丝绸暗角（0.10，不抢色相、不发黑发脏）+ 柔和暗部托底避免纯死黑
                        double u = x / (double)(outSize - 1);
                        double dx = (u - 0.5) * 1.25;
                        double r2 = Math.Clamp(dx * dx + dy * dy, 0.0, 1.0);
                        double vig = 1.0 - 0.10 * r2;

                        int di = outRow + x * 4;
                        outBuf[di] = (byte)Math.Clamp(Math.Round(b * vig * 255.0), 14, 215);
                        outBuf[di + 1] = (byte)Math.Clamp(Math.Round(g * vig * 255.0), 14, 215);
                        outBuf[di + 2] = (byte)Math.Clamp(Math.Round(red * vig * 255.0), 14, 215);
                        outBuf[di + 3] = 255;
                    }
                }

                var cWb = System.Windows.Media.Imaging.BitmapSource.Create(outSize, outSize, 96, 96, PixelFormats.Bgra32, null, outBuf, outStride);
                cWb.Freeze();
                return cWb;
            }

            int srcW = Math.Max(1, source.PixelWidth);
            int srcH = Math.Max(1, source.PixelHeight);

            // 1. 截取专辑封面视觉中心（中央 72% 正方形区域，保留完整主体构图同时避开边缘黑/白框）
            int minSide = Math.Min(srcW, srcH);
            int cropSide = Math.Max(1, (int)Math.Round(minSide * 0.72));
            int cropX = Math.Clamp((srcW - cropSide) / 2, 0, Math.Max(0, srcW - cropSide));
            int cropY = Math.Clamp((srcH - cropSide) / 2, 0, Math.Max(0, srcH - cropSide));
            var cropped = new System.Windows.Media.Imaging.CroppedBitmap(source, new Int32Rect(cropX, cropY, cropSide, cropSide));

            // 2. 缩放到 128x128 做 3 遍 radius=9 深柔化高斯模糊（彻底化开人像/杂物轮廓成纯粹色域，配合深丝绒蒙版高级通透）
            const int size = 128;
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(cropped, new ScaleTransform(
                (double)size / Math.Max(1, cropped.PixelWidth),
                (double)size / Math.Max(1, cropped.PixelHeight)));
            var fmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int stride = size * 4;
            var buf = new byte[size * stride];
            var tmp = new byte[size * stride];
            fmt.CopyPixels(buf, stride, 0);

            const int r = 9;
            const int div = r * 2 + 1;
            for (int pass = 0; pass < 3; pass++)
            {
                // O(N) sliding-window horizontal pass (bit-identical to naive sum, 10x faster!)
                for (int y = 0; y < size; y++)
                {
                    int row = y * stride;
                    int bSum = 0, gSum = 0, rSum = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int sx = Math.Clamp(k, 0, size - 1) * 4;
                        bSum += buf[row + sx];
                        gSum += buf[row + sx + 1];
                        rSum += buf[row + sx + 2];
                    }
                    for (int x = 0; x < size; x++)
                    {
                        int dst = row + x * 4;
                        tmp[dst] = (byte)(bSum / div);
                        tmp[dst + 1] = (byte)(gSum / div);
                        tmp[dst + 2] = (byte)(rSum / div);
                        tmp[dst + 3] = 255;

                        int outX = Math.Clamp(x - r, 0, size - 1) * 4;
                        int inX = Math.Clamp(x + r + 1, 0, size - 1) * 4;
                        bSum += buf[row + inX] - buf[row + outX];
                        gSum += buf[row + inX + 1] - buf[row + outX + 1];
                        rSum += buf[row + inX + 2] - buf[row + outX + 2];
                    }
                }
                // O(N) sliding-window vertical pass
                for (int x = 0; x < size; x++)
                {
                    int col = x * 4;
                    int bSum = 0, gSum = 0, rSum = 0;
                    for (int k = -r; k <= r; k++)
                    {
                        int sy = Math.Clamp(k, 0, size - 1) * stride + col;
                        bSum += tmp[sy];
                        gSum += tmp[sy + 1];
                        rSum += tmp[sy + 2];
                    }
                    for (int y = 0; y < size; y++)
                    {
                        int dst = y * stride + col;
                        buf[dst] = (byte)(bSum / div);
                        buf[dst + 1] = (byte)(gSum / div);
                        buf[dst + 2] = (byte)(rSum / div);
                        buf[dst + 3] = 255;

                        int outY = Math.Clamp(y - r, 0, size - 1) * stride + col;
                        int inY = Math.Clamp(y + r + 1, 0, size - 1) * stride + col;
                        bSum += tmp[inY] - tmp[outY];
                        gSum += tmp[inY + 1] - tmp[outY + 1];
                        rSum += tmp[inY + 2] - tmp[outY + 2];
                    }
                }
            }

            // 暗房色调映射：提纯色彩饱和度（1.55x）并压实灰白雾感（gamma 1.35），即使浅灰/纯白封面也能呈现深邃通透的暗调氛围
            for (int i = 0; i < buf.Length; i += 4)
            {
                double b = buf[i] / 255.0;
                double g = buf[i + 1] / 255.0;
                double rr = buf[i + 2] / 255.0;

                // Gamma 压暗中间灰雾，让暗部更沉稳、高光不发白发脏
                rr = Math.Pow(Math.Clamp(rr, 0, 1), 1.35);
                g = Math.Pow(Math.Clamp(g, 0, 1), 1.35);
                b = Math.Pow(Math.Clamp(b, 0, 1), 1.35);

                double lum = 0.299 * rr + 0.587 * g + 0.114 * b;
                const double sat = 1.55;
                rr = lum + (rr - lum) * sat;
                g = lum + (g - lum) * sat;
                b = lum + (b - lum) * sat;

                // 限制最高亮度避免浅色封面发灰发白
                double cap = lum > 0.52 ? (0.52 / lum) : 1.0;
                buf[i] = (byte)Math.Clamp(b * cap * 235.0, 8, 210);
                buf[i + 1] = (byte)Math.Clamp(g * cap * 235.0, 8, 210);
                buf[i + 2] = (byte)Math.Clamp(rr * cap * 235.0, 8, 210);
            }

            var wb = System.Windows.Media.Imaging.BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, buf, stride);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private void StartCoverRhythm()
    {
        if (!CanAnimateLyrics || _settings.UltraLowMemoryMode)
        {
            StopCoverRhythm();
            return;
        }

        if (LyricsMeshPrevImage.Source == null && _lastSoftMeshBitmap != null)
        {
            LyricsMeshPrevImage.Source = _lastSoftMeshBitmap;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = _lastSoftMeshBitmap;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = _lastSoftMeshBitmap;
        }

        _lastBeatTicks = Stopwatch.GetTimestamp();
        if (!_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = true;
            CompositionTarget.Rendering += OnCoverRhythmRendering;
        }
    }

    private void StopCoverRhythm()
    {
        if (_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = false;
            CompositionTarget.Rendering -= OnCoverRhythmRendering;
        }
        if (!_isLyricsViewOpen || _settings.UltraLowMemoryMode) ResetCoverRhythmVisuals();
    }

    private void ResetCoverRhythmVisuals()
    {
        _beatEnvelope = 0;
        _beatEnergyAvg = 0;
        _beatPunch = 0;
        if (BigCoverBeatScale != null)
        {
            BigCoverBeatScale.ScaleX = 1.0;
            BigCoverBeatScale.ScaleY = 1.0;
        }
        if (BigCoverBeatRotate != null)
            BigCoverBeatRotate.Angle = 0.0;
        if (BigCoverAuraScale != null)
        {
            BigCoverAuraScale.ScaleX = 1.0;
            BigCoverAuraScale.ScaleY = 1.0;
        }
        ResetLyricsVisualizerBars();
        if (BigCoverAura != null)
            BigCoverAura.Opacity = 0.24;
        if (BigCoverSheen != null)
            BigCoverSheen.Opacity = 0.08;
        if (BigCoverSheenTranslate != null)
            BigCoverSheenTranslate.X = 0;
        string style = NormalizedLyricsBgStyle;
        bool isFluid = style == "FluidGlow";
        bool isCinematic = style == "CinematicCover";
        if (LyricsMeshPrevImage != null)
            LyricsMeshPrevImage.Opacity = isFluid ? 0.72 : (isCinematic ? 1.0 : 0.94);
        if (Mesh1Scale != null)
        {
            double s1 = isFluid ? 1.85 : (isCinematic ? 1.10 : 1.16);
            Mesh1Scale.ScaleX = s1;
            Mesh1Scale.ScaleY = s1;
        }
        if (SilkShear != null) SilkShear.AngleX = SilkShear.AngleY = 0;
        if (Mesh1Rotate != null) Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null) { Mesh1Translate.X = 0; Mesh1Translate.Y = 0; }
        if (Mesh2Scale != null)
        {
            double s2 = isFluid ? 2.15 : 1.16;
            Mesh2Scale.ScaleX = s2;
            Mesh2Scale.ScaleY = s2;
        }
        if (Mesh2Rotate != null) Mesh2Rotate.Angle = isFluid ? 120 : 0;
        if (Blob1Scale != null) { Blob1Scale.ScaleX = 1.0; Blob1Scale.ScaleY = 1.0; }
        if (Blob2Scale != null) { Blob2Scale.ScaleX = 1.0; Blob2Scale.ScaleY = 1.0; }
        if (Blob3Scale != null) { Blob3Scale.ScaleX = 1.0; Blob3Scale.ScaleY = 1.0; }
        if (Blob4Scale != null) { Blob4Scale.ScaleX = 1.0; Blob4Scale.ScaleY = 1.0; }
    }

    private double _ambientAccumDt;

    private void OnCoverRhythmRendering(object? sender, EventArgs e)
    {
        if (!CanAnimateLyrics || _settings.UltraLowMemoryMode)
        {
            StopCoverRhythm();
            return;
        }

        if (!_isDraggingSlider && _lyricsBound && !_initialLyricLayout)
        {
            var position = _player.Position;
            UpdateBreath(position);
            if (_settings.EnableWordByWordLyrics) UpdateActiveLyricWordProgress(position);
        }

        long now = Stopwatch.GetTimestamp();
        if (now < _coverFocusAnimUntilTicks || now < _lyricScrollAnimUntilTicks)
            return;
        // 正在手动滚轮滑动歌词时，暂缓背景/海浪/封面每帧更新，避免抢占 WPF 唯一合成线程导致滚歌词掉帧
        if (_isRenderHooked)
            return;
        double rawDt = (now - _lastBeatTicks) / (double)Stopwatch.Frequency;
        // 背景流光、封面律动与海浪频谱随刷新率档位优雅缩放（30Hz 省电 / 60Hz 均衡 / 垂直同步与高刷平滑 60Hz）
        double maxRhythmHz = _settings.TargetFps switch
        {
            30 => 24.0,
            60 => 45.0,
            _ => 60.0
        };
        double minFrameInterval = 1.0 / maxRhythmHz;
        if (rawDt < minFrameInterval * 0.85)
            return;
        double dt = Math.Clamp(rawDt, 0.001, 0.05);
        _lastBeatTicks = now;

        double targetEnergy = 0.0;
        double targetPunch = 0.0;
        bool isAudible = _player.IsPlaying && !_player.IsMuted && _player.Volume > 0.005;

        bool hasFftFrame = false;
        if (isAudible && (_settings.EnableCoverRhythm || _settings.EnableLyricsVisualizer || _settings.EnableAmbientMotion))
        {
            _rhythmPhase += dt;
            // 直接使用 BASS 进程内 FFT 能量（0 跨进程 COM RPC，彻底消除 WASAPI AudioMeter 偶发阻塞 UI 线程）
            hasFftFrame = _player.TryGetSpectrum(_vizFftBuffer);
            if (hasFftFrame)
            {
                double sum = 0.0;
                for (int b = 1; b <= 24; b++)
                    sum += _vizFftBuffer[b];
                double level = Math.Pow(Math.Clamp((sum / 24.0) * 6.5, 0.0, 1.0), 0.78);
                _beatEnergyAvg += (level - _beatEnergyAvg) * (1.0 - Math.Exp(-3.2 * dt));
                double transient = Math.Max(0.0, level - _beatEnergyAvg * 0.92);
                targetEnergy = level;
                targetPunch = Math.Min(1.0, transient * 2.6);
            }
            else
            {
                targetEnergy = 0.25 + 0.18 * (0.5 + 0.5 * Math.Sin(_rhythmPhase * 2.4));
                targetPunch = 0.12 * Math.Pow(0.5 + 0.5 * Math.Sin(_rhythmPhase * 4.2), 3);
            }
        }

        // 帧率无关的指数平滑（60Hz / 120Hz / 144Hz 观感完全一致）
        double envRate = targetEnergy > _beatEnvelope ? 15.0 : 5.5;
        _beatEnvelope += (targetEnergy - _beatEnvelope) * (1.0 - Math.Exp(-envRate * dt));

        double punchRate = targetPunch > _beatPunch ? 22.0 : 7.5;
        _beatPunch += (targetPunch - _beatPunch) * (1.0 - Math.Exp(-punchRate * dt));

        if (_settings.EnableCoverRhythm)
        {
            // 柔和呼吸 + 节拍脉冲：静音时平滑回归静止，取消静音即刻恢复律动
            double breath = isAudible ? 0.0045 * Math.Sin(_rhythmPhase * 1.9) : 0.0;
            double coverScale = 1.0 + breath + _beatEnvelope * 0.018 + _beatPunch * 0.022;
            BigCoverBeatScale.ScaleX = coverScale;
            BigCoverBeatScale.ScaleY = coverScale;

            // 极轻微的律动浮摆（±0.42°），增加立体呼吸感而不眩晕
            double tilt = isAudible
                ? Math.Sin(_rhythmPhase * 1.35) * (0.22 + _beatEnvelope * 0.24)
                : 0.0;
            BigCoverBeatRotate.Angle = tilt;

            // 封面背光光晕随鼓点扩散与提亮（独立于 BigCoverContainer 外部，不破坏封面 BitmapCache）
            double auraScale = 0.98 + _beatEnvelope * 0.14 + _beatPunch * 0.12;
            BigCoverAuraScale.ScaleX = auraScale;
            BigCoverAuraScale.ScaleY = auraScale;
            BigCoverAura.Opacity = Math.Clamp(0.20 + _beatEnvelope * 0.42 + _beatPunch * 0.26, 0.16, 0.86);
        }

        if (_settings.EnableAmbientMotion)
        {
            // 动态背景漂移/旋流本身速度极缓，独立限频 30Hz 更新；配合 ImmersiveBackdropHost 0.35x 常驻 GPU 缓存，其余帧直接零重绘复用纹理
            _ambientAccumDt += dt;
            if (_ambientAccumDt >= (1.0 / 30.0))
            {
                double ambDt = _ambientAccumDt;
                _ambientAccumDt = 0;

                double flowSpeed = _player.IsPlaying
                    ? (0.35 + _beatEnvelope * 0.55)
                    : 0.08;
                _fluidPhase += ambDt * flowSpeed;

                if (NormalizedLyricsBgStyle == "CinematicCover")
                {
                    // One shared transform keeps both cover layers aligned during a dissolve.
                    double phase = _fluidPhase;
                    Mesh1Scale.ScaleX = 1.16 + 0.024 * Math.Sin(phase * 0.57);
                    Mesh1Scale.ScaleY = 1.16 + 0.025 * Math.Cos(phase * 0.48);
                    SilkShear.AngleX = 2.1 * Math.Sin(phase * 0.46);
                    SilkShear.AngleY = 0.85 * Math.Sin(phase * 0.37);
                    Mesh1Rotate.Angle = 0.8 * Math.Sin(phase * 0.28);
                    Mesh1Translate.X = LyricsMeshLayer.ActualWidth * 0.025 * Math.Sin(phase * 0.41);
                    Mesh1Translate.Y = LyricsMeshLayer.ActualHeight * 0.023 * Math.Sin(phase * 0.33);
                    LyricsMeshPrevImage.Opacity = 1.0;
                }
                else
                {
                    // 主色弥散：4 团封面主色调柔焦云团随音乐轻柔呼吸漂移
                    double b1 = 1.0 + _beatEnvelope * 0.14 + 0.06 * Math.Sin(_fluidPhase * 0.65);
                    double b2 = 1.0 + _beatEnvelope * 0.12 + 0.06 * Math.Cos(_fluidPhase * 0.52);
                    double b3 = 1.0 + _beatEnvelope * 0.10 + 0.05 * Math.Sin(_fluidPhase * 0.48 + 1.2);
                    double b4 = 1.0 + _beatEnvelope * 0.12 + 0.05 * Math.Cos(_fluidPhase * 0.58 + 2.1);
                    if (Blob1Scale != null) { Blob1Scale.ScaleX = b1; Blob1Scale.ScaleY = b1; }
                    if (Blob2Scale != null) { Blob2Scale.ScaleX = b2; Blob2Scale.ScaleY = b2; }
                    if (Blob3Scale != null) { Blob3Scale.ScaleX = b3; Blob3Scale.ScaleY = b3; }
                    if (Blob4Scale != null) { Blob4Scale.ScaleX = b4; Blob4Scale.ScaleY = b4; }
                }
            }
        }

        if (_settings.EnableLyricsVisualizer)
            UpdateLyricsVisualizerFrame(dt, hasFftFrame);
    }

    private const int WavePointCount = 28;
    private const double WaveCanvasW = 360.0;
    private const double WaveCanvasH = 54.0;
    private double[]? _waveFrontLevels;
    private double[]? _waveBackLevels;
    private readonly float[] _vizFftBuffer = new float[128];
    private double _wavePhase;
    private PolyQuadraticBezierSegment? _waveBackBezier;
    private LineSegment? _waveBackStartLine;
    private LineSegment? _waveBackEndLine;
    private PolyQuadraticBezierSegment? _waveFrontBezier;
    private LineSegment? _waveFrontStartLine;
    private LineSegment? _waveFrontEndLine;

    private static (LineSegment startLine, PolyQuadraticBezierSegment bezier, LineSegment endLine) EnsureWaveGeometry(System.Windows.Shapes.Path? path)
    {
        var startLine = new LineSegment(new Point(0, WaveCanvasH), isStroked: false);
        var pts = new PointCollection((WavePointCount - 1) * 2);
        for (int i = 0; i < (WavePointCount - 1) * 2; i++)
            pts.Add(new Point(0, WaveCanvasH));
        var bezier = new PolyQuadraticBezierSegment(pts, isStroked: false);
        var endLine = new LineSegment(new Point(WaveCanvasW, WaveCanvasH), isStroked: false);
        var closeLine = new LineSegment(new Point(WaveCanvasW, WaveCanvasH), isStroked: false);

        var fig = new PathFigure
        {
            StartPoint = new Point(0, WaveCanvasH),
            IsFilled = true,
            IsClosed = true
        };
        fig.Segments.Add(startLine);
        fig.Segments.Add(bezier);
        fig.Segments.Add(endLine);
        fig.Segments.Add(closeLine);

        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        if (path != null)
            path.Data = geom;
        return (startLine, bezier, endLine);
    }

    private void InitLyricsVisualizerBars()
    {
        if (_waveFrontLevels != null)
            return;

        _waveFrontLevels = new double[WavePointCount];
        _waveBackLevels = new double[WavePointCount];
        (_waveBackStartLine, _waveBackBezier, _waveBackEndLine) = EnsureWaveGeometry(LyricsWaveBackPath);
        (_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine) = EnsureWaveGeometry(LyricsWaveFrontPath);
        ResetLyricsVisualizerBars();
    }

    private void ResetLyricsVisualizerBars()
    {
        if (_waveFrontLevels == null || _waveBackLevels == null) return;
        for (int i = 0; i < WavePointCount; i++)
        {
            _waveFrontLevels[i] = 0.0;
            _waveBackLevels[i] = 0.0;
        }
        UpdateWaveGeometryInPlace(_waveBackStartLine, _waveBackBezier, _waveBackEndLine, _waveBackLevels, baseHeight: 3.5);
        UpdateWaveGeometryInPlace(_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine, _waveFrontLevels, baseHeight: 2.2);
    }

    private void UpdateLyricsVisualizerFrame(double dt, bool hasFft)
    {
        if (_waveFrontLevels == null || _waveBackLevels == null)
            return;

        _wavePhase += dt * (hasFft ? (1.35 + _beatEnvelope * 1.9) : 0.48);

        // 更柔和的液态惯性阻尼（彻底消除瞬时跳变与抖动感）
        double attack = 1.0 - Math.Exp(-6.8 * dt);
        double decay = 1.0 - Math.Exp(-3.2 * dt);

        // 先读取各节点目标高度（低中频驱动中央涌浪，高频驱动两侧微波，左右边缘正弦平滑收束）
        for (int i = 0; i < WavePointCount; i++)
        {
            double t = (double)i / (WavePointCount - 1); // 0..1
            double window = Math.Sin(Math.PI * t);       // 两端柔和归零，中间饱满
            window = Math.Pow(window, 0.78);

            double targetFront = 0.0;
            double targetBack = 0.0;

            if (hasFft)
            {
                // 对称频谱均值采样（用均值代替尖峰最大值，波形如丝绸般顺滑）
                double distFromCenter = Math.Abs(t * 2.0 - 1.0);
                int bin0 = Math.Clamp((int)(1 + Math.Pow(distFromCenter, 1.45) * 44), 1, 116);
                int bin1 = Math.Clamp(bin0 + 3, bin0, 122);
                double sum = 0.0;
                for (int b = bin0; b <= bin1; b++)
                    sum += _vizFftBuffer[b];
                double mag = sum / (bin1 - bin0 + 1);

                double energy = Math.Sqrt(Math.Clamp(mag * (2.6 + distFromCenter * 1.5), 0.0, 1.0));
                double swellFront = 0.58 + 0.42 * Math.Sin(_wavePhase * 1.25 + t * Math.PI * 2.8);
                double swellBack = 0.58 + 0.42 * Math.Cos(_wavePhase * 0.92 - t * Math.PI * 2.2 + 0.8);

                targetFront = (4.0 + energy * 26.0 * swellFront) * window;
                targetBack = (5.5 + energy * 33.0 * swellBack) * window;
            }
            else
            {
                // 暂停/静音时保持极轻柔连绵的丝滑微潮
                targetFront = (1.8 + 1.4 * Math.Sin(_wavePhase + t * Math.PI * 2.2)) * window;
                targetBack = (2.6 + 1.8 * Math.Cos(_wavePhase * 0.78 - t * Math.PI * 1.8)) * window;
            }

            double prevF = _waveFrontLevels[i];
            _waveFrontLevels[i] = prevF + (targetFront - prevF) * (targetFront > prevF ? attack : decay);

            double prevB = _waveBackLevels[i];
            _waveBackLevels[i] = prevB + (targetBack - prevB) * (targetBack > prevB ? attack * 0.75 : decay * 0.75);
        }

        // 3 遍空间高斯平滑（[1,2,1]/4），让整条海浪曲线达到液态丝绸级顺滑，绝无折角
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 1; i < WavePointCount - 1; i++)
            {
                _waveFrontLevels[i] = (_waveFrontLevels[i - 1] + _waveFrontLevels[i] * 2.0 + _waveFrontLevels[i + 1]) * 0.25;
                _waveBackLevels[i] = (_waveBackLevels[i - 1] + _waveBackLevels[i] * 2.0 + _waveBackLevels[i + 1]) * 0.25;
            }
        }

        UpdateWaveGeometryInPlace(_waveBackStartLine, _waveBackBezier, _waveBackEndLine, _waveBackLevels, baseHeight: 4.5);
        UpdateWaveGeometryInPlace(_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine, _waveFrontLevels, baseHeight: 2.8);
    }

    /// <summary>原地复用 PathGeometry 节点坐标（每帧 0 堆分配，彻底消除原先每秒新建 96 个 StreamGeometry 引发的周期性 GC 掉帧）。</summary>
    private static void UpdateWaveGeometryInPlace(
        LineSegment? startLine,
        PolyQuadraticBezierSegment? bezier,
        LineSegment? endLine,
        double[] levels,
        double baseHeight)
    {
        if (startLine == null || bezier == null || endLine == null) return;
        int n = levels.Length;
        double stepX = WaveCanvasW / (n - 1);
        var pts = bezier.Points;

        double y0 = Math.Clamp(WaveCanvasH - baseHeight - levels[0], 4.0, WaveCanvasH);
        startLine.Point = new Point(0, y0);

        for (int i = 0; i < n - 1; i++)
        {
            double x1 = i * stepX;
            double y1 = Math.Clamp(WaveCanvasH - baseHeight - levels[i], 4.0, WaveCanvasH);
            double x2 = (i + 1) * stepX;
            double y2 = Math.Clamp(WaveCanvasH - baseHeight - levels[i + 1], 4.0, WaveCanvasH);
            pts[i * 2] = new Point(x1, y1);
            pts[i * 2 + 1] = new Point((x1 + x2) * 0.5, (y1 + y2) * 0.5);
        }

        double yLast = Math.Clamp(WaveCanvasH - baseHeight - levels[n - 1], 4.0, WaveCanvasH);
        endLine.Point = new Point(WaveCanvasW, yLast);
    }

    #endregion

    #region Play Queue Drawer & Global Shortcuts

    private bool _isQueueOpen;

    private void QueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(!_isQueueOpen);
    }

    private void CloseQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueueOverlayBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueuePanel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void SetQueueOpen(bool open)
    {
        if (_isQueueOpen == open) return;
        _isQueueOpen = open;

        var ease = SharedEaseOutCubic;
        var dur = TimeSpan.FromMilliseconds(open ? 210 : 170);

        if (open)
        {
            SearchSuggestPopup.IsOpen = false;

            RefreshQueueList();
            QueueOverlay.Visibility = Visibility.Visible;
            QueueGlassLayout();
            QueueOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            var queueSlideIn = new DoubleAnimation(340, 0, dur) { EasingFunction = ease };
            queueSlideIn.Completed += (_, _) =>
            {
                if (_isQueueOpen)
                    UpdateGlassBackdropRects();
            };
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, queueSlideIn);
        }
        else
        {
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 340, dur) { EasingFunction = ease });
            var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isQueueOpen)
                    QueueOverlay.Visibility = Visibility.Collapsed;
            };
            QueueOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void RefreshQueueList()
    {
        var queue = _player.Queue;
        QueueListBox.ItemsSource = null;
        QueueListBox.ItemsSource = queue;
        if (queue.Count > 0 && !string.IsNullOrWhiteSpace(_queueSourceName))
        {
            QueueSourceText.Text = $"来自：{_queueSourceName}";
            QueueSourceText.ToolTip = _queueSourceName;
            QueueSourceText.Visibility = Visibility.Visible;
        }
        else
        {
            QueueSourceText.Text = string.Empty;
            QueueSourceText.ToolTip = null;
            QueueSourceText.Visibility = Visibility.Collapsed;
        }
        QueueCountText.Text = $"共 {queue.Count} 首歌曲";

        if (_player.CurrentTrack is TrackItem current)
        {
            QueueListBox.SelectedItem = current;
            QueueListBox.ScrollIntoView(current);
        }
    }

    private static bool IsClickInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void QueuePinNextBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;

        _player.InsertNext(track);
        RefreshQueueList();
        ShowToast($"已置顶为下一首：《{track.Name}》");
    }

    private async void QueueRemoveBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;

        var (removed, wasCurrent, nextToPlay) = _player.RemoveFromQueue(track);
        if (!removed)
            return;

        RefreshQueueList();
        if (wasCurrent)
        {
            if (nextToPlay != null)
            {
                await PlayTrackAsync(nextToPlay);
            }
            else
            {
                _player.StopImmediatelyForSwitch();
                ShowToast("待播清单已清空");
                return;
            }
        }
        ShowToast($"已从待播移除：《{track.Name}》");
    }

    private async void QueueListBox_Click(object sender, MouseButtonEventArgs e)
    {
        if (IsClickInsideButton(e.OriginalSource as DependencyObject))
            return;
        if (QueueListBox.SelectedItem is TrackItem track &&
            (_player.CurrentTrack is not { } current || TrackKey.From(track) != TrackKey.From(current)))
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private async void QueueListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsClickInsideButton(e.OriginalSource as DependencyObject))
            return;
        if (QueueListBox.SelectedItem is TrackItem track)
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();

        // 鼠标侧键返回（XButton1）：浏览歌单 / 歌手 / 专辑后一键返回上一页
        if (e.ChangedButton == MouseButton.XButton1)
        {
            if (BackNavBtn.IsEnabled)
            {
                BackNavBtn_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }

    private void HandleGlobalHotkeyAction(HotkeyAction action)
    {
        if (_isReallyExiting || _recordingHotkeyAction != null || (IsActive && EditingText())) return;
        switch (action)
        {
            case HotkeyAction.PlayPause:
                PlayPauseBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.NextTrack:
                NextBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.PrevTrack:
                PrevBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.VolumeUp:
                AdjustVolumeByDelta(+2);
                break;
            case HotkeyAction.VolumeDown:
                AdjustVolumeByDelta(-2);
                break;
        }
    }

    private void AdjustVolumeByDelta(int deltaPct)
    {
        double baseVol = _player.IsMuted ? 0.0 : _volumeTargetRatio;
        if (_player.IsMuted && deltaPct > 0)
        {
            _player.Volume = _volumeVisualRatio;
            _player.IsMuted = false;
        }
        int curPct = (int)Math.Round(Math.Clamp(baseVol, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + deltaPct, 0, 100);
        double next = nextPct / 100.0;
        StartVolumeSmoothTo(next, tauSec: 0.048, applyToPlayer: true);
        if (!_isInLowPowerBackground)
            ShowTransientVolumeBadge();
        ScheduleSaveVolume(next);
    }

    private void ApplyGlobalHotkeys(bool showConflictToast)
    {
        if (_globalHotkeys == null) return;
        var failed = _globalHotkeys.ApplySettings(_settings);
        UpdateGlobalHotkeyVisuals();
        if (showConflictToast && failed.Count > 0)
            ShowToast($"被其他软件占用：{string.Join("、", failed)}（点击可自定义换键）");
    }

    private void UpdateGlobalHotkeyVisuals()
    {
        if (GlobalHotkeysPanel != null)
            GlobalHotkeysPanel.Visibility = _settings.EnableGlobalHotkeys ? Visibility.Visible : Visibility.Collapsed;

        var accent = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalBg = Application.Current.Resources["ThemeSurfaceBrush"] as Brush ?? Brushes.Transparent;
        var normalFg = Application.Current.Resources["ThemeTextPrimary"] as Brush ?? Brushes.White;

        void StyleBtn(Button? btn, HotkeyAction act, string combo)
        {
            if (btn == null) return;
            bool rec = _recordingHotkeyAction == act;
            bool conflict = !rec && _settings.EnableGlobalHotkeys && (_globalHotkeys?.IsFailed(act) == true);
            btn.Content = rec
                ? "请按下组合键... (Esc取消)"
                : (conflict ? $"{GlobalHotkeyService.FormatDisplay(combo)} · 被占用" : GlobalHotkeyService.FormatDisplay(combo));
            btn.Background = rec ? accent : normalBg;
            btn.Foreground = rec ? Brushes.White : (conflict ? BrushNeteaseRed : normalFg);
        }

        StyleBtn(HotkeyBtnPlayPause, HotkeyAction.PlayPause, _settings.HotkeyPlayPause);
        StyleBtn(HotkeyBtnNext, HotkeyAction.NextTrack, _settings.HotkeyNext);
        StyleBtn(HotkeyBtnPrev, HotkeyAction.PrevTrack, _settings.HotkeyPrev);
        StyleBtn(HotkeyBtnVolUp, HotkeyAction.VolumeUp, _settings.HotkeyVolUp);
        StyleBtn(HotkeyBtnVolDown, HotkeyAction.VolumeDown, _settings.HotkeyVolDown);
    }

    private void GlobalHotkeysToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _recordingHotkeyAction = null;
        _settings.EnableGlobalHotkeys = ChkGlobalHotkeys.IsChecked == true;
        UpdateGlobalHotkeyVisuals();
        AppSettingsService.SaveAsync(_settings);
        ApplyGlobalHotkeys(showConflictToast: true);
        if (_settings.EnableGlobalHotkeys)
            ShowToast("已开启全局快捷键（全屏游戏 / 托盘后台均可用）");
        else
            ShowToast("已关闭全局快捷键");
    }

    private void HotkeyRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag || !Enum.TryParse<HotkeyAction>(tag, out var act))
            return;

        if (_recordingHotkeyAction == act)
        {
            _recordingHotkeyAction = null;
            ApplyGlobalHotkeys(showConflictToast: false);
        }
        else
        {
            _recordingHotkeyAction = act;
            _globalHotkeys?.UnregisterAll(); // 录制期间暂解绑，避免旧热键拦截新输入
        }
        UpdateGlobalHotkeyVisuals();
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _recordingHotkeyAction = null;
        _settings.HotkeyPlayPause = "Ctrl+Shift+Space";
        _settings.HotkeyNext = "Ctrl+Shift+Right";
        _settings.HotkeyPrev = "Ctrl+Shift+Left";
        _settings.HotkeyVolUp = "Ctrl+Shift+Up";
        _settings.HotkeyVolDown = "Ctrl+Shift+Down";
        AppSettingsService.SaveAsync(_settings);
        UpdateGlobalHotkeyVisuals();
        ApplyGlobalHotkeys(showConflictToast: true);
        ShowToast("全局快捷键已恢复默认（Ctrl + Shift + 方向键/空格）");
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        MarkUserActivity();

        if (_recordingHotkeyAction is HotkeyAction recAction)
        {
            Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (actualKey == Key.Escape)
            {
                _recordingHotkeyAction = null;
                UpdateGlobalHotkeyVisuals();
                ApplyGlobalHotkeys(showConflictToast: false);
                e.Handled = true;
                return;
            }

            var combo = GlobalHotkeyService.BuildComboString(Keyboard.Modifiers, actualKey);
            if (!string.IsNullOrEmpty(combo))
            {
                switch (recAction)
                {
                    case HotkeyAction.PlayPause: _settings.HotkeyPlayPause = combo; break;
                    case HotkeyAction.NextTrack: _settings.HotkeyNext = combo; break;
                    case HotkeyAction.PrevTrack: _settings.HotkeyPrev = combo; break;
                    case HotkeyAction.VolumeUp: _settings.HotkeyVolUp = combo; break;
                    case HotkeyAction.VolumeDown: _settings.HotkeyVolDown = combo; break;
                }
                _recordingHotkeyAction = null;
                AppSettingsService.SaveAsync(_settings);
                UpdateGlobalHotkeyVisuals();
                ApplyGlobalHotkeys(showConflictToast: true);
                ShowToast($"快捷键已设为 {GlobalHotkeyService.FormatDisplay(combo)}");
            }
            e.Handled = true;
            return;
        }

        if (e.Handled || (Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase && e.Key is Key.Space or Key.Enter))
            return;
        if (HandlePlaybackKey(e.Key, Keyboard.Modifiers, e.IsRepeat, e))
            e.Handled = true;
        else if (e.Key == Key.Escape && !e.IsRepeat)
        {
            if (IsTrackBatchMode) ExitTrackBatchMode();
            else if (IsPlaylistBatchMode) ExitPlaylistBatchMode();
            else return;
            e.Handled = true;
        }
    }

    private async void StatsRankRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not StatsRankRowItem row)
            return;
        if (_statsRankTracks.Count == 0)
            return;

        _queueSourceName = _activeSource == MusicSource.QQ ? "QQ 音乐听歌排行" : "网易云听歌排行";
        SetPlaybackQueue(_statsRankTracks, row.Track);
        await PlayTrackAsync(row.Track);
    }

    private void CarouselScrollBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !double.TryParse(parts[1], out double delta))
            return;
        if (FindName(parts[0]) is not ScrollViewer sv)
            return;

        SmoothScrollHorizontal(sv, delta);
    }

    private void CarouselScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv)
            return;

        // 按住 Shift 滚轮时横向丝滑滚动歌单；普通滚轮直接冒泡给外层 DiscoverView 做纵向滚动
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            SmoothScrollHorizontal(sv, e.Delta > 0 ? -320 : 320);
            e.Handled = true;
            return;
        }

        e.Handled = true;
        var forward = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        DiscoverView.RaiseEvent(forward);
    }

    private readonly Dictionary<ScrollViewer, (double Current, double Target)> _globalSmoothScrolls = [];
    private bool _isGlobalSmoothHooked;
    private long _lastGlobalScrollTicks;

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        MarkUserActivity();

        // 音量区域 / Shift 横向滚轮由各自处理器接管，不抢占
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        if (e.OriginalSource is not DependencyObject origin)
            return;

        // 跳过音量滑杆区
        DependencyObject? cur = origin;
        while (cur != null)
        {
            if (cur is Slider)
                return;
            if (cur is FrameworkElement fe && fe.ToolTip is string tip && tip.Contains("音量"))
                return;
            cur = GetSafeVisualOrLogicalParent(cur);
        }

        // 查找最近的纵向可滚动 ScrollViewer（跳过横向歌单轮播栏，让纵滑直达外层 DiscoverView）
        ScrollViewer? targetSv = FindVerticalScrollViewer(origin);
        if (targetSv == null || targetSv.ScrollableHeight <= 0.5)
            return;

        // Let the lyric viewer handle both scrolling and the return to automatic tracking.
        if (ReferenceEquals(targetSv, LyricsScrollViewer)) return;

        double current = targetSv.VerticalOffset;
        bool continueActive = _globalSmoothScrolls.TryGetValue(targetSv, out var state) && Math.Abs(state.Current - current) < 24;
        double activeCurrent = continueActive ? state.Current : current;
        double baseTarget = continueActive ? state.Target : current;

        double nextTarget = Math.Clamp(baseTarget - e.Delta * 0.92, 0.0, targetSv.ScrollableHeight);
        _globalSmoothScrolls[targetSv] = (activeCurrent, nextTarget);

        if (!_isGlobalSmoothHooked)
        {
            _isGlobalSmoothHooked = true;
            _lastGlobalScrollTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnGlobalSmoothScrollRendering;
        }

        e.Handled = true;
    }

    private static DependencyObject? GetSafeVisualOrLogicalParent(DependencyObject node)
        => node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    private static ScrollViewer? FindVerticalScrollViewer(DependencyObject start)
    {
        DependencyObject? cur = start;
        while (cur != null)
        {
            if (cur is ScrollViewer sv &&
                sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                sv.ScrollableHeight > 0.5)
            {
                return sv;
            }
            cur = GetSafeVisualOrLogicalParent(cur);
        }
        return null;
    }

    private readonly List<ScrollViewer> _scrollActiveKeys = new(4);
    private readonly List<ScrollViewer> _scrollFinishedKeys = new(4);

    private void OnGlobalSmoothScrollRendering(object? sender, EventArgs e)
    {
        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastGlobalScrollTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastGlobalScrollTicks = now;

        // 帧率无关的指数惯性阻尼（60Hz / 120Hz / 144Hz 均为丝滑无极阻尼手感；复用缓冲列表，每帧零堆分配）
        double factor = 1.0 - Math.Exp(-13.5 * dt);
        _scrollActiveKeys.Clear();
        _scrollFinishedKeys.Clear();
        foreach (var key in _globalSmoothScrolls.Keys)
            _scrollActiveKeys.Add(key);

        for (int i = 0; i < _scrollActiveKeys.Count; i++)
        {
            var sv = _scrollActiveKeys[i];
            if (!_globalSmoothScrolls.TryGetValue(sv, out var state))
                continue;

            double target = Math.Clamp(state.Target, 0.0, sv.ScrollableHeight);
            double diff = target - state.Current;
            double dpiY = VisualTreeHelper.GetDpi(sv).DpiScaleY;
            if (!double.IsFinite(dpiY) || dpiY <= 0) dpiY = 1.0;

            if (Math.Abs(diff) < 0.35 || !sv.IsVisible)
            {
                double snappedTarget = Math.Clamp(Math.Round(target * dpiY) / dpiY, 0.0, sv.ScrollableHeight);
                sv.ScrollToVerticalOffset(snappedTarget);
                _scrollFinishedKeys.Add(sv);
            }
            else
            {
                double next = state.Current + diff * factor;
                double snappedNext = Math.Clamp(Math.Round(next * dpiY) / dpiY, 0.0, sv.ScrollableHeight);
                if (Math.Abs(snappedNext - sv.VerticalOffset) >= 0.01)
                    sv.ScrollToVerticalOffset(snappedNext);
                _globalSmoothScrolls[sv] = (next, target);
            }
        }

        for (int i = 0; i < _scrollFinishedKeys.Count; i++)
            _globalSmoothScrolls.Remove(_scrollFinishedKeys[i]);

        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
        }
    }

    private sealed class CarouselMotion
    {
        public long Started;
        public double Start, Target;
        public EventHandler Frame = null!;
    }

    private readonly Dictionary<ScrollViewer, CarouselMotion> _carousels = [];

    private void StopCarousel(ScrollViewer sv)
    {
        if (!_carousels.Remove(sv, out var motion)) return;
        CompositionTarget.Rendering -= motion.Frame;
        sv.IsVisibleChanged -= CarouselVisibilityChanged;
    }

    private void CarouselVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ScrollViewer sv && !sv.IsVisible) StopCarousel(sv);
    }

    private void SmoothScrollHorizontal(ScrollViewer sv, double delta)
    {
        if (!sv.IsVisible) return;
        double start = sv.HorizontalOffset;
        _carousels.TryGetValue(sv, out var motion);
        double target = Math.Clamp((motion?.Target ?? start) + delta, 0, sv.ScrollableWidth);
        if (motion?.Target == target) return;
        if (Math.Abs(target - start) < 1)
        {
            StopCarousel(sv);
            sv.ScrollToHorizontalOffset(target);
            return;
        }
        if (motion == null)
        {
            motion = new CarouselMotion();
            _carousels.Add(sv, motion);
            motion.Frame = (_, _) =>
            {
                if (!sv.IsVisible) { StopCarousel(sv); return; }
                double t = Math.Clamp(Stopwatch.GetElapsedTime(motion.Started).TotalSeconds / 0.30, 0, 1);
                double eased = 1 - Math.Pow(1 - t, 3);
                sv.ScrollToHorizontalOffset(motion.Start + (motion.Target - motion.Start) * eased);
                if (t >= 1) StopCarousel(sv);
            };
            sv.IsVisibleChanged += CarouselVisibilityChanged;
            CompositionTarget.Rendering += motion.Frame;
        }
        motion.Start = start;
        motion.Target = target;
        motion.Started = Stopwatch.GetTimestamp();
    }

    #endregion
}
