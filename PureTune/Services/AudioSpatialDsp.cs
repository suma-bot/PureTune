using System.Runtime.CompilerServices;

namespace CloudLitePlayer.Services;

public enum SpatialAudioMode
{
    Off = 0,
    Orbit3D = 1,
    Wide3D = 2,
    Crossfeed = 3
}

/// <summary>
/// Stereo spatial processing and track loudness matching. Wide3D adds width
/// above the bass region and adapts its own tone shaping to the upstream EQ.
/// </summary>
public sealed class AudioSpatialDsp
{
    // 4 路高密度互质大厅梳状滤波器延时（毫秒），避开金属感与短促澡堂味
    private static readonly double[] CombMsL = [27.3, 33.1, 39.7, 46.3];
    private static readonly double[] CombMsR = [28.4, 34.6, 41.2, 47.9];
    private static readonly double[] AllpassMsL = [5.3, 2.1];
    private static readonly double[] AllpassMsR = [5.9, 2.4];

    // 互补相位扩散全通延时（毫秒，左右非对称，营造无染色全息声场）
    private static readonly double[] DecorMsL = [1.15, 2.75];
    private static readonly double[] DecorMsR = [1.65, 3.45];

    private readonly struct BiquadCoeffs
    {
        public readonly bool Active;
        public readonly double B0, B1, B2, A1, A2;

        public BiquadCoeffs(bool active, double b0, double b1, double b2, double a1, double a2)
        {
            Active = active;
            B0 = b0;
            B1 = b1;
            B2 = b2;
            A1 = a1;
            A2 = a2;
        }
    }

    private struct BiquadState
    {
        public double Z1, Z2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Process(double x, in BiquadCoeffs c)
        {
            if (!c.Active) return x;
            double y = c.B0 * x + Z1;
            Z1 = c.B1 * x - c.A1 * y + Z2;
            Z2 = c.B2 * x - c.A2 * y;
            return y;
        }

        public void Reset()
        {
            Z1 = 0;
            Z2 = 0;
        }
    }

    private sealed class Snapshot
    {
        public readonly bool Bypass;
        public readonly SpatialAudioMode Mode;
        public readonly double OrbitSpeed;
        public readonly double Depth;
        public readonly double Clarity;
        public readonly bool LoudnessNorm;
        public readonly int SampleRate;

        // 3D 丽音专用预计算 64 位双精度 Biquad 系数（零音频线程三角函数开销）
        public readonly BiquadCoeffs LiYinSub;
        public readonly BiquadCoeffs LiYinMudCut;
        public readonly BiquadCoeffs LiYinPresence;
        public readonly BiquadCoeffs LiYinAirShelf;
        public readonly double LiYinTrim;

        public Snapshot(
            bool bypass,
            SpatialAudioMode mode,
            double orbitSpeed,
            double depth,
            double clarity,
            bool loudnessNorm,
            int sampleRate,
            BiquadCoeffs liYinSub,
            BiquadCoeffs liYinMudCut,
            BiquadCoeffs liYinPresence,
            BiquadCoeffs liYinAirShelf,
            double liYinTrim)
        {
            Bypass = bypass;
            Mode = mode;
            OrbitSpeed = orbitSpeed;
            Depth = depth;
            Clarity = clarity;
            LoudnessNorm = loudnessNorm;
            SampleRate = sampleRate;
            LiYinSub = liYinSub;
            LiYinMudCut = liYinMudCut;
            LiYinPresence = liYinPresence;
            LiYinAirShelf = liYinAirShelf;
            LiYinTrim = liYinTrim;
        }
    }

    private readonly object _configLock = new();
    private SpatialAudioMode _mode = SpatialAudioMode.Off;
    private double _orbitSpeed = 0.75;
    private double _depth = 0.70;
    private double _clarity = 0.65;
    private bool _loudnessNorm;
    private int _sampleRate = 48000;

    private sealed class TrackGainState(bool hasStaticGain, double linearGain, double appliedDb, string? sourceLabel)
    {
        public readonly bool HasStaticGain = hasStaticGain;
        public readonly double LinearGain = linearGain;
        public readonly double AppliedDb = appliedDb;
        public readonly string? SourceLabel = sourceLabel;
    }

    private Snapshot _snapshot = new(true, SpatialAudioMode.Off, 0.75, 0.70, 0.65, false, 48000, default, default, default, default, 1.0);
    private TrackGainState _trackGain = new(false, 1.0, 0.0, null);
    private volatile int _resetStateFlag;

    // 音频回调线程独占状态（无锁访问）
    private int _bufferSampleRate;
    private int _rampSamplesRemaining;
    private int _rampTotalSamples;
    private double _orbitPhase;
    private double _sideLow, _midPower, _sidePower, _width, _highPower;
    private double _bassRoom = 1, _warmthRoom = 1, _airRoom = 1;

    // The user EQ is authoritative. Only scale the extra boosts in Wide3D.
    internal void SetEqualizerCurve(double[]? bands)
    {
        double Boost(int i) => bands == null ? 0 : Math.Max(0, bands[i]);
        lock (_configLock)
        {
            _bassRoom = Math.Clamp(1 - (0.2 * Boost(0) + 0.5 * Boost(1) + 0.3 * Boost(2)) / 4, 0, 1);
            _warmthRoom = Math.Clamp(1 - (Boost(2) + Boost(3)) / 4, 0, 1);
            _airRoom = Math.Clamp(1 - (Boost(8) + Boost(9)) / 7, 0, 1);
            if (_mode == SpatialAudioMode.Wide3D) RebuildSnapshotLocked();
        }
    }

    private double _subState;
    private double _shadowL;
    private double _shadowR;
    private double _frontBoostL;
    private double _frontBoostR;
    private double _crossfeedLpfL;
    private double _crossfeedLpfR;

