using CloudLitePlayer.Models;
namespace PlaybackOffline;
// Only platform/UI edges are fakes. ExtractPlayback.ps1 compiles the actual production
// queue, account invalidation, resolve, play, stale-fallback and prefetch methods beside these fields.
internal sealed partial class Coordinator
{
    internal readonly FakeApi _api = new(); internal readonly FakeQq _qq = new(); internal readonly FakePlayer _player = new();
    readonly HashSet<string> _qqLikedExternalIds=[];readonly HashSet<long> _likedSongIds=[];
    (TrackKey Key,AudioQuality Quality,string Url,AudioQuality? ActualQuality,DateTime At,long AccountEpoch)? _prefetchedUrl;
    TrackKey? _actualQualityTrackId, _selectedTrackKey, _scrobbledTrackId; AudioQuality? _actualTrackQuality;
    bool _isMixedQueue, _isRoamingMode=false;long _playbackEpoch,_neteaseAccountEpoch,_qqAccountEpoch,_qualityRequest;
    CancellationTokenSource? _playTrackCts;string _activeViewKey="";
    long AccountEpoch(MusicSource source)=>source==MusicSource.QQ?_qqAccountEpoch:_neteaseAccountEpoch;
    long _queuePlaylistId=0,_currentSourcePlaylistId=0;readonly List<TrackItem> _allTracksInView=[];
    void OnLibraryAccountChanged(MusicSource source){} Task ReportCurrentTrackDurationIfNeeded(){_ = _scrobbledTrackId;return Task.CompletedTask;}
    void OnTrackChanged(TrackItem track){} Task LoadArtworkAndAmbientAsync(TrackItem track,CancellationToken ct)=>Task.CompletedTask;
    Task LoadLyricsAsync(TrackItem track,CancellationToken ct)=>Task.CompletedTask;void UpdateQualityBadgeTexts(){}
    Task FetchMoreRoamTracksIfNeededAsync()=>Task.CompletedTask;
    AudioQuality GetPreferredQuality(MusicSource source)=>AudioQuality.Standard;
    internal readonly List<string> Toasts=[];void ShowToast(string message)=>Toasts.Add(message);
    internal void Queue(IEnumerable<TrackItem> tracks,TrackItem selected,bool mixed=false)=>SetPlaybackQueue(tracks,selected,mixed);
    internal Task Play(TrackItem track)=>PlayTrackAsync(track);
    internal Task Prefetch(TrackItem track)=>PrefetchNextTrackWithSkipAsync(track);
    internal void ChangeAccount(MusicSource source)=>InvalidatePlaybackForAccountChange(source);
    internal Task<(string? Url,AudioQuality? ActualQuality,string? Error)> Resolve(TrackItem track,CancellationToken ct=default)=>ResolvePlayUrlAsync(track,AudioQuality.Standard,ct);
    internal void ExpirePrefetch(){if(_prefetchedUrl is {} p)_prefetchedUrl=(p.Key,p.Quality,p.Url,p.ActualQuality,DateTime.UtcNow.AddMinutes(-6),p.AccountEpoch);}
    internal bool HasPrefetch=>_prefetchedUrl!=null;
    internal sealed class FakePlayer
    {
        internal TrackItem? CurrentTrack;internal List<TrackItem> Queue=[];internal bool HasMixedSources=>Queue.Select(t=>t.Source).Distinct().Take(2).Count()>1;
        internal long QueueRevision { get; set; }
        internal int Stops,Preloads;internal readonly List<(TrackItem Track,string Url)> Played=[];
        internal void SetQueueAndSelect(IEnumerable<TrackItem> tracks,TrackItem selected){Queue=tracks.ToList();CurrentTrack=selected;}
        internal void SelectTrack(TrackItem track)=>CurrentTrack=track;internal void StopImmediatelyForSwitch()=>Stops++;
        internal void InvalidatePreload()=>Preloads=0;internal bool HasPreloadedTrack(TrackItem track)=>false;
        internal void PlayUrl(TrackItem track,string url,bool isLocalFile,int fadeInMs){CurrentTrack=track;Played.Add((track,url));}
        internal TrackItem? PeekNextTrack(int offset=1)=>Queue.Count==0?null:Queue[(Math.Max(Queue.IndexOf(CurrentTrack!),0)+offset)%Queue.Count];
        internal void PreloadNextUrl(TrackItem track,string url,bool isLocalFile)=>Preloads++;
    }
    internal sealed class FakeApi
    {
        internal readonly FakeUser CurrentUser=new();internal int Requests,CloudRequests,CacheClears;
        internal Func<long,Task<(string? Url,string? Level,long Size)>> Handler=id=>Task.FromResult<(string?,string?,long)>(($"https://ne.invalid/{id}","standard",1));
        internal Task<(string? Url,string? Level,long Size)> GetSongUrlAsync(long id,AudioQuality quality,CancellationToken ct){Requests++;return Handler(id);}
        internal Task<(string? Url,string? Level,long Size)> GetCloudSongUrlAsync(TrackItem track,CancellationToken ct){CloudRequests++;return Handler(track.Id);}
        internal void ClearPlaybackUrlCache()=>CacheClears++;
    }
    internal sealed class FakeQq
    {
        internal bool HasCookie=true;internal int Requests;
        internal Func<string,Task<(string? Url,AudioQuality? Quality,string? Error)>> Handler=mid=>Task.FromResult<(string?,AudioQuality?,string?)>(($"https://qq.invalid/{mid}",AudioQuality.Standard,null));
        internal Task<(string? Url,AudioQuality? Quality,string? Error)> GetSongUrlAsync(string mid,AudioQuality quality,string mediaMid,CancellationToken ct){Requests++;return Handler(mid);}
    }
    internal sealed class FakeUser { internal bool IsLoggedIn=true; }
}
