using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

internal static class Program
{
    static int _passed;
    static void Check(bool value,string name){if(!value)throw new Exception(name);Console.WriteLine($"PASS {++_passed}: {name}");}
    static TrackItem Ne(long id,long owner=0)=>new(){Id=id,Source=MusicSource.Netease,CloudOwnerId=owner};
    static TrackItem Qq(long id,string mid)=>new(){Id=id,Source=MusicSource.QQ,ExternalId=mid};
    [STAThread] static void Main()
    {
        IdentityAndQueue();
        Engines().GetAwaiter().GetResult();
        CoordinatorChecks().GetAwaiter().GetResult();
        Console.WriteLine($"PlaybackChecks: {_passed} passed; no network or accounts used.");
    }
    static void IdentityAndQueue()
    {
        var ne=Ne(7);var qq=Qq(7,"mid-a");
        Check(TrackKey.From(ne)!=TrackKey.From(qq),"same numeric ID across sources stays distinct");
        Check(TrackKey.From(qq)==TrackKey.From(Qq(-99,"mid-a")),"QQ stable mid wins over numeric ID");
        Check(TrackKey.From(qq)!=TrackKey.From(Qq(7,"mid-b")),"QQ differing mids stay distinct");
        Check(TrackKey.From(Ne(7,1))!=TrackKey.From(Ne(7,2)),"cloud owner is part of identity");
        Check(TrackKey.From(Ne(7,1))!=TrackKey.From(ne),"cloud and public songs stay distinct");
        var empty=Ne(0);Check(TrackKey.From(empty)==TrackKey.From(empty),"unidentified same reference matches");
        Check(TrackKey.From(empty)!=TrackKey.From(Ne(0)),"unidentified separate objects never collide");
        Check(TrackKey.From(Qq(-9,""))==TrackKey.From(Qq(-9,"")),"QQ legacy numeric fallback is explicit");
        try {TrackKey.From(null!);throw new Exception("null accepted");}catch(ArgumentNullException){Check(true,"null rejected");}
        using var player=new AudioPlayerService();
        var duplicate=Ne(7); ne.IsPlaying=true;duplicate.IsPlaying=true;
        player.SetQueueAndSelect([ne,qq,duplicate],duplicate);
        Check(ReferenceEquals(player.CurrentTrack,duplicate),"queue selection prefers exact duplicate reference");
        Check(!ne.IsPlaying&&!duplicate.IsPlaying,"queue replacement clears reused flags");
        Check(player.HasMixedSources,"mixed-source flag is cached");
        player.SelectTrack(Qq(-100,"mid-a"));Check(ReferenceEquals(player.CurrentTrack,qq),"queue selection uses stable QQ identity");
        player.SelectTrack(Ne(7));Check(ReferenceEquals(player.CurrentTrack,ne),"copied duplicate resolves first matching key");
        player.AppendToQueue([Qq(7,"mid-a"),Qq(7,"mid-b"),Ne(7,2)]);
        Check(player.Queue.Count==5,"append deduplicates persistently with source and owner");
        player.SetQueueAndSelect([qq],qq);Check(!player.HasMixedSources,"queue replacement resets mixed-source flag");
        var appended=Ne(11);appended.IsPlaying=true;player.AppendToQueue([appended]);Check(!appended.IsPlaying&&player.HasMixedSources,"append clears reused flag and updates mixedness");
        // Exact identity and marker handling on the real service; no native stream is opened until Task.Run executes.
        player.PlayUrl(qq,"queue-fast");player.SelectTrack(appended);
        Check(!qq.IsPlaying,"selection clears previous marked object only");
        player.PlayUrl(appended,"queue-fast");player.StopImmediatelyForSwitch();player.SetQueueAndSelect([appended],appended);
        Check(!appended.IsPlaying,"replacement clears marker from prior playback");
        Bench();
    }
    static void Bench()
    {
        foreach(var count in new[]{1000,10000})
        {
            var tracks=Enumerable.Range(1,count).Select(i=>Ne(i)).ToList();
            using var player=new AudioPlayerService();player.SetQueueAndSelect(tracks,tracks[0]);
            var indices=Enumerable.Range(0,2000).Select(i=>(i*7919)%count).ToArray();
            int baselineIndex=0;
            // Copied queue bookkeeping from 11b0caa PlayUrl (same tracks and index sequence).
            void Baseline(){foreach(int i in indices){var track=tracks[i];foreach(var t in tracks)t.IsPlaying=false;var idx=tracks.FindIndex(t=>t.Id==track.Id);baselineIndex=idx;tracks[idx].IsPlaying=true;}}
            void Current(){foreach(int i in indices)player.SelectTrack(tracks[i]);}
            Baseline();Current();var old=new double[7];var next=new double[7];
            for(int round=0;round<7;round++){var sw=Stopwatch.StartNew();Baseline();old[round]=sw.Elapsed.TotalMilliseconds;sw.Restart();Current();next[round]=sw.Elapsed.TotalMilliseconds;}
            Array.Sort(old);Array.Sort(next);
            Check(baselineIndex==indices[^1]&&ReferenceEquals(player.CurrentTrack,tracks[indices[^1]]),$"{count} benchmark ends on same requested track");
            Console.WriteLine($"BENCH queue bookkeeping only | n={count} switches={indices.Length} Release median7 baseline11b0caa={old[3]:F3}ms indexedSelect={next[3]:F3}ms ratio={old[3]/next[3]:F2}x");
        }
    }
    static async Task CoordinatorChecks()
    {
        var ne=Ne(901);var qq=Qq(901,"mid-901");var c=new PlaybackOffline.Coordinator();
        c.Queue([ne,qq],ne,mixed:true);c._api.CurrentUser.IsLoggedIn=false;
        var missing=await c.Resolve(ne);Check(missing.Url==null&&missing.Error!.Contains("登录")&&c._api.Requests==0,"mixed queue refuses missing source account before URL request");
        c._qq.HasCookie=false;missing=await c.Resolve(qq);Check(missing.Url==null&&missing.Error!.Contains("QQ")&&c._qq.Requests==0,"mixed QQ requires QQ account independently");
        c.Queue([ne],ne);var free=await c.Resolve(ne);Check(free.Url!=null,"ordinary free NetEase song remains playable without mixed queue account rule");
        c._api.CurrentUser.IsLoggedIn=true;c._qq.HasCookie=true;c.Queue([ne,qq],ne,mixed:true);
        c._qq.Handler=_=>Task.FromResult<(string?,AudioQuality?,string?)>((null,null,"QQ 无播放权益"));
        int neBefore=c._api.Requests;var rights=await c.Resolve(qq);
        Check(rights.Url==null&&rights.Error=="QQ 无播放权益"&&c._api.Requests==neBefore,"QQ entitlement failure never searches or substitutes NetEase");
        c._api.Handler=_=>Task.FromException<(string?,string?,long)>(new System.Net.Http.HttpRequestException("offline"));
        await c.Play(ne);Check(c.Toasts.Last().Contains("网络"),"network error gets distinct playback message");
        c._api.Handler=id=>Task.FromResult<(string?,string?,long)>(($"https://ne.invalid/{id}","standard",1));
        c._qq.Handler=mid=>Task.FromResult<(string?,AudioQuality?,string?)>(($"https://qq.invalid/{mid}",AudioQuality.Standard,null));
        await c.Play(ne);await c.Prefetch(qq);int requests=c._qq.Requests;
        Check(c.HasPrefetch&&c._player.Preloads==1,"next track URL and native preload are prepared");
        await c.Play(qq);Check(c._qq.Requests==requests&&c._player.Played.Last().Track==qq,"manual next play consumes prefetched URL across playback epoch");
        c.Queue([ne,qq],ne,mixed:true);await c.Play(ne);await c.Prefetch(qq);requests=c._qq.Requests;
        c.ChangeAccount(MusicSource.QQ);await c.Play(qq);Check(c._qq.Requests==requests+1,"account change invalidates prefetched authorization");
        c.Queue([ne,qq],ne,mixed:true);await c.Play(ne);await c.Prefetch(qq);requests=c._qq.Requests;c.ExpirePrefetch();await c.Play(qq);
        Check(c._qq.Requests==requests+1,"expired prefetched URL is never reused");
        var delayed=new TaskCompletionSource<(string?,string?,long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Queue([ne,qq],ne,mixed:true);c._api.Handler=_=>delayed.Task;
        var old=c.Play(ne);await c.Play(qq);delayed.SetResult(("https://ne.invalid/old","standard",1));await old;
        Check(c._player.CurrentTrack==qq&&c._player.Played.Last().Track==qq,"slow URL result cannot overwrite rapid cross-source selection");
        delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);c._api.Handler=_=>delayed.Task;old=c.Play(ne);c.ChangeAccount(MusicSource.Netease);
        int played=c._player.Played.Count;delayed.SetResult(("https://ne.invalid/old-account","standard",1));await old;
        Check(c._player.Played.Count==played,"same-source account change rejects old URL even if provider ignores cancellation");
        delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);c._api.Handler=_=>delayed.Task;old=c.Play(ne);int cacheClears=c._api.CacheClears;c.ChangeAccount(MusicSource.QQ);
        delayed.SetResult(("https://ne.invalid/current-account","standard",1));await old;
        Check(c._player.Played.Last().Track==ne&&c._api.CacheClears==cacheClears,"QQ account change keeps current NetEase resolution and cache valid");
        var cloud=Ne(902,19);c._api.Handler=id=>Task.FromResult<(string?,string?,long)>(($"https://cloud.invalid/{id}",null,1));
        c.Queue([cloud],cloud);int ordinary=c._api.Requests;await c.Play(cloud);
        Check(c._api.CloudRequests==1&&c._api.Requests==ordinary,"private cloud song uses owner-checked cloud API path");
        c.Queue([ne,qq],ne,mixed:true);await c.Play(ne);
        var qqDelay=new TaskCompletionSource<(string?,AudioQuality?,string?)>(TaskCreationOptions.RunContinuationsAsynchronously);c._qq.Handler=_=>qqDelay.Task;
        var pre=c.Prefetch(qq);c.ChangeAccount(MusicSource.QQ);qqDelay.SetResult(("https://qq.invalid/old-account",AudioQuality.Standard,null));await pre;
        Check(!c.HasPrefetch&&c._player.Preloads==0,"old-source account prefetch cannot repopulate either cache or native preload");
    }

    static async Task Engines()
    {
        var ne=Ne(100);var qq=Qq(100,"qq-100");
        using var engine=new BassGaplessEngine();
        Check(await engine.PlayAsync(ne,"ne-current",true,null,true,default),"engine loads current track");
        Check(engine.HasLoadedTrack(TrackKey.From(ne))&&!engine.HasLoadedTrack(TrackKey.From(qq)),"loaded native handle checks full source identity");
        Check(await engine.PreloadNextAsync(qq,"qq-next",true,default),"engine preloads next source");
        Check(engine.HasPreloaded(TrackKey.From(qq))&&!engine.HasPreloaded(TrackKey.From(ne)),"preloaded native handle checks full identity");
        Check(await engine.PlayAsync(qq,"unused-because-preloaded",true,null,true,default),"matching preloaded track hot-swaps");
        Check(engine.HasLoadedTrack(TrackKey.From(qq))&&!engine.HasPreloaded(TrackKey.From(qq)),"hot swap transfers matching handle");
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        Bass.Gates["slow"]=(entered,release);
        var slow=engine.PlayAsync(ne,"slow",true,null,true,default);
        Check(entered.Wait(5000),"old play request reaches blocked native open");
        await engine.PlayAsync(qq,"new-fast",true,null,true,default);release.Set();
        Check(!await slow&&engine.HasLoadedTrack(TrackKey.From(qq)),"old uncancellable native open cannot overwrite newer selection");
        Check(!Bass.Live.Values.Contains("slow"),"superseded native handle is freed");
        using var pe=new ManualResetEventSlim();using var pr=new ManualResetEventSlim();Bass.Gates["pre-slow"]=(pe,pr);
        var preload=engine.PreloadNextAsync(ne,"pre-slow",true,default);Check(pe.Wait(5000),"preload reaches blocked native open");
        engine.ClearPreload();pr.Set();Check(!await preload&&!engine.HasPreloaded(TrackKey.From(ne)),"clear invalidates an in-flight preload even without cancellation");
        using var se=new ManualResetEventSlim();using var sr=new ManualResetEventSlim();Bass.Gates["stop-slow"]=(se,sr);
        var pending=engine.PlayAsync(ne,"stop-slow",true,null,true,default);Check(se.Wait(5000),"pending play reaches native open before stop");
        engine.SilenceAndDetachCurrent();sr.Set();Check(!await pending&&!engine.HasLoadedTrack(TrackKey.From(ne)),"stop invalidates pending native open");
        await engine.PlayAsync(qq,"https://unusual-cdn.example/audio",false,null,true,default);
        Check(Bass.LastUrl?.Contains("Referer: https://y.qq.com/")==true,"QQ header follows source with unfamiliar CDN");
        await engine.PlayAsync(ne,"https://qq.com.example/audio",false,null,true,default);
        Check(Bass.LastUrl=="https://qq.com.example/audio","NetEase header is not misclassified by URL substring");
        using var gapless=new ManualResetEventSlim();TrackItem? advanced=null;
        engine.GaplessAdvanced+=track=>{advanced=track;gapless.Set();};
        await engine.PlayAsync(ne,"gapless-ne",true,null,true,default);await engine.PreloadNextAsync(qq,"gapless-qq",true,default);
        int currentHandle=Bass.Live.First(pair=>pair.Value=="gapless-ne").Key;Bass.End(currentHandle);
        Check(gapless.Wait(5000)&&advanced==qq&&engine.HasLoadedTrack(TrackKey.From(qq)),"native end callback promotes cross-source preloaded identity");
        Check(engine.ListenSnapshot().Track==qq,"listen snapshot follows actual promoted native track");
        using var ended=new ManualResetEventSlim();TrackItem? endedTrack=null;engine.TrackEndedWithoutNext+=track=>{endedTrack=track;ended.Set();};
        Bass.End(Bass.Live.First(pair=>pair.Value=="gapless-qq").Key);
        Check(ended.Wait(5000)&&endedTrack==qq,"end-without-next reports actual final source track");
        int failures=0;engine.PlaybackFailed+=(_,_,_)=>failures++;
        Check(!await engine.PlayAsync(ne,"fail",true,null,true,default)&&failures==1,"real stream-open failure remains observable for same-source compatibility");

        // Pause during slow native open must attach paused instead of starting audible playback.
        using var pauseEnter=new ManualResetEventSlim();using var pauseRelease=new ManualResetEventSlim();
        Bass.Gates["pause-during-open"]=(pauseEnter,pauseRelease);
        var openTask=engine.PlayAsync(ne,"pause-during-open",true,null,true,default);
        Check(pauseEnter.Wait(5000),"pause-during-open reaches blocked native open");
        engine.Pause();
        pauseRelease.Set();
        Check(await openTask&&!engine.IsPlaying,"pause during slow native open attaches stream paused");

        // EnqueueNext ("下一首播放") & Shuffle/Gapless consistency
        using var player=new AudioPlayerService();
        var tA=Ne(1);var tB=Ne(2);var tC=Ne(3);var tD=Ne(4);var tX=Qq(9,"mid-x");
        var emptyRes=player.EnqueueNext([tA,tB,tA]);
        Check(emptyRes.Added==2&&emptyRes.ShouldStartPlayback&&emptyRes.FirstTrack==tA&&player.Queue.Count==2,"EnqueueNext on empty queue deduplicates and requests immediate start");
        player.SetQueueAndSelect([tA,tB,tC,tD],tA);
        long revBefore=player.QueueRevision;
        var batchRes=player.EnqueueNext([tC,tX,tC,tA]);
        Check(batchRes.Added==2&&!batchRes.ShouldStartPlayback&&player.QueueRevision>revBefore,"EnqueueNext skips current, deduplicates, bumps QueueRevision");
        Check(player.Queue.SequenceEqual([tA,tC,tX,tB,tD])&&player.CurrentTrack==tA,"EnqueueNext moves existing track and inserts batch immediately after current");
        player.Mode=PlayMode.SingleLoop;
        Check(player.PeekNextTrack(1)==tC&&player.GetNextTrack(manual:false)==tC,"EnqueueNext takes priority over SingleLoop");
        player.Mode=PlayMode.Shuffle;
        Check(player.PeekNextTrack(1)==tX&&player.GetNextTrack(manual:false)==tX,"EnqueueNext takes priority over Shuffle");
        var peekedShuffle=player.PeekNextTrack(1);
        Check(peekedShuffle!=null&&player.GetNextTrack(manual:false)==peekedShuffle,"Shuffle PeekNextTrack and GetNextTrack agree on exact same next song");
    }
}
