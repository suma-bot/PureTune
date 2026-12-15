using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// Attached property that loads artwork through our fast pooled + disk-cached ImageCacheService
/// instead of WPF's slow WinINet URL loader, with automatic cancellation on virtualized item recycling
/// and frame-paced UI texture commits (max 3 covers/frame) so scrolling and cover loads stay 144fps silky.
/// </summary>
public static class AsyncImage
{
    public static ImageCacheService? CacheService { get; set; }

    private static readonly DoubleAnimation SharedFadeInAnim = CreateFrozenFadeIn();

    // 按帧分批提交封面到 UI 树，避免 20~40 张图同一帧集中上传 GPU 纹理引发瞬时掉帧
    private const int MaxCommitsPerFrame = 3;
    private static readonly Queue<(Image Img, string Url, int Size, BitmapImage Bmp)> PendingCommits = new();
    private static bool _drainScheduled;

    private static DoubleAnimation CreateFrozenFadeIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        anim.Freeze();
        return anim;
    }

    public static readonly DependencyProperty UrlProperty =
        DependencyProperty.RegisterAttached(
            "Url",
            typeof(string),
            typeof(AsyncImage),
            new PropertyMetadata(null, OnUrlChanged));

    public static readonly DependencyProperty DecodeSizeProperty =
        DependencyProperty.RegisterAttached(
            "DecodeSize",
            typeof(int),
            typeof(AsyncImage),
            new PropertyMetadata(80, OnDecodeSizeChanged));

    private static void OnDecodeSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Image img && !string.IsNullOrWhiteSpace(GetUrl(img)))
        {
            LoadImageForElement(img, GetUrl(img));
        }
    }

    private static readonly DependencyProperty ActiveCtsProperty =
        DependencyProperty.RegisterAttached(
            "ActiveCts",
            typeof(CancellationTokenSource),
            typeof(AsyncImage),
            new PropertyMetadata(null));

    public static string? GetUrl(DependencyObject obj) => (string?)obj.GetValue(UrlProperty);
    public static void SetUrl(DependencyObject obj, string? value) => obj.SetValue(UrlProperty, value);

    public static int GetDecodeSize(DependencyObject obj) => (int)obj.GetValue(DecodeSizeProperty);
    public static void SetDecodeSize(DependencyObject obj, int value) => obj.SetValue(DecodeSizeProperty, value);

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image img)
            return;
        img.DpiChanged -= OnImageDpiChanged;
        img.Loaded -= OnImageLoaded;
        if (e.NewValue is string { Length: > 0 })
        {
            img.DpiChanged += OnImageDpiChanged;
            img.Loaded += OnImageLoaded;
        }
        LoadImageForElement(img, e.NewValue as string);
    }

    private static void OnImageLoaded(object sender, RoutedEventArgs e)
    {
        var img = (Image)sender;
        if (img.GetValue(ActiveCtsProperty) == null)
            RefreshResolution(img);
    }

    private static void OnImageDpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (sender is Image img && img.IsLoaded) RefreshResolution(img);
    }

    private static void RefreshResolution(Image img)
    {
        if (img.Source is BitmapSource source && source.PixelWidth >= GetDpiDecodeSize(img, GetDecodeSize(img)))
            return;
        LoadImageForElement(img, GetUrl(img), keepCurrent: true);
    }

    private static async void LoadImageForElement(Image img, string? url, bool keepCurrent = false)
    {
        if (CacheService == null)
            return;

        // Cancel any previous in-flight load for this recycled Image control
        if (img.GetValue(ActiveCtsProperty) is CancellationTokenSource oldCts)
        {
            oldCts.Cancel();
            oldCts.Dispose();
            img.SetValue(ActiveCtsProperty, null);
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            img.Source = null;
            return;
        }

        int size = GetDecodeSize(img);
        int decodeSize = GetDpiDecodeSize(img, size);

        // 0ms synchronous RAM cache hit
        var cached = CacheService.TryGetCached(url, decodeSize);
        if (cached != null)
        {
            img.BeginAnimation(UIElement.OpacityProperty, null);
            img.Opacity = 1.0;
            img.Source = cached;
            return;
        }

        // 跨屏时保留旧图直到高清图就绪，虚拟化换行时立即清空旧图。
        if (!keepCurrent) img.Source = null;

        var cts = new CancellationTokenSource();
        img.SetValue(ActiveCtsProperty, cts);

        try
        {
            var bmp = await CacheService.GetImageAsync(url, decodeSize, cts.Token);
            if (!cts.IsCancellationRequested && bmp != null && GetUrl(img) == url && GetDecodeSize(img) == size)
            {
                if (keepCurrent && img.Source != null)
                    img.Source = bmp;
                else
                    EnqueueCommit(img, url, size, bmp);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(img.GetValue(ActiveCtsProperty), cts))
                img.SetValue(ActiveCtsProperty, null);
            cts.Dispose();
        }
    }

    private static int GetDpiDecodeSize(Visual visual, int logicalSize)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        double scale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        return Math.Min(ImageCacheService.MaxDecodeSize, Math.Max(1, (int)Math.Ceiling(logicalSize * Math.Max(1.0, scale))));
    }

    private static void EnqueueCommit(Image img, string url, int size, BitmapImage bmp)
    {
        PendingCommits.Enqueue((img, url, size, bmp));
        if (_drainScheduled)
            return;

        _drainScheduled = true;
        img.Dispatcher.BeginInvoke(DispatcherPriority.Background, DrainPendingCommits);
    }

    private static void DrainPendingCommits()
    {
        int committed = 0;
        while (PendingCommits.Count > 0 && committed < MaxCommitsPerFrame)
        {
            var (img, url, size, bmp) = PendingCommits.Dequeue();

            // 已被虚拟化回收或已切换 URL/不可见的控件直接跳过，0ms 省去无效 GPU 纹理上传
            if (!img.IsLoaded || GetUrl(img) != url || GetDecodeSize(img) != size)
                continue;

            if (bmp.PixelWidth < GetDpiDecodeSize(img, size))
            {
                RefreshResolution(img);
                continue;
            }
            img.Source = bmp;
            if (size > 80 && img.IsVisible)
            {
                img.BeginAnimation(UIElement.OpacityProperty, SharedFadeInAnim);
            }
            else
            {
                img.BeginAnimation(UIElement.OpacityProperty, null);
                img.Opacity = 1.0;
            }
            committed++;
        }

        if (PendingCommits.Count > 0)
        {
            var disp = Application.Current?.Dispatcher;
            if (disp != null)
            {
                disp.BeginInvoke(DispatcherPriority.Background, DrainPendingCommits);
                return;
            }
        }

        _drainScheduled = false;
    }
}
