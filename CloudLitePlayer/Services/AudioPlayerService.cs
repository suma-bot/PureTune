using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public readonly record struct EnqueueNextResult(int Added, bool ShouldStartPlayback, TrackItem? FirstTrack);

/// <summary>
/// 基于 BASS + BASSmix + BASSFLAC（BassGaplessEngine）的极低内存真·无缝连播播放服务：
/// - 共享模式匹配设备采样率，WASAPI 独占模式按曲目协商采样率，同格式时无缝拼接。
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
    private readonly Dictionary<TrackKey, int> _queueIndex = [];
    private readonly Dictionary<TrackItem, int> _referenceIndex = new(ReferenceEqualityComparer.Instance);
    private TrackItem? _markedTrack;
    public bool HasMixedSources { get; private set; }
    public long QueueRevision { get; private set; }
    private List<TrackItem> _originalQueue = [];
    private int _currentIndex = -1;
    private int _upNextCount;

    private int FindTrackIndex(TrackItem track) => _referenceIndex.TryGetValue(track, out var exact) ? exact
        : _queueIndex.TryGetValue(TrackKey.From(track), out var first) ? first : -1;

    private void MarkTrack(TrackItem? track)
    {
        if (_markedTrack != null && !ReferenceEquals(_markedTrack, track)) _markedTrack.IsPlaying = false;
        _markedTrack = track;
        if (track != null) track.IsPlaying = true;
    }

    private int AddQueueTrack(TrackItem track)
    {
        int index = _queue.Count;
        _queue.Add(track);
        _queueIndex.TryAdd(TrackKey.From(track), index);
        _referenceIndex.TryAdd(track, index);
        if (index > 0 && track.Source != _queue[0].Source) HasMixedSources = true;
        return index;
    }

    private void RebuildQueueIndices()
    {
        _queueIndex.Clear();
        _referenceIndex.Clear();
        HasMixedSources = false;
        var firstSource = _queue.Count > 0 ? _queue[0].Source : MusicSource.Netease;
        for (int i = 0; i < _queue.Count; i++)
        {
            var t = _queue[i];
            _queueIndex.TryAdd(TrackKey.From(t), i);
            _referenceIndex.TryAdd(t, i);
            if (i > 0 && t.Source != firstSource) HasMixedSources = true;
        }
    }
    private CancellationTokenSource? _fadeCts;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _preloadCts;
    private Func<bool>? _preloadIsValid;
    private double _targetVolume = 0.75;
    private TimeSpan? _pendingSeekTarget;
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private bool _uiUpdatesSuspended;
    private bool _disposed;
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
    private (TrackKey Key, TimeSpan Position)? _resumePoint;
    private long _resumeRevision;

    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public IReadOnlyList<TrackItem> Queue => _queue;
    // 0 = ordinary queue, -1 = QQ liked, positive = NetEase liked playlist ID.
    public long LikedPlaylistId { get; private set; }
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
            InvalidatePlaybackOrder();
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
            var (loaded, position) = ListenSnapshot();
            return loaded != null && IsCurrentTrack(loaded) ? position : TimeSpan.Zero;
        }
    }

    internal (TrackItem? Track, TimeSpan Position) ListenSnapshot() => _engine.ListenSnapshot();

    private bool IsCurrentTrack(TrackItem track) => CurrentTrack is { } current &&
        (ReferenceEquals(current, track) || TrackKey.From(current) == TrackKey.From(track));

    /// <summary>仅返回当前曲目尚未恢复的断点；QQ 的 mid 和云盘所属账号也参与匹配。</summary>
    public TimeSpan? GetResumePosition(TrackItem track) =>
        _resumePoint is { } point && point.Key == TrackKey.From(track) && IsCurrentTrack(track)
            ? point.Position : null;

    private void RememberResumePosition(TrackItem track, TimeSpan position)
    {
        _resumePoint = (TrackKey.From(track), position < TimeSpan.Zero ? TimeSpan.Zero : position);
        ++_resumeRevision;
    }

    private void ClearResumePosition()
    {
        _resumePoint = null;
        ++_resumeRevision;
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
            var track = CurrentTrack;
            if (track == null) return TimeSpan.Zero;
            var d = _engine.HasLoadedTrack(track) ? _engine.Duration : TimeSpan.Zero;
            return d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(track.DurationMs);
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
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) ||
                    !_engine.HasLoadedTrack(nextTrack)) return;
                ClearResumePosition();
                _prefetchTriggeredFor = null;
                int prevIndex = _currentIndex;
                var idx = FindTrackIndex(nextTrack);
                _currentIndex = idx >= 0 ? idx : AddQueueTrack(nextTrack);
                if (_upNextCount > 0 && _currentIndex == prevIndex + 1) _upNextCount--;
                else if (_currentIndex != prevIndex) _upNextCount = 0;
                MarkTrack(_queue[_currentIndex]);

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
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) || !IsCurrentTrack(track))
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
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) || !IsCurrentTrack(ended)) return;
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
                if (generation != _playbackGeneration || _playCts?.IsCancellationRequested == true || !IsCurrentTrack(track)) return;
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

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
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

            if (!_uiUpdatesSuspended)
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

    public void SetQueueAndSelect(IEnumerable<TrackItem> tracks, TrackItem selected, long likedPlaylistId = 0)
    {
        var incoming = tracks.ToList();
        var previous = CurrentTrack;
        int previousIndex = _currentIndex;
        bool changed = !_queue.SequenceEqual(incoming) || _upNextCount > 0;
        LikedPlaylistId = likedPlaylistId;
        MarkTrack(null);
        foreach (var t in _queue) t.IsPlaying = false;
        _originalQueue = [.. incoming];
        _queue = incoming;
        foreach (var t in _queue) t.IsPlaying = false;
        RebuildQueueIndices();
        _upNextCount = 0;
        _currentIndex = FindTrackIndex(selected);
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
        if (Mode == PlayMode.Shuffle && _queue.Count > 1)
            ApplyShuffleOrderLocked();
        if (previous != null && !IsCurrentTrack(previous)) CancelPlayRequest();
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePlaybackOrder(changed || previousIndex != _currentIndex);
    }

    private void InvalidatePlaybackOrder(bool changed = true)
    {
        QueueRevision++;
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
        InvalidatePlaybackOrder();
    }

    private void ApplyShuffleOrderLocked()
    {
        if (_queue.Count <= 1) return;
        TrackItem? current = (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
        var pinned = new List<TrackItem>();
        var pinnedKeys = new HashSet<TrackKey>();
        if (current != null)
        {
            pinned.Add(current);
            pinnedKeys.Add(TrackKey.From(current));
        }
        if (_upNextCount > 0 && _currentIndex >= 0)
        {
            int upEnd = Math.Min(_queue.Count - 1, _currentIndex + _upNextCount);
            for (int i = _currentIndex + 1; i <= upEnd; i++)
            {
                var up = _queue[i];
                if (pinnedKeys.Add(TrackKey.From(up))) pinned.Add(up);
            }
        }
        var rest = new List<TrackItem>(_queue.Count);
        foreach (var t in _queue)
        {
            if (!pinnedKeys.Contains(TrackKey.From(t)))
                rest.Add(t);
        }
        for (int i = rest.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }
        _queue.Clear();
        _queue.AddRange(pinned);
        _queue.AddRange(rest);
        _currentIndex = _queue.Count > 0 ? 0 : -1;
        _upNextCount = current != null ? Math.Max(0, pinned.Count - 1) : 0;
        RebuildQueueIndices();
    }

    private void RestoreOriginalOrder()
    {
        if (_originalQueue.Count == 0) return;
        var current = CurrentTrack;
        _queue = [.. _originalQueue];
        _upNextCount = 0;
        RebuildQueueIndices();
        if (current != null)
        {
            int idx = FindTrackIndex(current);
            if (idx >= 0) _currentIndex = idx;
        }
    }

    public void AppendToQueue(IEnumerable<TrackItem> tracks)
    {
        bool added = false;
        foreach (var t in tracks)
        {
            if (_queueIndex.ContainsKey(TrackKey.From(t))) continue;
            t.IsPlaying = false;
            AddQueueTrack(t);
            if (_originalQueue.Count > 0) _originalQueue.Add(t);
            added = true;
        }
        if (added) InvalidatePlaybackOrder();
    }

    /// <summary>
    /// Inserts one or more tracks immediately after the current track ("下一首播放").
    /// Deduplicates by TrackKey in input order, moves existing queued copies instead of duplicating,
    /// preserves paused state, and plays ahead of Shuffle/SingleLoop in O(Q + B).
    /// </summary>
    public EnqueueNextResult EnqueueNext(IReadOnlyList<TrackItem> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (tracks.Count == 0) return new(0, false, null);

        var current = CurrentTrack;
        TrackKey? currentKey = current != null ? TrackKey.From(current) : null;

        // Deduplicate requested tracks in display order, skipping the currently playing track.
        var batch = new List<TrackItem>(tracks.Count);
        var batchKeys = new HashSet<TrackKey>();
        foreach (var t in tracks)
        {
            if (t == null) continue;
            var key = TrackKey.From(t);
            if (currentKey.HasValue && key == currentKey.Value) continue;
            if (batchKeys.Add(key)) batch.Add(t);
        }

        if (batch.Count == 0) return new(0, false, null);

        // Empty queue / nothing selected: start playing the first requested track.
        if (_queue.Count == 0 || _currentIndex < 0)
        {
            LikedPlaylistId = 0;
            _queue = new List<TrackItem>(batch.Count);
            foreach (var t in batch) { t.IsPlaying = false; _queue.Add(t); }
            _originalQueue = [.. _queue];
            _currentIndex = 0;
            _upNextCount = Math.Max(0, batch.Count - 1);
            RebuildQueueIndices();
            DiscardResumePositionForOtherTrack(CurrentTrack);
            InvalidatePlaybackOrder();
            return new(batch.Count, true, batch[0]);
        }

        // Remove any existing occurrences of requested tracks from the queue in one pass,
        // adjusting _currentIndex and _upNextCount accurately.
        var rebuilt = new List<TrackItem>(_queue.Count + batch.Count);
        int newCurrentIndex = _currentIndex;
        int upNextEnd = Math.Min(_queue.Count - 1, _currentIndex + _upNextCount);
        int removedBeforeCurrent = 0;
        int removedInUpNext = 0;

        for (int i = 0; i < _queue.Count; i++)
        {
            var item = _queue[i];
            if (i != _currentIndex && batchKeys.Contains(TrackKey.From(item)))
            {
                if (i < _currentIndex) removedBeforeCurrent++;
                else if (i <= upNextEnd) removedInUpNext++;
                continue;
            }
            rebuilt.Add(item);
        }

        newCurrentIndex -= removedBeforeCurrent;
        int insertAt = newCurrentIndex + 1;
        foreach (var t in batch) t.IsPlaying = false;
        rebuilt.InsertRange(insertAt, batch);

        _queue = rebuilt;
        _currentIndex = newCurrentIndex;
        _upNextCount = Math.Max(0, _upNextCount - removedInUpNext) + batch.Count;
        if (_originalQueue.Count > 0)
        {
            var origKeys = new HashSet<TrackKey>(_originalQueue.Select(TrackKey.From));
            foreach (var t in batch)
            {
                if (origKeys.Add(TrackKey.From(t))) _originalQueue.Add(t);
            }
        }
        RebuildQueueIndices();
        InvalidatePlaybackOrder();
        return new(batch.Count, false, batch[0]);
    }

    /// <summary>单曲「下一首播放」；返回 false 表示原本没有当前曲目，由调用方起播。</summary>
    public bool InsertNext(TrackItem track) => track != null && !EnqueueNext([track]).ShouldStartPlayback;

    /// <summary>从待播队列中移除指定曲目（同时从原始顺序备份中移除，切回顺序播放也不会复活）。</summary>
    public (bool Removed, bool WasCurrent, TrackItem? NextToPlay) RemoveFromQueue(TrackItem track)
    {
        if (track == null || _queue.Count == 0)
            return (false, false, null);

        int idx = FindTrackIndex(track);
        if (idx < 0)
            return (false, false, null);

        var removedKey = TrackKey.From(_queue[idx]);
        bool wasInUpNext = _upNextCount > 0 && idx > _currentIndex && idx <= _currentIndex + _upNextCount;
        _queue[idx].IsPlaying = false;
        if (ReferenceEquals(_markedTrack, _queue[idx])) _markedTrack = null;
        _queue.RemoveAt(idx);
        _originalQueue.RemoveAll(t => TrackKey.From(t) == removedKey);

        bool wasCurrent = idx == _currentIndex;
        TrackItem? nextToPlay = null;
        if (idx < _currentIndex)
        {
            _currentIndex--;
        }
        else if (wasCurrent)
        {
            _upNextCount = 0;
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
        else if (wasInUpNext)
        {
            _upNextCount = Math.Max(0, _upNextCount - 1);
        }

        RebuildQueueIndices();
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePlaybackOrder();
        return (true, wasCurrent, nextToPlay);
    }

    public void SetBackgroundMode(bool isMinimized, bool keepLyricTicks = false)
    {
        _uiUpdatesSuspended = isMinimized && !keepLyricTicks;
        // 最小化且无需桌面歌词时降为 1 秒低频 tick；开启桌面歌词时保持 150ms 轻量节拍兼顾省电与歌词精准同步
        _timer.Interval = isMinimized
            ? (keepLyricTicks ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(1))
            : TimeSpan.FromMilliseconds(50);
        if ((!isMinimized || keepLyricTicks) && IsPlaying)
            PositionUpdated?.Invoke(Position, Duration);
    }

    public void SelectTrack(TrackItem track)
    {
        CancelPlayRequest();
        _preloadCts?.Cancel();
        MarkTrack(null);
        SelectQueueItem(track);
        DiscardResumePositionForOtherTrack(CurrentTrack);
    }

    private void SelectQueueItem(TrackItem track)
    {
        var index = FindTrackIndex(track);
        int prevIndex = _currentIndex;
        _currentIndex = index >= 0 ? index : AddQueueTrack(track);
        if (_currentIndex != prevIndex)
        {
            _upNextCount = 0;
        }
    }

    private void CancelPlayRequest()
    {
        ++_playbackGeneration;
        _pendingGeneration = 0;
        _logicalRequestTrack = null;
        _playCts?.Cancel();
    }

    public void StopImmediatelyForSwitch()
    {
        CancelFadeOut();
        ClearResumePosition();
        CancelPlayRequest();
        _playWhenReady = false;
        InvalidatePreload();
        _engine.SilenceAndDetachCurrent();
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        PositionUpdated?.Invoke(TimeSpan.Zero, TimeSpan.Zero);
    }

    // 旧的数字 ID 接口仅用于身份明确的队列；同号的不同来源或云盘账号不能共用直链。
    private TrackItem? FindUnambiguousTrack(long trackId)
    {
        TrackItem? match = null;
        foreach (var track in _queue)
        {
            if (track.Id != trackId) continue;
            if (match != null && TrackKey.From(match) != TrackKey.From(track)) return null;
            match ??= track;
        }
        return match;
    }

    public bool HasPreloadedTrack(long trackId) => FindUnambiguousTrack(trackId) is { } track && HasPreloadedTrack(track);
    public bool HasPreloadedTrack(TrackItem track) => _engine.HasPreloaded(track);

    public void PreloadNextUrl(long trackId, string url, bool isLocalFile = false)
    {
        if (FindUnambiguousTrack(trackId) is { } track) PreloadNextUrl(track, url, isLocalFile);
    }

    public void PreloadNextUrl(TrackItem track, string url, bool isLocalFile = false, Func<bool>? isValid = null,
        double? replayGainDb = null, double? replayPeak = null)
    {
        if (string.IsNullOrEmpty(url) || isValid?.Invoke() == false) return;
        var index = FindTrackIndex(track);
        if (index < 0) return;
        track = _queue[index];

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
        startPosition ??= GetResumePosition(track);
        if (startPosition is { } resumePosition) RememberResumePosition(track, resumePosition);
        _pendingSeekTarget = startPosition;
        _seekHoldUntil = startPosition.HasValue ? DateTime.UtcNow.AddMilliseconds(12500) : DateTime.MinValue;
        _prefetchTriggeredFor = null;
        _lastObservedPosSec = startPosition?.TotalSeconds ?? 0;
        _lastPosAdvanceTickMs = Environment.TickCount64;
        _reconnectSignaledForCurrentStall = false;

        SelectQueueItem(track);
        MarkTrack(_queue[_currentIndex]);

        var (generation, ct) = BeginPlayRequest(track, true, cancellationToken);
        _engine.Volume = fadeInMs > 0 ? 0.0 : _targetVolume;
        IsPlaying = false;
        _timer.Stop();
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
        long resumeRevision = _resumeRevision;
        bool Valid() => generation == Interlocked.Read(ref _playbackGeneration) && isValid?.Invoke() != false;
        bool ok;
        try
        {
            // 直接在 Dispatcher 上启动，令引擎登记初始意图；等待原生开流后仍回到 UI 消费结果。
            ok = await _engine.PlayAsync(track, url, isLocalFile, position, _playWhenReady, ct, Valid, generation, replayGainDb, replayPeak);
        }
        catch (OperationCanceledException) { ok = false; }
        if (generation != _playbackGeneration) return false;

        _pendingGeneration = 0;
        // 取消的半开连接可能仍保留旧句柄；只有本次开流持有的断点才可被消费。
        if (resumeRevision == _resumeRevision && (ok || _engine.HasLoadedTrack(track))) ClearResumePosition();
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

        if (_upNextCount > 0 && offset >= 1 && offset <= _upNextCount && _currentIndex + offset < _queue.Count)
            return _queue[_currentIndex + offset];

        if (Mode == PlayMode.SingleLoop)
            return CurrentTrack;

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
        var track = CurrentTrack;
        if (track == null) return;
        var duration = Duration;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration) position = duration;

        bool loaded = _engine.HasLoadedTrack(track);
        if (_pendingGeneration != 0 || !loaded || GetResumePosition(track).HasValue)
            RememberResumePosition(track, position);
        _pendingSeekTarget = position;
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(900);
        if (loaded) _engine.Seek(position);
        PositionUpdated?.Invoke(position, duration);
    }

    public TrackItem? GetNextTrack(bool manual = false)
    {
        if (_queue.Count == 0)
            return null;

        if (_upNextCount > 0 && _currentIndex >= 0 && _currentIndex + 1 < _queue.Count)
        {
            _upNextCount--;
            _currentIndex++;
            DiscardResumePositionForOtherTrack(CurrentTrack);
            return _queue[_currentIndex];
        }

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

        _upNextCount = 0;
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
        _preloadIsValid = null;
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
        if (!IsCurrentTrack(track)) return false;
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