    // 3D 丽音音色 + 泛音激励 + 高通滤波状态
    private BiquadState _subEqL, _subEqR;
    private BiquadState _mudEqL, _mudEqR;
    private BiquadState _presEqL, _presEqR;
    private BiquadState _airEqL, _airEqR;
    private double _excHpInL, _excHpInR;
    private double _excHpOutL, _excHpOutR;
    private double _revHpL, _revHpR;
    private double _haloHpState;

    // 多抽头早期反射 + 双耳 ITD/Haas 环形延时线（容纳 >= 45ms）
    private double[] _delayBufL = [];
    private double[] _delayBufR = [];
    private double[] _erBufL = [];
    private double[] _erBufR = [];
    private int _delayMask;
    private int _delayWritePos;
    private int _erMask;
    private int _erWritePos;

    // 互补全通相位扩散滤波器（每声道 2 级）
    private readonly double[][] _decorBufL = new double[2][];
    private readonly double[][] _decorBufR = new double[2][];
    private readonly int[] _decorIdxL = new int[2];
    private readonly int[] _decorIdxR = new int[2];

    // 立体声大厅微混响（4 Comb + 2 Allpass per channel）
    private readonly double[][] _combBufL = new double[4][];
    private readonly double[][] _combBufR = new double[4][];
    private readonly int[] _combIdxL = new int[4];
    private readonly int[] _combIdxR = new int[4];
    private readonly double[] _combDampL = new double[4];
    private readonly double[] _combDampR = new double[4];

    private readonly double[][] _apBufL = new double[2][];
    private readonly double[][] _apBufR = new double[2][];
    private readonly int[] _apIdxL = new int[2];
    private readonly int[] _apIdxR = new int[2];

    // 智能响度平衡（类 EBU R128 长时响度锁定：只在切歌间拉齐音量，单曲内绝不抽吸波动）
    private const double TargetRms = 0.138;
    private const double TargetEnergy = TargetRms * TargetRms;
    private const double SilenceGateEnergy = 1.5849e-4; // -38 dBFS 有效音乐门限，忽略安静前奏/间奏
    private double _rmsEnergy = TargetEnergy;
    private double _normGain = 1.0;
    private double _peakEnv, _normMix, _wetMix = 1;
    private double[] _lookL = [], _lookR = [];
    private int _head, _attackLeft, _holdLeft;
    private double _queuedGoal = 1, _releaseCap = 1;
    private int _capFrames;
    private double _limitGain = 1, _limitTarget = 1;
    private bool _dry;
    private double _detHpL;
    private double _detHpR;
    private int _normActiveSamples;

    public SpatialAudioMode Mode
    {
        get { lock (_configLock) return _mode; }
    }

    public double OrbitSpeed
    {
        get { lock (_configLock) return _orbitSpeed; }
    }

    public double Depth
    {
        get { lock (_configLock) return _depth; }
    }

    public double Clarity
    {
        get { lock (_configLock) return _clarity; }
    }

    public bool LoudnessNormEnabled
    {
        get { lock (_configLock) return _loudnessNorm; }
    }

    public bool IsBypass => Volatile.Read(ref _snapshot).Bypass;

    /// <summary>
    /// 整曲静态增益补偿 2.5 dB，按已知峰值预留约 1 dB 余量。
    /// 无静态数据时使用单曲锁定实时 AGC。
    /// </summary>
    public void SetTrackReplayGain(double? gainDb, double? peak, string? sourceLabel)
    {
        if (gainDb is { } db && double.IsFinite(db))
        {
            double effectiveDb = Math.Clamp(db + 2.5, -12.0, 4.0);
            double linear = Math.Pow(10.0, effectiveDb / 20.0);
            if (peak is { } p && double.IsFinite(p) && p > 0.01 && linear * p > 0.891)
                linear = 0.891 / p;
            double appliedDb = 20.0 * Math.Log10(Math.Max(linear, 1e-6));
            string label = string.IsNullOrWhiteSpace(sourceLabel) ? "官方" : sourceLabel.Trim();
            Volatile.Write(ref _trackGain, new TrackGainState(true, linear, appliedDb, label));
        }
        else
        {
            Volatile.Write(ref _trackGain, new TrackGainState(false, 1.0, 0.0, null));
        }
    }

