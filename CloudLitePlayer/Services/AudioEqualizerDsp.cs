using System.Runtime.InteropServices;

namespace CloudLitePlayer.Services;

public sealed record EqPreset(string Key, string Name, double[] Bands);

/// <summary>
/// 64 位双精度浮点 10 段参数均衡器（RBJ Biquad Direct Form II Transposed）：
/// - 支持任意采样率（44.1kHz ~ 384kHz），完全运行在 64-bit double 内部状态，无 DX8 频点上限与量化噪声；
/// - 关闭或全部频段为 0 dB 时自动直通（Bit-Perfect Bypass，零计算、零改动原始采样）；
/// - 内置柔和防削波前置衰减 + 透明软拐点限幅器，大幅提升低频也不会产生破音削顶。
/// </summary>
public sealed class AudioEqualizerDsp
{
    public const int BandCount = 10;

    public static readonly double[] CenterFrequencies =
        [31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0];

    public static readonly string[] BandLabels =
        ["31", "62", "125", "250", "500", "1K", "2K", "4K", "8K", "16K"];

    public static readonly EqPreset[] Presets =
    [
        new("Flat",     "直通均衡", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        new("HiFi",     "发烧清晰", [1.5, 2.0, 0.5, -0.5, 0, 0.5, 1.5, 2.5, 3.0, 2.5]),
        new("Vocal",    "温暖人声", [-1.0, -0.5, 0.5, 1.5, 2.5, 3.0, 2.0, 1.0, 0.5, 0]),
        new("Bass",     "澎湃低音", [5.0, 4.5, 3.0, 1.0, 0, -0.5, 0, 0.5, 1.0, 1.0]),
        new("Stage",    "现场声场", [2.5, 2.0, 0.5, -1.0, -1.5, 0, 1.5, 2.5, 3.0, 2.0]),
        new("Night",    "深夜耐听", [2.0, 2.5, 1.5, 0.5, 0, -0.5, -1.0, -1.5, -2.0, -2.5]),
        new("Acoustic", "原声清透", [0.5, 1.0, 0.5, 0, 0.5, 1.0, 1.5, 2.0, 2.5, 1.5])
    ];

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

    private sealed class Snapshot
    {
        public readonly bool Bypass;
        public readonly double PreampLinear;
        public readonly BiquadCoeffs[] Bands;

        public Snapshot(bool bypass, double preampLinear, BiquadCoeffs[] bands)
        {
            Bypass = bypass;
            PreampLinear = preampLinear;
            Bands = bands;
        }
    }

    private readonly object _configLock = new();
    private readonly double[] _gainsDb = new double[BandCount];
    private bool _enabled;
    private int _sampleRate = 48000;

    // 音频回调线程独占状态（零锁访问），配置快照通过 Volatile 原子替换
    private Snapshot _snapshot = new(true, 1.0, new BiquadCoeffs[BandCount]);
    private readonly double[] _z1L = new double[BandCount];
    private readonly double[] _z2L = new double[BandCount];
    private readonly double[] _z1R = new double[BandCount];
    private readonly double[] _z2R = new double[BandCount];
    private volatile int _resetStateFlag;

    public bool Enabled
    {
        get { lock (_configLock) return _enabled; }
    }

    public bool IsBypass => Volatile.Read(ref _snapshot).Bypass;

    public double[] GetBandsCopy()
    {
        lock (_configLock)
            return [.. _gainsDb];
    }

    public void Configure(bool enabled, IReadOnlyList<double>? bandsDb, int? sampleRate = null)
    {
        lock (_configLock)
        {
            _enabled = enabled;
            if (bandsDb != null)
            {
                for (int i = 0; i < BandCount; i++)
                {
                    double v = i < bandsDb.Count && double.IsFinite(bandsDb[i]) ? bandsDb[i] : 0.0;
                    _gainsDb[i] = Math.Clamp(v, -12.0, 12.0);
                }
            }

            if (sampleRate is > 8000 and <= 768000 && sampleRate.Value != _sampleRate)
            {
                _sampleRate = sampleRate.Value;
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

    public void ResetFilterState() => Interlocked.Exchange(ref _resetStateFlag, 1);

    private void RebuildSnapshotLocked()
    {
        bool anyActive = false;
        double maxBoost = 0.0;
        var coeffs = new BiquadCoeffs[BandCount];

        if (_enabled)
        {
            for (int i = 0; i < BandCount; i++)
            {
                double db = _gainsDb[i];
                if (Math.Abs(db) < 0.05 || CenterFrequencies[i] >= _sampleRate * 0.45)
                {
                    coeffs[i] = default;
                    continue;
                }

                anyActive = true;
                if (db > maxBoost) maxBoost = db;
                coeffs[i] = i switch
                {
                    0 => ComputeLowShelf(_sampleRate, CenterFrequencies[i], db, 0.75),
                    BandCount - 1 => ComputeHighShelf(_sampleRate, CenterFrequencies[i], db, 0.75),
                    _ => ComputePeaking(_sampleRate, CenterFrequencies[i], db, 1.41)
                };
            }
        }

        // 温和自适应前置衰减（只扣掉峰值增益的一半，避免音量骤降的同时留出充裕动态余量）
        double preampDb = maxBoost > 0.5 ? -Math.Min(6.0, maxBoost * 0.52) : 0.0;
        double preampLinear = preampDb < 0 ? Math.Pow(10.0, preampDb / 20.0) : 1.0;

        Volatile.Write(ref _snapshot, new Snapshot(!anyActive, preampLinear, coeffs));
    }

    private static BiquadCoeffs ComputePeaking(double fs, double f0, double gainDb, double q)
    {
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
        if (snap.Bypass || buffer == IntPtr.Zero || lengthBytes < 8)
            return;

        int floatCount = lengthBytes / sizeof(float);
        ProcessStereoFloatSpan(new Span<float>((void*)buffer, floatCount), snap);
    }

    private void ProcessStereoFloatSpan(Span<float> samples, Snapshot snap)
    {
        if (Interlocked.Exchange(ref _resetStateFlag, 0) != 0)
        {
            Array.Clear(_z1L);
            Array.Clear(_z2L);
            Array.Clear(_z1R);
            Array.Clear(_z2R);
        }

        var bands = snap.Bands;
        double preamp = snap.PreampLinear;
        int pairs = samples.Length / 2;

        for (int s = 0; s < pairs; s++)
        {
            int idx = s * 2;
            double l = samples[idx] * preamp;
            double r = samples[idx + 1] * preamp;

            for (int b = 0; b < BandCount; b++)
            {
                ref readonly var c = ref bands[b];
                if (!c.Active) continue;

                double outL = c.B0 * l + _z1L[b];
                _z1L[b] = c.B1 * l - c.A1 * outL + _z2L[b];
                _z2L[b] = c.B2 * l - c.A2 * outL;
                l = outL;

                double outR = c.B0 * r + _z1R[b];
                _z1R[b] = c.B1 * r - c.A1 * outR + _z2R[b];
                _z2R[b] = c.B2 * r - c.A2 * outR;
                r = outR;
            }

            samples[idx] = (float)SoftLimit(l);
            samples[idx + 1] = (float)SoftLimit(r);
        }
    }

    private static double SoftLimit(double x)
    {
        const double knee = 0.94;
        const double headroom = 0.058;
        double ax = Math.Abs(x);
        if (ax <= knee) return x;
        double limited = knee + headroom * Math.Tanh((ax - knee) / headroom);
        return x >= 0 ? limited : -limited;
    }
}
