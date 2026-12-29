using System.IO;
using CloudLitePlayer.Models;
using ManagedBass;
using ManagedBass.Mix;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace CloudLitePlayer.Services;

/// <summary>
/// 基于 BASS + BASSmix + BASSFLAC + WASAPI 独占的高解析真·无缝连播（Gapless Playback）引擎：
/// - 共享模式：自动对齐 Windows 声卡原生采样率（44.1k / 48k / 96k / 192kHz Float32），消除硬编码 48kHz 二次重采样；
/// - 独占模式：基于 Windows Core Audio WASAPI Exclusive 绕过系统混音器与限幅器，优先匹配歌曲采样率；
/// - 64 点 Sinc 高精度重采样（SRCQuality = 4）+ 64 位双精度浮点 10 段参数均衡器（关闭时 Bit-Perfect 直通）；
/// - 同采样率双解码句柄拼接、热切换输出设备、弱网断点检测与频谱海浪。
/// </summary>
public readonly record struct AudioOutputDevice(int Index, string Name, bool IsDefault, bool IsCurrent);

public readonly record struct AudioEngineStatus(
    bool IsExclusiveActive,
    bool IsExclusiveRequested,
    int OutputSampleRate,
    int OutputBitDepth,
    bool OutputIsFloat,
    int TrackSampleRate,
    bool EqEnabled,
    bool EqActive,
    SpatialAudioMode SpatialMode,
    bool LoudnessNormEnabled,
    string DeviceName,
    double? AppliedLoudnessDb = null,
    string? LoudnessSource = null, bool VolumeAdjusted = false)
{
    public bool AnyDspActive => EqActive || SpatialMode != SpatialAudioMode.Off || LoudnessNormEnabled;

    public string FormatSummary()
    {
        string mode = IsExclusiveActive ? "WASAPI 独占" : "WASAPI 共享";
        string rate = OutputSampleRate > 0 ? $"{OutputSampleRate / 1000.0:0.#} kHz" : "待初始化";
        string fmt = OutputIsFloat ? "Float32" : $"{OutputBitDepth}-bit PCM";
        string src = TrackSampleRate <= 0 || OutputSampleRate <= 0 ? "待确认采样率"
            : OutputSampleRate == TrackSampleRate ? "原生采样率" : "高精度重采样";

        var fx = new List<string>(3);
        if (SpatialMode != SpatialAudioMode.Off)
            fx.Add(AudioSpatialDsp.GetModeShortTag(SpatialMode));
        if (EqActive)
            fx.Add("64位 EQ");
        if (LoudnessNormEnabled)
        {
            if (AppliedLoudnessDb is { } db && !string.IsNullOrWhiteSpace(LoudnessSource))
                fx.Add($"响度平衡 ({(db >= 0 ? "+" : "")}{db:0.0} dB · {LoudnessSource})");
            else
                fx.Add("响度平衡");
        }
        if (VolumeAdjusted) fx.Add("软件音量调整");
        if (IsExclusiveActive && !OutputIsFloat && OutputBitDepth == 16) fx.Add("16 位抖动");
        string fxText = fx.Count > 0 ? string.Join(" + ", fx) : "音效关闭";

        string trackInfo = TrackSampleRate > 0 ? $" · 曲目 {TrackSampleRate / 1000.0:0.#} kHz" : string.Empty;
        return $"{mode} · {rate} {fmt} · {src} · {fxText}{trackInfo}";
    }
}

public sealed class BassGaplessEngine : IDisposable
{
    public const int FallbackSampleRate = 48000;
    public const int OutputChannels = 2;

