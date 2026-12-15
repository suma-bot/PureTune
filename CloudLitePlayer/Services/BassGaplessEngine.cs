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
public readonly record struct AudioOutputDevice(int Index, string Name, bool IsDefault, bool IsCurrent);

public sealed class BassGaplessEngine : IDisposable
{
    public const int OutputSampleRate = 48000;
    public const int OutputChannels = 2;

    private readonly object _lock = new();
    private readonly SyncProcedure _mixtimeEndProc;

    private bool _initialized;
    private int _flacPlugin;
    private int _mixer;
    private int _activeDeviceIndex = -1;
    private string _preferredDeviceName = string.Empty;

    private int _currentHandle;
    private TrackItem? _currentTrack;
    private double _currentDurationSec;
    private bool _currentIsLocalFile;

    private int _nextHandle;
    private TrackItem? _nextTrack;
    private double _nextDurationSec;
    private string? _nextUrl;
    private Func<bool>? _nextIsValid;
    private bool _nextIsLocalFile;
    private long _preloadGeneration;
    private long _playGeneration;    // 最新的引擎请求（包括尚未挂载的开流）。
    private long _currentGeneration; // 已挂载句柄所属的服务请求，EOF 回调沿用此代次。
    private long _transition;
    private bool _playWhenReady;

    private volatile bool _isPlaying;
    private volatile bool _isMuted;
    private volatile float _volume = 0.75f;
    private volatile bool _disposed;

    public event Action<TrackItem>? GaplessAdvanced;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<TrackItem>? TrackEndedWithoutNext;
    public event Action<TrackItem, TimeSpan>? StreamStalledOrDropped;
    public event Action<TrackItem, string, string>? PlaybackFailed;
    internal event Action<TrackItem, long, long>? GaplessAdvancedForPlayback;
    internal event Action<TrackItem, long, long>? TrackEndedForPlayback;
    internal event Action<TrackItem, TimeSpan, long, long>? StreamStalledOrDroppedForPlayback;
    internal event Action<TrackItem, string, string, long>? PlaybackFailedForPlayback;

    private void ReportPlaybackFailure(TrackItem track, string url, string error, long generation)
    {
        PlaybackFailedForPlayback?.Invoke(track, url, error, generation);
        PlaybackFailed?.Invoke(track, url, error);
    }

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
    public bool CurrentIsLocalFile
    {
        get { lock (_lock) return _currentIsLocalFile; }
    }

    internal bool IsCurrentTransition(long transition)
    {
        lock (_lock) return !_disposed && transition == _transition;
    }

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

    // 保留按 ID 查询的旧接口；内部按完整 TrackKey 区分 QQ songmid、云盘账号及无 ID 的曲目。
    public bool HasPreloaded(long trackId)
    {
        lock (_lock)
            return _nextHandle != 0 && _nextTrack?.Id == trackId && _nextIsValid?.Invoke() != false;
    }

    public bool HasPreloaded(TrackItem track) => HasPreloaded(TrackKey.From(track));

    public bool HasPreloaded(TrackKey trackKey)
    {
        lock (_lock)
            return _nextHandle != 0 && _nextTrack != null && TrackKey.From(_nextTrack) == trackKey && _nextIsValid?.Invoke() != false;
    }

    public bool HasLoadedTrack(long trackId)
    {
        lock (_lock)
            return _currentHandle != 0 && _currentTrack?.Id == trackId;
    }

    public bool HasLoadedTrack(TrackItem track) => HasLoadedTrack(TrackKey.From(track));

    public bool HasLoadedTrack(TrackKey trackKey)
    {
        lock (_lock)
            return _currentHandle != 0 && _currentTrack != null && TrackKey.From(_currentTrack) == trackKey;
    }

    private static bool SameTrack(TrackItem? left, TrackItem right) =>
        left != null && TrackKey.From(left) == TrackKey.From(right);

