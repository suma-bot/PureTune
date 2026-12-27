using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// 任务栏悬停封面预览（DWM Iconic Thumbnail + Live Preview）与原生缩略图播放控制栏。
/// 始终按 Windows 请求的完整宽屏 maxWidth × maxHeight 渲染（柔和模糊封面背景 + 居中高清圆角专辑封面），
/// 保证 Alt+Tab / Win+Tab 卡片尺寸与常规应用完全一致、绝不缩小；支持一键切回系统原生实时窗口画面。
/// </summary>
internal sealed class TaskbarPreviewService : IDisposable
{
    private const int DwmwaForceIconicRepresentation = 7;
    private const int DwmwaHasIconicBitmap = 10;
    private const int WmDwmSendIconicThumbnail = 0x0323;
    private const int WmDwmSendIconicLivePreviewBitmap = 0x0326;
    private const int BiRgb = 0;

    private readonly Window _window;
    private readonly TaskbarItemInfo _itemInfo;
    private readonly ThumbButtonInfo _previous;
    private readonly ThumbButtonInfo _playPause;
    private readonly ThumbButtonInfo _next;
    private readonly ImageSource _playIcon;
    private readonly ImageSource _pauseIcon;
    private HwndSource? _source;
    private TrackItem? _track;
    private BitmapSource? _cover;
    private BitmapSource? _blurredBackdrop;
    private WeakReference<RenderTargetBitmap>? _thumbnailTarget, _liveTarget;
    private bool _coverPreviewEnabled = true;
    private bool _disposed;

    internal event Action<bool, int, int, int>? BitmapSubmitted;

