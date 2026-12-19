using System.Reflection;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

internal static class MergeChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Dispatcher Ui = Dispatcher.CurrentDispatcher;
    private static Action<bool, string> Check = null!;
    private static TrackItem Track(long id, MusicSource source = MusicSource.Netease) => new()
        { Id = id, Source = source, Name = "merge-" + id, DurationMs = 100000 };
    private static BassGaplessEngine Engine(AudioPlayerService service) =>
        (BassGaplessEngine)typeof(AudioPlayerService).GetField("_engine", PrivateInstance)!.GetValue(service)!;
    private static int Handle(BassGaplessEngine engine) =>
        (int)typeof(BassGaplessEngine).GetField("_currentHandle", PrivateInstance)!.GetValue(engine)!;
    private static void Need(bool value, string stage)
    {
        if (!value) throw new InvalidOperationException("merge barrier: " + stage);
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

    public static void Run(Action<bool, string> check)
    {
        Check = check;
        QueueAndResumePosition();
        NetworkDrop(stale: false, pause: false);
        NetworkDrop(stale: true, pause: false);
        NetworkDrop(stale: false, pause: true);
        NormalNetworkEnd();
        CancelNetworkSeek();
    }

    private static void CancelNetworkSeek()
    {
        using var service = new AudioPlayerService();
        var a = Track(231);
        service.SetQueueAndSelect(new[] { a }, a);
        Need(Wait(service.PlayUrlAsync(a, "seek-old-local", true)), "old stream before seek retry");
        var engine = Engine(service);
        int oldHandle = Handle(engine), seekHandle = 0;
        using var seeking = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        Bass.FailSeek = true;
        Bass.Seeking = handle => { seekHandle = handle; seeking.Set(); };
        try
        {
            var pending = service.SwitchQualityKeepingPositionAsync(a, "https://fixture.invalid/seek", TimeSpan.FromSeconds(30), true,
                cancellationToken: cancellation.Token);
            Need(seeking.Wait(TimeSpan.FromSeconds(5)), "HTTP seek fails before retry");
            cancellation.Cancel();
            Check(!Wait(pending) && Handle(engine) == oldHandle && Bass.Freed.ContainsKey(seekHandle) && !Bass.Attached.ContainsKey(seekHandle),
                "cancelled HTTP resume seek releases new stream and preserves old stream without attaching at zero");
        }
        finally { Bass.FailSeek = false; Bass.Seeking = null; }
    }

    private static void QueueAndResumePosition()
    {
        using var service = new AudioPlayerService();
        var a = Track(201); var sameId = Track(201, MusicSource.QQ); var tail = Track(202);
        service.SetQueueAndSelect(new[] { a, tail }, a);
        int changes = 0;
        service.PlaybackOrderChanged += () => ++changes;
        Check(service.InsertNext(sameId) && service.Queue.SequenceEqual(new[] { a, sameId, tail }) && changes == 1,
            "upstream InsertNext preserves cross-source equal IDs and invalidates window prefetch");
        service.Mode = PlayMode.Shuffle;
        Check(service.NextPlayMode(allowHeartbeat: true) == PlayMode.Heartbeat && service.NextPlayMode(allowHeartbeat: false) == PlayMode.Sequential,
            "upstream heartbeat mode remains in the playback mode cycle");
        Need(Wait(service.PlayUrlAsync(a, "resume-local", true, startPosition: TimeSpan.FromSeconds(30))), "resume-position open");
        int handle = Handle(Engine(service));
        Check(Bass.SeekRequests.TryGetValue(handle, out long requested) && requested == 300 && service.IsPlaying,
            "awaitable playback forwards upstream resume position before native attach");
        Check(service.TryGetSpectrum(new float[128]), "upstream spectrum remains available on playing merged service");
    }

    private static void NetworkDrop(bool stale, bool pause)
    {
        using var service = new AudioPlayerService { PauseFadeMs = 0 };
        var a = Track(211); var b = Track(212);
        service.SetQueueAndSelect(new[] { a, b }, a);
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/network")), "network open");
        var engine = Engine(service);
        int reconnects = 0, nextRequests = 0;
        TimeSpan requestedPosition = default;
        service.StreamReconnectRequested += (track, position) =>
        {
            Need(ReferenceEquals(track, a), "reconnect identity");
            requestedPosition = position;
            ++reconnects;
        };
        service.RequestPlayTrack += _ => ++nextRequests;
        using var posted = new ManualResetEventSlim();
        engine.StreamStalledOrDropped += (_, _) => posted.Set();
        End(engine, 300);
        Need(posted.Wait(TimeSpan.FromSeconds(5)), "network drop dispatcher posted");
        if (stale) Need(Wait(service.PlayUrlAsync(b, "manual-local", true)), "manual selection after drop");
        if (pause) service.TogglePlayPause();
        Pump();
        if (stale)
            Check(reconnects == 0 && nextRequests == 0 && ReferenceEquals(service.CurrentTrack, b) && engine.HasLoadedTrack(b),
                "stale upstream network-drop callback cannot reconnect over a manually selected track");
        else if (pause)
            Check(reconnects == 0 && nextRequests == 0 && !service.IsPlaying,
                "pause before network-drop consumption suppresses automatic reconnect");
        else
            Check(reconnects == 1 && nextRequests == 0 && requestedPosition == TimeSpan.FromSeconds(30),
                "premature network EOF requests one position-preserving reconnect rather than next track");
    }

    private static void NormalNetworkEnd()
    {
        using var service = new AudioPlayerService();
        var a = Track(221); var b = Track(222);
        service.SetQueueAndSelect(new[] { a, b }, a);
        Need(Wait(service.PlayUrlAsync(a, "https://fixture.invalid/completed")), "normal network open");
        var engine = Engine(service);
        Need(Wait(engine.PreloadNextAsync(b, "next-local", true, CancellationToken.None)), "normal next preload");
        int reconnects = 0;
        service.StreamReconnectRequested += (_, _) => ++reconnects;
        using var posted = new ManualResetEventSlim();
        engine.GaplessAdvanced += _ => posted.Set();
        End(engine, 990);
        Need(posted.Wait(TimeSpan.FromSeconds(5)), "normal network EOF posted");
        Pump();
        Check(reconnects == 0 && ReferenceEquals(service.CurrentTrack, b) && engine.HasLoadedTrack(b),
            "completed network EOF still promotes a valid local preload without reconnect");
    }
}