    private bool EnsureInitialized()
    {
        if (_initialized) return true;
        if (_disposed) return false;

        try
        {
            // 抗弱网网络缓冲配置：15 秒环形缓冲（~1-2MB 内存）抗住 Wi-Fi 抖动，10% 预缓冲（~1.5s）快速起播
            Bass.Configure(Configuration.NetBufferLength, 15000);
            Bass.Configure(Configuration.NetPreBuffer, 10);
            Bass.Configure(Configuration.NetReadTimeOut, 30000);
            Bass.Configure(Configuration.NetTimeOut, 15000);
            Bass.NetAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            Bass.Configure(Configuration.UpdatePeriod, 15);
            Bass.Configure(Configuration.PlaybackBufferLength, 120);

            int initDevice = ResolveDeviceIndexByName(_preferredDeviceName);
            if (!Bass.Init(initDevice, OutputSampleRate, DeviceInitFlags.Default))
            {
                var err = Bass.LastError;
                if (err != Errors.Already)
                {
                    // 首选设备不可用时回退系统默认设备
                    if (initDevice != -1 && (Bass.Init(-1, OutputSampleRate, DeviceInitFlags.Default) || Bass.LastError == Errors.Already))
                    {
                        DiagnosticLogger.Warn("BASS", $"Preferred device '{_preferredDeviceName}' failed ({err}), fell back to default.");
                    }
                    else
                    {
                        DiagnosticLogger.Error("BASS", $"Bass.Init failed: {err}");
                        return false;
                    }
                }
            }
            _activeDeviceIndex = Bass.CurrentDevice;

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

    public void SetPreferredOutputDevice(string? deviceName)
    {
        lock (_lock)
            _preferredDeviceName = deviceName?.Trim() ?? string.Empty;
    }

    public List<AudioOutputDevice> GetOutputDevices()
    {
        var result = new List<AudioOutputDevice>();
        try
        {
            int currentDevice = _initialized ? _activeDeviceIndex : ResolveDeviceIndexByName(_preferredDeviceName);
            bool useDefault = string.IsNullOrWhiteSpace(_preferredDeviceName);
            result.Add(new AudioOutputDevice(-1, "系统默认输出设备", true, useDefault));

            int count = Bass.DeviceCount;
            for (int i = 1; i < count; i++)
            {
                if (!Bass.GetDeviceInfo(i, out var info))
                    continue;
                if (!info.IsEnabled)
                    continue;
                string name = string.IsNullOrWhiteSpace(info.Name) ? $"音频设备 #{i}" : info.Name.Trim();
                bool isCurrent = !useDefault && (i == currentDevice || string.Equals(name, _preferredDeviceName, StringComparison.OrdinalIgnoreCase));
                result.Add(new AudioOutputDevice(i, name, info.IsDefault, isCurrent));
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("BASS", $"GetOutputDevices failed: {ex.Message}");
            if (result.Count == 0)
                result.Add(new AudioOutputDevice(-1, "系统默认输出设备", true, true));
        }
        return result;
    }

    public bool SwitchOutputDevice(int deviceIndex, string? deviceName)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _preferredDeviceName = deviceIndex < 0 ? string.Empty : (deviceName?.Trim() ?? string.Empty);
            if (!_initialized || _mixer == 0)
                return true;

            int concreteIndex = deviceIndex;
            if (concreteIndex < 0)
            {
                concreteIndex = FindSystemDefaultDeviceIndex();
                if (concreteIndex <= 0)
                    return false;
            }

            if (concreteIndex == _activeDeviceIndex)
                return true;

            try
            {
                if (!Bass.Init(concreteIndex, OutputSampleRate, DeviceInitFlags.Default))
                {
                    var err = Bass.LastError;
                    if (err != Errors.Already)
                    {
                        DiagnosticLogger.Error("BASS", $"SwitchOutputDevice Bass.Init({concreteIndex}) failed: {err}");
                        return false;
                    }
                }

                Bass.CurrentDevice = concreteIndex;
                if (!Bass.ChannelSetDevice(_mixer, concreteIndex))
                {
                    DiagnosticLogger.Error("BASS", $"SwitchOutputDevice ChannelSetDevice({concreteIndex}) failed: {Bass.LastError}");
                    return false;
                }

                _activeDeviceIndex = concreteIndex;
                ApplyMixerVolume();
                if (_isPlaying && Bass.ChannelIsActive(_mixer) != PlaybackState.Playing)
                    Bass.ChannelPlay(_mixer, false);

                DiagnosticLogger.Info("BASS", $"Switched audio output device -> #{concreteIndex} ({_preferredDeviceName})");
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("BASS", "SwitchOutputDevice exception", ex);
                return false;
            }
        }
    }

    private static int FindSystemDefaultDeviceIndex()
    {
        int count = Bass.DeviceCount;
        int firstEnabled = -1;
        for (int i = 1; i < count; i++)
        {
            if (!Bass.GetDeviceInfo(i, out var info) || !info.IsEnabled)
                continue;
            if (firstEnabled < 0) firstEnabled = i;
            if (info.IsDefault) return i;
        }
        return firstEnabled;
    }

    private static int ResolveDeviceIndexByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return -1;
        int count = Bass.DeviceCount;
        for (int i = 1; i < count; i++)
        {
            if (Bass.GetDeviceInfo(i, out var info) && info.IsEnabled &&
                string.Equals(info.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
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
            // 按实际 URL 域名决定自定义 Header（避免 QQ→网易云兜底直链误带 y.qq.com Referer 被 403）
            bool isQqCdn = PlaybackPreparation.IsQqCdnUrl(url);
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
    public async Task<bool> PreloadNextAsync(TrackItem track, string url, bool isLocalFile, CancellationToken ct, Func<bool>? isValid = null)
    {
        if (_disposed || ct.IsCancellationRequested || string.IsNullOrEmpty(url))
            return false;

        long generation;
        lock (_lock)
        {
            if (_disposed || isValid?.Invoke() == false || ct.IsCancellationRequested) return false;
            generation = ++_preloadGeneration;
            if (_nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url && _nextIsLocalFile == isLocalFile && _nextIsValid?.Invoke() != false)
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
        bool committed = false;
        lock (_lock)
        {
            if (!_disposed && generation == _preloadGeneration && isValid?.Invoke() != false && !ct.IsCancellationRequested)
            {
                oldNext = _nextHandle;
                _nextHandle = newHandle;
                _nextTrack = track;
                _nextDurationSec = newDur;
                _nextUrl = url;
                _nextIsValid = isValid;
                _nextIsLocalFile = isLocalFile;
                committed = true;
            }
        }
        if (!committed)
        {
            Bass.StreamFree(newHandle);
            return false;
        }

        if (oldNext != 0)
            Bass.StreamFree(oldNext);

        DiagnosticLogger.Info("BASS", $"Preloaded next track ready: {track.Name} (handle={newHandle})");
        return true;
    }

    /// <summary>
    /// 播放指定曲目：命中已预热的 Next 句柄则 0ms 热切换；否则后台打开解码流并无缝接入单一常开混音器。
    /// </summary>
    public async Task<bool> PlayAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? startPosition, bool startPlaying, CancellationToken ct, Func<bool>? isValid = null, long playbackGeneration = 0)
    {
        if (_disposed || ct.IsCancellationRequested) return false;

        long generation;
        lock (_lock)
        {
            if (_disposed || isValid?.Invoke() == false || ct.IsCancellationRequested) return false;
            generation = Interlocked.Increment(ref _playGeneration);
            _playWhenReady = startPlaying;
            if (!EnsureInitialized())
            {
                ReportPlaybackFailure(track, url, "音频引擎初始化失败", playbackGeneration);
                return false;
            }
        }

        bool IsRequestCurrent() => !_disposed && isValid?.Invoke() != false &&
            !ct.IsCancellationRequested && generation == PlaybackGeneration;

        // 快路径：只复用同一曲目、同一音质地址、同一开流方式的有效预加载。
        if (startPosition == null)
        {
            int hitHandle = 0, oldCur = 0, staleNext;
            bool current, attached = false;
            lock (_lock)
            {
                staleNext = DetachInvalidPreloadLocked();
                current = IsRequestCurrent();
                if (current && _nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url && _nextIsLocalFile == isLocalFile)
                {
                    double hitDur = _nextDurationSec;
                    hitHandle = TakePreloadLocked();
                    oldCur = _currentHandle;
                    attached = AttachAsCurrentLocked(hitHandle, track, hitDur, isLocalFile, _playWhenReady, playbackGeneration);
                }
            }

            if (staleNext != 0) Bass.StreamFree(staleNext);
            if (!current) return false;
            if (hitHandle != 0)
            {
                if (!attached)
                {
                    Bass.StreamFree(hitHandle);
                    if (IsRequestCurrent()) ReportPlaybackFailure(track, url, "BASS 混音器挂载失败", playbackGeneration);
                    return false;
                }
                if (oldCur != 0) FreeChannelDetached(oldCur);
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

        if (!IsRequestCurrent())
        {
            if (newHandle != 0) Bass.StreamFree(newHandle);
            return false;
        }

        if (newHandle == 0)
        {
            DiagnosticLogger.Error("BASS", $"CreateDecodeStream failed ({track.Name}): {err}");
            ReportPlaybackFailure(track, url, $"BASS 解码失败 ({err})", playbackGeneration);
            return false;
        }

        if (startPosition is { } pos && pos > TimeSpan.Zero)
        {
            long bytePos = Bass.ChannelSeconds2Bytes(newHandle, pos.TotalSeconds);
            bool positioned = bytePos >= 0 && Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes);
            if (!positioned && !isLocalFile)
            {
                // HTTP 刚开流时目标字节可能尚未可用；每 50ms 重试，最长 12 秒。
                // 定位成功前保持解码流脱离混音器，避免恢复播放漏出 00:00 音频。
                var deadline = Environment.TickCount64 + 12000;
                while (!positioned && bytePos >= 0 && Environment.TickCount64 < deadline && IsRequestCurrent())
                {
                    try { await Task.Delay(50, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    if (!IsRequestCurrent()) break;
                    positioned = Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes);
                }
            }

            if (!positioned)
            {
                Bass.StreamFree(newHandle);
                if (IsRequestCurrent())
                    ReportPlaybackFailure(track, url, "音频恢复位置定位失败", playbackGeneration);
                return false;
            }
        }

        int prevCur = 0, dupNext = 0;
        bool attempted, attachedOk = false;
        lock (_lock)
        {
            // 最终检查与挂载共用临界区，过期的开流或音质切换不能替换当前句柄。
            attempted = IsRequestCurrent();
            if (attempted)
            {
                prevCur = _currentHandle;
                attachedOk = AttachAsCurrentLocked(newHandle, track, newDur, isLocalFile, _playWhenReady, playbackGeneration);
                if (attachedOk && _nextHandle != 0 && SameTrack(_nextTrack, track))
                    dupNext = TakePreloadLocked();
            }
        }
        if (!attachedOk)
        {
            Bass.StreamFree(newHandle);
            if (attempted && IsRequestCurrent()) ReportPlaybackFailure(track, url, "BASS 混音器挂载失败", playbackGeneration);
            return false;
        }
        if (prevCur != 0) FreeChannelDetached(prevCur);
        if (dupNext != 0) Bass.StreamFree(dupNext);
        DiagnosticLogger.Info("BASS", $"PlayAsync started: {track.Name} ({track.Source}, local={isLocalFile}, handle={newHandle})");
        return true;
    }

    private bool AttachAsCurrentLocked(int handle, TrackItem track, double durationSec, bool isLocalFile,
        bool startPlaying, long playbackGeneration)
    {
        // 新流先暂停挂载：失败时保留原流；成功后再切换，不让两个音质的声音重叠。
        var flags = BassFlags.MixerChanNoRampin | BassFlags.AutoFree | BassFlags.MixerChanPause;
        if (!BassMix.MixerAddChannel(_mixer, handle, flags)) return false;
        if (_currentHandle != 0) BassMix.MixerRemoveChannel(_currentHandle);

        _currentHandle = handle;
        _currentTrack = track;
        _currentDurationSec = durationSec;
        _currentGeneration = playbackGeneration;
        ++_transition;
        _currentIsLocalFile = isLocalFile;
        _isPlaying = startPlaying;

        BassMix.ChannelSetSync(handle, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
        if (startPlaying) BassMix.ChannelFlags(handle, 0, BassFlags.MixerChanPause);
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
        long playbackGeneration, engineGeneration, transition;
        TrackItem? droppedTrack = null;
        double droppedPosSec = 0;

        lock (_lock)
        {
            if (channel != _currentHandle || _disposed)
                return;

            // 在原生 EOF 创建事件时保存身份，后续线程池/Dispatcher 都不得重新捕获。
            playbackGeneration = _currentGeneration;
            engineGeneration = _playGeneration;
            transition = ++_transition;

            // 关键：区分“真正播完”与“弱网断流导致提前 EOF”。位置查询失败时不据此判定断流。
            long posBytes = BassMix.ChannelGetPosition(channel, PositionFlags.Bytes);
            double posSec = posBytes >= 0 ? Bass.ChannelBytes2Seconds(channel, posBytes) : 0;
            bool isPrematureNetworkDrop = !_currentIsLocalFile
                && posBytes >= 0 && posSec >= 0 && _currentDurationSec > 10.0
                && posSec < (_currentDurationSec - 3.5);

            if (isPrematureNetworkDrop)
            {
                droppedTrack = _currentTrack;
                droppedPosSec = Math.Max(0, posSec);
                _currentHandle = 0;
                _currentTrack = null;
                _currentDurationSec = 0;
                _currentIsLocalFile = false;
                _isPlaying = false;
            }
            else
            {
                finishedTrack = _currentTrack;
                finishedSecs = (int)Math.Max(0, _currentDurationSec);

                int invalidNext = DetachInvalidPreloadLocked();
                if (invalidNext != 0) Bass.StreamFree(invalidNext);
                if (_nextHandle != 0 && _nextTrack != null)
                {
                    var nextT = _nextTrack;
                    double nextD = _nextDurationSec;
                    bool nextLocal = _nextIsLocalFile;
                    int nextH = TakePreloadLocked();

                    // 关键：在同一个 Mixtime 回调里将下一首直接拼进混音器！
                    // 严禁调用 ChannelSetPosition(_mixer, 0) 以免丢弃当前曲目最后几十毫秒的缓冲尾部！
                    var flags = BassFlags.MixerChanNoRampin | BassFlags.AutoFree;
                    if (!_playWhenReady) flags |= BassFlags.MixerChanPause;
                    if (BassMix.MixerAddChannel(_mixer, nextH, flags))
                    {
                        BassMix.ChannelSetSync(nextH, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
                        _currentHandle = nextH;
                        _currentTrack = nextT;
                        _currentDurationSec = nextD;
                        _currentIsLocalFile = nextLocal;
                        _isPlaying = _playWhenReady;
                        promotedTrack = nextT;
                    }
                    else
                    {
                        Bass.StreamFree(nextH);
                        _currentHandle = 0;
                        _currentTrack = null;
                        _currentDurationSec = 0;
                        _currentIsLocalFile = false;
                        _isPlaying = false;
                    }
                }
                else
                {
                    _currentHandle = 0;
                    _currentTrack = null;
                    _currentDurationSec = 0;
                    _currentIsLocalFile = false;
                    _isPlaying = false;
                }
            }
        }

        // 所有 UI 事件投递到线程池，绝不阻塞原生音频混音线程
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // 未传服务代次的调用者没有 Dispatcher 校验，沿用引擎自身的过期事件保护。
            if (_disposed || (playbackGeneration == 0 && (engineGeneration != PlaybackGeneration || !IsCurrentTransition(transition)))) return;
            if (droppedTrack != null)
            {
                DiagnosticLogger.Warn("BASS", $"Premature network drop at {droppedPosSec:F1}s: {droppedTrack.Name}");
                var resumePosition = TimeSpan.FromSeconds(droppedPosSec);
                StreamStalledOrDroppedForPlayback?.Invoke(droppedTrack, resumePosition, playbackGeneration, transition);
                StreamStalledOrDropped?.Invoke(droppedTrack, resumePosition);
                return;
            }

            if (finishedTrack != null)
                TrackFinished?.Invoke(finishedTrack, finishedSecs);

            if (promotedTrack != null)
            {
                DiagnosticLogger.Info("BASS", $"Gapless mixtime spliced -> {promotedTrack.Name}");
                GaplessAdvancedForPlayback?.Invoke(promotedTrack, playbackGeneration, transition);
                GaplessAdvanced?.Invoke(promotedTrack);
            }
            else if (finishedTrack != null)
            {
                TrackEndedForPlayback?.Invoke(finishedTrack, playbackGeneration, transition);
                TrackEndedWithoutNext?.Invoke(finishedTrack);
            }
        });
    }

    internal void SetPlaybackIntent(bool playWhenReady)
    {
        lock (_lock) _playWhenReady = playWhenReady;
    }

    public void Pause()
    {
        lock (_lock)
        {
            _playWhenReady = false;
            _isPlaying = false;
            if (_currentHandle != 0)
                BassMix.ChannelFlags(_currentHandle, BassFlags.MixerChanPause, BassFlags.MixerChanPause);
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            _playWhenReady = true;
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
            Interlocked.Increment(ref _playGeneration);
            ++_transition;
            _playWhenReady = false;
            _isPlaying = false;
            oldCur = _currentHandle;
            _currentHandle = 0;
            _currentTrack = null;
            _currentDurationSec = 0;
            _currentIsLocalFile = false;
            if (oldCur != 0)
                BassMix.MixerRemoveChannel(oldCur);
            if (_mixer != 0)
                Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
        }
        if (oldCur != 0)
            _ = Task.Run(() => Bass.StreamFree(oldCur));
    }

    private int DetachInvalidPreloadLocked() =>
        _nextHandle != 0 && _nextIsValid?.Invoke() == false ? TakePreloadLocked() : 0;

    private int TakePreloadLocked()
    {
        int handle = _nextHandle;
        _nextHandle = 0;
        _nextTrack = null;
        _nextDurationSec = 0;
        _nextUrl = null;
        _nextIsValid = null;
        _nextIsLocalFile = false;
        return handle;
    }

    public bool ClearInvalidPreload()
    {
        int stale;
        lock (_lock) stale = DetachInvalidPreloadLocked();
        if (stale != 0) _ = Task.Run(() => Bass.StreamFree(stale));
        return stale != 0;
    }

    public void ClearPreload(TrackItem? preserveTrack = null)
    {
        int oldNext;
        lock (_lock)
        {
            ++_preloadGeneration;
            if (preserveTrack != null && _nextHandle != 0 && SameTrack(_nextTrack, preserveTrack) && _nextIsValid?.Invoke() != false)
                return;
            oldNext = TakePreloadLocked();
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

    public bool TryGetSpectrum(float[] fft128)
    {
        int m = _mixer;
        if (m == 0 || fft128 == null || fft128.Length < 128)
            return false;
        try
        {
            return Bass.ChannelGetData(m, fft128, (int)DataFlags.FFT256) > 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _isPlaying = false;
            if (_currentHandle != 0) { try { Bass.StreamFree(_currentHandle); } catch { } _currentHandle = 0; }
            if (_nextHandle != 0) { try { Bass.StreamFree(_nextHandle); } catch { } _nextHandle = 0; }
            if (_mixer != 0) { try { Bass.StreamFree(_mixer); } catch { } _mixer = 0; }
            if (_flacPlugin != 0) { try { Bass.PluginFree(_flacPlugin); } catch { } _flacPlugin = 0; }
            if (_initialized) { try { Bass.Free(); } catch { } _initialized = false; }
        }
    }
}
