using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public readonly record struct EnqueueNextResult(int Added, bool ShouldStartPlayback, TrackItem? FirstTrack);

/// <summary>
/// 基于 BASS + BASSmix + BASSFLAC（BassGaplessEngine）的极低内存真·无缝连播播放服务：
/// - 单一常开 48kHz 混音流，切歌不断流、不重开声卡，采样级 0.000ms 无缝拼接。
/// - 剩余 ~14 秒延迟请求下一首直链并预热解码流（约 200KB 缓冲，零磁盘写入）。
/// - 保留全部原有队列、淡出暂停、音质切换、后台低占用模式与诊断日志。
/// </summary>
public class AudioPlayerService : IDisposable
{
    private readonly BassGaplessEngine _engine = new();
    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private readonly Random _rng = new();

    private List<TrackItem> _queue = [];
    private List<TrackItem> _originalQueue = [];
    private int _currentIndex = -1;
    private CancellationTokenSource? _fadeCts;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _preloadCts;
    private Func<bool>? _preloadIsValid;
    private double _targetVolume = 0.75;
    private TimeSpan? _pendingSeekTarget;
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private bool _disposed;
    private bool _isMinimized;
    private bool _highFreqLyrics;
    private TrackKey? _prefetchTriggeredFor;
    private long _playbackGeneration;
    private long _pendingGeneration;
    private bool _playWhenReady;
    private CancellationToken _logicalRequestToken;
    private TrackKey? _logicalRequestTrack;
    private PlayMode _mode = PlayMode.Sequential;
    private double _lastObservedPosSec = -1;
    private long _lastPosAdvanceTickMs;
    private bool _reconnectSignaledForCurrentStall;
    // 开流线程只读不可变快照，队列和播放意图仍由 Dispatcher 管理。
    private sealed record ResumePoint(TrackKey Key, TimeSpan Position);
    private volatile ResumePoint? _resumePoint;

    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public IReadOnlyList<TrackItem> Queue => _queue;
    public IReadOnlyList<TrackItem> OriginalQueue => _originalQueue;
    // 0 = ordinary queue, -1 = QQ liked, positive = NetEase liked playlist ID.
    public long LikedPlaylistId { get; private set; }
    public bool HasLikedOrigin(MusicSource source) => source switch
    {
        MusicSource.QQ => LikedPlaylistId == -1,
        MusicSource.Netease => LikedPlaylistId > 0,
        _ => false
    };

