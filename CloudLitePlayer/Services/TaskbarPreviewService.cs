using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>按需向 DWM 提交封面缩略图，底部使用 Windows 原生缩略图工具栏。</summary>
internal sealed class TaskbarPreviewService : IDisposable
{
    private const int WmDwmSendIconicThumbnail = 0x0323;
    private const int WmDwmSendIconicLivePreviewBitmap = 0x0326;
    private const int WmDwmCompositionChanged = 0x031E;
    private const int DwmwaForceIconicRepresentation = 7;
    private const int DwmwaHasIconicBitmap = 10;
    private readonly Window _window;
    private readonly TaskbarItemInfo _itemInfo;
    private readonly ThumbButtonInfo _previous;
    private readonly ThumbButtonInfo _playPause;
    private readonly ThumbButtonInfo _next;
    private readonly ImageSource _playIcon;
    private readonly ImageSource _pauseIcon;
    private HwndSource? _source;
    private TrackItem? _track;
    private ImageSource? _cover;
    private bool _customPreviewEnabled;
    private bool _disposed;

    // 只观察实际原生提交结果，供链接此服务的 Windows 集成检查验证消息路径。
    internal event Action<bool, int, int, int>? BitmapSubmitted;

    public TaskbarPreviewService(Window window, Action previous, Action playPause, Action next)
    {
        _window = window;
        _playIcon = CreateButtonImage("IconPlayGeometry");
        _pauseIcon = CreateButtonImage("IconPauseGeometry");
        _previous = CreateButton("上一首", CreateButtonImage("IconPrevGeometry"), previous);
        _playPause = CreateButton("播放", _playIcon, playPause);
        _next = CreateButton("下一首", CreateButtonImage("IconNextGeometry"), next);
        _itemInfo = new TaskbarItemInfo
        {
            Description = "PureTune · 尚未播放歌曲",
            ThumbButtonInfos = new ThumbButtonInfoCollection { _previous, _playPause, _next }
        };
        window.TaskbarItemInfo = _itemInfo;
        window.SourceInitialized += OnSourceInitialized;
        window.Closed += OnClosed;
        if (PresentationSource.FromVisual(window) is HwndSource source)
            Attach(source);
    }

    private static ThumbButtonInfo CreateButton(string description, ImageSource image, Action action)
    {
        var button = new ThumbButtonInfo
        {
            Description = description,
            ImageSource = image,
            IsEnabled = false,
            // 连续切歌时保持预览展开，也不激活主窗口。
            DismissWhenClicked = false
        };
        button.Click += (_, _) => action();
        return button;
    }

