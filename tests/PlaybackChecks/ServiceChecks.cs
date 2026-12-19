using System.Reflection;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

internal static class ServiceChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Dispatcher Ui = Dispatcher.CurrentDispatcher;
    private static Action<bool, string> Check = null!;
    private static TrackItem Track(long id) => new() { Id = id, Name = "service-" + id, DurationMs = 100000 };
    private static BassGaplessEngine Engine(AudioPlayerService service) => (BassGaplessEngine)typeof(AudioPlayerService).GetField("_engine", PrivateInstance)!.GetValue(service)!;
    private static int Handle(BassGaplessEngine engine, string field = "_currentHandle") => (int)typeof(BassGaplessEngine).GetField(field, PrivateInstance)!.GetValue(engine)!;
    private static void End(BassGaplessEngine engine) => typeof(BassGaplessEngine).GetMethod("OnMixtimeTrackEnd", PrivateInstance)!.Invoke(engine, new object[] { 0, Handle(engine), 0, IntPtr.Zero });
    private static void Need(bool value, string stage) { if (!value) throw new InvalidOperationException("barrier: " + stage); }
    private static void Until(Func<bool> predicate, string stage) => Need(SpinWait.SpinUntil(predicate, TimeSpan.FromSeconds(5)), stage);
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Ui.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
    private static T Wait<T>(Task<T> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) Pump();
        Need(task.IsCompleted, "UI task completed");
        return task.GetAwaiter().GetResult();
    }
    private static bool Paused(BassGaplessEngine engine) => (Bass.Flags[Handle(engine)] & BassFlags.MixerChanPause) != 0;

    public static void Run(Action<bool, string> check)
    {
        Check = check;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Ui));
        StaleEof(promote: true, delayWorker: false);
        StaleEof(promote: false, delayWorker: false);
        StaleEof(promote: true, delayWorker: true);
        StaleEof(promote: false, delayWorker: true);
        NormalEofAndHotSwap();
        PreloadInvalidation(mode: true);
        PreloadInvalidation(mode: false);
        SessionRecovery(pause: false, quality: false);
        SessionRecovery(pause: true, quality: false);
        SessionRecovery(pause: true, quality: true);
        QualityIntent(resume: false);
        QualityIntent(resume: true);
        PendingIntentAndCancel();
        RetryEndsWithoutUrl();
        PausedAndReorderedEof();
        DisposedFailureIsIgnored();
        NativeFailureOnce();
    }

    private static void StaleEof(bool promote, bool delayWorker)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(101); var b = Track(102); var c = Track(103); var d = Track(104);
        service.SetQueueAndSelect(new[] { a, b, c, d }, a);
        var engine = Engine(service);
        Need(Wait(service.PlayUrlAsync(a, "a", true)), "initial EOF playback");
        if (promote) Need(Wait(engine.PreloadNextAsync(b, "b", true, CancellationToken.None)), "EOF B preload");
        int requests = 0;
        service.RequestPlayTrack += _ => requests++;
        using var delivered = new ManualResetEventSlim();
        engine.GaplessAdvanced += _ => delivered.Set();
        engine.TrackEndedWithoutNext += _ => delivered.Set();
        using var occupied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        try
        {
            if (delayWorker)
            {
                Need(ThreadPool.SetMinThreads(1, minIo) && ThreadPool.SetMaxThreads(1, maxIo), "single worker pool");
                ThreadPool.QueueUserWorkItem(_ => { occupied.Set(); release.Wait(TimeSpan.FromSeconds(5)); exited.Set(); });
                Need(occupied.Wait(TimeSpan.FromSeconds(5)), "worker occupied before native EOF");
            }
            End(engine);
            if (delayWorker) Need(!delivered.IsSet, "EOF work has not executed");
            else Need(delivered.Wait(TimeSpan.FromSeconds(5)), "EOF dispatcher notification posted");
            var manual = service.PlayUrlAsync(c, "c", true);
            release.Set();
            Need(Wait(manual), "manual C attached");
            Need(delivered.Wait(TimeSpan.FromSeconds(5)), "old EOF notification delivered");
            Pump();
            Check(ReferenceEquals(service.CurrentTrack, c) && engine.HasLoadedTrack(c) && service.IsPlaying && requests == 0,
                $"stale {(promote ? "promotion" : "no-next EOF")} cannot replace manual C ({(delayWorker ? "before thread-pool dispatch" : "before Dispatcher consumption")})");
        }
        finally
        {
            release.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
            if (delayWorker) Need(exited.Wait(TimeSpan.FromSeconds(5)), "worker barrier released");
        }
    }

    private static void NormalEofAndHotSwap()
    {
        using var service = new AudioPlayerService();
        var a = Track(111); var b = Track(112); var c = Track(113);
        service.SetQueueAndSelect(new[] { a, b, c }, a);
        var engine = Engine(service);
        Need(Wait(service.PlayUrlAsync(a, "a", true)), "normal A");
        service.PreloadNextUrl(b, "b", true);
        Until(() => engine.HasPreloaded(b), "normal B preload");
        using var posted = new ManualResetEventSlim();
        engine.GaplessAdvanced += _ => posted.Set();
        End(engine);
        Need(posted.Wait(TimeSpan.FromSeconds(5)), "normal promotion");
        Pump();
        Check(ReferenceEquals(service.CurrentTrack, b) && engine.HasLoadedTrack(b) && service.IsPlaying && !a.IsPlaying && b.IsPlaying,
            "normal EOF promotes preloaded B and updates queue, flags and play state");
        Need(Wait(engine.PreloadNextAsync(c, "c", true, CancellationToken.None)), "C hot preload");
        int hot = Handle(engine, "_nextHandle");
        service.InvalidatePreload(c);
        Check(engine.HasPreloaded(c) && Wait(service.PlayUrlAsync(c, "c", true)) && Handle(engine) == hot,
            "manual hot swap preserves the completed valid target preload without reopening");
        TrackItem? requested = null;
        service.RequestPlayTrack += track => requested = track;
        using var ended = new ManualResetEventSlim();
        engine.TrackEndedWithoutNext += _ => ended.Set();
        End(engine);
        Need(ended.Wait(TimeSpan.FromSeconds(5)), "normal no-next EOF");
        Pump();
        Check(ReferenceEquals(requested, a) && !service.IsPlaying, "normal EOF without preload requests the next queue item");
    }

    private static void PreloadInvalidation(bool mode)
    {
        using var service = new AudioPlayerService();
        var a = Track(121); var b = Track(122); var c = Track(123);
        service.SetQueueAndSelect(new[] { a, b }, a);
        var engine = Engine(service);
        Need(Wait(service.PlayUrlAsync(a, "a", true)), "preload initial");
        int changes = 0;
        service.PlaybackOrderChanged += () => changes++;
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int created = 0;
        Bass.Creating = handle => { created = handle; opening.Set(); Need(release.Wait(TimeSpan.FromSeconds(5)), "preload release"); };
        try
        {
            service.PreloadNextUrl(b, "b", true);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "preload blocked in native open");
            if (mode) { service.Mode = service.NextPlayMode(allowHeartbeat: false); Need(service.Mode == PlayMode.SingleLoop, "switch single loop"); }
            else service.SetQueueAndSelect(new[] { a, c }, a);
            release.Set();
            Until(() => Bass.Freed.ContainsKey(created), "stale preload freed");
            Check(!engine.HasPreloaded(b) && changes == 1, $"{(mode ? "mode" : "queue")} change cancels native preload and announces ordering change");
        }
        finally { release.Set(); Bass.Creating = null; }
        var next = mode ? a : c;
        service.PreloadNextUrl(next, "new-next", true);
        Until(() => engine.HasPreloaded(next), "fresh preload after ordering change");
        using var posted = new ManualResetEventSlim();
        engine.GaplessAdvanced += _ => posted.Set();
        End(engine);
        Need(posted.Wait(TimeSpan.FromSeconds(5)), "fresh EOF promotion");
        Pump();
        Check(engine.HasLoadedTrack(next) && ReferenceEquals(service.CurrentTrack, next),
            $"fresh preload follows {(mode ? "single-loop mode" : "replacement queue")} at EOF");
        int before = changes;
        service.Mode = PlayMode.Shuffle;
        service.Mode = PlayMode.Shuffle;
        var appended = Track(124);
        service.AppendToQueue(new[] { appended });
        service.AppendToQueue(new[] { appended });
        Check(changes == before + 2, "direct Mode setter and changed queue append notify once each; repeated values do not notify");
    }

    private static void SessionRecovery(bool pause, bool quality)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(131);
        service.SetQueueAndSelect(new[] { a }, a);
        var engine = Engine(service);
        if (quality) Need(Wait(service.PlayUrlAsync(a, "initial", true)), "quality recovery initial");
        using var request = new CancellationTokenSource();
        long session = 1;
        int resolves = 0, opens = 0, errors = 0;
        service.PlaybackError += _ => errors++;
        service.StreamPlaybackFailed += (_, _) => errors++;
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int stale = 0;
        Bass.Creating = handle =>
        {
            if (Interlocked.Increment(ref opens) != 1) return;
            stale = handle;
            opening.Set();
            Need(release.Wait(TimeSpan.FromSeconds(5)), "recovery native release");
        };
        try
        {
            var pending = PlaybackPreparation.PrepareAsync(
                () => new PlaybackCacheKey(MusicSource.Netease, a.Id, AudioQuality.ExHigh, 0, session),
                (key, _) => { resolves++; return Task.FromResult(new PlaybackResolution(key, "local-" + key.NeteaseSessionRevision)); },
                async (value, ct) =>
                {
                    Need(Ui.CheckAccess(), "prepare starts on UI");
                    bool Valid() => value.Key.NeteaseSessionRevision == Interlocked.Read(ref session);
                    bool attached = quality
                        ? await service.SwitchQualityKeepingPositionAsync(a, value.Url!, TimeSpan.FromSeconds(30), service.IsPlaying, true, Valid, ct)
                        : await service.PlayUrlAsync(a, value.Url!, true, isValid: Valid, cancellationToken: ct);
                    Need(Ui.CheckAccess(), "attach await returns to UI");
                    return attached ? value : value with { Url = null, Error = "open failed" };
                }, key => key.NeteaseSessionRevision == Interlocked.Read(ref session), request.Token);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "recovery initial open");
            if (pause) service.TogglePlayPause();
            if (!quality) Check(!service.IsPlaying && !engine.HasLoadedTrack(a), "pending initial open does not advertise Playing without an attached stream");
            Interlocked.Increment(ref session);
            release.Set();
            var result = Wait(pending);
            Check(resolves == 2 && opens == 2 && result.Url == "local-2" && engine.HasLoadedTrack(a) && Bass.Freed.ContainsKey(stale) && errors == 0,
                $"production preparation re-resolves after session changes during {(quality ? "quality" : "initial")} native open");
            Check(service.IsPlaying == !pause && engine.IsPlaying == !pause && Paused(engine) == pause,
                $"{(quality ? "quality" : "initial")} revision retry preserves latest {(pause ? "pause" : "play")} intent through native attach");
        }
        finally { release.Set(); Bass.Creating = null; }
    }

    private static void QualityIntent(bool resume)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(141);
        service.SetQueueAndSelect(new[] { a }, a);
        var engine = Engine(service);
        Need(Wait(service.PlayUrlAsync(a, "initial", true)), "quality initial");
        if (resume) service.TogglePlayPause();
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Bass.Creating = _ => { opening.Set(); Need(release.Wait(TimeSpan.FromSeconds(5)), "quality release"); };
        try
        {
            var pending = service.SwitchQualityKeepingPositionAsync(a, "quality", TimeSpan.FromSeconds(30), service.IsPlaying, true);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "quality open barrier");
            service.TogglePlayPause();
            release.Set();
            Check(Wait(pending) && service.IsPlaying == resume && engine.IsPlaying == resume && Paused(engine) == !resume,
                $"quality native attach honors {(resume ? "resume from paused" : "pause from playing")} after opening begins");
        }
        finally { release.Set(); Bass.Creating = null; }
    }

    private static void PendingIntentAndCancel()
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(151);
        service.SetQueueAndSelect(new[] { a }, a);
        var engine = Engine(service);
        int requests = 0;
        service.RequestPlayTrack += _ => requests++;
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int created = 0;
        Bass.Creating = handle => { created = handle; opening.Set(); Need(release.Wait(TimeSpan.FromSeconds(5)), "pending release"); };
        try
        {
            var pending = service.PlayUrlAsync(a, "pending", true);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "pending open");
            service.TogglePlayPause();
            service.TogglePlayPause();
            release.Set();
            Check(Wait(pending) && requests == 0 && service.IsPlaying && engine.IsPlaying,
                "pause then resume while no handle is loaded updates pending intent without another network request");
        }
        finally { release.Set(); Bass.Creating = null; }
        opening.Reset(); release.Reset();
        using var cancellation = new CancellationTokenSource();
        Bass.Creating = handle => { created = handle; opening.Set(); Need(release.Wait(TimeSpan.FromSeconds(5)), "cancel release"); };
        try
        {
            int old = Handle(engine);
            var pending = service.SwitchQualityKeepingPositionAsync(a, "cancel", TimeSpan.FromSeconds(20), true, true, cancellationToken: cancellation.Token);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "cancel native open");
            cancellation.Cancel();
            release.Set();
            Check(!Wait(pending) && Handle(engine) == old && Bass.Freed.ContainsKey(created), "cancelled quality open returns false, frees new handle and retains current stream");
        }
        finally { release.Set(); Bass.Creating = null; }
    }

    private static void RetryEndsWithoutUrl()
    {
        using var service = new AudioPlayerService();
        var a = Track(171);
        service.SetQueueAndSelect(new[] { a }, a);
        using var request = new CancellationTokenSource();
        long session = 1;
        int resolves = 0, requests = 0;
        service.RequestPlayTrack += _ => requests++;
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Bass.Creating = _ => { opening.Set(); Need(release.Wait(TimeSpan.FromSeconds(5)), "empty retry release"); };
        try
        {
            var pending = PlaybackPreparation.PrepareAsync(
                () => new PlaybackCacheKey(MusicSource.Netease, a.Id, AudioQuality.ExHigh, 0, session),
                (key, _) => Task.FromResult(new PlaybackResolution(key, ++resolves == 1 ? "first" : null)),
                async (value, ct) => await service.PlayUrlAsync(a, value.Url!, true,
                    isValid: () => value.Key.NeteaseSessionRevision == session, cancellationToken: ct)
                        ? value : value with { Url = null },
                key => key.NeteaseSessionRevision == session, request.Token);
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "empty retry open");
            session++;
            release.Set();
            var result = Wait(pending);
            service.TogglePlayPause();
            Check(resolves == 2 && result.Url == null && !service.IsPlaying && requests == 1,
                "invalidated native open followed by empty resolution clears pending state and allows another play request");
        }
        finally { release.Set(); Bass.Creating = null; }
    }

    private static void PausedAndReorderedEof()
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(181); var b = Track(182); var c = Track(183);
        service.SetQueueAndSelect(new[] { a, b, c }, a);
        var engine = Engine(service);
        Need(Wait(service.PlayUrlAsync(a, "a", true)), "paused EOF A");
        Need(Wait(engine.PreloadNextAsync(b, "b", true, CancellationToken.None)), "paused EOF B preload");
        service.TogglePlayPause();
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var firstDelivered = new ManualResetEventSlim();
        using var secondDelivered = new ManualResetEventSlim();
        engine.TrackFinished += (track, _) =>
        {
            if (!ReferenceEquals(track, a)) return;
            firstEntered.Set();
            Need(releaseFirst.Wait(TimeSpan.FromSeconds(5)), "first EOF delivery release");
        };
        engine.GaplessAdvanced += track =>
        {
            if (ReferenceEquals(track, b)) firstDelivered.Set();
            if (ReferenceEquals(track, c)) secondDelivered.Set();
        };
        try
        {
            End(engine);
            Need(firstEntered.Wait(TimeSpan.FromSeconds(5)), "first EOF before service event");
            Check(engine.HasLoadedTrack(b) && !engine.IsPlaying && Paused(engine), "EOF promotion honors the latest pause intent in native mixer flags");
            Need(Wait(engine.PreloadNextAsync(c, "c", true, CancellationToken.None)), "second EOF preload");
            End(engine);
            Need(secondDelivered.Wait(TimeSpan.FromSeconds(5)), "second EOF overtakes first");
            Pump();
            releaseFirst.Set();
            Need(firstDelivered.Wait(TimeSpan.FromSeconds(5)), "first EOF arrives late");
            Pump();
            Check(ReferenceEquals(service.CurrentTrack, c) && engine.HasLoadedTrack(c) && !service.IsPlaying,
                "out-of-order EOF notifications in one playback generation retain the newest native transition");
        }
        finally { releaseFirst.Set(); }
    }

    private static void DisposedFailureIsIgnored()
    {
        var service = new AudioPlayerService();
        var a = Track(191);
        service.SetQueueAndSelect(new[] { a }, a);
        int errors = 0;
        service.PlaybackError += _ => errors++;
        using var posted = new ManualResetEventSlim();
        Engine(service).PlaybackFailed += (_, _, _) => posted.Set();
        Bass.FailCreate = true;
        try
        {
            var pending = service.PlayUrlAsync(a, "failure", true);
            Need(posted.Wait(TimeSpan.FromSeconds(5)), "native failure queued before dispose");
            service.Dispose();
            Check(!Wait(pending) && errors == 0 && !service.IsPlaying, "Dispose invalidates queued native failure and suppresses later fallback events");
        }
        finally { Bass.FailCreate = false; service.Dispose(); }
    }

    private static void NativeFailureOnce()
    {
        using var service = new AudioPlayerService();
        var a = Track(161);
        service.SetQueueAndSelect(new[] { a }, a);
        int errors = 0;
        service.StreamPlaybackFailed += (_, _) => errors++;
        service.PlaybackError += _ => errors++;
        Bass.FailCreate = true;
        try
        {
            bool result = Wait(service.PlayUrlAsync(a, "https://fixture/native-fail"));
            Pump();
            Check(!result && !service.IsPlaying && errors == 1, "native open failure returns false and emits exactly one existing error event");
        }
        finally { Bass.FailCreate = false; }
        Need(Wait(service.PlayUrlAsync(a, "initial", true)), "quality failure initial stream");
        errors = 0;
        Bass.FailCreate = true;
        try
        {
            bool result = Wait(service.SwitchQualityKeepingPositionAsync(a, "https://fixture/quality-fail", TimeSpan.FromSeconds(30), true));
            Pump();
            Check(!result && service.IsPlaying && Engine(service).IsPlaying && errors == 1,
                "quality native failure retains the playing current stream and reports one error without a stale paused UI");
        }
        finally { Bass.FailCreate = false; }
    }
}
