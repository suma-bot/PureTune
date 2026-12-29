using System.Buffers.Binary;
using ManagedBass;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WaveFormat = NAudio.Wave.WaveFormat;

namespace CloudLitePlayer.Services;

/// <summary>
/// 纯托管 Windows Core Audio WASAPI 独占模式输出：
/// - 彻底绕过 Windows 系统混音器与 CAudioLimiter，自动探测设备在独占模式下支持的最高位深
///   （IEEE Float 32 -> PCM 32 -> PCM 24 -> PCM 16 TPDF Dither）并匹配歌曲原生采样率；
/// - 从 decode-only 的 BASSmix 混音流直接拉取 Float32 采样（保留 0ms 无缝连播与 64 位 EQ）；
/// - 同步维护一个无锁 256 点环形采样窗并计算 Hann 窗 FFT，保证独占模式下歌词页频谱海浪依然流畅律动。
/// </summary>
internal sealed class WasapiExclusiveSink : IDisposable
{
    private enum SampleEncoding
    {
        Float32,
        Pcm32,
        Pcm24,
        Pcm16
    }

    private sealed class BassMixerWaveProvider : IWaveProvider
    {
        private readonly Func<int> _getMixerHandle;
        private readonly Func<float> _getVolume;
        private readonly SampleEncoding _encoding;
        private readonly int _bytesPerSample;
        private readonly float[] _floatBuf;
        private readonly float _smooth;
        internal long CompletedReads;
        internal int ShortReads;
        private float _smoothedVol;
        private uint _ditherState = 0x9E3779B9u;

        // 256-sample mono ring buffer for FFT spectrum visualization
        private readonly float[] _spectrumRing = new float[256];
        private int _spectrumWritePos;

        public WaveFormat WaveFormat { get; }

        public BassMixerWaveProvider(WaveFormat waveFormat, SampleEncoding encoding, Func<int> getMixerHandle, Func<float> getVolume)
        {
            WaveFormat = waveFormat;
            _floatBuf = new float[2 * Math.Max(1024, waveFormat.SampleRate / 16)];
            _smooth = (float)(1 - Math.Pow(0.985, 48000.0 / waveFormat.SampleRate));
            _encoding = encoding;
            _bytesPerSample = encoding switch
            {
                SampleEncoding.Float32 => 4,
                SampleEncoding.Pcm32 => 4,
                SampleEncoding.Pcm24 => 3,
                _ => 2
            };
            _getMixerHandle = getMixerHandle;
            _getVolume = getVolume;
            _smoothedVol = getVolume();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int frameBytes = _bytesPerSample * 2;
            int alignedCount = (count / frameBytes) * frameBytes;
            if (alignedCount <= 0) return 0;

            int done = 0;
            while (done < alignedCount)
            {
                int bytes = Math.Min(alignedCount - done, _floatBuf.Length * _bytesPerSample);
                Fill(buffer, offset + done, bytes / _bytesPerSample);
                done += bytes;
            }
            Interlocked.Increment(ref CompletedReads);
            return alignedCount;
        }