    public void GetAppliedLoudnessInfo(out double? appliedDb, out string? sourceLabel)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (!snap.LoudnessNorm)
        {
            appliedDb = null;
            sourceLabel = null;
            return;
        }
        var gain = Volatile.Read(ref _trackGain);
        if (gain.HasStaticGain)
        {
            appliedDb = gain.AppliedDb;
            sourceLabel = gain.SourceLabel;
            return;
        }
        appliedDb = 20.0 * Math.Log10(Math.Max(_normGain, 1e-4));
        sourceLabel = "实时";
    }

    public static SpatialAudioMode ParseMode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return SpatialAudioMode.Off;
        return Enum.TryParse<SpatialAudioMode>(text.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : SpatialAudioMode.Off;
    }

    public static string GetModeDisplayName(SpatialAudioMode mode) => mode switch
    {
        SpatialAudioMode.Orbit3D => "3D 旋转环绕",
        SpatialAudioMode.Wide3D => "3D 丽音",
        SpatialAudioMode.Crossfeed => "耳机自然声场",
        _ => "关闭直通"
    };

    public static string GetModeShortTag(SpatialAudioMode mode) => mode switch
    {
        SpatialAudioMode.Orbit3D => "3D环绕",
        SpatialAudioMode.Wide3D => "3D丽音",
        SpatialAudioMode.Crossfeed => "自然声场",
        _ => string.Empty
    };

    public void Configure(
        SpatialAudioMode mode,
        double orbitSpeed,
        double depth,
        bool loudnessNorm,
        int? sampleRate = null,
        double? clarity = null)
    {
        lock (_configLock)
        {
            bool modeChanged = _mode != mode;
            _mode = Enum.IsDefined(mode) ? mode : SpatialAudioMode.Off;
            _orbitSpeed = double.IsFinite(orbitSpeed) ? Math.Clamp(orbitSpeed, 0.25, 2.0) : 0.75;
            _depth = double.IsFinite(depth) ? Math.Clamp(depth, 0.0, 1.0) : 0.70;
            if (clarity.HasValue && double.IsFinite(clarity.Value))
                _clarity = Math.Clamp(clarity.Value, 0.0, 1.0);
            _loudnessNorm = loudnessNorm;

            if (sampleRate is > 8000 and <= 768000 && sampleRate.Value != _sampleRate)
            {
                _sampleRate = sampleRate.Value;
                Interlocked.Exchange(ref _resetStateFlag, 1);
            }
            else if (modeChanged && _mode == SpatialAudioMode.Off)
            {
                Interlocked.Exchange(ref _resetStateFlag, 1);
            }

            RebuildSnapshotLocked();
        }
    }

    public void UpdateSampleRate(int sampleRate)
    {
        if (sampleRate is <= 8000 or > 768000) return;
        lock (_configLock)
        {
            if (_sampleRate == sampleRate) return;
            _sampleRate = sampleRate;
            Interlocked.Exchange(ref _resetStateFlag, 1);
            RebuildSnapshotLocked();
        }
    }

    /// <summary>切歌或拖动进度时调用：清空混响拖尾、重置响度包络，并启动 15ms 防咔哒微淡入。</summary>
    public void ResetState() => Interlocked.Exchange(ref _resetStateFlag, 1);

    private void RebuildSnapshotLocked()
    {
        bool spatialActive = _mode != SpatialAudioMode.Off && (_depth > 0.005 || (_mode == SpatialAudioMode.Wide3D && _clarity > 0.005));
        bool bypass = !spatialActive && !_loudnessNorm;

        BiquadCoeffs sub = default, mud = default, pres = default, air = default;
        double trim = 1.0;

        if (_mode == SpatialAudioMode.Wide3D && _clarity > 0.01)
        {
            double c = _clarity;
            double fs = _sampleRate;
            sub = ComputeLowShelf(fs, 85.0, 2.2 * c * _bassRoom, 0.72);
            mud = ComputePeaking(fs, 190.0, 0.8 * c * _warmthRoom, 0.78);
            pres = ComputePeaking(fs, 2900.0, -0.35 * c, 0.85);
            air = fs > 28000 ? ComputeHighShelf(fs, 11500.0, 2.1 * c * _airRoom, 0.72) : default;
            trim = Math.Pow(10.0, (-1.0 * c) / 20.0);
        }

        Volatile.Write(ref _snapshot, new Snapshot(
            bypass,
            spatialActive ? _mode : SpatialAudioMode.Off,
            _orbitSpeed,
            _depth,
            _clarity,
            _loudnessNorm,
            _sampleRate,
            sub,
            mud,
            pres,
            air,
            trim));
    }

    private static BiquadCoeffs ComputePeaking(double fs, double f0, double gainDb, double q)
    {
        if (Math.Abs(gainDb) < 0.05 || f0 >= fs * 0.45) return default;
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * f0 / fs;
        double cosW = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);

        double b0 = 1.0 + alpha * a;
        double b1 = -2.0 * cosW;
        double b2 = 1.0 - alpha * a;
        double a0 = 1.0 + alpha / a;
        double a1 = -2.0 * cosW;
        double a2 = 1.0 - alpha / a;
        return new BiquadCoeffs(true, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
    }

    private static BiquadCoeffs ComputeLowShelf(double fs, double f0, double gainDb, double slope)
    {
        if (Math.Abs(gainDb) < 0.05 || f0 >= fs * 0.45) return default;
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * f0 / fs;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / 2.0 * Math.Sqrt((a + 1.0 / a) * (1.0 / slope - 1.0) + 2.0);
        double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        double b0 = a * ((a + 1.0) - (a - 1.0) * cosW + twoSqrtAAlpha);
        double b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW);
        double b2 = a * ((a + 1.0) - (a - 1.0) * cosW - twoSqrtAAlpha);
        double a0 = (a + 1.0) + (a - 1.0) * cosW + twoSqrtAAlpha;
        double a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW);
        double a2 = (a + 1.0) + (a - 1.0) * cosW - twoSqrtAAlpha;
        return new BiquadCoeffs(true, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
    }

    private static BiquadCoeffs ComputeHighShelf(double fs, double f0, double gainDb, double slope)
    {
        if (Math.Abs(gainDb) < 0.05 || f0 >= fs * 0.45) return default;
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * f0 / fs;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / 2.0 * Math.Sqrt((a + 1.0 / a) * (1.0 / slope - 1.0) + 2.0);
        double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        double b0 = a * ((a + 1.0) + (a - 1.0) * cosW + twoSqrtAAlpha);
        double b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW);
        double b2 = a * ((a + 1.0) + (a - 1.0) * cosW - twoSqrtAAlpha);
        double a0 = (a + 1.0) - (a - 1.0) * cosW + twoSqrtAAlpha;
        double a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW);
        double a2 = (a + 1.0) - (a - 1.0) * cosW - twoSqrtAAlpha;
        return new BiquadCoeffs(true, b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
    }

    /// <summary>BASS 原生 DSP 回调入口（原地处理交错立体声 Float32 采样）。</summary>
    public unsafe void ProcessBassDsp(int handle, int channel, IntPtr buffer, int lengthBytes, IntPtr user)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (buffer == IntPtr.Zero || lengthBytes < 8)
            return;

        int floatCount = lengthBytes / sizeof(float);
        ProcessStereoFloatSpan(new Span<float>((void*)buffer, floatCount), snap);
    }

    /// <summary>供单元测试/硬件自检直接调用的处理入口。</summary>
    public void ProcessStereoFloatSpan(Span<float> samples)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (samples.Length < 2)
            return;
        ProcessStereoFloatSpan(samples, snap);
    }

    private void EnsureBuffers(int fs)
    {
        if (_bufferSampleRate == fs && _delayBufL.Length > 0)
            return;

        _bufferSampleRate = fs;
        _rampTotalSamples = Math.Max(64, (int)Math.Round(fs * 0.015)); // 15ms 防咔哒软斜坡

        // 短延时线（>= 8ms）用于 ITD / Haas / Crossfeed
        int minDelay = Math.Max(256, (int)Math.Ceiling(fs * 0.008) + 8);
        int pow2 = 256;
        while (pow2 < minDelay) pow2 <<= 1;
        _delayBufL = new double[pow2];
        _delayBufR = new double[pow2];
        _delayMask = pow2 - 1;
        _delayWritePos = 0;

        // 早期反射多抽头延时线（>= 45ms）
        int minEr = Math.Max(2048, (int)Math.Ceiling(fs * 0.045) + 16);
        int erPow2 = 2048;
        while (erPow2 < minEr) erPow2 <<= 1;
        _erBufL = new double[erPow2];
        _erBufR = new double[erPow2];
        _erMask = erPow2 - 1;
        _erWritePos = 0;

        for (int i = 0; i < 2; i++)
        {
            _decorBufL[i] = new double[Math.Max(8, (int)Math.Round(DecorMsL[i] * fs / 1000.0))];
            _decorBufR[i] = new double[Math.Max(8, (int)Math.Round(DecorMsR[i] * fs / 1000.0))];
            _decorIdxL[i] = 0;
            _decorIdxR[i] = 0;
        }

        for (int i = 0; i < 4; i++)
        {
            _combBufL[i] = new double[Math.Max(16, (int)Math.Round(CombMsL[i] * fs / 1000.0))];
            _combBufR[i] = new double[Math.Max(16, (int)Math.Round(CombMsR[i] * fs / 1000.0))];
            _combIdxL[i] = 0;
            _combIdxR[i] = 0;
            _combDampL[i] = 0;
            _combDampR[i] = 0;
        }

        for (int i = 0; i < 2; i++)
        {
            _apBufL[i] = new double[Math.Max(8, (int)Math.Round(AllpassMsL[i] * fs / 1000.0))];
            _apBufR[i] = new double[Math.Max(8, (int)Math.Round(AllpassMsR[i] * fs / 1000.0))];
            _apIdxL[i] = 0;
            _apIdxR[i] = 0;
        }

        int delay = (int)Math.Round(fs * .003);
        _lookL = new double[delay];
        _lookR = new double[delay];
        ClearInternalStates(triggerRamp: false);
    }

    private void ClearInternalStates(bool triggerRamp)
    {
        _sideLow = _midPower = _sidePower = _highPower = 0;
        _width = 0.7;
        _subState = 0;
        _shadowL = 0;
        _shadowR = 0;
        _frontBoostL = 0;
        _frontBoostR = 0;
        _crossfeedLpfL = 0;
        _crossfeedLpfR = 0;
        _subEqL.Reset(); _subEqR.Reset();
        _mudEqL.Reset(); _mudEqR.Reset();
        _presEqL.Reset(); _presEqR.Reset();
        _airEqL.Reset(); _airEqR.Reset();
        _excHpInL = 0; _excHpInR = 0;
        _excHpOutL = 0; _excHpOutR = 0;
        _revHpL = 0; _revHpR = 0;
        _haloHpState = 0;
        _rmsEnergy = TargetEnergy;
        _normGain = 1.0;
        _peakEnv = _normMix = 0;
        ResetLimiter();
        _wetMix = 1;
        _detHpL = 0;
        _detHpR = 0;
        _normActiveSamples = 0;

        if (triggerRamp)
            _rampSamplesRemaining = _rampTotalSamples;

        Array.Clear(_delayBufL);
        Array.Clear(_delayBufR);
        _delayWritePos = 0;

        Array.Clear(_erBufL);
        Array.Clear(_erBufR);
        _erWritePos = 0;

        for (int i = 0; i < 2; i++)
        {
            if (_decorBufL[i] != null) Array.Clear(_decorBufL[i]);
            if (_decorBufR[i] != null) Array.Clear(_decorBufR[i]);
            _decorIdxL[i] = 0;
            _decorIdxR[i] = 0;
        }

        for (int i = 0; i < 4; i++)
        {
            if (_combBufL[i] != null) Array.Clear(_combBufL[i]);
            if (_combBufR[i] != null) Array.Clear(_combBufR[i]);
            _combIdxL[i] = 0;
            _combIdxR[i] = 0;
            _combDampL[i] = 0;
            _combDampR[i] = 0;
        }
        for (int i = 0; i < 2; i++)
        {
            if (_apBufL[i] != null) Array.Clear(_apBufL[i]);
            if (_apBufR[i] != null) Array.Clear(_apBufR[i]);
            _apIdxL[i] = 0;
            _apIdxR[i] = 0;
        }
    }

    private void ProcessStereoFloatSpan(Span<float> samples, Snapshot snap)
    {
        if (snap.Bypass && (_dry || _lookL.Length == 0))
        {
            _dry = true;
            return;
        }
        int pairs = samples.Length / 2;
        int fs = snap.SampleRate;
        EnsureBuffers(fs);

        if (Interlocked.Exchange(ref _resetStateFlag, 0) != 0)
            ClearInternalStates(triggerRamp: true);

        if (_dry)
        {
            _wetMix = 0;
            _dry = false;
        }
        double mixStep = 1.0 / (.020 * fs);
        double peakDecay = Math.Exp(-1 / (.35 * fs));
        int attack = (int)Math.Round(.0015 * fs);
        int hold = (int)Math.Round(.008 * fs) + _lookL.Length;
        double release = 1 - Math.Exp(-1 / (.090 * fs));
        var mode = snap.Mode;
        double depth = snap.Depth;
        double clarity = snap.Clarity;
        bool norm = snap.LoudnessNorm;
        var trackGain = Volatile.Read(ref _trackGain);

        // 预计算滤波时间常数
        double powerAlpha = 1 - Math.Exp(-1 / (0.18 * fs));
        double widthAlpha = 1 - Math.Exp(-1 / (0.32 * fs));
        double brightAlpha = 1 - Math.Exp(-1 / (0.025 * fs));
        double subAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 115.0 / fs);
        double revHpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 170.0 / fs);
        double haloHpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 260.0 / fs);
        double excHpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 7500.0 / fs);
        double frontLpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 2800.0 / fs);
        double crossAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 700.0 / fs);

        double phaseStep = 2.0 * Math.PI * (0.125 * snap.OrbitSpeed) / fs;
        double maxItdSamples = 0.00076 * fs * depth; // 0.76ms 双耳时间差（真实头宽范围）
        double haasLDelay = 0.00145 * fs;
        double haasRDelay = 0.00215 * fs;
        double crossDelaySamples = 0.00026 * fs;

        // 8 抽头对侧早期反射采样偏移（不对称互质毫秒，瞬间打破头中效应）
        double erL1 = 0.0073 * fs, erL2 = 0.0119 * fs, erL3 = 0.0174 * fs, erL4 = 0.0258 * fs;
        double erR1 = 0.0081 * fs, erR2 = 0.0132 * fs, erR3 = 0.0191 * fs, erR4 = 0.0279 * fs;

        // 响度侧链 180Hz 高通（忽略低音鼓点瞬态能量，避免节奏型歌曲一踩底鼓就压音量）
        double detHpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 180.0 / fs);
        // 前 1.8 秒快速识别新曲基准响度，之后进入超慢速锁定模式（12s 积分 + 死区冻结，单曲内零抽吸）
        int warmupSamples = (int)(1.8 * fs);
        double rmsWarmAlpha = 1.0 - Math.Exp(-1.0 / (0.65 * fs));
        double rmsLockAlpha = 1.0 - Math.Exp(-1.0 / (12.0 * fs));
        double gainWarmAlpha = 1.0 - Math.Exp(-1.0 / (0.55 * fs));
        double gainLockDownAlpha = 1.0 - Math.Exp(-1.0 / (4.5 * fs));
        double gainLockUpAlpha = 1.0 - Math.Exp(-1.0 / (12.0 * fs));

        // 立体声大厅微混响参数（更温润的木质阻尼，避免偏冷偏亮）
        double combFeedback = 0.52 + 0.15 * depth;
        double combDamp = 0.58;

        double crossFeedGain = 0.14 + 0.24 * depth;
        double crossDirectScale = 1.0 / (1.0 + crossFeedGain * 0.55);

        for (int s = 0; s < pairs; s++)
        {
            int idx = s * 2;
            double inL = samples[idx];
            double inR = samples[idx + 1];
            if (!double.IsFinite(inL)) inL = 0;
            if (!double.IsFinite(inR)) inR = 0;

            double outL = inL;
            double outR = inR;

            if (mode == SpatialAudioMode.Wide3D)
            {
                // =========================================================================
                // Wide3D tone shaping
                double tL = inL * snap.LiYinTrim;
                double tR = inR * snap.LiYinTrim;
                if (clarity > 0.01)
                {
                    tL = _subEqL.Process(tL, snap.LiYinSub);
                    tL = _mudEqL.Process(tL, snap.LiYinMudCut);
                    tL = _presEqL.Process(tL, snap.LiYinPresence);
                    tL = _airEqL.Process(tL, snap.LiYinAirShelf);

                    tR = _subEqR.Process(tR, snap.LiYinSub);
                    tR = _mudEqR.Process(tR, snap.LiYinMudCut);
                    tR = _presEqR.Process(tR, snap.LiYinPresence);
                    tR = _airEqR.Process(tR, snap.LiYinAirShelf);

                    // Reduce added harmonics on bright transients.
                    _excHpInL += excHpAlpha * (tL - _excHpInL);
                    _excHpInR += excHpAlpha * (tR - _excHpInR);
                    double hiAirL = tL - _excHpInL;
                    double hiAirR = tR - _excHpInR;

                    double satL = Math.Tanh(hiAirL * 2.1) - hiAirL;
                    double satR = Math.Tanh(hiAirR * 2.1) - hiAirR;
                    _excHpOutL += excHpAlpha * (satL - _excHpOutL);
                    _excHpOutR += excHpAlpha * (satR - _excHpOutR);
                    _highPower += brightAlpha * (0.5 * (hiAirL * hiAirL + hiAirR * hiAirR) - _highPower);
                    double excGain = 0.09 * clarity / (1 + 160 * _highPower);
                    tL += (satL - _excHpOutL) * excGain;
                    tR += (satR - _excHpOutR) * excGain;
                }

                double mono = 0.5 * (tL + tR);
                _subState += subAlpha * (mono - _subState);
                double low = _subState;
                double mid = mono - low;
                double originalSide = 0.5 * (tL - tR);
                _sideLow += subAlpha * (originalSide - _sideLow);
                double side = originalSide - _sideLow;

                // Smooth stereo energy share independently of buffer size and level.
                _midPower += powerAlpha * (mid * mid - _midPower);
                _sidePower += powerAlpha * (side * side - _sidePower);
                double power = _midPower + _sidePower;
                if (power > 1e-8)
                    _width += widthAlpha * (1 - 0.9 * _sidePower / power - _width);
                double spread = depth * _width;

                _haloHpState += haloHpAlpha * (mid - _haloHpState);
                double midUpper = mid - _haloHpState;
                ProcessDecorrelator(midUpper, out double haloL, out double haloR);

                // 微哈斯立体声空气延时（1.45ms / 2.15ms 非对称铺开）
                int wp = _delayWritePos;
                _delayBufL[wp] = side;
                _delayBufR[wp] = -side;
                _delayWritePos = (wp + 1) & _delayMask;

                double haasL = ReadDelayLinear(_delayBufL, _delayMask, wp, haasLDelay);
                double haasR = ReadDelayLinear(_delayBufR, _delayMask, wp, haasRDelay);

                double center = mid * (1 - 0.025 * depth);
                double stereo = originalSide + spread * (0.64 * side + 0.14 * (haloL - haloR));
                double stageL = center + stereo + haasL * (0.13 * spread);
                double stageR = center - stereo + haasR * (0.13 * spread);

                // Filter the ambience separately from the direct sound.
                _revHpL += revHpAlpha * (stageL - _revHpL);
                _revHpR += revHpAlpha * (stageR - _revHpR);
                double rInL = stageL - _revHpL;
                double rInR = stageR - _revHpR;

                int erWp = _erWritePos;
                _erBufL[erWp] = rInL;
                _erBufR[erWp] = rInR;
                _erWritePos = (erWp + 1) & _erMask;

                double earlyL =
                    0.30 * ReadDelayLinear(_erBufR, _erMask, erWp, erL1)
                    - 0.23 * ReadDelayLinear(_erBufL, _erMask, erWp, erL2)
                    + 0.19 * ReadDelayLinear(_erBufR, _erMask, erWp, erL3)
                    - 0.14 * ReadDelayLinear(_erBufL, _erMask, erWp, erL4);
                double earlyR =
                    0.30 * ReadDelayLinear(_erBufL, _erMask, erWp, erR1)
                    - 0.23 * ReadDelayLinear(_erBufR, _erMask, erWp, erR2)
                    + 0.19 * ReadDelayLinear(_erBufL, _erMask, erWp, erR3)
                    - 0.14 * ReadDelayLinear(_erBufR, _erMask, erWp, erR4);

                ProcessMicroReverb(rInL * 0.65 + earlyL * 0.35, rInR * 0.65 + earlyR * 0.35,
                    combFeedback, combDamp, out double tailL, out double tailR);

                double earlyMix = 0.17 * depth;
                double tailMix = 0.09 * depth;
                double dryScale = 1.0 - 0.045 * depth;

                outL = low + stageL * dryScale + earlyL * earlyMix + tailL * tailMix;
                outR = low + stageR * dryScale + earlyR * earlyMix + tailR * tailMix;
            }
            else if (mode == SpatialAudioMode.Orbit3D)
            {
                // =========================================================================
                // 3D 旋转环绕 2.0：真实前后 HRTF 耳廓滤波 + 对侧墙面外部化 + 深度 360° 双耳轨迹
                // =========================================================================
                double mono = 0.5 * (inL + inR);
                _subState += subAlpha * (mono - _subState);
                double low = _subState;
                double hiL = inL - low;
                double hiR = inR - low;

                double midHi = 0.5 * (hiL + hiR);
                double focus = 0.58 * depth;
                double srcL = hiL * (1.0 - focus) + midHi * focus;
                double srcR = hiR * (1.0 - focus) + midHi * focus;

                int wp = _delayWritePos;
                _delayBufL[wp] = srcL;
                _delayBufR[wp] = srcR;
                _delayWritePos = (wp + 1) & _delayMask;

                _orbitPhase += phaseStep;
                if (_orbitPhase >= 2.0 * Math.PI) _orbitPhase -= 2.0 * Math.PI;
                double pan = Math.Sin(_orbitPhase);
                double frontBack = Math.Cos(_orbitPhase);

                double p = pan * (0.48 + 0.45 * depth); // 更鲜明的左右轨迹，最大 ±0.93
                double rearFactor = frontBack < 0.0 ? -frontBack : 0.0;
                double frontFactor = frontBack > 0.0 ? frontBack : 0.0;
                double rearDistDelay = rearFactor * (0.00085 * fs * depth); // 后方多一点声程延迟

                double itL = (p > 0.0 ? p * maxItdSamples : 0.0) + rearDistDelay;
                double itR = (p < 0.0 ? -p * maxItdSamples : 0.0) + rearDistDelay;

                double delL = ReadDelayLinear(_delayBufL, _delayMask, wp, itL);
                double delR = ReadDelayLinear(_delayBufR, _delayMask, wp, itR);

                // 远耳头影 + 后方耳廓衰减 + 前方临场提亮（真实前后纵深！）
                double farL = p > 0.0 ? p : 0.0;
                double farR = p < 0.0 ? -p : 0.0;
                double fcL = Math.Max(1650.0, 17500.0 - farL * 14800.0 - rearFactor * 6800.0 * depth);
                double fcR = Math.Max(1650.0, 17500.0 - farR * 14800.0 - rearFactor * 6800.0 * depth);
                double aL = 1.0 - Math.Exp(-2.0 * Math.PI * fcL / fs);
                double aR = 1.0 - Math.Exp(-2.0 * Math.PI * fcR / fs);

                _shadowL += aL * (delL - _shadowL);
                _shadowR += aR * (delR - _shadowR);

                // 前方时补一点 2.8kHz+ 清亮空气感，模拟声源在正前方直达耳廓
                _frontBoostL += frontLpAlpha * (_shadowL - _frontBoostL);
                _frontBoostR += frontLpAlpha * (_shadowR - _frontBoostR);
                double frontPresence = 0.24 * frontFactor * depth;
                double earL = _shadowL + (_shadowL - _frontBoostL) * frontPresence;
                double earR = _shadowR + (_shadowR - _frontBoostR) * frontPresence;

                double angle = (p + 1.0) * (0.25 * Math.PI);
                double rearAtten = 1.0 - 0.22 * rearFactor * depth;
                const double sqrt2 = 1.4142135623730951;
                double directL = earL * Math.Cos(angle) * sqrt2 * rearAtten;
                double directR = earR * Math.Sin(angle) * sqrt2 * rearAtten;

                // 对侧墙面早期反射 + 240Hz 高通空间尾音（消除单耳空洞感，声音在头外绕圈！）
                _revHpL += revHpAlpha * (directL - _revHpL);
                _revHpR += revHpAlpha * (directR - _revHpR);
                double rInL = directL - _revHpL;
                double rInR = directR - _revHpR;

                int erWp = _erWritePos;
                _erBufL[erWp] = rInL;
                _erBufR[erWp] = rInR;
                _erWritePos = (erWp + 1) & _erMask;

                double contraL = 0.34 * ReadDelayLinear(_erBufR, _erMask, erWp, erL2) + 0.20 * ReadDelayLinear(_erBufL, _erMask, erWp, erL3);
                double contraR = 0.34 * ReadDelayLinear(_erBufL, _erMask, erWp, erR2) + 0.20 * ReadDelayLinear(_erBufR, _erMask, erWp, erR3);

                ProcessMicroReverb(rInL * 0.7 + contraL * 0.3, rInR * 0.7 + contraR * 0.3,
                    combFeedback, combDamp, out double tailL, out double tailR);

                double wetScale = (0.14 + 0.16 * depth) * (1.0 + 0.30 * rearFactor);
                double dryScale = 1.0 - 0.22 * depth;
                outL = low + directL * dryScale + contraL * (0.26 * depth) + tailL * wetScale;
                outR = low + directR * dryScale + contraR * (0.26 * depth) + tailR * wetScale;
            }
            else if (mode == SpatialAudioMode.Crossfeed)
            {
                // BS2B 风格自然耳机串音 + 轻微近场监听反射，久听不累
                int wp = _delayWritePos;
                _delayBufL[wp] = inL;
                _delayBufR[wp] = inR;
                _delayWritePos = (wp + 1) & _delayMask;

                double delayedL = ReadDelayLinear(_delayBufL, _delayMask, wp, crossDelaySamples);
                double delayedR = ReadDelayLinear(_delayBufR, _delayMask, wp, crossDelaySamples);

                _crossfeedLpfL += crossAlpha * (delayedL - _crossfeedLpfL);
                _crossfeedLpfR += crossAlpha * (delayedR - _crossfeedLpfR);

                outL = (inL + _crossfeedLpfR * crossFeedGain) * crossDirectScale;
                outR = (inR + _crossfeedLpfL * crossFeedGain) * crossDirectScale;
            }

            _normMix = norm ? Math.Min(1, _normMix + mixStep) : Math.Max(0, _normMix - mixStep);
            if (_normMix > 0)
            {
                if (trackGain.HasStaticGain)
                {
                    // 拥有整曲静态 ReplayGain（官方 gain/peak 或本地快速扫描）：完全跳过实时 AGC，0 抽吸波动
                    double gain = 1 + _normMix * (trackGain.LinearGain - 1);
                    outL *= gain;
                    outR *= gain;
                }
                else
                {
                    // 兜底：无官方 gain 时（如 QQ 音乐）使用单曲锁定实时响度平衡
                    _peakEnv = Math.Max(_peakEnv * peakDecay, Math.Max(Math.Abs(outL), Math.Abs(outR)));
                    _detHpL += detHpAlpha * (outL - _detHpL);
                    _detHpR += detHpAlpha * (outR - _detHpR);
                    double dL = outL - _detHpL;
                    double dR = outR - _detHpR;
                    double energy = 0.5 * (dL * dL + dR * dR);

                    if (energy > SilenceGateEnergy)
                    {
                        bool warming = _normActiveSamples < warmupSamples;
                        if (warming) _normActiveSamples++;

                        double rAlpha = warming ? rmsWarmAlpha : rmsLockAlpha;
                        _rmsEnergy += rAlpha * (energy - _rmsEnergy);

                        double desiredGain = Math.Min(0.89 / Math.Max(_peakEnv, 0.25),
                            Math.Clamp(TargetRms / Math.Sqrt(Math.Max(_rmsEnergy, SilenceGateEnergy)), 0.50, 1.35));

                        // 锁定后设置 ±18%（约 ±1.5 dB）死区：同一首歌正常主歌/副歌起伏完全冻结增益，绝不时大时小
                        double ratio = desiredGain / Math.Max(_normGain, 0.01);
                        if (warming || ratio < 0.84 || ratio > 1.18)
                        {
                            double gAlpha = warming
                                ? gainWarmAlpha
                                : (desiredGain < _normGain ? gainLockDownAlpha : gainLockUpAlpha);
                            _normGain += gAlpha * (desiredGain - _normGain);
                        }
                    }

                    double gain = 1 + _normMix * (_normGain - 1);
                    outL *= gain;
                    outR *= gain;
                }
            }

            // 切歌/拖动进度后的 15ms 防咔哒微淡入
            if (_rampSamplesRemaining > 0)
            {
                double ramp = 1.0 - (double)_rampSamplesRemaining / _rampTotalSamples;
                _rampSamplesRemaining--;
                outL *= ramp;
                outR *= ramp;
            }

            // 旁路交接时同步淡入直通信号，避免突然跳过前瞻延时。
            _wetMix = snap.Bypass ? Math.Max(0, _wetMix - mixStep) : Math.Min(1, _wetMix + mixStep);
            if (_wetMix == 0 && snap.Bypass)
            {
                _dry = true;
                _normMix = 0;
                ResetLimiter();
                return;
            }
            LimitStereo(ref outL, ref outR, attack, hold, release);
            if (_wetMix < 1)
            {
                outL = inL + _wetMix * (outL - inL);
                outR = inR + _wetMix * (outR - inR);
            }
            samples[idx] = (float)Math.Clamp(outL, -0.995, 0.995);
            samples[idx + 1] = (float)Math.Clamp(outR, -0.995, 0.995);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ReadDelayLinear(double[] buffer, int mask, int writePos, double delaySamples)
    {
        if (delaySamples <= 0.0001)
            return buffer[writePos];
        int intDelay = (int)delaySamples;
        double frac = delaySamples - intDelay;
        int idx0 = (writePos - intDelay) & mask;
        int idx1 = (idx0 - 1) & mask;
        return buffer[idx0] + frac * (buffer[idx1] - buffer[idx0]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessDecorrelator(double x, out double outL, out double outR)
    {
        const double g = 0.52;
        double yL = x;
        double yR = x;

        for (int i = 0; i < 2; i++)
        {
            var bL = _decorBufL[i];
            int idxL = _decorIdxL[i];
            double dL = bL[idxL];
            double nextL = -yL * g + dL;
            bL[idxL] = yL + dL * g;
            if (++idxL >= bL.Length) idxL = 0;
            _decorIdxL[i] = idxL;
            yL = nextL;

            var bR = _decorBufR[i];
            int idxR = _decorIdxR[i];
            double dR = bR[idxR];
            double nextR = -yR * g + dR;
            bR[idxR] = yR + dR * g;
            if (++idxR >= bR.Length) idxR = 0;
            _decorIdxR[i] = idxR;
            yR = nextR;
        }

        outL = yL;
        outR = yR;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessMicroReverb(double inL, double inR, double feedback, double damp, out double outL, out double outR)
    {
        double sumL = 0.0;
        double sumR = 0.0;
        double invDamp = 1.0 - damp;

        for (int i = 0; i < 4; i++)
        {
            var bufL = _combBufL[i];
            int idxL = _combIdxL[i];
            double yL = bufL[idxL];
            _combDampL[i] = yL * invDamp + _combDampL[i] * damp;
            bufL[idxL] = inL + _combDampL[i] * feedback;
            if (++idxL >= bufL.Length) idxL = 0;
            _combIdxL[i] = idxL;
            sumL += yL;

            var bufR = _combBufR[i];
            int idxR = _combIdxR[i];
            double yR = bufR[idxR];
            _combDampR[i] = yR * invDamp + _combDampR[i] * damp;
            bufR[idxR] = inR + _combDampR[i] * feedback;
            if (++idxR >= bufR.Length) idxR = 0;
            _combIdxR[i] = idxR;
            sumR += yR;
        }

        double apL = sumL * 0.25;
        double apR = sumR * 0.25;
        const double apGain = 0.45;

        for (int i = 0; i < 2; i++)
        {
            var bufL = _apBufL[i];
            int idxL = _apIdxL[i];
            double dL = bufL[idxL];
            double yL = -apL * apGain + dL;
            bufL[idxL] = apL + dL * apGain;
            if (++idxL >= bufL.Length) idxL = 0;
            _apIdxL[i] = idxL;
            apL = yL;

            var bufR = _apBufR[i];
            int idxR = _apIdxR[i];
            double dR = bufR[idxR];
            double yR = -apR * apGain + dR;
            bufR[idxR] = apR + dR * apGain;
            if (++idxR >= bufR.Length) idxR = 0;
            _apIdxR[i] = idxR;
            apR = yR;
        }

        outL = apL;
        outR = apR;
    }

    private void ResetLimiter()
    {
        Array.Clear(_lookL);
        Array.Clear(_lookR);
        _head = _attackLeft = _holdLeft = 0;
        _capFrames = 0;
        _releaseCap = _queuedGoal = _limitGain = _limitTarget = 1;
    }

    private void LimitStereo(ref double left, ref double right, int attack, int hold, double release)
    {
        double peak = Math.Max(Math.Abs(left), Math.Abs(right));
        double goal = peak > .95 ? .95 / peak : 1;
        if (goal < _limitTarget)
        {
            // 更高峰只能提前压低增益，不能推迟前一个峰的截止时间。
            _limitTarget = goal;
            if (_attackLeft == 0) _attackLeft = attack;
        }
        if (goal < 1 && goal <= _limitTarget)
        {
            _holdLeft = hold;
            _queuedGoal = 1;
        }
        // 释放时仍保护延时线中尚未输出的次峰。
        if (_capFrames == 0)
        {
            _releaseCap = _queuedGoal;
            _queuedGoal = 1;
            _capFrames = _lookL.Length;
        }
        _capFrames--;
        _queuedGoal = Math.Min(_queuedGoal, goal);
        if (_attackLeft > 0)
        {
            _limitGain += (_limitTarget - _limitGain) / _attackLeft;
            _attackLeft--;
        }
        else if (_holdLeft == 0)
        {
            _limitGain = Math.Min(Math.Min(_queuedGoal, _releaseCap), _limitGain + release * (1 - _limitGain));
            _limitTarget = _limitGain;

        }
        if (_holdLeft > 0) _holdLeft--;

        double oldL = _lookL[_head], oldR = _lookR[_head];
        _lookL[_head] = left;
        _lookR[_head] = right;
        if (++_head == _lookL.Length) _head = 0;
        left = oldL * _limitGain;
        right = oldR * _limitGain;
    }
}
