using System.Runtime.InteropServices;

namespace CloudLitePlayer.Services;

/// <summary>
/// 极轻量 Windows Core Audio 实时音频峰值采样器（零 NuGet 依赖，零每帧分配）。
/// 用于驱动沉浸歌词页的 Apple Music 同款封面律动与背光呼吸效果。
/// </summary>
public sealed class AudioPeakMeter : IDisposable
{
    private IAudioMeterInformation? _meter;
    private IMMDevice? _device;
    private IMMDeviceEnumerator? _enumerator;
    private bool _initAttempted;
    private bool _disposed;

    public float GetPeak()
    {
        if (_disposed)
            return -1f;

        if (!_initAttempted)
            Initialize();

        if (_meter == null)
            return -1f;

        try
        {
            int hr = _meter.GetPeakValue(out float peak);
            return hr == 0 ? Math.Clamp(peak, 0f, 1f) : -1f;
        }
        catch
        {
            return -1f;
        }
    }

    private void Initialize()
    {
        _initAttempted = true;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (type == null)
                return;

            _enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (_enumerator == null)
                return;

            int hr = _enumerator.GetDefaultAudioEndpoint(0, 1, out _device);
            if (hr != 0 || _device == null)
                return;

            var iidMeter = typeof(IAudioMeterInformation).GUID;
            hr = _device.Activate(ref iidMeter, 23, IntPtr.Zero, out var obj);
            if (hr == 0 && obj is IAudioMeterInformation meter)
                _meter = meter;
        }
        catch
        {
            _meter = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_meter != null) { try { Marshal.ReleaseComObject(_meter); } catch { } _meter = null; }
        if (_device != null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
        if (_enumerator != null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);
    }
}