    private sealed class DefaultDeviceNotificationClient(Action onRenderDefaultChanged) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
                onRenderDefaultChanged();
        }
    }

    private readonly object _lock = new();
    private readonly SyncProcedure _mixtimeEndProc;
    private readonly DSPProcedure _eqDspProc;
    private readonly DSPProcedure _spatialDspProc;
    private readonly AudioEqualizerDsp _eq = new();
    private readonly AudioSpatialDsp _spatial = new();
    private readonly WasapiExclusiveSink _exclusiveSink = new();
    private MMDeviceEnumerator? _deviceEnumerator;
    private DefaultDeviceNotificationClient? _notificationClient;

    private bool _decodeDeviceInitialized;
    private bool _sharedDeviceInitialized;
    private bool _initialized;
    private int _flacPlugin;
    private int _mixer;
    private int _eqDspHandle;
    private int _spatialDspHandle;
    private int _activeDeviceIndex = -1;
    private string _preferredDeviceName = string.Empty;
    private string _activeDeviceName = "系统默认输出设备";
    private string _activeEndpointId = string.Empty;

    private bool _exclusiveRequested;
    private bool _exclusiveActive;
    private int _activeSampleRate = FallbackSampleRate;
    private int _activeBitDepth = 32;
    private bool _activeIsFloat = true;
    private int _currentTrackSampleRate;

    private int _currentHandle;
    private TrackItem? _currentTrack;
    private double _currentDurationSec;
    private bool _currentIsLocalFile;
    private double? _currentReplayGainDb;
    private double? _currentReplayPeak;
    private string? _currentReplaySource;

    private int _nextHandle;
    private TrackItem? _nextTrack;
    private double _nextDurationSec;
    private string? _nextUrl;
    private Func<bool>? _nextIsValid;
    private long _preloadGeneration;
    private long _currentGeneration;
    private long _transition;
    private bool _playWhenReady;
    private bool _nextIsLocalFile;
    private double? _nextReplayGainDb;
    private double? _nextReplayPeak;
    private string? _nextReplaySource;
    private readonly Dictionary<string, (double GainDb, double Peak)> _localGainCache = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _isPlaying;
    private volatile bool _isMuted;
    private volatile float _volume = 0.75f;
    private bool _disposed;

    public event Action<TrackItem>? GaplessAdvanced;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<TrackItem>? TrackEndedWithoutNext;
    public event Action<TrackItem, TimeSpan>? StreamStalledOrDropped;
    public event Action<TrackItem, string, string>? PlaybackFailed;
    public event Action? OutputStatusChanged;
    public event Action<string>? ExclusiveFallbackNotice;
    public event Action? DefaultOutputDeviceChanged;
    internal event Action<TrackItem, long, long>? GaplessAdvancedForPlayback;
    internal event Action<TrackItem, long, long, bool>? TrackEndedForPlayback;
    private TrackItem? _pauseAtEnd;

    internal void PauseAtEndOf(TrackItem? track)
    {
        lock (_lock) _pauseAtEnd = track;
    }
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
        _eqDspProc = _eq.ProcessBassDsp;
        _spatialDspProc = _spatial.ProcessBassDsp;
        TryRegisterDeviceNotification();
    }

    private void TryRegisterDeviceNotification()
    {
        try
        {
            _deviceEnumerator = new MMDeviceEnumerator();
            _notificationClient = new DefaultDeviceNotificationClient(() =>
            {
                if (_disposed) return;
                var handler = DefaultOutputDeviceChanged;
                if (handler != null)
                    ThreadPool.QueueUserWorkItem(_ => { try { if (!_disposed) handler(); } catch { } });
            });
            _deviceEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("WASAPI", $"Failed to register default device notification: {ex.Message}");
            UnregisterDeviceNotification();
        }
    }

    private void UnregisterDeviceNotification()
    {
        var enumerator = _deviceEnumerator;
        var client = _notificationClient;
        _deviceEnumerator = null;
        _notificationClient = null;
        if (enumerator != null)
        {
            if (client != null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(client); } catch { }
            }
            try { enumerator.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 人耳对数感知音量曲线：低音量区（5%~25%）极其细腻平滑，100% 时严格等于 1.0f（独占模式下零乘法 Bit-Perfect）。
    /// </summary>
    public static float ToPerceptualGain(float linear)
    {
        if (linear <= 0.0001f) return 0f;
        if (linear >= 0.9999f) return 1f;
        return (float)Math.Pow(linear, 1.85);
    }

    public double Volume
    {
        get => _volume;
        set
        {
            bool wasUnity = _volume == 1f;
            _volume = (float)Math.Clamp(value, 0.0, 1.0);
            ApplyMixerVolume();
            if (wasUnity != (_volume == 1f) && !_isMuted) NotifyStatusChanged();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            bool changed = _isMuted != value;
            _isMuted = value;
            ApplyMixerVolume();
            if (changed && _volume == 1f) NotifyStatusChanged();
        }
    }

    public bool IsPlaying => _isPlaying;
    public bool IsExclusiveModeRequested { get { lock (_lock) return _exclusiveRequested; } }
    public bool IsExclusiveModeActive { get { lock (_lock) return _exclusiveActive; } }
    public bool CurrentIsLocalFile
    {
        get { lock (_lock) return _currentIsLocalFile; }
    }

    internal bool IsCurrentTransition(long transition)
    {
        lock (_lock) return !_disposed && transition == _transition;
    }

    public AudioEngineStatus GetStatus()
    {
        lock (_lock)
        {
            var activeSpatial = _spatial.Mode != SpatialAudioMode.Off &&
                                (_spatial.Depth > 0.005 || (_spatial.Mode == SpatialAudioMode.Wide3D && _spatial.Clarity > 0.005))
                ? _spatial.Mode
                : SpatialAudioMode.Off;
            _spatial.GetAppliedLoudnessInfo(out double? appliedDb, out string? loudnessSrc);
            return new AudioEngineStatus(
                _exclusiveActive,
                _exclusiveRequested,
                _activeSampleRate,
                _activeBitDepth,
                _activeIsFloat,
                _currentTrackSampleRate,
                _eq.Enabled,
                !_eq.IsBypass,
                activeSpatial,
                _spatial.LoudnessNormEnabled,
                _activeDeviceName,
                appliedDb,
                loudnessSrc, _isMuted || _volume < 1f);
        }
    }

    public void ConfigureEqualizer(bool enabled, IReadOnlyList<double>? bandsDb)
    {
        lock (_lock)
        {
            _eq.Configure(enabled, bandsDb, _activeSampleRate);
            _spatial.SetEqualizerCurve(_eq.IsBypass ? null : _eq.GetBandsCopy());
        }
        NotifyStatusChanged();
    }

    public void ConfigureSpatialAndLoudness(SpatialAudioMode mode, double orbitSpeed, double depth, bool loudnessNorm, double clarity = 0.65)
    {
        lock (_lock)
        {
            _spatial.Configure(mode, orbitSpeed, depth, loudnessNorm, _activeSampleRate, clarity);
        }
        NotifyStatusChanged();
    }

    public void SetExclusiveModePreference(bool enabled)
    {
        lock (_lock)
            _exclusiveRequested = enabled;
    }

    public bool SetExclusiveMode(bool enabled, out string? error)
    {
        error = null;
        lock (_lock)
        {
            if (_disposed) return false;
            _exclusiveRequested = enabled;
            if (!_initialized)
            {
                NotifyStatusChanged();
                return true;
            }

            if (enabled == _exclusiveActive)
            {
                NotifyStatusChanged();
                return true;
            }

            bool ok = enabled
                ? SwitchToExclusiveLocked(_currentTrackSampleRate > 0 ? _currentTrackSampleRate : _activeSampleRate, out error)
                : SwitchToSharedLocked(out error);

            if (!ok && enabled)
            {
                _exclusiveRequested = false;
                SwitchToSharedLocked(out _);
            }

            NotifyStatusChanged();
            return ok;
        }
    }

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

    // 保留上游按 ID 查询的接口；内部路径使用 Source + Id 的强身份版本。
    public bool HasPreloaded(long trackId)
    {
        lock (_lock)
            return _nextHandle != 0 && _nextTrack?.Id == trackId && _nextIsValid?.Invoke() != false;
    }

    public bool HasPreloaded(TrackItem track)
    {
        lock (_lock)
        {
            return _nextHandle != 0 && SameTrack(_nextTrack, track) && _nextIsValid?.Invoke() != false;
        }
    }

    public bool HasLoadedTrack(long trackId)
    {
        lock (_lock)
            return _currentHandle != 0 && _currentTrack?.Id == trackId;
    }

    public bool HasLoadedTrack(TrackItem track)
    {
        lock (_lock)
        {
            return _currentHandle != 0 && SameTrack(_currentTrack, track);
        }
    }

    private static bool SameTrack(TrackItem? left, TrackItem right) =>
        left != null && (ReferenceEquals(left, right) ||
            (left.Source == MusicSource.Local && right.Source == MusicSource.Local
                ? string.Equals(left.ExternalId ?? "", right.ExternalId ?? "", StringComparison.OrdinalIgnoreCase)
                : TrackKey.From(left) == TrackKey.From(right)));

    private void NotifyStatusChanged()
    {
        var handler = OutputStatusChanged;
        if (handler != null)
            ThreadPool.QueueUserWorkItem(_ => { try { if (!_disposed) handler(); } catch { } });
    }

    private void EnsureDecodeDeviceLocked()
    {
        if (_decodeDeviceInitialized) return;

        // 高解析全局管线参数：全 32-bit 浮点 DSP + 64 点 Sinc 高阶重采样
        Bass.Configure(Configuration.FloatDSP, true);
        Bass.Configure(Configuration.SRCQuality, 4);
        Bass.Configure(Configuration.NetBufferLength, 15000);
        Bass.Configure(Configuration.NetPreBuffer, 10);
        Bass.Configure(Configuration.NetReadTimeOut, 30000);
        Bass.Configure(Configuration.NetTimeOut, 15000);
        Bass.NetAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
        Bass.Configure(Configuration.UpdatePeriod, 15);
        Bass.Configure(Configuration.PlaybackBufferLength, 120);

        // 始终初始化 0 号「无声解码设备」：所有 Decode 解码流均承载于 0 号设备，
        // 切换硬件设备或进出 WASAPI 独占模式时绝不中断/销毁已打开的解码流与预加载句柄！
        if (!Bass.Init(0, FallbackSampleRate, DeviceInitFlags.Default) && Bass.LastError != Errors.Already)
        {
            DiagnosticLogger.Warn("BASS", $"No-sound decode device init returned {Bass.LastError}");
        }

        // 加载官方 bassflac.dll 插件（原生无损 FLAC 解码）
        if (_flacPlugin == 0)
        {
            _flacPlugin = Bass.PluginLoad("bassflac.dll");
            if (_flacPlugin == 0)
            {
                string flacPath = Path.Combine(AppContext.BaseDirectory, "bassflac.dll");
                if (File.Exists(flacPath))
                    _flacPlugin = Bass.PluginLoad(flacPath);
            }
            DiagnosticLogger.Info("BASS", $"Loaded bassflac.dll (handle={_flacPlugin})");
        }

        _decodeDeviceInitialized = true;
    }

    private bool EnsureInitialized()
    {
        if (_initialized) return true;
        if (_disposed) return false;

        try
        {
            EnsureDecodeDeviceLocked();

            if (_exclusiveRequested)
            {
                int targetRate = _currentTrackSampleRate > 0 ? _currentTrackSampleRate : FallbackSampleRate;
                if (SwitchToExclusiveLocked(targetRate, out string? exErr))
                {
                    _initialized = true;
                    NotifyStatusChanged();
                    return true;
                }

                DiagnosticLogger.Warn("WASAPI", $"Exclusive startup failed, falling back to shared: {exErr}");
                _exclusiveRequested = false;
                if (!string.IsNullOrEmpty(exErr))
                {
                    var notice = ExclusiveFallbackNotice;
                    if (notice != null) ThreadPool.QueueUserWorkItem(_ => { try { notice(exErr); } catch { } });
                }
            }

            if (!SwitchToSharedLocked(out string? sharedErr))
            {
                DiagnosticLogger.Error("BASS", $"Shared init failed: {sharedErr}");
                return false;
            }

            _initialized = true;
            DiagnosticLogger.Info("BASS",
                $"Engine initialized | BASS={Bass.Version} | Mixer={_mixer} | Rate={_activeSampleRate}Hz | SRC=64pt");
            NotifyStatusChanged();
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("BASS", "EnsureInitialized exception", ex);
            return false;
        }
    }

    private void DetachMixerAndFreeLocked(out bool hadCurrent)
    {
        if (_currentHandle != 0)
        {
            // 先清除 AutoFree 再移除，确保切换输出设备或进出独占模式时绝不会销毁正在播放的解码句柄！
            try { BassMix.ChannelFlags(_currentHandle, 0, BassFlags.AutoFree); } catch { }
            try { BassMix.MixerRemoveChannel(_currentHandle); } catch { }
            if (!Bass.ChannelGetInfo(_currentHandle, out _))
            {
                _currentHandle = 0;
                _isPlaying = false;
            }
        }
        hadCurrent = _currentHandle != 0;
        if (_mixer != 0)
        {
            if (_eqDspHandle != 0)
            {
                try { Bass.ChannelRemoveDSP(_mixer, _eqDspHandle); } catch { }
                _eqDspHandle = 0;
            }
            if (_spatialDspHandle != 0)
            {
                try { Bass.ChannelRemoveDSP(_mixer, _spatialDspHandle); } catch { }
                _spatialDspHandle = 0;
            }
            try { Bass.ChannelStop(_mixer); } catch { }
            try { Bass.StreamFree(_mixer); } catch { }
            _mixer = 0;
        }
    }

    private bool ReattachCurrentToMixerLocked()
    {
        if (_currentHandle == 0 || _mixer == 0) return false;

        var flags = BassFlags.MixerChanNoRampin;
        if (!_playWhenReady)
            flags |= BassFlags.MixerChanPause;

        Bass.ChannelSetAttribute(_currentHandle, ChannelAttribute.SampleRateConversion, 4);
        if (!BassMix.MixerAddChannel(_mixer, _currentHandle, flags)) return false;
        BassMix.ChannelSetSync(_currentHandle, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
        _isPlaying = _playWhenReady;
        return true;
    }

    private void ReleaseSharedHardwareDeviceLocked()
    {
        if (!_sharedDeviceInitialized || _activeDeviceIndex <= 0)
            return;

        try
        {
            Bass.CurrentDevice = _activeDeviceIndex;
            Bass.Free();
        }
        catch { }

        _sharedDeviceInitialized = false;
        _activeDeviceIndex = -1;
    }

    private bool SwitchToSharedLocked(out string? error)
    {
        error = null;
        EnsureDecodeDeviceLocked();

        // 1) 先释放独占 sink，避免共享初始化被独占占用
        _exclusiveSink.Stop();
        _exclusiveActive = false;

        DetachMixerAndFreeLocked(out bool hadCurrent);

        int initDevice = ResolveDeviceIndexByName(_preferredDeviceName);
        if (initDevice < 0)
            initDevice = FindSystemDefaultDeviceIndex();

        if (!Bass.Init(initDevice, FallbackSampleRate, DeviceInitFlags.Frequency))
        {
            var err = Bass.LastError;
            if (err != Errors.Already)
            {
                if (initDevice != -1 && (Bass.Init(-1, FallbackSampleRate, DeviceInitFlags.Frequency) || Bass.LastError == Errors.Already))
                {
                    DiagnosticLogger.Warn("BASS", $"Preferred device '{_preferredDeviceName}' failed ({err}), fell back to default.");
                    initDevice = Bass.CurrentDevice;
                }
                else
                {
                    error = $"共享设备初始化失败 ({err})";
                    return false;
                }
            }
        }

        _activeDeviceIndex = Bass.CurrentDevice;
        _sharedDeviceInitialized = _activeDeviceIndex > 0;
        _activeDeviceName = ResolveDeviceFriendlyName(_activeDeviceIndex, _preferredDeviceName);
        _activeEndpointId = ResolveCoreAudioEndpointId(_preferredDeviceName);

        // 读取 Windows 音频设备的真实原生混音采样率（如 44.1k / 48k / 96k / 192kHz），避免二次重采样与 Hi-Res 被降频
        int nativeRate = FallbackSampleRate;
        if (Bass.GetInfo(out var bassInfo) && bassInfo.SampleRate is >= 44100 and <= 384000)
            nativeRate = bassInfo.SampleRate;

        _activeSampleRate = nativeRate;
        _activeBitDepth = 32;
        _activeIsFloat = true;

        Bass.CurrentDevice = _activeDeviceIndex;
        _mixer = BassMix.CreateMixerStream(nativeRate, OutputChannels, BassFlags.Float | BassFlags.MixerNonStop);
        if (_mixer == 0)
        {
            error = $"CreateMixerStream 失败 ({Bass.LastError})";
            return false;
        }

        _eq.UpdateSampleRate(nativeRate);
        _eqDspHandle = Bass.ChannelSetDSP(_mixer, _eqDspProc, IntPtr.Zero, 10);
        _spatial.UpdateSampleRate(nativeRate);
        _spatialDspHandle = Bass.ChannelSetDSP(_mixer, _spatialDspProc, IntPtr.Zero, 5);

        ApplyMixerVolume();
        if (!Bass.ChannelPlay(_mixer, false))
        {
            error = $"Mixer ChannelPlay 失败 ({Bass.LastError})";
            return false;
        }

        if (hadCurrent && !ReattachCurrentToMixerLocked())
        {
            DiagnosticLogger.Warn("BASS", $"Shared reattach current failed ({Bass.LastError}); clearing stale handle while keeping mixer running.");
            _currentHandle = 0;
            _isPlaying = false;
        }

        DiagnosticLogger.Info("BASS",
            $"Shared mode active: {_activeDeviceName} | {nativeRate}Hz Float32 | SRC=64pt");
        return true;
    }

    private bool SwitchToExclusiveLocked(int requestedRate, out string? error)
    {
        error = null;
        EnsureDecodeDeviceLocked();

        // 1) 拆掉旧混音器并彻底释放 BASS 共享设备句柄，确保 WASAPI 独占不会撞上 AUDCLNT_E_DEVICE_IN_USE
        _exclusiveSink.Stop();
        DetachMixerAndFreeLocked(out bool hadCurrent);
        ReleaseSharedHardwareDeviceLocked();

        int targetRate = requestedRate is >= 44100 and <= 384000 ? requestedRate : FallbackSampleRate;

        // 2) 先启动 WASAPI 独占探测并打开设备，获取硬件真实协商出的采样率与位深
        int localMixer = 0;
        if (!_exclusiveSink.TryStart(
                _preferredDeviceName,
                targetRate,
                () => Volatile.Read(ref _mixer),
                () => _isMuted ? 0f : ToPerceptualGain(_volume),
                out error))
        {
            _exclusiveActive = false;
            return false;
        }

        int negotiatedRate = _exclusiveSink.SampleRate > 0 ? _exclusiveSink.SampleRate : targetRate;

        // 3) 在 0 号无声解码设备上创建匹配硬件采样率的 Float32 解码混音器
        Bass.CurrentDevice = 0;
        localMixer = BassMix.CreateMixerStream(negotiatedRate, OutputChannels, BassFlags.Decode | BassFlags.Float | BassFlags.MixerNonStop);
        if (localMixer == 0)
        {
            error = $"独占混音器创建失败 ({Bass.LastError})";
            _exclusiveSink.Stop();
            _exclusiveActive = false;
            return false;
        }

        _activeSampleRate = negotiatedRate;
        _activeBitDepth = _exclusiveSink.BitDepth;
        _activeIsFloat = _exclusiveSink.IsFloat;
        _activeDeviceName = _exclusiveSink.DeviceName;
        _activeEndpointId = _exclusiveSink.ActiveEndpointId ?? ResolveCoreAudioEndpointId(_preferredDeviceName);
        _exclusiveActive = true;

        _eq.UpdateSampleRate(negotiatedRate);
        _eqDspHandle = Bass.ChannelSetDSP(localMixer, _eqDspProc, IntPtr.Zero, 10);
        _spatial.UpdateSampleRate(negotiatedRate);
        _spatialDspHandle = Bass.ChannelSetDSP(localMixer, _spatialDspProc, IntPtr.Zero, 5);

        Volatile.Write(ref _mixer, localMixer);
        if (hadCurrent && !ReattachCurrentToMixerLocked())
        {
            DiagnosticLogger.Warn("WASAPI", $"Exclusive reattach current failed ({Bass.LastError}); clearing stale handle while keeping exclusive active.");
            _currentHandle = 0;
            _isPlaying = false;
        }

        return true;
    }

    private static string ResolveDeviceFriendlyName(int deviceIndex, string fallbackPreferred)
    {
        if (deviceIndex > 0 && Bass.GetDeviceInfo(deviceIndex, out var info) && !string.IsNullOrWhiteSpace(info.Name))
            return info.Name.Trim();
        return string.IsNullOrWhiteSpace(fallbackPreferred) ? "系统默认输出设备" : fallbackPreferred;
    }

    public void SetPreferredOutputDevice(string? deviceName)
    {
        lock (_lock)
            _preferredDeviceName = deviceName?.Trim() ?? string.Empty;
    }

    public string GetEffectiveDeviceName()
    {
        lock (_lock)
        {
            if (_initialized && !string.IsNullOrWhiteSpace(_activeDeviceName) &&
                !string.Equals(_activeDeviceName, "系统默认输出设备", StringComparison.Ordinal))
            {
                return _activeDeviceName;
            }
            if (!string.IsNullOrWhiteSpace(_preferredDeviceName))
                return _preferredDeviceName;
        }
        try
        {
            var devices = GetOutputDevices();
            var defaultDev = devices.FirstOrDefault(d => d.Index > 0 && d.IsDefault);
            if (!string.IsNullOrWhiteSpace(defaultDev.Name))
                return defaultDev.Name;
        }
        catch { }
        return string.Empty;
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
            if (!_initialized)
                return true;

            string targetEndpointId = ResolveCoreAudioEndpointId(_preferredDeviceName);

            if (_exclusiveActive)
            {
                if (!_exclusiveRequested)
                {
                    bool sharedOk = SwitchToSharedLocked(out _);
                    NotifyStatusChanged();
                    return sharedOk;
                }
                // 单/双屏切换时 Windows HDMI/DP 音频重枚举会误触默认设备通知：若真实 CoreAudio 硬件端点未变且独占仍在运行，零中断放行
                if (deviceIndex < 0 && _exclusiveSink.IsRunning &&
                    !string.IsNullOrEmpty(targetEndpointId) &&
                    string.Equals(targetEndpointId, _exclusiveSink.ActiveEndpointId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                int targetRate = _currentTrackSampleRate > 0 ? _currentTrackSampleRate : _activeSampleRate;
                if (SwitchToExclusiveLocked(targetRate, out string? exErr))
                {
                    NotifyStatusChanged();
                    return true;
                }

                DiagnosticLogger.Warn("WASAPI", $"Exclusive switch to '{_preferredDeviceName}' failed ({exErr}), falling back to shared.");
                _exclusiveRequested = false;
                if (!string.IsNullOrEmpty(exErr))
                {
                    var notice = ExclusiveFallbackNotice;
                    if (notice != null) ThreadPool.QueueUserWorkItem(_ => { try { notice(exErr); } catch { } });
                }
                bool fallbackOk = SwitchToSharedLocked(out _);
                NotifyStatusChanged();
                return fallbackOk;
            }

            // 共享模式防误切：单/双屏切换可能导致 BASS 设备编号重排，优先按 CoreAudio 真实硬件端点 ID 判定，
            // 只要物理输出设备未变且混音器正常运行，绝不释放重建 BASS，彻底消除切屏停顿。
            bool mixerHealthy = _mixer != 0 && Bass.ChannelIsActive(_mixer) != PlaybackState.Stopped;
            if (deviceIndex < 0 && mixerHealthy &&
                !string.IsNullOrEmpty(targetEndpointId) &&
                string.Equals(targetEndpointId, _activeEndpointId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            int concreteIndex = deviceIndex;
            if (concreteIndex < 0)
            {
                concreteIndex = FindSystemDefaultDeviceIndex();
                if (concreteIndex <= 0)
                    return false;
            }

            if (concreteIndex == _activeDeviceIndex && mixerHealthy)
                return true;

            if (deviceIndex < 0 && mixerHealthy &&
                Bass.GetDeviceInfo(concreteIndex, out var targetInfo) &&
                !string.IsNullOrWhiteSpace(targetInfo.Name) &&
                string.Equals(targetInfo.Name.Trim(), _activeDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                _activeDeviceIndex = concreteIndex;
                if (!string.IsNullOrEmpty(targetEndpointId)) _activeEndpointId = targetEndpointId;
                return true;
            }

            try
            {
                // 切设备时重新按新设备的原生采样率重建混音器（例如从 48k 笔记本扬声器切换到 192k USB DAC）
                ReleaseSharedHardwareDeviceLocked();
                bool ok = SwitchToSharedLocked(out string? err);
                if (!ok)
                {
                    DiagnosticLogger.Error("BASS", $"SwitchOutputDevice failed: {err}");
                    return false;
                }
                NotifyStatusChanged();
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("BASS", "SwitchOutputDevice exception", ex);
                return false;
            }
        }
    }

    private static string ResolveCoreAudioEndpointId(string? preferredName)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                string target = preferredName.Trim();
                foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    using (d)
                    {
                        if (string.Equals(d.FriendlyName?.Trim(), target, StringComparison.OrdinalIgnoreCase))
                            return d.ID ?? string.Empty;
                    }
                }
            }
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return def?.ID ?? string.Empty;
        }
        catch
        {
            return string.Empty;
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
        if (_exclusiveActive)
            return; // 独占模式音量由 WasapiExclusiveSink 内部平滑应用（100% 时零乘法 Bit-Perfect）
        int m = _mixer;
        if (m != 0)
            Bass.ChannelSetAttribute(m, ChannelAttribute.Volume, _isMuted ? 0f : ToPerceptualGain(_volume));
    }

    private int CreateDecodeStream(TrackItem track, string url, bool isLocalFile, out double durationSec, out Errors lastErr)
    {
        durationSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0;
        lastErr = Errors.OK;

        // 强制在 0 号无声解码设备上打开解码流，与物理播放设备解耦
        Bass.CurrentDevice = 0;

        int handle;
        if (isLocalFile)
        {
            handle = Bass.CreateStream(url, 0, 0, BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
        }
        else
        {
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

        // 强制 64 点 Sinc 高精度重采样
        Bass.ChannelSetAttribute(handle, ChannelAttribute.SampleRateConversion, 4);

        long lenBytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
        if (lenBytes > 0)
        {
            double sec = Bass.ChannelBytes2Seconds(handle, lenBytes);
            if (sec > 0) durationSec = sec;
        }
        return handle;
    }

    /// <summary>
    /// 在 0 号无声解码设备上快速抽样扫描本地音频文件的整曲感知响度（14 段 180Hz 高通 RMS + 峰值），
    /// 结果按「路径 + LastWriteTimeUtc」缓存，换算至 -18 LUFS 口径供 AudioSpatialDsp 目标 -14 LUFS 统一拉齐。
    /// </summary>
    private (double GainDb, double Peak)? ScanLocalFileLoudness(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            var fi = new FileInfo(filePath);
            string cacheKey = $"{fi.FullName}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_localGainCache)
            {
                if (_localGainCache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }

            int handle = 0;
            try
            {
                Bass.CurrentDevice = 0;
                handle = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode | BassFlags.Float);
                if (handle == 0) return null;
                if (!Bass.ChannelGetInfo(handle, out var info) || info.Frequency <= 0 || info.Channels <= 0)
                    return null;
                long totalBytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
                double durationSec = totalBytes > 0 ? Bass.ChannelBytes2Seconds(handle, totalBytes) : 0;
                if (durationSec <= 0.5) return null;

                const int segments = 14;
                int channels = info.Channels;
                int fs = info.Frequency;
                int windowFrames = Math.Max(2048, (int)(fs * 0.25));
                var buf = new float[windowFrames * channels];
                double hpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 180.0 / fs);

                double sumEnergy = 0;
                long totalActive = 0;
                double maxPeak = 0;

                for (int s = 0; s < segments; s++)
                {
                    double frac = (s + 0.5) / segments;
                    double targetSec = durationSec * (0.04 + 0.92 * frac);
                    long bytePos = Bass.ChannelSeconds2Bytes(handle, targetSec);
                    if (bytePos < 0 || !Bass.ChannelSetPosition(handle, bytePos, PositionFlags.Bytes))
                        continue;

                    int readBytes = Bass.ChannelGetData(handle, buf, buf.Length * sizeof(float));
                    if (readBytes <= 0) continue;
                    int floatsRead = Math.Min(buf.Length, readBytes / sizeof(float));
                    int framesRead = floatsRead / channels;
                    double hpL = 0, hpR = 0;
                    for (int f = 0; f < framesRead; f++)
                    {
                        int baseIdx = f * channels;
                        double l = buf[baseIdx];
                        double r = channels > 1 ? buf[baseIdx + 1] : l;
                        double absMax = Math.Max(Math.Abs(l), Math.Abs(r));
                        if (absMax > maxPeak) maxPeak = absMax;

                        hpL += hpAlpha * (l - hpL);
                        hpR += hpAlpha * (r - hpR);
                        double dl = l - hpL;
                        double dr = r - hpR;
                        double energy = 0.5 * (dl * dl + dr * dr);
                        if (energy > 1e-4)
                        {
                            sumEnergy += energy;
                            totalActive++;
                        }
                    }
                }

                if (totalActive < 512 || maxPeak < 0.005)
                    return null;

                double rms = Math.Sqrt(sumEnergy / totalActive);
                double lufsApprox = 20.0 * Math.Log10(Math.Max(rms, 1e-6)) - 0.691;
                double gainDb = Math.Clamp(-18.0 - lufsApprox, -24.0, 18.0);
                double peak = Math.Clamp(maxPeak, 0.02, 4.0);
                var result = (gainDb, peak);
                lock (_localGainCache)
                {
                    if (_localGainCache.Count > 256) _localGainCache.Clear();
                    _localGainCache[cacheKey] = result;
                }
                return result;
            }
            finally
            {
                if (handle != 0)
                {
                    try { Bass.StreamFree(handle); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("ReplayGain", $"Local scan failed: {ex.Message}");
            return null;
        }
    }

    private void QueueLocalGainScanIfNeeded(string filePath, long transition, TrackItem track)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        _ = Task.Run(() =>
        {
            var scanned = ScanLocalFileLoudness(filePath);
            if (scanned is not { } g) return;
            lock (_lock)
            {
                if (_disposed || _transition != transition || !SameTrack(_currentTrack, track)) return;
                if (_currentReplaySource == "官方") return;
                _currentReplayGainDb = g.GainDb;
                _currentReplayPeak = g.Peak;
                _currentReplaySource = "扫描";
                _spatial.SetTrackReplayGain(g.GainDb, g.Peak, "扫描");
            }
            NotifyStatusChanged();
        });
    }

    /// <summary>
    /// 后台预取下一首解码流（仅拉取文件头与开头约 200KB 缓冲即待命，零磁盘写入）。
    /// </summary>
    public async Task<bool> PreloadNextAsync(TrackItem track, string url, bool isLocalFile, CancellationToken ct,
        Func<bool>? isValid = null, double? replayGainDb = null, double? replayPeak = null)
    {
        if (_disposed || string.IsNullOrEmpty(url))
            return false;

        long generation;
        lock (_lock)
        {
            generation = _preloadGeneration;
            if (ct.IsCancellationRequested || _disposed || isValid?.Invoke() == false) return false;
            if (_nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url && _nextIsValid?.Invoke() != false)
                return true;
            if (!EnsureInitialized())
                return false;
        }

        int newHandle = 0;
        double newDur = 0;
        Errors err = Errors.OK;
        double? resolvedGain = replayGainDb;
        double? resolvedPeak = replayPeak;
        string? resolvedSource = replayGainDb.HasValue ? "官方" : null;

        await Task.Run(() =>
        {
            if (ct.IsCancellationRequested || _disposed) return;
            newHandle = CreateDecodeStream(track, url, isLocalFile, out newDur, out err);
            if (newHandle != 0 && !ct.IsCancellationRequested && Bass.ChannelGetInfo(newHandle, out var preloadInfo))
                _exclusiveSink.PrepareRate(preloadInfo.Frequency);
            if (newHandle != 0 && isLocalFile && !resolvedGain.HasValue && !ct.IsCancellationRequested)
            {
                if (ScanLocalFileLoudness(url) is { } scanned)
                {
                    resolvedGain = scanned.GainDb;
                    resolvedPeak = scanned.Peak;
                    resolvedSource = "扫描";
                }
            }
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
            if (!ct.IsCancellationRequested && !_disposed && generation == _preloadGeneration && isValid?.Invoke() != false)
            {
                oldNext = _nextHandle;
                _nextHandle = newHandle;
                _nextTrack = track;
                _nextDurationSec = newDur;
                _nextUrl = url;
                _nextIsValid = isValid;
                _nextIsLocalFile = isLocalFile;
                _nextReplayGainDb = resolvedGain;
                _nextReplayPeak = resolvedPeak;
                _nextReplaySource = resolvedSource;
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
    public async Task<bool> PlayAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? startPosition,
        bool startPlaying, CancellationToken ct, Func<bool>? isValid = null, long playbackGeneration = 0,
        double? replayGainDb = null, double? replayPeak = null, Func<TimeSpan?>? latestPosition = null)
    {
        if (_disposed || ct.IsCancellationRequested) return false;

        lock (_lock)
        {
            if (_disposed || ct.IsCancellationRequested || isValid?.Invoke() == false) return false;
            _playWhenReady = startPlaying;
            if (!EnsureInitialized())
            {
                ReportPlaybackFailure(track, url, "音频引擎初始化失败", playbackGeneration);
                return false;
            }
        }

        // 快路径：命中已预热的 Next 解码流（0ms 热切换）
        if (startPosition == null)
        {
            int hitHandle = 0;
            double hitDur = 0;
            int oldCur = 0;
            int staleNext;
            lock (_lock)
            {
                staleNext = DetachInvalidPreloadLocked();
                if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false &&
                    _nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url)
                {
                    hitHandle = _nextHandle;
                    hitDur = _nextDurationSec;
                    bool hitLocal = _nextIsLocalFile;
                    double? hitGain = replayGainDb ?? _nextReplayGainDb;
                    double? hitPeak = replayGainDb.HasValue ? replayPeak : _nextReplayPeak;
                    string? hitSource = replayGainDb.HasValue ? "官方" : _nextReplaySource;
                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;
                    _nextUrl = null;
                    _nextIsValid = null;
                    _nextIsLocalFile = false;
                    _nextReplayGainDb = null;
                    _nextReplayPeak = null;
                    _nextReplaySource = null;

                    oldCur = _currentHandle;
                    AttachAsCurrentLocked(hitHandle, track, hitDur, hitLocal, _playWhenReady, playbackGeneration,
                        hitGain, hitPeak, hitSource, hitLocal ? url : null);
                }
            }

            if (staleNext != 0) Bass.StreamFree(staleNext);
            if (hitHandle != 0)
            {
                if (oldCur != 0)
                    FreeChannelDetached(oldCur);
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

        if (ct.IsCancellationRequested || _disposed || isValid?.Invoke() == false)
        {
            if (newHandle != 0) Bass.StreamFree(newHandle);
            return false;
        }

        if (newHandle == 0)
        {
            DiagnosticLogger.Error("BASS", $"CreateDecodeStream failed ({track.Name}): {err}");
            ReportPlaybackFailure(track, url, $"音频解码失败 ({err})", playbackGeneration);
            return false;
        }

        // 仅在新句柄上执行最新定位。若网络还在缓冲，每次重试都重新读取目标。
        var appliedPosition = TimeSpan.Zero;
        var deadline = Environment.TickCount64 + 12000;
        while ((latestPosition?.Invoke() ?? startPosition) is { } pos && pos != appliedPosition)
        {
            if (ct.IsCancellationRequested || _disposed || isValid?.Invoke() == false) break;
            long bytePos = Bass.ChannelSeconds2Bytes(newHandle, pos.TotalSeconds);
            bool positioned = bytePos >= 0 && Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes);
            if (positioned)
            {
                appliedPosition = pos;
                continue;
            }
            if (!isLocalFile && bytePos >= 0 && Environment.TickCount64 < deadline)
            {
                try { await Task.Delay(50, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            Bass.StreamFree(newHandle);
            if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false)
                ReportPlaybackFailure(track, url, "音频恢复位置定位失败", playbackGeneration);
            return false;
        }

        int prevCur = 0;
        int dupNext = 0;
        bool committed = false;
        lock (_lock)
        {
            if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false)
            {
                prevCur = _currentHandle;
                if (_nextHandle != 0 && SameTrack(_nextTrack, track))
                {
                    dupNext = _nextHandle;
                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;
                    _nextUrl = null;
                    _nextIsValid = null;
                    _nextIsLocalFile = false;
                }
                AttachAsCurrentLocked(newHandle, track, newDur, isLocalFile, _playWhenReady, playbackGeneration,
                    replayGainDb, replayPeak, replayGainDb.HasValue ? "官方" : null, isLocalFile ? url : null);
                committed = true;
            }
        }
        if (!committed)
        {
            Bass.StreamFree(newHandle);
            return false;
        }
        if (prevCur != 0) FreeChannelDetached(prevCur);
        if (dupNext != 0) Bass.StreamFree(dupNext);
        DiagnosticLogger.Info("BASS", $"PlayAsync started: {track.Name} ({track.Source}, local={isLocalFile}, trackRate={_currentTrackSampleRate}Hz, outRate={_activeSampleRate}Hz, excl={_exclusiveActive})");
        return true;
    }

    private void AttachAsCurrentLocked(int handle, TrackItem track, double durationSec, bool isLocalFile,
        bool startPlaying, long playbackGeneration,
        double? replayGainDb = null, double? replayPeak = null, string? replaySource = null, string? localFilePath = null)
    {
        if (_currentHandle != 0)
            BassMix.MixerRemoveChannel(_currentHandle);

        int trackRate = Bass.ChannelGetInfo(handle, out var chInfo) && chInfo.Frequency > 0
            ? chInfo.Frequency
            : 0;
        _currentTrackSampleRate = trackRate;

        // 独占模式下若新曲采样率与当前硬件采样率不同，自动切换硬件采样率实现真·源码直出（如 44.1kHz <-> 96kHz）
        if (_exclusiveActive && _exclusiveSink.NeedsSwitch(trackRate))
        {
            _currentHandle = 0;
            if (!SwitchToExclusiveLocked(trackRate, out string? exErr))
            {
                DiagnosticLogger.Warn("WASAPI", $"Rate switch to {trackRate}Hz failed ({exErr}), keeping shared fallback.");
                _exclusiveRequested = false;
                SwitchToSharedLocked(out _);
            }
        }

        _currentHandle = handle;
        _currentTrack = track;
        _currentDurationSec = durationSec;
        _currentGeneration = playbackGeneration;
        var myTransition = ++_transition;
        _currentIsLocalFile = isLocalFile;
        _isPlaying = startPlaying;

        _currentReplayGainDb = replayGainDb;
        _currentReplayPeak = replayPeak;
        _currentReplaySource = replayGainDb.HasValue ? (replaySource ?? "官方") : null;
        _spatial.SetTrackReplayGain(_currentReplayGainDb, _currentReplayPeak, _currentReplaySource);

        var flags = BassFlags.MixerChanNoRampin;
        if (!startPlaying)
            flags |= BassFlags.MixerChanPause;

        Bass.ChannelSetAttribute(handle, ChannelAttribute.SampleRateConversion, 4);
        BassMix.MixerAddChannel(_mixer, handle, flags);
        BassMix.ChannelSetSync(handle, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
        _eq.ResetFilterState();
        _spatial.ResetState();
        if (!_exclusiveActive)
        {
            Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
            if (Bass.ChannelIsActive(_mixer) != PlaybackState.Playing)
                Bass.ChannelPlay(_mixer, false);
        }
        ApplyMixerVolume();
        NotifyStatusChanged();

        if (isLocalFile && !replayGainDb.HasValue && !string.IsNullOrWhiteSpace(localFilePath))
            QueueLocalGainScanIfNeeded(localFilePath, myTransition, track);
    }

    /// <summary>
    /// 在 BASS 原生混音线程的精确最后一个采样点触发：
    /// 同输出格式直接接入，跨采样率独占切换交给后台线程处理。
    /// </summary>
    private void OnMixtimeTrackEnd(int syncHandle, int channel, int data, IntPtr user)
    {
        TrackItem? finishedTrack = null;
        int finishedSecs = 0;
        bool pauseHere = false;
        TrackItem? promotedTrack = null;
        long playbackGeneration;
        long transition;
        TrackItem? droppedTrack = null;
        double droppedPosSec = 0;
        int promotedSampleRate = 0;
        bool needExclusiveRateResync = false;

        lock (_lock)
        {
            if (channel != _currentHandle || _disposed)
                return;

            playbackGeneration = _currentGeneration;
            transition = ++_transition;

            long posBytes = BassMix.ChannelGetPosition(channel, PositionFlags.Bytes);
            double posSec = posBytes >= 0 ? Bass.ChannelBytes2Seconds(channel, posBytes) : 0;
            bool isPrematureNetworkDrop = !_currentIsLocalFile
                && posBytes >= 0 && _currentDurationSec > 10.0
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
                // Decide before mixing any sample of the preloaded stream.
                // A fade can reach EOF after pause was requested but before the mixer stops.
                pauseHere = !_playWhenReady || (_pauseAtEnd != null && SameTrack(finishedTrack, _pauseAtEnd));
                if (pauseHere)
                {
                    _pauseAtEnd = null;
                    _playWhenReady = false;
                }
                if (!pauseHere && _nextHandle != 0 && _nextTrack != null)
                {
                    int nextH = _nextHandle;
                    var nextT = _nextTrack;
                    double nextD = _nextDurationSec;
                    bool nextLocal = _nextIsLocalFile;
                    string? nextPath = _nextUrl;
                    double? nextGain = _nextReplayGainDb;
                    double? nextPeak = _nextReplayPeak;
                    string? nextSource = _nextReplaySource;

                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;
                    _nextUrl = null;
                    _nextIsValid = null;
                    _nextIsLocalFile = false;
                    _nextReplayGainDb = null;
                    _nextReplayPeak = null;
                    _nextReplaySource = null;

                    promotedSampleRate = Bass.ChannelGetInfo(nextH, out var nInfo) && nInfo.Frequency > 0
                        ? nInfo.Frequency
                        : 0;
                    _currentTrackSampleRate = promotedSampleRate;
                    needExclusiveRateResync = _exclusiveActive && _exclusiveSink.NeedsSwitch(promotedSampleRate);

                    var flags = BassFlags.MixerChanNoRampin;
                    if (!_playWhenReady) flags |= BassFlags.MixerChanPause;
                    Bass.ChannelSetAttribute(nextH, ChannelAttribute.SampleRateConversion, 4);
                    // Preserve frame zero until the newly negotiated mixer is ready.
                    if (needExclusiveRateResync || BassMix.MixerAddChannel(_mixer, nextH, flags))
                    {
                        if (!needExclusiveRateResync) BassMix.ChannelSetSync(nextH, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
                        _currentHandle = nextH;
                        _currentTrack = nextT;
                        _currentDurationSec = nextD;
                        _currentIsLocalFile = nextLocal;
                        _currentReplayGainDb = nextGain;
                        _currentReplayPeak = nextPeak;
                        _currentReplaySource = nextSource;
                        _spatial.SetTrackReplayGain(nextGain, nextPeak, nextSource);
                        _spatial.ResetState();
                        _isPlaying = _playWhenReady;
                        promotedTrack = nextT;
                        if (nextLocal && !nextGain.HasValue && !string.IsNullOrWhiteSpace(nextPath))
                            QueueLocalGainScanIfNeeded(nextPath, transition, nextT);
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

        // 所有 UI 事件与独占采样率切换投递到线程池，绝不阻塞原生音频混音线程
        int finishedChannel = channel;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                BassMix.MixerRemoveChannel(finishedChannel);
                Bass.StreamFree(finishedChannel);
            }
            catch { }

            if (droppedTrack != null)
            {
                DiagnosticLogger.Warn("BASS", $"Premature network drop at {droppedPosSec:F1}s: {droppedTrack.Name}");
                var resumePosition = TimeSpan.FromSeconds(droppedPosSec);
                StreamStalledOrDroppedForPlayback?.Invoke(droppedTrack, resumePosition, playbackGeneration, transition);
                StreamStalledOrDropped?.Invoke(droppedTrack, resumePosition);
                return;
            }

            if (needExclusiveRateResync && promotedTrack != null)
            {
                _exclusiveSink.DrainBoundary();
                lock (_lock)
                {
                    if (_disposed || _transition != transition || _currentHandle == 0 || _currentTrack != promotedTrack) return;
                    if (_exclusiveActive &&
                        promotedSampleRate != _activeSampleRate)
                    {
                        if (!SwitchToExclusiveLocked(promotedSampleRate, out string? _))
                        {
                            _exclusiveRequested = false;
                            if (!SwitchToSharedLocked(out var failure))
                            {
                                DiagnosticLogger.Warn("WASAPI", $"Boundary fallback failed: {failure}");
                                Bass.StreamFree(_currentHandle);
                                _currentHandle = 0;
                                _currentTrack = promotedTrack = null;
                                _isPlaying = false;
                            }
                        }
                    }
                }
            }

            if (finishedTrack != null)
                TrackFinished?.Invoke(finishedTrack, finishedSecs);

            if (promotedTrack != null)
            {
                DiagnosticLogger.Info("BASS", $"Gapless mixtime spliced -> {promotedTrack.Name}");
                NotifyStatusChanged();
                GaplessAdvancedForPlayback?.Invoke(promotedTrack, playbackGeneration, transition);
                GaplessAdvanced?.Invoke(promotedTrack);
            }
            else if (finishedTrack != null)
            {
                TrackEndedForPlayback?.Invoke(finishedTrack, playbackGeneration, transition, pauseHere);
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
            _playWhenReady = false;
            _isPlaying = false;
            oldCur = _currentHandle;
            _currentHandle = 0;
            _currentTrack = null;
            _currentDurationSec = 0;
            _currentIsLocalFile = false;
            if (oldCur != 0)
                BassMix.MixerRemoveChannel(oldCur);
            if (_mixer != 0 && !_exclusiveActive)
                Bass.ChannelSetPosition(_mixer, 0, PositionFlags.Bytes);
        }
        if (oldCur != 0)
            _ = Task.Run(() => Bass.StreamFree(oldCur));
    }

    private int DetachInvalidPreloadLocked()
    {
        if (_nextHandle == 0 || _nextIsValid?.Invoke() != false) return 0;
        int stale = _nextHandle;
        _nextHandle = 0;
        _nextTrack = null;
        _nextDurationSec = 0;
        _nextUrl = null;
        _nextIsValid = null;
        _nextIsLocalFile = false;
        return stale;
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
            oldNext = _nextHandle;
            _nextHandle = 0;
            _nextTrack = null;
            _nextDurationSec = 0;
            _nextUrl = null;
            _nextIsValid = null;
            _nextIsLocalFile = false;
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
                _eq.ResetFilterState();
                _spatial.ResetState();
                if (_mixer != 0 && !_exclusiveActive)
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
        if (fft128 == null || fft128.Length < 128)
            return false;
        if (_exclusiveActive)
            return _exclusiveSink.TryGetSpectrum(fft128);
        int m = _mixer;
        if (m == 0)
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
            UnregisterDeviceNotification();
            _exclusiveSink.Dispose();
            if (_currentHandle != 0) { try { Bass.StreamFree(_currentHandle); } catch { } _currentHandle = 0; }
            if (_nextHandle != 0) { try { Bass.StreamFree(_nextHandle); } catch { } _nextHandle = 0; }
            DetachMixerAndFreeLocked(out _);
            ReleaseSharedHardwareDeviceLocked();
            if (_decodeDeviceInitialized)
            {
                try { Bass.CurrentDevice = 0; Bass.Free(); } catch { }
                _decodeDeviceInitialized = false;
            }
            _initialized = false;
        }
    }
}