    public TaskbarPreviewService(Window window, Action previous, Action playPause, Action next, bool coverPreviewEnabled = true)
    {
        _window = window;
        _coverPreviewEnabled = coverPreviewEnabled;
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

    public void SetCoverPreviewEnabled(bool enabled)
    {
        if (_disposed || _coverPreviewEnabled == enabled) return;
        _coverPreviewEnabled = enabled;
        ApplyDwmAttributes();
        if (enabled && _source != null)
        {
            try { DwmInvalidateIconicBitmaps(_source.Handle); } catch { }
        }
    }

    private long _artworkVersion;

    public void SetTrack(TrackItem track)
    {
        if (_disposed) return;
        if (_track?.Source != track.Source || _track.Id != track.Id)
        {
            Interlocked.Increment(ref _artworkVersion);
            _cover = _blurredBackdrop = null;
        }
        _track = track;
        _itemInfo.Description = $"{track.Name} — {track.Artists} | PureTune";
        _previous.IsEnabled = _playPause.IsEnabled = _next.IsEnabled = true;
        InvalidateIconic();
    }

    public async void SetArtwork(TrackItem track, ImageSource cover)
    {
        if (_disposed || _track?.Source != track.Source || _track.Id != track.Id ||
            cover is not BitmapSource bmp || ReferenceEquals(_cover, bmp)) return;

        long version = Interlocked.Increment(ref _artworkVersion);
        var identity = (track.Source, track.Id);
        try
        {
            var frozen = bmp.IsFrozen ? bmp : (BitmapSource)bmp.GetAsFrozen();
            _cover = frozen;
            _blurredBackdrop = null;
            var result = await Task.Run(() => Volatile.Read(ref _artworkVersion) == version
                ? BuildBlurredBackdrop(frozen) : null);
            if (_disposed || version != _artworkVersion || _track == null ||
                (_track.Source, _track.Id) != identity) return;
            _blurredBackdrop = result;
            InvalidateIconic();
        }
        catch (Exception error)
        {
            if (!_disposed && version == _artworkVersion)
            {
                _cover = bmp;
                InvalidateIconic();
                DiagnosticLogger.Warn("Taskbar", $"Preview unavailable: {error.GetType().Name}");
            }
        }
    }

    public void SetPlaying(bool playing)
    {
        if (_disposed) return;
        _playPause.Description = playing ? "暂停" : "播放";
        _playPause.ImageSource = playing ? _pauseIcon : _playIcon;
    }

    private void InvalidateIconic()
    {
        if (!_coverPreviewEnabled || _source == null || _disposed) return;
        try { DwmInvalidateIconicBitmaps(_source.Handle); } catch { }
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
        _source.AddHook(WndProcHook);
        ApplyDwmAttributes();
    }

    private void ApplyDwmAttributes()
    {
        if (_source == null || _disposed) return;
        int flag = _coverPreviewEnabled ? 1 : 0;
        try
        {
            DwmSetWindowAttribute(_source.Handle, DwmwaForceIconicRepresentation, ref flag, sizeof(int));
            DwmSetWindowAttribute(_source.Handle, DwmwaHasIconicBitmap, ref flag, sizeof(int));
            if (_coverPreviewEnabled)
                DwmInvalidateIconicBitmaps(_source.Handle);
        }
        catch { }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_coverPreviewEnabled || _disposed)
            return IntPtr.Zero;

        if (msg == WmDwmSendIconicThumbnail)
        {
            long lp = lParam.ToInt64();
            int maxW = Math.Clamp((int)((lp >> 16) & 0xFFFF), 32, 1920);
            int maxH = Math.Clamp((int)(lp & 0xFFFF), 32, 1080);
            int side = Math.Min(maxW, maxH);
            SubmitThumbnail(hwnd, side, side, isLivePreview: false);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmDwmSendIconicLivePreviewBitmap)
        {
            int w = 960;
            int h = 540;
            if (GetClientRect(hwnd, out var rc))
            {
                int cw = rc.Right - rc.Left;
                int ch = rc.Bottom - rc.Top;
                if (cw >= 64 && ch >= 64)
                {
                    double scale = Math.Min(1.0, Math.Min(1280.0 / cw, 720.0 / ch));
                    w = Math.Max(64, (int)Math.Round(cw * scale));
                    h = Math.Max(64, (int)Math.Round(ch * scale));
                }
            }
            SubmitThumbnail(hwnd, w, h, isLivePreview: true);
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void SubmitThumbnail(IntPtr hwnd, int width, int height, bool isLivePreview)
    {
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var rtb = RenderCoverPreview(width, height, isLivePreview);
            hBitmap = CreateHBitmapFromBitmapSource(rtb);
            if (hBitmap == IntPtr.Zero) return;

            int hr = isLivePreview
                ? DwmSetIconicLivePreviewBitmap(hwnd, hBitmap, IntPtr.Zero, 0)
                : DwmSetIconicThumbnail(hwnd, hBitmap, 0);
            BitmapSubmitted?.Invoke(isLivePreview, width, height, hr);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Taskbar", $"Iconic preview submit failed: {ex.Message}");
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                ReleaseBitmap(hBitmap);
        }
    }

    private static BitmapSource? BuildBlurredBackdrop(BitmapSource source)
    {
        // Materialize the scaled pixels here, so the UI never forces a lazy decode.
        const int edge = 48;
        var scaled = new TransformedBitmap(source, new ScaleTransform(
            edge / (double)source.PixelWidth, edge / (double)source.PixelHeight));
        var data = new FormatConvertedBitmap(scaled, PixelFormats.Pbgra32, null, 0);
        var result = new CachedBitmap(data, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        result.Freeze();
        return result;
    }

    private RenderTargetBitmap RenderCoverPreview(int width, int height, bool live)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            var fullRect = new Rect(0, 0, width, height);
            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(22, 22, 28),
                Color.FromRgb(12, 12, 16),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bgBrush, null, fullRect);

            var cover = _cover;
            if (cover != null)
            {
                double aspect = width / (double)Math.Max(1, height);
                if (aspect < 1.25)
                {
                    // 接近正方形时高清全幅铺满封面
                    DrawCoverCrop(dc, cover, fullRect);
                }
                else
                {
                    // 宽屏预览：填满请求尺寸（保证 Alt+Tab 卡片尺寸正常不缩小）
                    // 底层铺满柔和模糊 + 暗角压暗的专辑封面氛围背景
                    var backdrop = _blurredBackdrop ?? cover;
                    DrawCoverCrop(dc, backdrop, fullRect);

                    var vignette = new LinearGradientBrush(
                        Color.FromArgb(140, 10, 10, 15),
                        Color.FromArgb(200, 6, 6, 10),
                        new Point(0, 0),
                        new Point(0, 1));
                    dc.DrawRectangle(vignette, null, fullRect);

                    // 中央略微偏上绘制高清晰度圆角投影专辑封面
                    double side = Math.Round(Math.Min(height * 0.80, width * 0.62));
                    double cx = (width - side) * 0.5;
                    double cy = Math.Max(4.0, (height - side) * 0.44);
                    double radius = Math.Max(6.0, side * 0.08);
                    var coverRect = new Rect(cx, cy, side, side);

                    // 柔和多层投影（无 DropShadowEffect GPU 离屏开销）
                    for (int s = 3; s >= 1; s--)
                    {
                        double spread = s * Math.Max(2.0, side * 0.018);
                        var shadowRect = new Rect(cx - spread * 0.5, cy + spread * 0.45, side + spread, side + spread);
                        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb((byte)(28 + (3 - s) * 14), 0, 0, 0)),
                            null, shadowRect, radius + spread * 0.4, radius + spread * 0.4);
                    }

                    dc.PushClip(new RectangleGeometry(coverRect, radius, radius));
                    DrawCoverCrop(dc, cover, coverRect);
                    dc.Pop();

                    dc.DrawRoundedRectangle(null,
                        new Pen(new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)), 1.0),
                        coverRect, radius, radius);
                }
            }
            else
            {
                var title = _track != null && !string.IsNullOrWhiteSpace(_track.Name) ? _track.Name : "PureTune";
                var formatted = new FormattedText(
                    title,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    Math.Max(14.0, height * 0.12),
                    Brushes.White,
                    1.0)
                {
                    MaxTextWidth = Math.Max(40, width - 32),
                    TextAlignment = TextAlignment.Center,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(formatted, new Point(16, (height - formatted.Height) * 0.5));
            }
        }

        // Reuse each size while available without pinning a full-window surface.
        var slot = live ? _liveTarget : _thumbnailTarget;
        if (slot == null || !slot.TryGetTarget(out var rtb) ||
            rtb.PixelWidth != width || rtb.PixelHeight != height)
        {
            rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            if (live) _liveTarget = new(rtb);
            else _thumbnailTarget = new(rtb);
        }
        else rtb.Clear();
        rtb.Render(visual);
        return rtb;
    }

    private static void DrawCoverCrop(DrawingContext dc, BitmapSource image, Rect target)
    {
        double iw = Math.Max(1, image.PixelWidth);
        double ih = Math.Max(1, image.PixelHeight);
        double scale = Math.Max(target.Width / iw, target.Height / ih);
        double dw = iw * scale;
        double dh = ih * scale;
        double dx = target.Left + (target.Width - dw) * 0.5;
        double dy = target.Top + (target.Height - dh) * 0.5;

        dc.PushClip(new RectangleGeometry(target));
        dc.DrawImage(image, new Rect(dx, dy, dw, dh));
        dc.Pop();
    }

    private static IntPtr CreateHBitmapFromBitmapSource(BitmapSource source)
    {
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        if (width <= 0 || height <= 0) return IntPtr.Zero;

        // The opaque gradient underneath the image makes both layouts identical.
        var converted = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int stride = width * 4;
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb,
                biSizeImage = (uint)(stride * height)
            }
        };

        IntPtr hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
        {
            if (hBitmap != IntPtr.Zero) ReleaseBitmap(hBitmap);
            return IntPtr.Zero;
        }

        try
        {
            converted.CopyPixels(new Int32Rect(0, 0, width, height), bitsPtr, checked(stride * height), stride);
            return hBitmap;
        }
        catch
        {
            ReleaseBitmap(hBitmap);
            throw;
        }
    }

    private static void ReleaseBitmap(IntPtr bitmap)
    {
        if (!DeleteObject(bitmap))
            DiagnosticLogger.Warn("Taskbar", "Failed to release preview HBITMAP.");
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _artworkVersion);
        _window.SourceInitialized -= OnSourceInitialized;
        _window.Closed -= OnClosed;
        if (_source != null)
        {
            try { _source.RemoveHook(WndProcHook); } catch { }
            _source = null;
        }
        _track = null;
        _cover = null;
        _blurredBackdrop = null;
        if (ReferenceEquals(_window.TaskbarItemInfo, _itemInfo)) _window.TaskbarItemInfo = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicThumbnail(IntPtr hwnd, IntPtr hbmp, uint dwSITFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicLivePreviewBitmap(IntPtr hwnd, IntPtr hbmp, IntPtr pptClient, uint dwSITFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmInvalidateIconicBitmaps(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
}