        private void Fill(byte[] buffer, int offset, int floatSamplesNeeded)
        {
            int mixer = _getMixerHandle();
            int bytesRead = mixer != 0
                ? Bass.ChannelGetData(mixer, _floatBuf, floatSamplesNeeded * sizeof(float))
                : 0;

            int floatsRead = bytesRead > 0 ? Math.Min(floatSamplesNeeded, bytesRead / sizeof(float)) : 0;
            if (floatsRead < floatSamplesNeeded)
            {
                if (mixer != 0) Interlocked.Increment(ref ShortReads);
                Array.Clear(_floatBuf, floatsRead, floatSamplesNeeded - floatsRead);
            }

            float targetVol = Math.Clamp(_getVolume(), 0f, 1f);
            bool unityGain = targetVol >= 0.9999f && _smoothedVol >= 0.9999f;
            float vol = _smoothedVol;

            // Update volume (bit-perfect bypass at 100% unity gain) + feed spectrum ring buffer
            int pairs = floatSamplesNeeded / 2;
            int ringPos = _spectrumWritePos;
            for (int p = 0; p < pairs; p++)
            {
                int i = p * 2;
                float rawL = float.IsFinite(_floatBuf[i]) ? _floatBuf[i] : 0;
                float rawR = float.IsFinite(_floatBuf[i + 1]) ? _floatBuf[i + 1] : 0;
                // Feed pre-volume mono PCM into the visualizer ring so low listening volume keeps full wave energy
                _spectrumRing[ringPos] = (rawL + rawR) * 0.5f;
                ringPos = (ringPos + 1) & 255;

                float l = rawL;
                float r = rawR;
                if (!unityGain)
                {
                    vol += (targetVol - vol) * _smooth;
                    l *= vol;
                    r *= vol;
                }
                _floatBuf[i] = l;
                _floatBuf[i + 1] = r;
            }
            _spectrumWritePos = ringPos;
            _smoothedVol = unityGain ? 1f : (Math.Abs(targetVol - vol) < 0.0005f ? targetVol : vol);

            // Pack Float32 into negotiated hardware Exclusive format
            int outPos = offset;
            switch (_encoding)
            {
                case SampleEncoding.Float32:
                    Buffer.BlockCopy(_floatBuf, 0, buffer, offset, floatSamplesNeeded * sizeof(float));
                    break;

                case SampleEncoding.Pcm32:
                    for (int i = 0; i < floatSamplesNeeded; i++)
                    {
                        double clamped = Math.Clamp((double)_floatBuf[i], -1.0, 1.0);
                        int sample = clamped >= 1.0 ? int.MaxValue : (int)Math.Round(clamped * 2147483648.0);
                        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(outPos, 4), sample);
                        outPos += 4;
                    }
                    break;

                case SampleEncoding.Pcm24:
                    for (int i = 0; i < floatSamplesNeeded; i++)
                    {
                        double clamped = Math.Clamp((double)_floatBuf[i], -1.0, 1.0);
                        int sample = (int)Math.Round(clamped * 8388608.0);
                        sample = Math.Clamp(sample, -8388608, 8388607);
                        buffer[outPos++] = (byte)(sample & 0xFF);
                        buffer[outPos++] = (byte)((sample >> 8) & 0xFF);
                        buffer[outPos++] = (byte)((sample >> 16) & 0xFF);
                    }
                    break;

                case SampleEncoding.Pcm16:
                    for (int i = 0; i < floatSamplesNeeded; i++)
                    {
                        // TPDF triangular dither to eliminate 16-bit quantization distortion
                        float dither = _floatBuf[i] == 0f ? 0f : (NextUniform() - NextUniform()) * (1.0f / 32768.0f);
                        double clamped = Math.Clamp((double)_floatBuf[i] + dither, -1.0, 1.0);
                        short sample = (short)Math.Clamp((int)Math.Round(clamped * 32768.0), short.MinValue, short.MaxValue);
                        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(outPos, 2), sample);
                        outPos += 2;
                    }
                    break;
            }