    private ImageSource CreateButtonImage(string resourceKey)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            // 固定深色底使图标在 Windows 的浅色、深色任务栏上都清晰可见。
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 36, 44)), null,
                new Rect(0, 0, 28, 28), 5, 5);
            if (_window.TryFindResource(resourceKey) is Geometry geometry)
            {
                dc.PushTransform(new TranslateTransform(4, 4));
                dc.PushTransform(new ScaleTransform(20.0 / 24, 20.0 / 24));
                dc.DrawGeometry(Brushes.White, null, geometry);
                dc.Pop();
                dc.Pop();
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    public void SetTrack(TrackItem track)
    {
        if (_disposed) return;
        if (!ReferenceEquals(_track, track))
        {
            _track = track;
            _cover = null; // 新封面到达之前不展示上一首的封面。
        }
        _itemInfo.Description = $"{track.Name} — {track.Artists} | PureTune";
        _previous.IsEnabled = _playPause.IsEnabled = _next.IsEnabled = true;
        InvalidatePreview();
    }

    public void SetArtwork(TrackItem track, ImageSource cover)
    {
        if (_disposed || !ReferenceEquals(track, _track)) return;
        _cover = cover;
        InvalidatePreview();
    }

    public void SetPlaying(bool playing)
    {
        if (_disposed) return;
        _playPause.Description = playing ? "暂停" : "播放";
        _playPause.ImageSource = playing ? _pauseIcon : _playIcon;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(_window) is HwndSource source)
            Attach(source);
    }

    private void Attach(HwndSource source)
    {
        if (_source != null || _disposed) return;
        _source = source;
        source.AddHook(WndProc);
        EnableCustomPreview();
    }

    private void EnableCustomPreview()
    {
        if (_source == null) return;
        int enabled = 1;
        int forceResult = DwmSetWindowAttribute(_source.Handle, DwmwaForceIconicRepresentation, ref enabled, sizeof(int));
        int bitmapResult = DwmSetWindowAttribute(_source.Handle, DwmwaHasIconicBitmap, ref enabled, sizeof(int));
        _customPreviewEnabled = forceResult >= 0 && bitmapResult >= 0;
        if (!_customPreviewEnabled)
        {
            // DWM 不可用时继续保留原生窗口缩略图与播放按钮。
            int disabled = 0;
            DwmSetWindowAttribute(_source.Handle, DwmwaForceIconicRepresentation, ref disabled, sizeof(int));
            DwmSetWindowAttribute(_source.Handle, DwmwaHasIconicBitmap, ref disabled, sizeof(int));
        }
        InvalidatePreview();
    }

    private void InvalidatePreview()
    {
        if (_customPreviewEnabled && _source != null)
            DwmInvalidateIconicBitmaps(_source.Handle);
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDwmCompositionChanged)
        {
            EnableCustomPreview();
        }
        else if (_customPreviewEnabled && message == WmDwmSendIconicThumbnail)
        {
            long size = lParam.ToInt64();
            int width = (int)((size >> 16) & 0xffff);
            int height = (int)(size & 0xffff);
            handled = SubmitBitmap(hwnd, width, height, livePreview: false);
        }
        else if (_customPreviewEnabled && message == WmDwmSendIconicLivePreviewBitmap)
        {
            // Aero Peek 也按需绘制封面；不依赖最小化后停止刷新的可视树。
            handled = SubmitBitmap(hwnd, 400, 400, livePreview: true);
        }
        return IntPtr.Zero;
    }

    private BitmapSource RenderCover(int maximumWidth, int maximumHeight)
    {
        int size = Math.Clamp(Math.Min(maximumWidth, maximumHeight), 1, 512);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(18, 18, 24)), null, new Rect(0, 0, size, size));
            if (_cover != null)
            {
                var brush = new ImageBrush(_cover) { Stretch = Stretch.UniformToFill };
                dc.DrawRectangle(brush, null, new Rect(0, 0, size, size));
            }
            else if (_window.Icon != null)
            {
                double inset = size * 0.22;
                dc.DrawImage(_window.Icon, new Rect(inset, inset, size - 2 * inset, size - 2 * inset));
            }
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private bool SubmitBitmap(IntPtr hwnd, int width, int height, bool livePreview)
    {
        if (width <= 0 || height <= 0) return false;
        IntPtr handle = IntPtr.Zero;
        try
        {
            var bitmap = RenderCover(width, height);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            var info = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = bitmap.PixelWidth,
                Height = -bitmap.PixelHeight, // top-down DIB，与 WPF 像素行序相同。
                Planes = 1,
                BitCount = 32,
                SizeImage = (uint)pixels.Length
            };
            handle = CreateDIBSection(IntPtr.Zero, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (handle == IntPtr.Zero || bits == IntPtr.Zero) return false;
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            int result = livePreview
                ? DwmSetIconicLivePreviewBitmap(hwnd, handle, IntPtr.Zero, 0)
                : DwmSetIconicThumbnail(hwnd, handle, 0);
            if (result < 0) Trace.WriteLine($"Taskbar preview DWM HRESULT: 0x{result:X8} (live={livePreview})");
            BitmapSubmitted?.Invoke(livePreview, bitmap.PixelWidth, bitmap.PixelHeight, result);
            return result >= 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException)
        {
            Trace.WriteLine($"Taskbar preview: {ex.Message}");
            return false;
        }
        finally
        {
            // DWM 在调用内复制位图；每次请求完成后立即释放 GDI 句柄。
            if (handle != IntPtr.Zero) DeleteObject(handle);
        }
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.SourceInitialized -= OnSourceInitialized;
        _window.Closed -= OnClosed;
        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            int disabled = 0;
            DwmSetWindowAttribute(_source.Handle, DwmwaForceIconicRepresentation, ref disabled, sizeof(int));
            DwmSetWindowAttribute(_source.Handle, DwmwaHasIconicBitmap, ref disabled, sizeof(int));
        }
        _source = null;
        _customPreviewEnabled = false;
        _track = null;
        _cover = null;
        if (ReferenceEquals(_window.TaskbarItemInfo, _itemInfo)) _window.TaskbarItemInfo = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmInvalidateIconicBitmaps(IntPtr hwnd);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicThumbnail(IntPtr hwnd, IntPtr bitmap, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicLivePreviewBitmap(IntPtr hwnd, IntPtr bitmap, IntPtr offset, uint flags);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