    public bool IsPlaying { get; private set; }
    public bool PlayWhenReady => _playWhenReady;
    public bool IsFadingOut { get; private set; }
    public PlayMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            var prev = _mode;
            _mode = value;
            if (value == PlayMode.Shuffle && _queue.Count > 1)
            {
                if (_originalQueue.Count == 0) _originalQueue = [.. _queue];
                ApplyShuffleOrderLocked();
            }
            else if (prev == PlayMode.Shuffle && value != PlayMode.Shuffle)
            {
                RestoreOriginalOrder();
            }
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
        }
    }
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public int PauseFadeMs { get; set; } = 650;
    public bool NetworkStreamingUnsupported => false;

    public double Volume
    {
        get => _targetVolume;
        set
        {
            _targetVolume = Math.Clamp(value, 0.0, 1.0);
            if (!IsFadingOut)
                _engine.Volume = _targetVolume;
        }
    }

    public bool IsMuted
    {
        get => _engine.IsMuted;
        set => _engine.IsMuted = value;
    }

    public TimeSpan Position
    {
        get
        {
            var track = CurrentTrack;
            if (track == null) return TimeSpan.Zero;
            if (GetResumePosition(track) is { } resumePosition) return resumePosition;
            var enginePos = _engine.HasLoadedTrack(track) ? _engine.Position : TimeSpan.Zero;
            if (_pendingSeekTarget is { } seekTarget && DateTime.UtcNow <= _seekHoldUntil &&
                Math.Abs((enginePos - seekTarget).TotalSeconds) > 1.2)
                return seekTarget;
            return enginePos;
        }
    }

    /// <summary>返回当前曲目尚未完成恢复的断点，身份包含音乐源、QQ mid 与云盘所属账号，成功接入后清除。</summary>
    public TimeSpan? GetResumePosition(TrackItem track) =>
        CurrentTrack is { } cur && SameQueueTrack(cur, track) &&
        _resumePoint is { } point && point.Key == TrackKey.From(track)
            ? point.Position : null;

    private void RememberResumePosition(TrackItem track, TimeSpan position)
    {
        _resumePoint = new(TrackKey.From(track), position < TimeSpan.Zero ? TimeSpan.Zero : position);
    }

    private void ClearResumePosition()
    {
        _resumePoint = null;
        _pendingSeekTarget = null;
    }

    private void DiscardResumePositionForOtherTrack(TrackItem? track)
    {
        if (_resumePoint is { } point && (track == null || point.Key != TrackKey.From(track)))
            ClearResumePosition();
    }

    public TimeSpan Duration
    {
        get
        {
            var d = CurrentTrack is { } track && _engine.HasLoadedTrack(track) ? _engine.Duration : TimeSpan.Zero;
            return d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(CurrentTrack?.DurationMs ?? 0);
        }
    }

    public event Action<TrackItem>? TrackChanged;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<bool>? PlayStateChanged;
    public event Action<TimeSpan, TimeSpan>? PositionUpdated;
    public event Action<string>? PlaybackError;
    public event Action<TrackItem>? RequestPlayTrack;
    public event Action<TrackItem>? GaplessTrackAdvanced;
    public event Action<TrackItem>? RequestNextPrefetch;
    public event Action<TrackItem, string>? StreamPlaybackFailed;
    public event Action? PlaybackOrderChanged;
    public event Action<TrackItem, TimeSpan>? StreamReconnectRequested;
    public event Action? AudioEngineStatusChanged;
    public event Action<string>? ExclusiveFallbackNotice;
    public event Action? DefaultOutputDeviceChanged;

    public AudioPlayerService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _engine.Volume = _targetVolume;
        _engine.OutputStatusChanged += () => _dispatcher.BeginInvoke(() => AudioEngineStatusChanged?.Invoke());
        _engine.ExclusiveFallbackNotice += msg => _dispatcher.BeginInvoke(() => ExclusiveFallbackNotice?.Invoke(msg));
        _engine.DefaultOutputDeviceChanged += () =>
        {
            if (!_disposed)
                _dispatcher.BeginInvoke(() => { if (!_disposed) DefaultOutputDeviceChanged?.Invoke(); });
        };

        _engine.TrackFinished += (track, secs) =>
        {
            _dispatcher.BeginInvoke(() => TrackFinished?.Invoke(track, secs));
        };

        _engine.GaplessAdvancedForPlayback += (nextTrack, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                ClearResumePosition();
                _prefetchTriggeredFor = null;
                foreach (var t in _queue) t.IsPlaying = false;
                var idx = _queue.FindIndex(t => SameQueueTrack(t, nextTrack));
                if (idx >= 0)
                {
                    _currentIndex = idx;
                    _queue[idx].IsPlaying = true;
                }
                else
                {
                    nextTrack.IsPlaying = true;
                }

                _playWhenReady = IsPlaying = _engine.IsPlaying;
                if (IsPlaying) _timer?.Start(); else _timer?.Stop();

                PositionUpdated?.Invoke(TimeSpan.Zero, Duration);
                TrackChanged?.Invoke(nextTrack);
                PlayStateChanged?.Invoke(IsPlaying);
                GaplessTrackAdvanced?.Invoke(nextTrack);
            });
        };

        _engine.StreamStalledOrDroppedForPlayback += (track, resumePos, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) ||
                    CurrentTrack == null || !SameQueueTrack(CurrentTrack, track))
                    return;

                // 原生 EOF 已清除句柄；即使暂停先于 Dispatcher 消费，也要保留断点供下次手动恢复。
                // 若用户已在断流后拖动进度，保留更新后的目标而非迟到的 EOF 位置。
                resumePos = GetResumePosition(track) ?? resumePos;
                RememberResumePosition(track, resumePos);
                _pendingSeekTarget = resumePos;
                _seekHoldUntil = DateTime.UtcNow.AddSeconds(15);
                _reconnectSignaledForCurrentStall = true;
                _lastObservedPosSec = resumePos.TotalSeconds;
                _lastPosAdvanceTickMs = Environment.TickCount64;
                if (_playWhenReady && IsPlaying)
                    StreamReconnectRequested?.Invoke(track, resumePos);
            });
        };

        _engine.TrackEndedForPlayback += (ended, generation, transition, pauseHere) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                ClearResumePosition();
                _playWhenReady = IsPlaying = false;
                _timer?.Stop();
                PlayStateChanged?.Invoke(false);

                if (pauseHere || IsFadingOut)
                {
                    InvalidatePreload();
                    var end = TimeSpan.FromMilliseconds(Math.Max(0, ended.DurationMs));
                    PositionUpdated?.Invoke(end, end);
                    if (pauseHere) SleepTrackFinished?.Invoke();
                    return;
                }
                var next = GetNextTrack(manual: false);
                if (next != null)
                    RequestPlayTrack?.Invoke(next);
            });
        };

        _engine.PlaybackFailedForPlayback += (track, url, err, generation) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration) return;
                IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
                if (IsPlaying) _timer?.Start(); else _timer?.Stop();
                PlayStateChanged?.Invoke(IsPlaying);
                if (!string.IsNullOrEmpty(url) &&
                    (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    StreamPlaybackFailed?.Invoke(track, url);
                }
                else
                {
                    PlaybackError?.Invoke(err);
                }
            });
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) =>
        {
            if (!IsPlaying || CurrentTrack == null)
            {
                _timer.Stop();
                return;
            }

            var pos = Position;
            var dur = Duration;

            if (_pendingSeekTarget is { } target)
            {
                if (Math.Abs((pos - target).TotalSeconds) < 1.2 || DateTime.UtcNow > _seekHoldUntil)
                    _pendingSeekTarget = null;
                else
                    pos = target;
            }

            // Keep the native timeline alive at the background timer cadence.
            PositionUpdated?.Invoke(pos, dur);

            // 弱网半开连接看门狗：在线播放期间若进度连续 8 秒完全停滞且未到曲尾，自动触发断点续连
            if (!_engine.CurrentIsLocalFile && _engine.HasLoadedTrack(CurrentTrack) && _pendingGeneration == 0 && !IsFadingOut && _pendingSeekTarget == null && dur.TotalSeconds > 10.0 && pos.TotalSeconds < dur.TotalSeconds - 3.0)
            {
                long nowTick = Environment.TickCount64;
                if (Math.Abs(pos.TotalSeconds - _lastObservedPosSec) > 0.02)
                {
                    _lastObservedPosSec = pos.TotalSeconds;
                    _lastPosAdvanceTickMs = nowTick;
                    _reconnectSignaledForCurrentStall = false;
                }
                else if (!_reconnectSignaledForCurrentStall && _lastPosAdvanceTickMs > 0 && nowTick - _lastPosAdvanceTickMs >= 8000)
                {
                    _reconnectSignaledForCurrentStall = true;
                    _lastPosAdvanceTickMs = nowTick;
                    DiagnosticLogger.Warn("AudioPlayer", $"Playback stalled for 8s at {pos.TotalSeconds:F1}s, requesting reconnect: {CurrentTrack.Name}");
                    RememberResumePosition(CurrentTrack, pos);
                    StreamReconnectRequested?.Invoke(CurrentTrack, pos);
                }
            }
            else
            {
                _lastObservedPosSec = pos.TotalSeconds;
                _lastPosAdvanceTickMs = Environment.TickCount64;
            }

            // 剩余 <= 14s 按需延迟拿链 + 预热下一首解码句柄（防防盗链过期，内存增量 < 1MB）
            if (dur.TotalSeconds > 18 && CurrentTrack != null && _prefetchTriggeredFor != TrackKey.From(CurrentTrack))
            {
                double remaining = (dur - pos).TotalSeconds;
                if (remaining <= 14.0 && remaining > 0.5)
                {
                    _prefetchTriggeredFor = TrackKey.From(CurrentTrack);
                    var next = PeekNextTrack(1);
                    if (next != null && !_engine.HasPreloaded(next))
                        RequestNextPrefetch?.Invoke(next);
                }
            }
        };
    }

    public int RemainingCount => _currentIndex < 0 ? 0 : Math.Max(0, _queue.Count - 1 - _currentIndex);

    private static bool SameQueueTrack(TrackItem a, TrackItem b) =>
        ReferenceEquals(a, b) || (a.Source == MusicSource.Local && b.Source == MusicSource.Local
            ? string.Equals(a.ExternalId ?? "", b.ExternalId ?? "", StringComparison.OrdinalIgnoreCase)
            : TrackKey.From(a) == TrackKey.From(b));

    public bool SelectTrackInCurrentQueue(TrackItem track)
    {
        int index = _queue.FindIndex(item => SameQueueTrack(item, track));
        if (index < 0) return false;
        _currentIndex = index;
        for (int i = 0; i < _queue.Count; i++) _queue[i].IsPlaying = i == index;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePreload(preserveTrack: _queue[index]);
        return true;
    }

    public void ReplaceQueueKeepingCurrentTrack(TrackItem current, IEnumerable<TrackItem> heartTracks)
    {
        if (!ReferenceEquals(CurrentTrack, current)) return;
        var next = heartTracks.Prepend(current)
            .DistinctBy(t => (t.Source, t.Id, t.ExternalId ?? string.Empty)).ToList();
        foreach (var item in next.Skip(1)) item.IsPlaying = false;
        _queue = next;
        _originalQueue = [.. next];
        _currentIndex = 0;
        LikedPlaylistId = 0;
        _mode = PlayMode.Heartbeat;
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
    }

    public void RestoreQueueKeepingCurrentTrack(TrackItem? current, IEnumerable<TrackItem> restoredTracks, PlayMode nextMode, long likedPlaylistId)
    {
        var list = restoredTracks.ToList();
        if (list.Count == 0)
        {
            _mode = nextMode;
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
            return;
        }
        foreach (var item in list) item.IsPlaying = false;
        int idx = current != null ? list.FindIndex(t => SameQueueTrack(t, current)) : -1;
        if (current != null)
        {
            current.IsPlaying = true;
            if (idx >= 0)
            {
                list[idx] = current;
            }
            else
            {
                list.Insert(0, current);
                idx = 0;
            }
        }
        else
        {
            idx = 0;
        }
        _originalQueue = [.. list];
        _queue = [.. list];
        _currentIndex = idx;
        LikedPlaylistId = likedPlaylistId;
        _mode = nextMode;
        if (nextMode == PlayMode.Shuffle && _queue.Count > 1)
            ApplyShuffleOrderLocked();
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
    }

    public void SetQueueAndSelect(IEnumerable<TrackItem> tracks, TrackItem selected, long likedPlaylistId = 0, bool preserveOrder = false)
    {
        var replacement = tracks.ToList();
        LikedPlaylistId = selected.Source switch
        {
            MusicSource.QQ when likedPlaylistId == -1 => -1,
            MusicSource.Netease when likedPlaylistId > 0 => likedPlaylistId,
            _ => 0
        };
        foreach (var t in _queue) t.IsPlaying = false;
        _originalQueue = [.. replacement];
        _queue = replacement;
        _currentIndex = _queue.FindIndex(t => SameQueueTrack(t, selected));
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
        if (!preserveOrder && Mode == PlayMode.Shuffle && _queue.Count > 1)
            ApplyShuffleOrderLocked();
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePreload();
        // Reselecting the same tracks still replaces the queue and its origin.
        PlaybackOrderChanged?.Invoke();
    }

    /// <summary>
    /// Fisher-Yates 真洗牌：将当前正在播放的曲目固定在队首（索引 0），其余曲目彻底随机打乱，
    /// 让「待播清单」UI、无缝预加载、下一首与上一首 100% 严格按同一套随机顺序推进。
    /// </summary>
    public void ApplyShuffleOrder()
    {
        if (_queue.Count <= 1) return;
        if (_originalQueue.Count == 0)
            _originalQueue = [.. _queue];
        ApplyShuffleOrderLocked();
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
    }

    private void ApplyShuffleOrderLocked()
    {
        if (_queue.Count <= 1) return;
        TrackItem? current = (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
        var rest = new List<TrackItem>(_queue.Count);
        foreach (var t in _queue)
        {
            if (!ReferenceEquals(t, current))
                rest.Add(t);
        }
        for (int i = rest.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }
        _queue.Clear();
        if (current != null)
        {
            _queue.Add(current);
            _currentIndex = 0;
        }
        _queue.AddRange(rest);
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
    }

    private void RestoreOriginalOrder()
    {
        if (_originalQueue.Count == 0) return;
        var current = CurrentTrack;
        _queue = [.. _originalQueue];
        if (current != null)
        {
            int idx = _queue.FindIndex(t => SameQueueTrack(t, current));
            if (idx >= 0) _currentIndex = idx;
        }
    }

    public void AppendToQueue(IEnumerable<TrackItem> tracks)
    {
        var existingIds = _queue.Select(t => (t.Source, t.Id)).ToHashSet();
        bool changed = false;
        foreach (var t in tracks)
        {
            if (existingIds.Add((t.Source, t.Id)))
            {
                _queue.Add(t);
                _originalQueue.Add(t);
                changed = true;
            }
        }
        if (changed)
        {
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
        }
    }

    /// <summary>将队列中的一行拖动到目标索引，保持当前播放位置并刷新下一首预载。</summary>
    public bool MoveQueuedTrack(int from, int to)
    {
        if (from == to || (uint)from >= (uint)_queue.Count || (uint)to >= (uint)_queue.Count) return false;
        var track = _queue[from];
        _queue.RemoveAt(from);
        _queue.Insert(to, track);
        if (_currentIndex == from) _currentIndex = to;
        else if (from < _currentIndex && _currentIndex <= to) _currentIndex--;
        else if (to <= _currentIndex && _currentIndex < from) _currentIndex++;

        if (Mode != PlayMode.Shuffle) _originalQueue = [.. _queue];
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        return true;
    }

    /// <summary>清空整个待播队列并停止播放。</summary>
    public void ClearQueue()
    {
        foreach (var track in _queue) track.IsPlaying = false;
        _queue = [];
        _originalQueue = [];
        _currentIndex = -1;
        LikedPlaylistId = 0;
        StopImmediatelyForSwitch();
        PlaybackOrderChanged?.Invoke();
    }

    /// <summary>将指定曲目插入到当前播放曲目的紧后一位（下一首播放），并清除旧的无缝预加载流。</summary>
    public bool InsertNext(TrackItem track)
    {
        if (track == null) return false;
        if (_queue.Count == 0 || _currentIndex < 0 || _currentIndex >= _queue.Count)
        {
            LikedPlaylistId = 0;
            _queue.Add(track);
            _currentIndex = 0;
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
            return false; // 之前队列为空，调用方可直接起播
        }

        if (SameQueueTrack(_queue[_currentIndex], track))
            return true;

        int existingIdx = _queue.FindIndex(t => SameQueueTrack(t, track));
        if (existingIdx >= 0)
        {
            _queue.RemoveAt(existingIdx);
            if (existingIdx < _currentIndex)
                _currentIndex--;
        }

        int insertAt = Math.Min(_currentIndex + 1, _queue.Count);
        _queue.Insert(insertAt, track);
        if (existingIdx < 0) _originalQueue.Add(track);
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        return true;
    }

    /// <summary>将一首或多首曲目依次插入到当前播放曲目之后（下一首播放）。队列为空时直接建队并提示调用方起播。</summary>
    public EnqueueNextResult EnqueueNext(IEnumerable<TrackItem> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var incoming = new List<TrackItem>();
        var seen = new HashSet<TrackKey>();
        foreach (var t in tracks)
        {
            if (t != null && seen.Add(TrackKey.From(t)))
                incoming.Add(t);
        }
        if (incoming.Count == 0) return new(0, false, null);

        if (_queue.Count == 0 || _currentIndex < 0 || _currentIndex >= _queue.Count)
        {
            LikedPlaylistId = 0;
            _queue = [.. incoming];
            _originalQueue = [.. incoming];
            _currentIndex = 0;
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
            return new(incoming.Count, true, incoming[0]);
        }

        var current = _queue[_currentIndex];
        var toInsert = incoming.Where(t => !SameQueueTrack(current, t)).ToList();
        if (toInsert.Count == 0) return new(0, false, null);

        foreach (var t in toInsert)
        {
            int existingIdx = _queue.FindIndex(q => SameQueueTrack(q, t));
            if (existingIdx >= 0)
            {
                _queue.RemoveAt(existingIdx);
                if (existingIdx < _currentIndex) _currentIndex--;
            }
            else
            {
                _originalQueue.Add(t);
            }
        }

        int insertAt = Math.Min(_currentIndex + 1, _queue.Count);
        _queue.InsertRange(insertAt, toInsert);
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        return new(toInsert.Count, false, toInsert[0]);
    }

    /// <summary>从待播队列中移除指定曲目（同时从原始顺序备份中移除，切回顺序播放也不会复活）。</summary>
    public (bool Removed, bool WasCurrent, TrackItem? NextToPlay) RemoveFromQueue(TrackItem track)
    {
        if (track == null || _queue.Count == 0)
            return (false, false, null);

        int idx = _queue.FindIndex(t => SameQueueTrack(t, track));
        if (idx < 0)
            return (false, false, null);

        _queue[idx].IsPlaying = false;
        _queue.RemoveAt(idx);
        _originalQueue.RemoveAll(t => SameQueueTrack(t, track));

        bool wasCurrent = idx == _currentIndex;
        TrackItem? nextToPlay = null;
        if (idx < _currentIndex)
        {
            _currentIndex--;
        }
        else if (wasCurrent)
        {
            if (_queue.Count == 0)
            {
                _currentIndex = -1;
                LikedPlaylistId = 0;
            }
            else
            {
                _currentIndex = idx % _queue.Count;
                nextToPlay = _queue[_currentIndex];
            }
        }

        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        return (true, wasCurrent, nextToPlay);
    }

    public void SetBackgroundMode(bool isMinimized, bool keepLyricTicks = false)
    {
        _isMinimized = isMinimized;
        UpdateTimerCadence(keepLyricTicks);
        if ((!isMinimized || keepLyricTicks) && IsPlaying)
            PositionUpdated?.Invoke(Position, Duration);
    }

    public void SetForegroundLyricsActive(bool active)
    {
        if (_highFreqLyrics == active) return;
        _highFreqLyrics = active;
        if (!_isMinimized) UpdateTimerCadence(false);
    }

    private void UpdateTimerCadence(bool keepLyricTicks)
    {
        // 后台无桌面歌词降为 1s；前台未开歌词页/桌面歌词时 200ms 匹配进度栏刷新率；开歌词时保持 50ms 精准同步
        _timer.Interval = _isMinimized
            ? (keepLyricTicks ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(1))
            : (_highFreqLyrics ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMilliseconds(200));
    }

    public void StopImmediatelyForSwitch()
    {
        CancelFadeOut();
        ClearResumePosition();
        ++_playbackGeneration;
        _pendingGeneration = 0;
        _playWhenReady = false;
        _logicalRequestTrack = null;
        _playCts?.Cancel();
        InvalidatePreload();
        _engine.SilenceAndDetachCurrent();
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        PositionUpdated?.Invoke(TimeSpan.Zero, TimeSpan.Zero);
    }

    public bool HasPreloadedTrack(long trackId) => _engine.HasPreloaded(trackId);
    public bool HasPreloadedTrack(TrackItem track) => _engine.HasPreloaded(track);

    public void PreloadNextUrl(long trackId, string url, bool isLocalFile = false)
    {
        var track = _queue.FirstOrDefault(t => t.Id == trackId);
        if (track != null) PreloadNextUrl(track, url, isLocalFile);
    }

    public void PreloadNextUrl(TrackItem track, string url, bool isLocalFile = false, Func<bool>? isValid = null,
        double? replayGainDb = null, double? replayPeak = null)
    {
        if (string.IsNullOrEmpty(url) || isValid?.Invoke() == false)
            return;

        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = new CancellationTokenSource();
        var ct = _preloadCts.Token;
        _preloadIsValid = isValid;
        _ = PreloadAsync();

        async Task PreloadAsync()
        {
            // 同步进入引擎，先捕获预加载代次，再把原生开流移到后台。
            try { await _engine.PreloadNextAsync(track, url, isLocalFile, ct, isValid, replayGainDb, replayPeak); }
            catch (OperationCanceledException) { }
        }
    }

    public void PlayUrl(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, TimeSpan? startPosition = null) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, isValid, startPosition: startPosition);

    // 兼容上游将恢复位置作为第五个参数传入的调用。
    public void PlayUrl(TrackItem track, string url, bool isLocalFile, int fadeInMs, TimeSpan? position) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, startPosition: position);

    public async Task<bool> PlayUrlAsync(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, CancellationToken cancellationToken = default, TimeSpan? startPosition = null,
        double? replayGainDb = null, double? replayPeak = null)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        // 取链或缓冲期间的手动定位优先于调用方较早捕获的恢复位置。
        startPosition = GetResumePosition(track) ?? startPosition;
        if (startPosition is { } resumePosition) RememberResumePosition(track, resumePosition);
        _pendingSeekTarget = startPosition;
        _seekHoldUntil = startPosition.HasValue ? DateTime.UtcNow.AddMilliseconds(12500) : DateTime.MinValue;
        _prefetchTriggeredFor = null;
        _lastObservedPosSec = startPosition?.TotalSeconds ?? 0;
        _lastPosAdvanceTickMs = Environment.TickCount64;
        _reconnectSignaledForCurrentStall = false;

        foreach (var t in _queue) t.IsPlaying = false;
        var idx = _queue.FindIndex(t => SameQueueTrack(t, track));
        if (idx >= 0)
        {
            _currentIndex = idx;
            _queue[idx].IsPlaying = true;
        }
        else
        {
            _queue.Add(track);
            _currentIndex = _queue.Count - 1;
            track.IsPlaying = true;
        }

        var (generation, ct) = BeginPlayRequest(track, true, cancellationToken);
        _engine.Volume = fadeInMs > 0 ? 0.0 : _targetVolume;
        IsPlaying = false;
        _timer.Stop();
        if (startPosition is { TotalSeconds: > 0.5 } startTarget)
        {
            _pendingSeekTarget = startTarget;
            _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(2500);
        }
        else
        {
            _pendingSeekTarget = null;
        }
        PositionUpdated?.Invoke(startPosition ?? TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        TrackChanged?.Invoke(track);
        PlayStateChanged?.Invoke(false);
        return await AttachAsync(track, url, isLocalFile, startPosition, fadeInMs, isValid, generation, ct, replayGainDb, replayPeak);
    }

    private (long Generation, CancellationToken Token) BeginPlayRequest(TrackItem track, bool startPlaying, CancellationToken cancellationToken)
    {
        // PrepareAsync 的修订重试使用同一外部 token；保留该逻辑请求中最新的暂停/恢复意图。
        var identity = TrackKey.From(track);
        bool retry = cancellationToken.CanBeCanceled && cancellationToken == _logicalRequestToken && _logicalRequestTrack == identity;
        if (!retry) _playWhenReady = startPlaying;
        _logicalRequestToken = cancellationToken;
        _logicalRequestTrack = identity;
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pendingGeneration = ++_playbackGeneration;
        return (_pendingGeneration, _playCts.Token);
    }

    private async Task<bool> AttachAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? position, int fadeInMs,
        Func<bool>? isValid, long generation, CancellationToken ct, double? replayGainDb = null, double? replayPeak = null)
    {
        var applied = _resumePoint;
        var trackKey = TrackKey.From(track);
        TimeSpan? LatestPosition()
        {
            var point = _resumePoint;
            if (point == null || point.Key != trackKey) return position;
            applied = point;
            return point.Position;
        }
        bool Valid() => generation == Interlocked.Read(ref _playbackGeneration) && isValid?.Invoke() != false;
        bool ok;
        try
        {
            // 直接在 Dispatcher 上启动，令引擎登记初始意图；等待原生开流后仍回到 UI 消费结果。
            ok = await _engine.PlayAsync(track, url, isLocalFile, LatestPosition(), _playWhenReady, ct, Valid, generation,
                replayGainDb, replayPeak, LatestPosition);
        }
        catch (OperationCanceledException) { ok = false; }
        if (generation != _playbackGeneration) return false;

        _pendingGeneration = 0;
        // 原生接入和 Dispatcher 恢复之间仍可能有最后一次拖动。失败或取消不能消费新断点。
        if (ok && !ct.IsCancellationRequested && _engine.HasLoadedTrack(track))
        {
            if (!ReferenceEquals(applied, _resumePoint) && GetResumePosition(track) is { } latest)
                _engine.Seek(latest);
            ClearResumePosition();
        }
        IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
        if (IsPlaying) _timer.Start(); else _timer.Stop();
        PlayStateChanged?.Invoke(IsPlaying);
        if (ok && fadeInMs > 0 && _playWhenReady) FadeInFromSilence(fadeInMs);
        return ok;
    }

    public void PauseForSwitch() => StopImmediatelyForSwitch();

    public void ResumeAfterFailedSwitch() { }

    public void FadeInFromSilence(int milliseconds = 140)
    {
        _engine.Volume = 0.0;
        _ = FadeInAsync(milliseconds);
    }

    public TrackItem? PeekNextTrack(int offset = 1)
    {
        if (_queue.Count == 0 || _currentIndex < 0)
            return null;

        if (Mode == PlayMode.SingleLoop)
            return CurrentTrack;

        if (Mode == PlayMode.Shuffle)
            return _queue.Count > 1 ? _queue[(_currentIndex + offset) % _queue.Count] : CurrentTrack;

        return _queue[(_currentIndex + offset) % _queue.Count];
    }

    internal event Action? SleepTrackFinished;
    internal void PauseAtEndOf(TrackItem? track) => _engine.PauseAtEndOf(track);

    internal void PauseForSleep()
    {
        if (IsFadingOut || CurrentTrack == null) return;
        if (_pendingGeneration != 0)
        {
            if (_playWhenReady) TogglePlayPause();
            return;
        }
        if (IsPlaying) PauseWithFade(PauseFadeMs > 0 ? PauseFadeMs : 650);
    }

    private void PauseWithFade(int milliseconds)
    {
        _playWhenReady = false;
        _engine.SetPlaybackIntent(false);
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        if (milliseconds <= 0) _engine.Pause();
        else _ = FadeOutAndPauseAsync(milliseconds);
    }

    public void TogglePlayPause()
    {
        if (CurrentTrack == null)
            return;

        if (_pendingGeneration != 0)
        {
            CancelFadeOut();
            _playWhenReady = !_playWhenReady;
            if (_playWhenReady)
            {
                _engine.Volume = _targetVolume;
                _engine.Resume();
            }
            else _engine.Pause();
            IsPlaying = _playWhenReady && _engine.HasLoadedTrack(CurrentTrack);
            if (IsPlaying) _timer.Start(); else _timer.Stop();
            PlayStateChanged?.Invoke(IsPlaying);
            return;
        }

        if (IsFadingOut)
        {
            CancelFadeOut();
            _playWhenReady = true;
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }
            IsPlaying = true;
            _engine.Resume();
            _timer.Start();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
            return;
        }

        if (IsPlaying)
        {
            PauseWithFade(PauseFadeMs);
        }
        else
        {
            // 启动恢复上次歌曲后尚未实际打开音频流时，点播放按钮直接触发联网起播
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                CancelFadeOut();
                _playWhenReady = true;
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }

            CancelFadeOut();
            _engine.Volume = 0.0;
            _engine.Resume();
            _playWhenReady = true;
            IsPlaying = true;
            _timer.Start();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
        }
    }

    private async Task FadeOutAndPauseAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;
        IsFadingOut = true;

        double startVol = _engine.Volume;
        const int stepMs = 15;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = Math.Pow(0.5 * (1.0 + Math.Cos(Math.PI * t)), 1.5);
                _engine.Volume = Math.Max(0.0, startVol * factor);
            }

            _engine.Volume = 0.0;
            if (!ct.IsCancellationRequested && !IsPlaying)
                _engine.Pause();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!ct.IsCancellationRequested) IsFadingOut = false;
        }
    }

    private async Task FadeInAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;

        double startVol = _engine.Volume;
        const int stepMs = 20;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = 0.5 * (1.0 - Math.Cos(Math.PI * t));
                _engine.Volume = Math.Clamp(startVol + (_targetVolume - startVol) * factor, 0.0, _targetVolume);
            }
            _engine.Volume = _targetVolume;
        }
        catch (OperationCanceledException) { }
    }

    private void CancelFadeOut()
    {
        _fadeCts?.Cancel();
        _fadeCts?.Dispose();
        _fadeCts = null;
        IsFadingOut = false;
    }

    public void Seek(TimeSpan position)
    {
        if (CurrentTrack == null)
            return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && position > Duration) position = Duration;

        if (_pendingGeneration != 0 || !_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            RememberResumePosition(CurrentTrack, position);
        _pendingSeekTarget = position;
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(900);
        if (_pendingGeneration == 0 && _engine.HasLoadedTrack(CurrentTrack))
            _engine.Seek(position);
        PositionUpdated?.Invoke(position, Duration);
    }

    public TrackItem? GetNextTrack(bool manual = false)
    {
        if (_queue.Count == 0)
            return null;

        if (!manual && Mode == PlayMode.SingleLoop && CurrentTrack != null)
            return CurrentTrack;

        _currentIndex = (_currentIndex + 1) % _queue.Count;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        return _queue[_currentIndex];
    }

    public TrackItem? GetPreviousTrack()
    {
        if (_queue.Count == 0)
            return null;

        _currentIndex = (_currentIndex - 1 + _queue.Count) % _queue.Count;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        return _queue[_currentIndex];
    }

    public PlayMode NextPlayMode(bool allowHeartbeat)
    {
        return Mode switch
        {
            PlayMode.Sequential => PlayMode.SingleLoop,
            PlayMode.SingleLoop => PlayMode.Shuffle,
            PlayMode.Shuffle when allowHeartbeat => PlayMode.Heartbeat,
            _ => PlayMode.Sequential
        };
    }

    /// <summary>取消旧预加载；手动切歌可保留目标曲目的热切句柄。</summary>
    public void InvalidatePreload(TrackItem? preserveTrack = null)
    {
        _preloadCts?.Cancel();
        _engine.ClearPreload(preserveTrack);
        _prefetchTriggeredFor = null;
    }

    public void InvalidateStalePreload()
    {
        bool invalidPending = _preloadIsValid?.Invoke() == false;
        if (invalidPending) _preloadCts?.Cancel();
        if (_engine.ClearInvalidPreload() || invalidPending) _prefetchTriggeredFor = null;
    }

    public void SwitchQualityKeepingPosition(TrackItem track, string url, TimeSpan position, bool wasPlaying, bool isLocalFile = false, Func<bool>? isValid = null) =>
        _ = SwitchQualityKeepingPositionAsync(track, url, position, wasPlaying, isLocalFile, isValid);

    public async Task<bool> SwitchQualityKeepingPositionAsync(TrackItem track, string url, TimeSpan position, bool wasPlaying,
        bool isLocalFile = false, Func<bool>? isValid = null, CancellationToken cancellationToken = default,
        double? replayGainDb = null, double? replayPeak = null)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        RememberResumePosition(track, position);
        var (generation, ct) = BeginPlayRequest(track, wasPlaying, cancellationToken);
        _engine.ClearInvalidPreload();
        _prefetchTriggeredFor = null;
        _engine.Volume = _targetVolume;
        return await AttachAsync(track, url, isLocalFile, position, 0, isValid, generation, ct, replayGainDb, replayPeak);
    }

    public bool TryGetSpectrum(float[] fft128) => IsPlaying && _engine.TryGetSpectrum(fft128);

    public void SetPreferredOutputDevice(string? deviceName) => _engine.SetPreferredOutputDevice(deviceName);
    public string GetEffectiveOutputDeviceName() => _engine.GetEffectiveDeviceName();
    public List<AudioOutputDevice> GetOutputDevices() => _engine.GetOutputDevices();
    public bool SwitchOutputDevice(int deviceIndex, string? deviceName) => _engine.SwitchOutputDevice(deviceIndex, deviceName);
    public void SetExclusiveModePreference(bool enabled) => _engine.SetExclusiveModePreference(enabled);
    public bool SetExclusiveMode(bool enabled, out string? error) => _engine.SetExclusiveMode(enabled, out error);
    public void ConfigureEqualizer(bool enabled, IReadOnlyList<double>? bandsDb) => _engine.ConfigureEqualizer(enabled, bandsDb);
    public void ConfigureSpatialAndLoudness(SpatialAudioMode mode, double orbitSpeed, double depth, bool loudnessNorm, double clarity = 0.65) =>
        _engine.ConfigureSpatialAndLoudness(mode, orbitSpeed, depth, loudnessNorm, clarity);
    public AudioEngineStatus GetAudioEngineStatus() => _engine.GetStatus();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearResumePosition();
        _playWhenReady = false;
        ++_playbackGeneration;
        _pendingGeneration = 0;
        IsPlaying = false;
        CancelFadeOut();
        _playCts?.Cancel();
        _playCts?.Dispose();
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _timer.Stop();
        _engine.Dispose();
    }
}
