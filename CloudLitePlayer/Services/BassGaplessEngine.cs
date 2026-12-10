using System.IO;
using CloudLitePlayer.Models;
using ManagedBass;
using ManagedBass.Mix;

namespace CloudLitePlayer.Services;

/// <summary>
/// 基于 BASS + BASSmix + BASSFLAC 的极低内存真·无缝连播（Gapless Playback）引擎：
/// - 模块 1：单一常开 48kHz Stereo Float32 BASSmix 混音输出流（MixerNonStop），整个生命周期绝不关停或重开声卡，自动重采样任意采样率。
/// - 模块 2：剩余 ~14s 按需打开下一首 HTTP 断点流（仅预缓冲 ~200KB，零磁盘写入，自动带 QQ Referer）。
/// - 模块 3：双解码句柄（Current / Next）热切换；在 BASS 原生 C 混音线程的 SyncFlags.Mixtime EOF 回调里，
///   将 Next 句柄的第 0 个样本紧接在 Current 最后一个样本之后直接写入同一音频缓冲区（0.000ms 停顿）。
/// - 模块 4：BASS 内置 MP3 LAME/Xing 头与 M4A elst 原子裁剪 + FLAC 原生无损解码，首尾波形严丝合缝。
/// </summary>
public sealed class BassGaplessEngine : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int OutputChannels = 2;

    private readonly object _lock = new();
    private readonly SyncProcedure _mixtimeEndProc;

    private bool _initialized;
    private int _flacPlugin;
    private int _mixer;

    private int _currentHandle;
    private TrackItem? _currentTrack;
    private double _currentDurationSec;

    private int _nextHandle;
    private TrackItem? _nextTrack;
    private double _nextDurationSec;

    private volatile bool _isPlaying;
    private bool _desiredPlaying;
    private volatile bool _isMuted;
    private volatile float _volume = 0.75f;
    private bool _disposed;
    private long _playGeneration;
    private long _preloadGeneration;

    public event Action<TrackItem>? GaplessAdvanced;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<TrackItem>? TrackEndedWithoutNext;
    public event Action<TrackItem, string, string>? PlaybackFailed;

    public BassGaplessEngine()
    {
        // 保持强引用，防止原生 C 回调期间被 GC 回收
        _mixtimeEndProc = OnMixtimeTrackEnd;
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = (float)Math.Clamp(value, 0.0, 1.0);
            ApplyMixerVolume();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            ApplyMixerVolume();
        }
    }

    public bool IsPlaying => _isPlaying;

    internal (TrackItem? Track, TimeSpan Position) ListenSnapshot()
    {
        lock (_lock) return (_currentTrack, Position);
    }
    public long PlaybackGeneration => Interlocked.Read(ref _playGeneration);

    public TimeSpan Position
    {
        get
        {
            lock (_lock)
            {
                if (_currentHandle == 0) return TimeSpan.Zero;
                long posBytes = BassMix.ChannelGetPosition(_currentHandle, PositionFlags.Bytes);
                if (posBytes < 0) return TimeSpan.Zero;
                double sec = Bass.ChannelBytes2Seconds(_currentHandle, posBytes);
                return sec > 0 ? TimeSpan.FromSeconds(sec) : TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            lock (_lock)
            {
                if (_currentDurationSec > 0)
                    return TimeSpan.FromSeconds(_currentDurationSec);
                if (_currentHandle != 0)
                {
                    long lenBytes = Bass.ChannelGetLength(_currentHandle, PositionFlags.Bytes);
                    if (lenBytes > 0)
                    {
                        double sec = Bass.ChannelBytes2Seconds(_currentHandle, lenBytes);
                        if (sec > 0)
                        {
                            _currentDurationSec = sec;
                            return TimeSpan.FromSeconds(sec);
                        }
                    }
                }
                return _currentTrack != null ? TimeSpan.FromMilliseconds(_currentTrack.DurationMs) : TimeSpan.Zero;
            }
        }
    }

    public bool HasPreloaded(TrackKey trackKey)
    {
        lock (_lock)
        {
            return _nextHandle != 0 && _nextTrack != null && TrackKey.From(_nextTrack) == trackKey;
        }
    }

    public bool HasLoadedTrack(TrackKey trackKey)
    {
        lock (_lock)
        {
            return _currentHandle != 0 && _currentTrack != null && TrackKey.From(_currentTrack) == trackKey;
        }
    }

    private bool EnsureInitialized()
    {
        if (_initialized) return true;
        if (_disposed) return false;

        try
        {
            // 极低内存网络缓冲配置（~200-350KB 环形缓冲，15% 预缓冲即起播）
            Bass.Configure(Configuration.NetBufferLength, 4000);
            Bass.Configure(Configuration.NetPreBuffer, 15);
            Bass.Configure(Configuration.NetReadTimeOut, 15000);
            Bass.Configure(Configuration.NetTimeOut, 10000);
            Bass.NetAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            Bass.Configure(Configuration.UpdatePeriod, 15);
            Bass.Configure(Configuration.PlaybackBufferLength, 120);

            if (!Bass.Init(-1, OutputSampleRate, DeviceInitFlags.Default))
            {
                var err = Bass.LastError;
                if (err != Errors.Already)
                {
                    DiagnosticLogger.Error("BASS", $"Bass.Init failed: {err}");
                    return false;
                }
            }

            // 仅从应用目录或运行时的原生解包目录加载插件。
            var nativeDirectories = new[] { AppContext.BaseDirectory }.Concat(
                (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
            foreach (var directory in nativeDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                var flacPath = Path.Combine(directory, "bassflac.dll");
                if (File.Exists(flacPath)) _flacPlugin = Bass.PluginLoad(flacPath);
                if (_flacPlugin != 0) break;
            }
            DiagnosticLogger.Info("BASS", $"Loaded bassflac.dll (handle={_flacPlugin})");

            // 创建全局唯一、常开的 48kHz Stereo Float32 混音输出流（MixerNonStop 确保切歌/暂停绝不关声卡）
            _mixer = BassMix.CreateMixerStream(OutputSampleRate, OutputChannels, BassFlags.Float | BassFlags.MixerNonStop);
            if (_mixer == 0)
            {
                DiagnosticLogger.Error("BASS", $"CreateMixerStream failed: {Bass.LastError}");
                return false;
            }

            ApplyMixerVolume();
            if (!Bass.ChannelPlay(_mixer, false))
            {
                DiagnosticLogger.Error("BASS", $"Mixer ChannelPlay failed: {Bass.LastError}");
                return false;
            }

            _initialized = true;
            DiagnosticLogger.Info("BASS", $"Engine initialized | BASS={Bass.Version} | Mixer={_mixer}");
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("BASS", "EnsureInitialized exception", ex);
            return false;
        }
    }

    private void ApplyMixerVolume()
    {
        int m = _mixer;
        if (m != 0)
            Bass.ChannelSetAttribute(m, ChannelAttribute.Volume, _isMuted ? 0f : _volume);
    }

    private static int CreateDecodeStream(TrackItem track, string url, bool isLocalFile, out double durationSec, out Errors lastErr)
    {
        durationSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0;
        lastErr = Errors.OK;

        int handle;
        if (isLocalFile)
        {
            handle = Bass.CreateStream(url, 0, 0, BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
        }
        else
        {
            // 播放地址已按来源解析，QQ 来源始终使用 QQ 的请求头。
            bool isQqCdn = track.Source == MusicSource.QQ;
            string bassUrl = isQqCdn
                ? $"{url}\r\nReferer: https://y.qq.com/\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\r\n"
                : url;
            handle = Bass.CreateStream(bassUrl, 0, BassFlags.Decode | BassFlags.Float, null, IntPtr.Zero);
        }

        if (handle == 0)
        {
            lastErr = Bass.LastError;
            return 0;
        }

        long lenBytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
        if (lenBytes > 0)
        {
            double sec = Bass.ChannelBytes2Seconds(handle, lenBytes);
            if (sec > 0) durationSec = sec;
        }
        return handle;
    }

    /// <summary>
    /// 后台预取下一首解码流（仅拉取文件头与开头约 200KB 缓冲即待命，零磁盘写入）。
    /// </summary>
    public async Task<bool> PreloadNextAsync(TrackItem track, string url, bool isLocalFile, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested || string.IsNullOrEmpty(url))
            return false;
        long generation = Interlocked.Increment(ref _preloadGeneration);

        lock (_lock)
        {
            if (_nextHandle != 0 && _nextTrack != null && TrackKey.From(_nextTrack) == TrackKey.From(track))
                return true;
            if (!EnsureInitialized())
                return false;
        }

        int newHandle = 0;
        double newDur = 0;
        Errors err = Errors.OK;

        await Task.Run(() =>
        {
            if (ct.IsCancellationRequested || _disposed) return;
            newHandle = CreateDecodeStream(track, url, isLocalFile, out newDur, out err);
        }, ct).ConfigureAwait(false);

        if (newHandle == 0)
        {
            DiagnosticLogger.Warn("BASS", $"PreloadNext failed ({track.Name}): {err}");
            return false;
        }

        if (ct.IsCancellationRequested || _disposed)
        {
            Bass.StreamFree(newHandle);
            return false;
        }

        int oldNext = 0;
        lock (_lock)
        {
            if (ct.IsCancellationRequested || _disposed || generation != _preloadGeneration)
            {
                Bass.StreamFree(newHandle);
                return false;
            }
            oldNext = _nextHandle;
            _nextHandle = newHandle;
            _nextTrack = track;
            _nextDurationSec = newDur;
        }

        if (oldNext != 0)
            Bass.StreamFree(oldNext);

        DiagnosticLogger.Info("BASS", $"Preloaded next track ready: {track.Name} (handle={newHandle})");
        return true;
    }

    /// <summary>
    /// 播放指定曲目：命中已预热的 Next 句柄则 0ms 热切换；否则后台打开解码流并无缝接入单一常开混音器。
    /// </summary>
    public async Task<bool> PlayAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? startPosition, bool startPlaying, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return false;
        long generation = Interlocked.Increment(ref _playGeneration);

        lock (_lock)
        {
            _desiredPlaying = startPlaying;
            if (!EnsureInitialized())
            {
                PlaybackFailed?.Invoke(track, url, "音频引擎初始化失败");
                return false;
            }
        }

        // 快路径：命中已预热的 Next 解码流（0ms 热切换）
        if (startPosition == null)
        {
            int hitHandle = 0;
            double hitDur = 0;
            int oldCur = 0;
            bool attached = false;
            lock (_lock)
            {
                if (ct.IsCancellationRequested || _disposed || generation != _playGeneration) return false;
                if (_nextHandle != 0 && _nextTrack != null && TrackKey.From(_nextTrack) == TrackKey.From(track))
                {
                    hitHandle = _nextHandle;
                    hitDur = _nextDurationSec;
                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;

                    oldCur = _currentHandle;
                    attached = AttachAsCurrentLocked(hitHandle, track, hitDur, startPlaying && _desiredPlaying);
                }
            }

            if (hitHandle != 0)
            {
                if (oldCur != 0)
                    FreeChannelDetached(oldCur);
                if (!attached)
                {
                    Bass.StreamFree(hitHandle);
                    PlaybackFailed?.Invoke(track, url, "BASS 混音器挂载失败");
                    return false;
                }
                DiagnosticLogger.Info("BASS", $"Hot-swapped preloaded track: {track.Name}");
                return true;
            }
        }

        int newHandle = 0;
        double newDur = 0;
        Errors err = Errors.OK;

        try
        {
            await Task.Run(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                newHandle = CreateDecodeStream(track, url, isLocalFile, out newDur, out err);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (ct.IsCancellationRequested || _disposed)
        {
            if (newHandle != 0) Bass.StreamFree(newHandle);
            return false;
        }

        if (generation != PlaybackGeneration) { if (newHandle != 0) Bass.StreamFree(newHandle); return false; }
        if (newHandle == 0)
        {
            DiagnosticLogger.Error("BASS", $"CreateDecodeStream failed ({track.Name}): {err}");
            PlaybackFailed?.Invoke(track, url, $"BASS 解码失败 ({err})");
            return false;
        }

        if (startPosition is { } pos && pos > TimeSpan.Zero)
        {
            long bytePos = Bass.ChannelSeconds2Bytes(newHandle, pos.TotalSeconds);
            if (bytePos > 0)
                Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes);
        }

        int prevCur = 0;
        int dupNext = 0;
        bool attachedOk;
        lock (_lock)
        {
            if (ct.IsCancellationRequested || _disposed || generation != _playGeneration)
            {
                Bass.StreamFree(newHandle);
                return false;
            }
            prevCur = _currentHandle;
            if (_nextHandle != 0 && _nextTrack != null && TrackKey.From(_nextTrack) == TrackKey.From(track))
            {
                dupNext = _nextHandle;
                _nextHandle = 0;
                _nextTrack = null;
                _nextDurationSec = 0;
            }
            attachedOk = AttachAsCurrentLocked(newHandle, track, newDur, startPlaying && _desiredPlaying);
        }

        if (prevCur != 0) FreeChannelDetached(prevCur);
        if (dupNext != 0) Bass.StreamFree(dupNext);
        if (!attachedOk)
        {
            Bass.StreamFree(newHandle);
            PlaybackFailed?.Invoke(track, url, "BASS 混音器挂载失败");
            return false;
        }

        DiagnosticLogger.Info("BASS", $"PlayAsync started: {track.Name} ({track.Source}, local={isLocalFile}, handle={newHandle})");
        return true;
    }

    private bool AttachAsCurrentLocked(int handle, TrackItem track, double durationSec, bool startPlaying)
    {
        if (_currentHandle != 0)
            BassMix.MixerRemoveChannel(_currentHandle);

        var flags = BassFlags.MixerChanNoRampin | BassFlags.AutoFree;
        if (!startPlaying)
            flags |= BassFlags.MixerChanPause;

        if (!BassMix.MixerAddChannel(_mixer, handle, flags))
        {
            _currentHandle = 0;
            _currentTrack = null;
            _currentDurationSec = 0;
            _isPlaying = false;
            return false;
        }

        _currentHandle = handle;
        _currentTrack = track;
        _currentDurationSec = durationSec;
        _isPlaying = startPlaying;

        BassMix.ChannelSetSync(handle, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
        // 清空混音器旧残留缓冲，切歌/定位瞬时生效，同时声卡保持常开
        Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
        ApplyMixerVolume();
        return true;
    }

    /// <summary>
    /// 在 BASS 原生混音线程的精确最后一个采样点触发：
    /// 立刻把预热的 _nextHandle 接入同一混音器，实现 0.000ms 真·采样级无缝拼接！
    /// </summary>
    private void OnMixtimeTrackEnd(int syncHandle, int channel, int data, IntPtr user)
    {
        TrackItem? finishedTrack = null;
        int finishedSecs = 0;
        TrackItem? promotedTrack = null;
        long completedGeneration;

        lock (_lock)
        {
            if (channel != _currentHandle || _disposed)
                return;

            completedGeneration = _playGeneration;
            finishedTrack = _currentTrack;
            finishedSecs = (int)Math.Max(0, _currentDurationSec);

            if (_nextHandle != 0 && _nextTrack != null)
            {
                int nextH = _nextHandle;
                var nextT = _nextTrack;
                double nextD = _nextDurationSec;

                _nextHandle = 0;
                _nextTrack = null;
                _nextDurationSec = 0;

                // 关键：在同一个 Mixtime 回调里将下一首直接拼进混音器！
                // 严禁调用 ChannelSetPosition(_mixer, 0) 以免丢弃当前曲目最后几十毫秒的缓冲尾部！
                if (BassMix.MixerAddChannel(_mixer, nextH, BassFlags.MixerChanNoRampin | BassFlags.AutoFree))
                {
                    BassMix.ChannelSetSync(nextH, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
                    _currentHandle = nextH;
                    _currentTrack = nextT;
                    _currentDurationSec = nextD;
                    _isPlaying = true;
                    promotedTrack = nextT;
                }
                else
                {
                    Bass.StreamFree(nextH);
                    _currentHandle = 0;
                    _currentTrack = null;
                    _currentDurationSec = 0;
                    _isPlaying = false;
                }
            }
            else
            {
                _currentHandle = 0;
                _currentTrack = null;
                _currentDurationSec = 0;
                _isPlaying = false;
            }
        }

        // 所有 UI 事件投递到线程池，绝不阻塞原生音频混音线程
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (completedGeneration != PlaybackGeneration || _disposed) return;
            if (finishedTrack != null)
                TrackFinished?.Invoke(finishedTrack, finishedSecs);

            if (promotedTrack != null)
            {
                DiagnosticLogger.Info("BASS", $"Gapless mixtime spliced -> {promotedTrack.Name}");
                GaplessAdvanced?.Invoke(promotedTrack);
            }
            else if (finishedTrack != null)
            {
                TrackEndedWithoutNext?.Invoke(finishedTrack);
            }
        });
    }

    public void Pause()
    {
        lock (_lock)
        {
            _desiredPlaying = false;
            _isPlaying = false;
            if (_currentHandle != 0)
                BassMix.ChannelFlags(_currentHandle, BassFlags.MixerChanPause, BassFlags.MixerChanPause);
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            _desiredPlaying = true;
            if (_currentHandle != 0)
            {
                BassMix.ChannelFlags(_currentHandle, 0, BassFlags.MixerChanPause);
                _isPlaying = true;
            }
        }
    }

    public void SilenceAndDetachCurrent()
    {
        int oldCur;
        lock (_lock)
        {
            ++_playGeneration;
            _desiredPlaying = false;
            _isPlaying = false;
            oldCur = _currentHandle;
            _currentHandle = 0;
            _currentTrack = null;
            _currentDurationSec = 0;
            if (oldCur != 0)
                BassMix.MixerRemoveChannel(oldCur);
            if (_mixer != 0)
                Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
        }
        if (oldCur != 0)
            _ = Task.Run(() => Bass.StreamFree(oldCur));
    }

    public void ClearPreload()
    {
        int oldNext;
        lock (_lock)
        {
            ++_preloadGeneration;
            oldNext = _nextHandle;
            _nextHandle = 0;
            _nextTrack = null;
            _nextDurationSec = 0;
        }
        if (oldNext != 0)
            _ = Task.Run(() => Bass.StreamFree(oldNext));
    }

    public void Seek(TimeSpan position)
    {
        lock (_lock)
        {
            if (_currentHandle == 0) return;
            double targetSec = Math.Max(0, position.TotalSeconds);
            if (_currentDurationSec > 0 && targetSec > _currentDurationSec)
                targetSec = _currentDurationSec;

            long bytePos = Bass.ChannelSeconds2Bytes(_currentHandle, targetSec);
            if (bytePos >= 0)
            {
                BassMix.ChannelSetPosition(_currentHandle, bytePos, PositionFlags.Bytes);
                if (_mixer != 0)
                    Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
            }
        }
    }

    private static void FreeChannelDetached(int handle)
    {
        _ = Task.Run(() =>
        {
            try
            {
                BassMix.MixerRemoveChannel(handle);
                Bass.StreamFree(handle);
            }
            catch { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isPlaying = false;

        lock (_lock)
        {
            if (_currentHandle != 0) { try { Bass.StreamFree(_currentHandle); } catch { } _currentHandle = 0; }
            if (_nextHandle != 0) { try { Bass.StreamFree(_nextHandle); } catch { } _nextHandle = 0; }
            if (_mixer != 0) { try { Bass.StreamFree(_mixer); } catch { } _mixer = 0; }
            if (_flacPlugin != 0) { try { Bass.PluginFree(_flacPlugin); } catch { } _flacPlugin = 0; }
            if (_initialized) { try { Bass.Free(); } catch { } _initialized = false; }
        }
    }
}