            if (floatsRead < floatSamplesNeeded)
                Array.Clear(buffer, offset + floatsRead * _bytesPerSample, (floatSamplesNeeded - floatsRead) * _bytesPerSample);
        }

        private float NextUniform()
        {
            uint x = _ditherState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _ditherState = x;
            return (x & 0x00FFFFFF) / 16777216.0f;
        }

        public bool TryCopySpectrum(float[] fft128)
        {
            if (fft128 == null || fft128.Length < 128) return false;
            const int n = 256;
            Span<double> re = stackalloc double[n];
            Span<double> im = stackalloc double[n];
            int start = _spectrumWritePos;

            for (int i = 0; i < n; i++)
            {
                double win = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
                re[i] = _spectrumRing[(start + i) & 255] * win;
                im[i] = 0.0;
            }

            // In-place Radix-2 Cooley-Tukey FFT (256 points, ~20 microseconds)
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wLenR = Math.Cos(ang);
                double wLenI = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double wR = 1.0, wI = 0.0;
                    int half = len >> 1;
                    for (int k = 0; k < half; k++)
                    {
                        double uR = re[i + k], uI = im[i + k];
                        double vR = re[i + k + half] * wR - im[i + k + half] * wI;
                        double vI = re[i + k + half] * wI + im[i + k + half] * wR;
                        re[i + k] = uR + vR;
                        im[i + k] = uI + vI;
                        re[i + k + half] = uR - vR;
                        im[i + k + half] = uI - vI;
                        double nextR = wR * wLenR - wI * wLenI;
                        wI = wR * wLenI + wI * wLenR;
                        wR = nextR;
                    }
                }
            }

            const double norm = 2.0 / n;
            for (int i = 0; i < 128; i++)
            {
                fft128[i] = (float)(Math.Sqrt(re[i] * re[i] + im[i] * im[i]) * norm);
            }
            return true;
        }
    }

    private WasapiOut? _wasapiOut;
    private MMDevice? _activeDevice;
    private BassMixerWaveProvider? _provider;

    private sealed record Plan(string Device, int Request, WaveFormat Format, SampleEncoding Encoding, long Stamp);
    private volatile Plan[] _plans = [];
    private volatile string? _endpoint;

    private Plan? Cached(string id, int request)
    {
        foreach (var p in _plans)
            if (p.Request == request && p.Device == id && Environment.TickCount64 - p.Stamp < 600000)
                return p;
        return null;
    }

    private Plan? Probe(MMDeviceEnumerator enumerator, string id, int request)
    {
        if (Cached(id, request) is { } known) return known;
        using var device = enumerator.GetDevice(id);
        foreach (int rate in BuildCandidateRates(request))
        {
            if (!TryProbeRate(device, rate, out var fmt, out var encoding)) continue;
            var plan = new Plan(id, request, fmt!, encoding, Environment.TickCount64);
            _plans = _plans.Where(p => p.Device == id && p.Request != request)
                           .TakeLast(7).Append(plan).ToArray();
            return plan;
        }
        return null;
    }

    internal void PrepareRate(int rate)
    {
        var id = _endpoint;
        if (id == null || rate == SampleRate || rate is < 44100 or > 384000 || Cached(id, rate) != null) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            Probe(enumerator, id, rate);
        }
        catch (Exception ex) { DiagnosticLogger.Warn("WASAPI", $"Preflight: {ex.Message}"); }
    }

    internal bool NeedsSwitch(int rate) => rate is >= 44100 and <= 384000 && rate != SampleRate &&
        (_endpoint == null || Cached(_endpoint, rate)?.Format.SampleRate != SampleRate);

    // Mixtime end occurs during a pull. Let that pull finish and the device
    // request the next buffer before closing the old client. Never wait on the audio thread.
    internal void DrainBoundary()
    {
        var p = _provider;
        if (p == null) return;
        long start = Environment.TickCount64, reads = Interlocked.Read(ref p.CompletedReads);
        while (ReferenceEquals(p, _provider) && Environment.TickCount64 - start < 130 &&
               Interlocked.Read(ref p.CompletedReads) - reads < 2)
            Thread.Sleep(2);
    }

    public int SampleRate { get; private set; }
    public int BitDepth { get; private set; }
    public bool IsFloat { get; private set; }
    public string DeviceName { get; private set; } = string.Empty;
    public string? ActiveEndpointId => _endpoint;
    public bool IsRunning => _wasapiOut != null;

    public bool TryStart(string? preferredDeviceName, int requestedRate, Func<int> getMixerHandle, Func<float> getVolume, out string? error)
    {
        Stop();
        error = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? deviceId = ResolveDeviceId(enumerator, preferredDeviceName, out string resolvedName);
            if (string.IsNullOrEmpty(deviceId))
            {
                error = "未找到可用的 WASAPI 音频输出设备";
                return false;
            }

            // 1) 用独立 MMDevice 探测独占模式支持的最佳采样率与位深
            var plan = Probe(enumerator, deviceId, requestedRate);
            var bestFormat = plan?.Format;
            if (bestFormat == null)
            {
                error = $"设备「{resolvedName}」不支持独占模式（常见于蓝牙耳机或驱动被其他软件独占）";
                return false;
            }

            var bestEncoding = plan!.Encoding;
            int bestBits = bestFormat.BitsPerSample;
            bool bestIsFloat = bestEncoding == SampleEncoding.Float32;

            // 2) 使用全新的 MMDevice 实例打开 WasapiOut（事件驱动优先，驱动不兼容时自动回退轮询独占）
            Exception? openErr = null;
            foreach (var (eventSync, latencyMs) in new[] { (true, 40), (false, 60) })
            {
                MMDevice? dev = null;
                WasapiOut? wasapi = null;
                try
                {
                    dev = enumerator.GetDevice(deviceId);
                    wasapi = new WasapiOut(dev, AudioClientShareMode.Exclusive, eventSync, latencyMs);
                    var provider = new BassMixerWaveProvider(bestFormat, bestEncoding, getMixerHandle, getVolume);
                    wasapi.Init(provider);
                    wasapi.Play();

                    _endpoint = deviceId;
                    _activeDevice = dev;
                    _wasapiOut = wasapi;
                    _provider = provider;
                    SampleRate = bestFormat.SampleRate;
                    BitDepth = bestBits;
                    IsFloat = bestIsFloat;
                    DeviceName = resolvedName;

                    DiagnosticLogger.Info("WASAPI",
                        $"Exclusive started: {resolvedName} | {SampleRate}Hz / {BitDepth}-bit {(IsFloat ? "Float" : "PCM")} | eventSync={eventSync}");
                    return true;
                }
                catch (Exception ex)
                {
                    openErr = ex;
                    try { wasapi?.Dispose(); } catch { }
                    try { dev?.Dispose(); } catch { }
                }
            }

            _plans = [];
            error = $"独占模式打开失败（可能正被其他应用占用）：{openErr?.Message}";
            DiagnosticLogger.Warn("WASAPI", $"Exclusive start failed on {resolvedName}: {openErr?.Message}");
            return false;
        }
        catch (Exception ex)
        {
            error = $"WASAPI 独占初始化异常：{ex.Message}";
            DiagnosticLogger.Warn("WASAPI", $"Exclusive init exception: {ex.Message}");
            return false;
        }
    }

    private static List<int> BuildCandidateRates(int requestedRate)
    {
        var list = new List<int>(6);
        if (requestedRate is >= 44100 and <= 384000)
            list.Add(requestedRate);
        // Prioritize the source clock family, nearest octave first.
        int[] family = [44100, 88200, 176400, 352800];
        int[] other = [48000, 96000, 192000, 384000];
        if (requestedRate % 44100 != 0) (family, other) = (other, family);
        foreach (int r in family.OrderBy(r => Math.Abs(Math.Log2(r / (double)Math.Max(1, requestedRate))))
                                .Concat(other))
        {
            if (!list.Contains(r)) list.Add(r);
        }
        return list;
    }

    private static WaveFormat Pcm32Extensible(int rate)
    {
        // NAudio's 32-bit extensible constructor defaults to IEEE float.
        // WAVEFORMATEXTENSIBLE.SubFormat immediately follows the 18-byte
        // WAVEFORMATEX, 2-byte valid bits and 4-byte channel mask.
        var ptr = WaveFormat.MarshalToPtr(new WaveFormatExtensible(rate, 32, 2));
        try
        {
            var pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
            System.Runtime.InteropServices.Marshal.Copy(pcm.ToByteArray(), 0, ptr + 24, 16);
            var format = (WaveFormatExtensible)WaveFormat.MarshalFromPtr(ptr);
            if (format.SubFormat != pcm) throw new InvalidOperationException("Invalid PCM subtype");
            return format;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
    }

    private static bool TryProbeRate(MMDevice device, int rate, out WaveFormat? format, out SampleEncoding encoding)
    {
        var candidates = new (WaveFormat Format, SampleEncoding Enc)[]
        {
            (WaveFormat.CreateIeeeFloatWaveFormat(rate, 2), SampleEncoding.Float32),
            (new WaveFormatExtensible(rate, 32, 2), SampleEncoding.Float32),
            (Pcm32Extensible(rate), SampleEncoding.Pcm32),
            (new WaveFormat(rate, 32, 2), SampleEncoding.Pcm32),
            (new WaveFormatExtensible(rate, 24, 2), SampleEncoding.Pcm24),
            (new WaveFormat(rate, 24, 2), SampleEncoding.Pcm24),
            (new WaveFormat(rate, 16, 2), SampleEncoding.Pcm16)
        };

        var audioClient = device.AudioClient;
        foreach (var c in candidates)
        {
            try
            {
                if (audioClient.IsFormatSupported(AudioClientShareMode.Exclusive, c.Format))
                {
                    format = c.Format;
                    encoding = c.Enc;
                    return true;
                }
            }
            catch { }
        }

        format = null;
        encoding = SampleEncoding.Pcm32;
        return false;
    }

    private static string? ResolveDeviceId(MMDeviceEnumerator enumerator, string? preferredName, out string resolvedName)
    {
        resolvedName = "系统默认输出设备";
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            string target = preferredName.Trim();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d)
                {
                    string fn = d.FriendlyName?.Trim() ?? string.Empty;
                    if (string.Equals(fn, target, StringComparison.OrdinalIgnoreCase) ||
                        fn.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                        target.Contains(fn, StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedName = fn;
                        return d.ID;
                    }
                }
            }
        }

        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            resolvedName = def.FriendlyName?.Trim() ?? "系统默认输出设备";
            return def.ID;
        }
        catch
        {
            return null;
        }
    }

    public bool TryGetSpectrum(float[] fft128) => _provider?.TryCopySpectrum(fft128) == true;

    public void Stop()
    {
        var w = _wasapiOut;
        var d = _activeDevice;
        _wasapiOut = null;
        _activeDevice = null;
        _endpoint = null;
        var provider = _provider;
        _provider = null;
        SampleRate = 0;
        BitDepth = 0;
        IsFloat = false;

        if (w != null)
        {
            try { w.Stop(); } catch { }
            try { w.Dispose(); } catch { }
        }
        if (provider != null && provider.ShortReads > 0)
            DiagnosticLogger.Warn("WASAPI", $"Mixer short reads: {provider.ShortReads}");
        if (d != null)
        {
            try { d.Dispose(); } catch { }
        }
    }

    public void Dispose() => Stop();
}
