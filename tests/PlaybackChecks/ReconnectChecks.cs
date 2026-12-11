using System.Reflection;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

internal static class ReconnectChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Dispatcher Ui = Dispatcher.CurrentDispatcher;
    private static Action<bool, string> Check = null!;
    private static TrackItem Track(long id, MusicSource source = MusicSource.Netease) =>
        new() { Id = id, Source = source, Name = "reconnect-" + id, DurationMs = 100000 };
    private static BassGaplessEngine Engine(AudioPlayerService service) =>
        (BassGaplessEngine)typeof(AudioPlayerService).GetField("_engine", PrivateInstance)!.GetValue(service)!;
    private static int Handle(BassGaplessEngine engine) =>
        (int)typeof(BassGaplessEngine).GetField("_currentHandle", PrivateInstance)!.GetValue(engine)!;
    private static void Need(bool value, string stage)
    {
        if (!value) throw new InvalidOperationException("reconnect barrier: " + stage);
    }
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
    private static void End(BassGaplessEngine engine, long position)
    {
        int handle = Handle(engine);
        Bass.Positions[handle] = position;
        typeof(BassGaplessEngine).GetMethod("OnMixtimeTrackEnd", PrivateInstance)!
            .Invoke(engine, new object[] { 0, handle, 0, IntPtr.Zero });
    }
    private static void Drop(AudioPlayerService service, TrackItem track, bool pauseBeforeConsumption = false)
    {
        Need(Wait(service.PlayUrlAsync(track, "https://fixture.invalid/stream")), "network initial stream");
        var engine = Engine(service);
        using var posted = new ManualResetEventSlim();
        void Posted(TrackItem _, TimeSpan __) => posted.Set();
        engine.StreamStalledOrDropped += Posted;
        try
        {
            End(engine, 300);
            Need(posted.Wait(TimeSpan.FromSeconds(5)), "premature EOF posted");
            Need(!engine.HasLoadedTrack(track), "native EOF detaches current stream");
            if (pauseBeforeConsumption) service.TogglePlayPause();
            Pump();
        }
        finally { engine.StreamStalledOrDropped -= Posted; }
    }

    public static void Run(Action<bool, string> check)
    {
        Check = check;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Ui));
        BackoffPauseResume(fade: false, pauseBeforeConsumption: false);
        BackoffPauseResume(fade: true, pauseBeforeConsumption: false);
        BackoffPauseResume(fade: false, pauseBeforeConsumption: true);
        foreach (bool seeking in new[] { false, true })
        {
            QualityTakeover(seeking, paused: false);
            QualityTakeover(seeking, paused: true);
            SeekDuringRecovery(seeking);
        }
        FailedAndCancelledRecovery();
        CancelledHalfOpenSeek();
        HalfOpenBackoffPauseResume(fade: false);
        HalfOpenBackoffPauseResume(fade: true);
        DiscardBoundaries();
    }

    private static void BackoffPauseResume(bool fade, bool pauseBeforeConsumption)
    {
        using var service = new AudioPlayerService { PauseFadeMs = fade ? 650 : 0 };
        var a = Track(301);
        service.SetQueueAndSelect(new[] { a }, a);
        int reconnects = 0, requests = 0;
        TimeSpan? resume = null;
        bool intent = false;
        service.StreamReconnectRequested += (_, _) => reconnects++;
        service.RequestPlayTrack += track =>
        {
            requests++;
            resume = service.GetResumePosition(track);
            intent = service.PlayWhenReady;
        };
        Drop(service, a, pauseBeforeConsumption);
        Check(service.GetResumePosition(a) == TimeSpan.FromSeconds(30) && service.Position == TimeSpan.FromSeconds(30) &&
            reconnects == (pauseBeforeConsumption ? 0 : 1),
            $"EOF at 30s preserves the resume point with {(pauseBeforeConsumption ? "pause before Dispatcher consumption" : "logical playback during backoff")}");
        if (!pauseBeforeConsumption) service.TogglePlayPause();
        Check(!service.PlayWhenReady && !service.IsPlaying && service.Position == TimeSpan.FromSeconds(30),
            "pause during reconnect backoff keeps the detached stream position");
        service.TogglePlayPause();
        Check(requests == 1 && resume == TimeSpan.FromSeconds(30) && intent && !service.IsPlaying,
            $"resume {(fade ? "during pause fade" : "after backoff cancellation")} requests the same track with its 30s resume point and play intent");
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/resume", startPosition: resume)), "manual resume attaches");
        int handle = Handle(Engine(service));
        Check(Bass.SeekRequests.GetValueOrDefault(handle) == 300 && service.GetResumePosition(a) == null && service.IsPlaying,
            "manual resume seeks before attach and clears the consumed recovery point");
    }

    private static void QualityTakeover(bool seeking, bool paused)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(311);
        service.SetQueueAndSelect(new[] { a }, a);
        Drop(service, a);
        var engine = Engine(service);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var reconnect = new CancellationTokenSource();
        using var quality = new CancellationTokenSource();
        int stale = 0, calls = 0;
        void Block(int handle)
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            stale = handle;
            entered.Set();
            Need(release.Wait(TimeSpan.FromSeconds(5)), "old reconnect release");
        }
        if (seeking) Bass.Seeking = Block; else Bass.Creating = Block;
        try
        {
            var old = service.PlayUrlAsync(a, "https://fixture.invalid/reconnect", cancellationToken: reconnect.Token,
                startPosition: service.GetResumePosition(a));
            Need(entered.Wait(TimeSpan.FromSeconds(5)), "old reconnect native barrier");
            if (paused) service.TogglePlayPause();
            Check(!service.IsPlaying && service.PlayWhenReady == !paused && service.Position == TimeSpan.FromSeconds(30),
                $"native reconnect {(seeking ? "seek" : "open")} exposes 30s and latest {(paused ? "pause" : "play")} intent while IsPlaying is false");
            bool attached = Wait(service.SwitchQualityKeepingPositionAsync(a, "https://fixture.invalid/quality", service.Position,
                service.PlayWhenReady, cancellationToken: quality.Token));
            int latest = Handle(engine);
            Check(attached && latest != stale && Bass.SeekRequests.GetValueOrDefault(latest) == 300 &&
                service.IsPlaying == !paused && engine.IsPlaying == !paused &&
                ((Bass.Flags[latest] & BassFlags.MixerChanPause) != 0) == paused && service.GetResumePosition(a) == null,
                $"quality with a new token takes over reconnect {(seeking ? "seek" : "open")} at 30s with {(paused ? "paused" : "playing")} native flags");
            Bass.Positions[latest] = 410;
            release.Set();
            Check(!Wait(old) && Handle(engine) == latest && Bass.Freed.ContainsKey(stale) &&
                service.Position == TimeSpan.FromSeconds(41) && service.GetResumePosition(a) == null && service.PlayWhenReady == !paused,
                "late superseded reconnect cannot replace the quality stream, restore its old point, or change intent");
        }
        finally { release.Set(); Bass.Creating = null; Bass.Seeking = null; }
    }

    private static void SeekDuringRecovery(bool seeking)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(321);
        service.SetQueueAndSelect(new[] { a }, a);
        Drop(service, a);
        var engine = Engine(service);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var reconnect = new CancellationTokenSource();
        int calls = 0, stale = 0;
        void Block(int handle)
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            stale = handle;
            entered.Set();
            Need(release.Wait(TimeSpan.FromSeconds(5)), "seek replacement release");
        }
        if (seeking) Bass.Seeking = Block; else Bass.Creating = Block;
        try
        {
            var old = service.PlayUrlAsync(a, "https://fixture.invalid/reconnect", cancellationToken: reconnect.Token,
                startPosition: service.GetResumePosition(a));
            Need(entered.Wait(TimeSpan.FromSeconds(5)), "seek replacement native barrier");
            reconnect.Cancel();
            service.Seek(TimeSpan.FromSeconds(45));
            Check(service.Position == TimeSpan.FromSeconds(45) && service.GetResumePosition(a) == TimeSpan.FromSeconds(45),
                $"seek during native reconnect {(seeking ? "seek" : "open")} saves the new 45s target");
            Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/new-target", startPosition: service.GetResumePosition(a))),
                "new seek target attaches");
            int latest = Handle(engine);
            release.Set();
            Check(!Wait(old) && Handle(engine) == latest && Bass.SeekRequests.GetValueOrDefault(latest) == 450 &&
                Bass.Freed.ContainsKey(stale) && service.GetResumePosition(a) == null,
                "replacement reconnect uses the dragged target and a cancelled older task leaves it intact");
        }
        finally { release.Set(); Bass.Creating = null; Bass.Seeking = null; }
    }

    private static void FailedAndCancelledRecovery()
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(331);
        service.SetQueueAndSelect(new[] { a }, a);
        Drop(service, a);
        Bass.FailCreate = true;
        try
        {
            Check(!Wait(service.PlayUrlAsync(a, "https://fixture.invalid/failure", startPosition: service.GetResumePosition(a))) &&
                service.GetResumePosition(a) == TimeSpan.FromSeconds(30) && service.Position == TimeSpan.FromSeconds(30),
                "failed reconnect open preserves its detached 30s recovery point");
        }
        finally { Bass.FailCreate = false; }
        using var seeking = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        int created = 0;
        Bass.FailSeek = true;
        Bass.Seeking = handle => { created = handle; seeking.Set(); };
        try
        {
            var pending = service.PlayUrlAsync(a, "https://fixture.invalid/cancel-seek", cancellationToken: cancellation.Token,
                startPosition: service.GetResumePosition(a));
            Need(seeking.Wait(TimeSpan.FromSeconds(5)), "failed seek before cancellation");
            service.TogglePlayPause();
            service.Seek(TimeSpan.FromSeconds(45));
            cancellation.Cancel();
            Check(!Wait(pending) && Bass.Freed.ContainsKey(created) && !Bass.Attached.ContainsKey(created) &&
                !service.PlayWhenReady && service.Position == TimeSpan.FromSeconds(45) &&
                service.GetResumePosition(a) == TimeSpan.FromSeconds(45),
                "cancelled reconnect seek preserves the latest paused 45s target without zero-position attach");
        }
        finally { Bass.FailSeek = false; Bass.Seeking = null; }
        TimeSpan? requested = null;
        service.RequestPlayTrack += track => requested = service.GetResumePosition(track);
        service.TogglePlayPause();
        Check(requested == TimeSpan.FromSeconds(45) && service.PlayWhenReady,
            "manual resume after failed and cancelled reconnect forwards the updated recovery point");
        Need(Wait(service.SwitchQualityKeepingPositionAsync(a, "https://fixture.invalid/recovered", service.Position, service.PlayWhenReady)),
            "quality succeeds after recovery failure");
        Check(service.GetResumePosition(a) == null && service.IsPlaying && Bass.SeekRequests[Handle(Engine(service))] == 450,
            "successful quality attach consumes a failure-retained recovery point");
    }

    private static void CancelledHalfOpenSeek()
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(336);
        service.SetQueueAndSelect(new[] { a }, a);
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/half-open")), "half-open initial stream");
        var engine = Engine(service);
        int current = Handle(engine), reconnects = 0;
        Bass.Positions[current] = 300;
        service.StreamReconnectRequested += (_, _) => reconnects++;
        typeof(AudioPlayerService).GetField("_lastObservedPosSec", PrivateInstance)!.SetValue(service, 30.0);
        typeof(AudioPlayerService).GetField("_lastPosAdvanceTickMs", PrivateInstance)!.SetValue(service, Environment.TickCount64 - 9000);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (reconnects == 0 && DateTime.UtcNow < deadline) Pump();
        Need(reconnects == 1 && service.GetResumePosition(a) == TimeSpan.FromSeconds(30), "production watchdog requests reconnect");
        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        Bass.Creating = _ =>
        {
            opening.Set();
            Need(release.Wait(TimeSpan.FromSeconds(5)), "cancelled half-open release");
        };
        try
        {
            var pending = service.PlayUrlAsync(a, "https://fixture.invalid/half-open-reconnect", cancellationToken: cancellation.Token,
                startPosition: service.GetResumePosition(a));
            Need(opening.Wait(TimeSpan.FromSeconds(5)), "half-open reconnect opening");
            cancellation.Cancel();
            service.Seek(TimeSpan.FromSeconds(45));
            // 半开旧连接仍报告 30s；新重连尚处退避，不登记下一次 BeginPlayRequest。
            Bass.Positions[current] = 300;
            release.Set();
            Check(!Wait(pending) && Handle(engine) == current && engine.Position == TimeSpan.FromSeconds(30) &&
                service.GetResumePosition(a) == TimeSpan.FromSeconds(45) && service.Position == TimeSpan.FromSeconds(45),
                "cancelled reconnect with a retained half-open handle cannot consume the newer 45s target during replacement backoff");
        }
        finally { release.Set(); Bass.Creating = null; }
        Need(Wait(service.SwitchQualityKeepingPositionAsync(a, "https://fixture.invalid/half-open-quality", service.Position,
            service.PlayWhenReady)), "quality takes over replacement backoff");
        Check(Bass.SeekRequests[Handle(engine)] == 450 && service.GetResumePosition(a) == null && service.IsPlaying,
            "quality during replacement backoff reads the newer target and successful attach clears it");
    }

    private static void HalfOpenBackoffPauseResume(bool fade)
    {
        using var service = new AudioPlayerService { PauseFadeMs = fade ? 650 : 0 };
        var a = Track(338);
        service.SetQueueAndSelect(new[] { a }, a);
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/watchdog-backoff")), "half-open backoff initial stream");
        var engine = Engine(service);
        int old = Handle(engine), reconnects = 0, requests = 0;
        TimeSpan? requested = null;
        Bass.Positions[old] = 300;
        service.StreamReconnectRequested += (_, _) => reconnects++;
        service.RequestPlayTrack += track => { requests++; requested = service.GetResumePosition(track); };
        typeof(AudioPlayerService).GetField("_lastObservedPosSec", PrivateInstance)!.SetValue(service, 30.0);
        typeof(AudioPlayerService).GetField("_lastPosAdvanceTickMs", PrivateInstance)!.SetValue(service, Environment.TickCount64 - 9000);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (reconnects == 0 && DateTime.UtcNow < deadline) Pump();
        Need(reconnects == 1 && service.GetResumePosition(a) == TimeSpan.FromSeconds(30), "watchdog backoff begins");
        service.TogglePlayPause();
        Bass.Positions[old] = 410;
        service.TogglePlayPause();
        Check(requests == 1 && requested == TimeSpan.FromSeconds(30) && service.PlayWhenReady && !service.IsPlaying &&
            Handle(engine) == old && engine.Position == TimeSpan.FromSeconds(41),
            $"half-open backoff resume {(fade ? "during pause fade" : "after pause")} reopens its saved point despite a retained advancing handle");
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/watchdog-resume", startPosition: requested)), "half-open manual recovery attaches");
        int latest = Handle(engine);
        Check(latest != old && Bass.SeekRequests[latest] == 300 && service.GetResumePosition(a) == null && service.IsPlaying,
            "half-open pause/resume consumes the recovery point through a fresh native attach");
        Bass.Positions[latest] = 410;
        Check(service.Position == TimeSpan.FromSeconds(41), "position follows native advancement after half-open manual recovery instead of freezing at the saved point");
    }

    private static void DiscardBoundaries()
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(341); var sameId = Track(341, MusicSource.QQ); var b = Track(342);
        service.SetQueueAndSelect(new[] { a, sameId, b }, a);
        Drop(service, a);
        Check(service.GetResumePosition(sameId) == null, "recovery identity separates equal IDs from different music sources");
        service.SetQueueAndSelect(new[] { a, sameId, b }, sameId);
        Check(service.GetResumePosition(a) == null && service.GetResumePosition(sameId) == null && service.Position == TimeSpan.Zero,
            "queue selection discards a previous source's recovery point before opening another track");
        Need(Wait(service.PlayUrlAsync(sameId, "other-source", true)), "same ID other source attaches");
        Check(Bass.SeekRequests.GetValueOrDefault(Handle(Engine(service))) == 0,
            "cross-source same-ID playback starts at zero rather than a previous source's breakpoint");
        Drop(service, a);
        service.GetNextTrack(manual: true);
        service.GetPreviousTrack();
        Check(service.GetResumePosition(a) == null, "next/previous selection does not revive an abandoned recovery point");
        Drop(service, a);
        service.StopImmediatelyForSwitch();
        Check(service.GetResumePosition(a) == null && service.Position == TimeSpan.Zero && !service.PlayWhenReady,
            "explicit stop clears recovery position and play intent");
        Drop(service, a);
        Need(Wait(service.PlayUrlAsync(b, "different-track", true)), "manual different track attaches");
        Check(service.GetResumePosition(a) == null && service.GetResumePosition(b) == null &&
            Bass.SeekRequests.GetValueOrDefault(Handle(Engine(service))) == 0,
            "manual track switch clears a detached recovery point and starts the new song at zero");
        Need(Wait(Engine(service).PreloadNextAsync(a, "gapless-next", true, CancellationToken.None)), "gapless next ready");
        service.Seek(TimeSpan.FromSeconds(90));
        using var promoted = new ManualResetEventSlim();
        Engine(service).GaplessAdvanced += _ => promoted.Set();
        End(Engine(service), 990);
        Need(promoted.Wait(TimeSpan.FromSeconds(5)), "gapless promotion posted");
        Pump();
        Check(ReferenceEquals(service.CurrentTrack, a) && service.GetResumePosition(a) == null && service.Position == TimeSpan.Zero,
            "gapless advance has no prior track's seek hold or recovery point");
    }
}
