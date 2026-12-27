using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int _checks;

    private static App CreateFixtureApp()
    {
        // PumpUntil also drains WPF's queued startup callback. Suppress it only during
        // Application construction, before loading the real resources and controls.
        var hooks = Dispatcher.CurrentDispatcher.Hooks;
        void SkipStartup(object? sender, DispatcherHookEventArgs e)
        {
            if (e.Operation.Priority == DispatcherPriority.Send) e.Operation.Abort();
        }
        hooks.OperationPosted += SkipStartup;
        try { return new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; }
        finally { hooks.OperationPosted -= SkipStartup; }
    }

    [STAThread]
    private static int Main()
    {
        try
        {
            // 加载真实生产资源，但不 Run/Shutdown：不进入 App.OnStartup/OnExit。
            var app = CreateFixtureApp();
            app.InitializeComponent();
            Check(app.Resources.Contains("IconHeartOutlineGeometry"), "production application resources loaded");

            int failures = 0;
            void Run(string name, Action<WindowFixture> check)
            {
                try
                {
                    using var fixture = new WindowFixture();
                    check(fixture);
                    fixture.CheckIsolation();
                }
                catch (Exception error)
                {
                    ++failures;
                    Console.Error.WriteLine($"FAIL {name}: {error}");
                }
            }

            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Run(nameof(CheckMergedControls), CheckMergedControls);
            Run(nameof(CheckReconnectTransport), CheckReconnectTransport);
            Run(nameof(CheckPlayingFlags), CheckPlayingFlags);
            Run(nameof(CheckTrackChanges), CheckTrackChanges);
            Run(nameof(CheckZeroTrackChanges), CheckZeroTrackChanges);
            Run(nameof(CheckPlaybackOrderChanged), CheckPlaybackOrderChanged);
            if (failures != 0)
            {
                Console.Error.WriteLine($"UI checks failed ({failures} groups, {_checks} assertions passed).");
                return 1;
            }
            Console.WriteLine($"UI checks passed ({_checks} assertions): real MainWindow XAML, source + ID highlighting and titles, duplicate identity, ID zero, prefetch invalidation and reconnect transport; no Loaded/Closing, playback, or music HTTP clients.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CheckMergedControls(WindowFixture fixture)
    {
        var window = fixture.Window;
        Check(window.FindName("NavCloudBtn") is Button && window.FindName("NavMixedBtn") is Button,
            "cloud and mixed playlist navigation remain available");
        Check(window.FindName("NavRecentBtn") is Button && window.FindName("NavStatsBtn") is Button,
            "local history and listening statistics have separate entries");
        Check(window.FindName("ChkCloseToTray") is CheckBox && new AppSettings().CloseToTray,
            "close-to-tray preference remains available and defaults to enabled");
        Check(window.FindName("BigAudioFxBtn") is Button && window.FindName("SleepEnd") is Button,
            "audio effects and sleep timer controls are present");
        Check(window.FindName("NavDailyBtn") == null && window.FindName("NavRoamBtn") == null &&
              window.FindName("DailyBannerCard") == null, "excluded navigation and banner stay removed");
    }

    private static void CheckPlayingFlags(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Netease, 42, "NetEase 42");
        var neCopy = Track(MusicSource.Netease, 42, "NetEase duplicate row");
        var qq = Track(MusicSource.QQ, 42, "QQ 42");
        var other = Track(MusicSource.Netease, 43, "Other");
        var zeroNe = Track(MusicSource.Netease, 0, "NetEase zero");
        var zeroQq = Track(MusicSource.QQ, 0, "QQ zero");
        TrackItem[] rows = [ne, neCopy, qq, other, zeroNe, zeroQq];
        fixture.SetRows(rows);

        foreach (var row in rows) row.IsPlaying = true;
        fixture.Sync(rows);
        Check(rows.All(row => !row.IsPlaying), "no current track clears stale row highlights");

        fixture.Select(ne, rows);
        fixture.Sync(rows);
        Check(ne.IsPlaying && neCopy.IsPlaying && !qq.IsPlaying && !other.IsPlaying && !zeroNe.IsPlaying && !zeroQq.IsPlaying,
            "NetEase 42 highlights both matching rows, not QQ 42 or another ID");

        fixture.Select(qq, rows);
        fixture.Sync(rows);
        Check(qq.IsPlaying && rows.Where(row => !ReferenceEquals(row, qq)).All(row => !row.IsPlaying),
            "QQ 42 highlights only its own source");

        fixture.Select(zeroNe, rows);
        fixture.Sync(rows);
        Check(zeroNe.IsPlaying && !zeroQq.IsPlaying && !ne.IsPlaying && !qq.IsPlaying,
            "ID zero is a valid current identity, still scoped by source");
        fixture.Select(ne, []);
        foreach (var row in rows) row.IsPlaying = true;
        fixture.Sync(rows);
        Check(rows.All(row => !row.IsPlaying), "clearing the queue clears every row highlight");
        Console.WriteLine("PASS SyncPlayingFlags: no current track, cross-source ID 42, duplicate matching rows, ID zero, cleared queue");
    }

    private static void CheckTrackChanges(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Netease, 42, "NetEase first");
        var qq = Track(MusicSource.QQ, 42, "QQ second");
        var other = Track(MusicSource.QQ, 43, "QQ third");
        TrackItem[] rows = [ne, qq, other];
        fixture.SetRows(rows);

        fixture.Select(ne, rows);
        fixture.ChangeTrack(ne);
        CheckMetadata(fixture, ne);
        Check(ne.IsPlaying, "NetEase callback highlights its current row");

        fixture.Select(qq, rows);
        fixture.ChangeTrack(qq);
        CheckMetadata(fixture, qq);
        Check(qq.IsPlaying && !ne.IsPlaying && !other.IsPlaying, "same-ID QQ callback synchronizes highlights");
        Console.WriteLine("PASS OnTrackChanged: source transition at ID 42 updates mini title, big title, window title, artists, album and rows");

        // 用另一个对象携带相同身份与不同元数据，证明去重按值且完整 UI 路径保持幂等。
        var sameIdentity = Track(MusicSource.QQ, 42, "Duplicate callback metadata");
        var miniArtists = fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource;
        var bigArtists = fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource;
        Set(fixture.Window, "_desktopLyricIndex", 17);
        fixture.ChangeTrack(sameIdentity);
        CheckMetadata(fixture, qq);
        Check(ReferenceEquals(miniArtists, fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource) &&
              ReferenceEquals(bigArtists, fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource),
            "same source + ID preserves artist item sources");
        Check((int)Get(fixture.Window, "_desktopLyricIndex")! == 17,
            "same source + ID skips the UI reset path");
        Check(fixture.Window.TaskbarItemInfo.Description == $"{sameIdentity.Name} — {sameIdentity.Artists} | PureTune",
            "duplicate callback still reaches the real preview service before UI deduplication");

        fixture.Select(other, rows);
        fixture.ChangeTrack(other);
        CheckMetadata(fixture, other);
        Check((int)Get(fixture.Window, "_desktopLyricIndex")! == -1,
            "different ID in the same source executes the complete UI reset path");
        Console.WriteLine("PASS OnTrackChanged: equal source + ID avoids refresh; a different ID refreshes and resets lyrics");
    }

    private static void CheckZeroTrackChanges(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Netease, 0, "NetEase zero first");
        var qq = Track(MusicSource.QQ, 0, "QQ zero second");
        TrackItem[] rows = [ne, qq];
        fixture.SetRows(rows);
        // 第一次回调就是 Id=0，揭露 long 字段默认值造成的错误早退。
        fixture.Select(ne, rows);
        fixture.ChangeTrack(ne);
        CheckMetadata(fixture, ne);
        Check(ne.IsPlaying && !qq.IsPlaying, "first zero-ID callback synchronizes visible rows");
        fixture.Select(qq, rows);
        fixture.ChangeTrack(qq);
        CheckMetadata(fixture, qq);
        Check(qq.IsPlaying && !ne.IsPlaying, "zero-ID source transition updates highlights");
        Console.WriteLine("PASS OnTrackChanged: first callback with ID zero and cross-source zero-ID transition update the real UI");
    }

    private static void CheckPlaybackOrderChanged(WindowFixture fixture)
    {
        using var pending = new CancellationTokenSource();
        var window = fixture.Window;
        var keyType = Nullable.GetUnderlyingType(Field(window, "_audioPrefetchKey").FieldType)!;
        var key = Activator.CreateInstance(keyType, MusicSource.QQ, 42L, AudioQuality.ExHigh, 0, -1L)!;
        var prefetchedType = Field(window, "_prefetchedUrl").FieldType;
        var resolutionType = prefetchedType.GetConstructors().Single().GetParameters()[0].ParameterType;
        var resolution = Activator.CreateInstance(resolutionType, [key, "https://fixture.invalid/audio", AudioQuality.ExHigh, null, null, null])!;
        var prefetched = Activator.CreateInstance(prefetchedType, resolution, DateTime.UtcNow)!;
        Set(window, "_prefetchRevision", 7);
        Set(window, "_prefetchedUrl", prefetched);
        Set(window, "_audioPrefetchKey", key);
        Set(window, "_audioPrefetchCts", pending);
        try
        {
            Call(window, "OnPlaybackOrderChanged");
            Check((int)Get(window, "_prefetchRevision")! == 8, "playback order handler advances the prefetch revision");
            Check(pending.IsCancellationRequested, "playback order handler cancels pending audio preparation");
            Check(Get(window, "_prefetchedUrl") == null && Get(window, "_audioPrefetchKey") == null,
                "playback order handler clears the URL and pending audio key");
            Call(window, "OnPlaybackOrderChanged");
            Check((int)Get(window, "_prefetchRevision")! == 9, "repeated order changes with empty caches remain valid");
        }
        finally { Set(window, "_audioPrefetchCts", null); }
        Console.WriteLine("PASS OnPlaybackOrderChanged: revision advances, pending audio is cancelled and cached URL/key are cleared");
    }

    private static void CheckReconnectTransport(WindowFixture fixture)
    {
        var window = fixture.Window;
        var player = (AudioPlayerService)Get(window, "_player")!;
        var track = Track(MusicSource.Netease, 51, "Interrupted track");
        track.DurationMs = 100000;
        fixture.Select(track, [track]);
        using var parent = new CancellationTokenSource();
        Set(window, "_playTrackCts", parent);
        // 模拟原生重连尚未提交：实际 Playing=false，用户意图仍为播放。
        Set(player, "_playWhenReady", true);
        Set(player, "_pendingGeneration", 1L);
        try
        {
            var reconnect = (Task)typeof(MainWindow).GetMethod("ReconnectCurrentTrackAsync", InstanceMembers)!
                .Invoke(window, [track, TimeSpan.FromSeconds(30)])!;
            Check(Get(window, "_reconnectCts") != null && !player.IsPlaying && player.PlayWhenReady,
                "real reconnect accepts pending play intent without a playing native stream");
            Call(window, "PlayPauseBtn_Click", window, new RoutedEventArgs());
            PumpUntil(() => reconnect.IsCompleted);
            reconnect.GetAwaiter().GetResult();
            Check(!player.PlayWhenReady && Get(window, "_reconnectCts") == null && Get(window, "_pendingResumeTrack") == null,
                "pause during real reconnect backoff exits without opening HTTP or treating pause as resume");

            Set(player, "_playWhenReady", true);
            var beforeSeek = (Task)typeof(MainWindow).GetMethod("ReconnectCurrentTrackAsync", InstanceMembers)!
                .Invoke(window, [track, TimeSpan.FromSeconds(30)])!;
            var oldCts = (CancellationTokenSource)Get(window, "_reconnectCts")!;
            var oldToken = oldCts.Token;
            Call(window, "SeekCurrentTrack", TimeSpan.FromSeconds(45));
            Check(oldToken.IsCancellationRequested && Get(window, "_reconnectCts") is CancellationTokenSource afterSeek &&
                  !ReferenceEquals(oldCts, afterSeek) && (int)Get(window, "_transportRevision")! == 2,
                "real seek cancels old reconnect and advances transport before restarting");
            Check(player.GetResumePosition(track) == TimeSpan.FromSeconds(45) &&
                  fixture.Control<TextBlock>("ToastText").Text.Contains("0:45"),
                "restarted reconnect receives the new seek position instead of the stale EOF position");
            parent.Cancel();
            PumpUntil(() => beforeSeek.IsCompleted && Get(window, "_reconnectCts") == null);
            beforeSeek.GetAwaiter().GetResult();
        }
        finally
        {
            parent.Cancel();
            ((CancellationTokenSource?)Get(window, "_toastCts"))?.Cancel();
            Set(window, "_playTrackCts", null);
            Set(player, "_pendingGeneration", 0L);
            Set(player, "_playWhenReady", false);
        }
        Console.WriteLine("PASS real MainWindow reconnect: pending intent, backoff pause, seek cancellation and new position; no music HTTP");
    }

    private static void PumpUntil(Func<bool> completed)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!completed() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        if (!completed()) throw new TimeoutException("MainWindow reconnect did not settle");
    }

    private static TrackItem Track(MusicSource source, long id, string name) => new()
    {
        Source = source,
        Id = id,
        Name = name,
        Artists = name + " artist",
        Album = name + " album"
    };

    private static void CheckMetadata(WindowFixture fixture, TrackItem track)
    {
        Check(fixture.Control<TextBlock>("MiniTitleText").Text == track.Name, $"mini title displays {track.Name}");
        Check(fixture.Control<TextBlock>("BigTitleText").Text == track.Name, $"big title displays {track.Name}");
        Check(fixture.Window.Title == $"{track.Name} - {track.Artists} | PureTune", $"window title displays {track.Name}");
        Check(ReferenceEquals(fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource, track.ArtistList) &&
              ReferenceEquals(fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource, track.ArtistList),
            $"both artist controls display {track.Name}");
        var album = fixture.Control<TextBlock>("BigAlbumText");
        Check(album.Text == track.Album && album.Visibility == Visibility.Visible, $"album displays {track.Name}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        ++_checks;
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, InstanceMembers) ?? throw new MissingFieldException(target.GetType().FullName, name);

    private static object? Get(object target, string name) => Field(target, name).GetValue(target);
    private static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);

    private static void Call(object target, string name, params object[] arguments)
    {
        var method = target.GetType().GetMethod(name, InstanceMembers) ?? throw new MissingMethodException(target.GetType().FullName, name);
        try { method.Invoke(target, arguments); }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private sealed class WindowFixture : IDisposable
    {
        public MainWindow Window { get; }
        private readonly AudioPlayerService _player;
        private IDisposable? _preview;
        private int _loaded;
        private int _closing;

        public WindowFixture()
        {
            _player = new AudioPlayerService();
            Window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
            try
            {
                // 旧审计仅分配对象，没初始化 DependencyObject，且只走 OnTrackChanged 的 early return。
                // 此处确实调用 Window 基类构造，再加载完整生产 BAML；保留真实 WPF 对象和命名控件。
                // 跳过 MainWindow 构造，避免 ImageCacheService 启动时创建/修剪用户封面缓存。
                typeof(Window).GetConstructor(Type.EmptyTypes)!.Invoke(Window, BindingFlags.Default, null, [], null);
                Set(Window, "_player", _player);
                Set(Window, "_settings", new AppSettings());
                Set(Window, "_likedSongIds", new HashSet<long>());
                Set(Window, "_allTracksInView", new List<TrackItem>());
                Set(Window, "_statsRankTracks", new List<TrackItem>());
                Set(Window, "_initializingSettings", true);
                Set(Window, "_syncingVolume", true);
                Set(Window, "_suppressFilterRebuild", true);
                Window.InitializeComponent();

                var previewType = typeof(MainWindow).Assembly.GetType("CloudLitePlayer.Services.TaskbarPreviewService", throwOnError: true)!;
                _preview = (IDisposable)Activator.CreateInstance(previewType, Window, (Action)(() => { }), (Action)(() => { }), (Action)(() => { }), false)!;
                Set(Window, "_taskbarPreview", _preview);
                Window.Loaded += (_, _) => ++_loaded;
                Window.Closing += (_, _) => ++_closing;

                Check(Window.IsInitialized && Window.Content is FrameworkElement,
                    "real Window base and complete production XAML initialize successfully");
                Check(ReferenceEquals(Window.FindName("MiniTitleText"), Control<TextBlock>("MiniTitleText")) &&
                      ReferenceEquals(Window.FindName("BigTitleText"), Control<TextBlock>("BigTitleText")),
                    "assertions use the actual named controls from the production XAML tree");
                CheckIsolation();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public T Control<T>(string name) where T : class =>
            Get(Window, name) as T ?? throw new InvalidOperationException($"Missing production XAML control: {name}");

        public void SetRows(IEnumerable<TrackItem> rows)
        {
            var list = rows.ToList();
            Set(Window, "_allTracksInView", list);
            Control<ListBox>("TracksListBox").ItemsSource = list;
        }

        public void Select(TrackItem selected, IEnumerable<TrackItem> queue) => _player.SetQueueAndSelect(queue, selected);
        public void Sync(IEnumerable<TrackItem> rows) => Call(Window, "SyncPlayingFlags", rows);
        public void ChangeTrack(TrackItem track) => Call(Window, "OnTrackChanged", track);

        public void CheckIsolation()
        {
            Check(!Window.IsLoaded && !Window.IsVisible && new WindowInteropHelper(Window).Handle == IntPtr.Zero && _loaded == 0 && _closing == 0,
                $"fixture isolation: visible={Window.IsVisible}, handle={new WindowInteropHelper(Window).Handle}, loaded={Window.IsLoaded}, Loaded={_loaded}, Closing={_closing}");
            Check(Get(Window, "_api") == null && Get(Window, "_qq") == null && Get(Window, "_imageCache") == null,
                "fixture never constructs music HTTP clients or the disk image cache");
            Check(!((DispatcherTimer)Get(_player, "_timer")!).IsEnabled && !_player.IsPlaying,
                "fixture never starts playback or its position timer");
        }

        public void Dispose()
        {
            // 不 Close/Shutdown，不触发产品的会话、最近播放、设置持久化退出路径。
            foreach (var field in typeof(MainWindow).GetFields(InstanceMembers))
                if (field.GetValue(Window) is DispatcherTimer timer) timer.Stop();
            _preview?.Dispose();
            _preview = null;
            _player.Dispose();
        }
    }
}
