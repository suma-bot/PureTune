using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>保留 Windows 原生实时窗口缩略图（确保 Alt+Tab / Win+Tab 尺寸与画面正常），底部挂载原生缩略图播放控制栏。</summary>
internal sealed class TaskbarPreviewService : IDisposable
{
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
    private bool _disposed;

    // 保留事件签名以兼容外部集成测试引用。
#pragma warning disable CS0067
    internal event Action<bool, int, int, int>? BitmapSubmitted;
#pragma warning restore CS0067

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
        _track = track;
        _itemInfo.Description = $"{track.Name} — {track.Artists} | PureTune";
        _previous.IsEnabled = _playPause.IsEnabled = _next.IsEnabled = true;
    }

    public void SetArtwork(TrackItem track, ImageSource cover)
    {
        // 原生 DWM 缩略图直接实时展示窗口内容，无需用 1:1 封面替换整个 Alt+Tab / 任务栏预览。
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
        // 确保关闭强制 Iconic 缩略图替换，让 Alt+Tab / Win+Tab 与任务栏悬停正常显示真实窗口画面与比例。
        int disabled = 0;
        DwmSetWindowAttribute(_source.Handle, DwmwaForceIconicRepresentation, ref disabled, sizeof(int));
        DwmSetWindowAttribute(_source.Handle, DwmwaHasIconicBitmap, ref disabled, sizeof(int));
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.SourceInitialized -= OnSourceInitialized;
        _window.Closed -= OnClosed;
        _source = null;
        _track = null;
        if (ReferenceEquals(_window.TaskbarItemInfo, _itemInfo)) _window.TaskbarItemInfo = null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
