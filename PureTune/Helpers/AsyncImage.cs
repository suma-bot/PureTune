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
/// instead of WPF's slow WinINet URL loader, with automatic cancellation on virtualized item recycling,
/// canonical-key deduplication (zero redundant reloads across CDN mirrors), and high-priority UI commits.
/// </summary>
public static class AsyncImage
{
    public static ImageCacheService? CacheService { get; set; }

    private static readonly DoubleAnimation SharedFadeInAnim = CreateFrozenFadeIn();

    // 缩略图按高优分批提交（每帧最多 12 张），保证打开歌单首屏 1~2 帧全亮、绝不因背景动画饿死
    private const int MaxCommitsPerFrame = 12;
    private static readonly Queue<(Image Img, string Url, int Size, string Key, BitmapImage Bmp)> PendingCommits = new();
    private static bool _drainScheduled;

    private static DoubleAnimation CreateFrozenFadeIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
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

    private static readonly DependencyProperty DisplayedKeyProperty =
        DependencyProperty.RegisterAttached(
            "DisplayedKey",
            typeof(string),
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
        string? url = GetUrl(img);
        if (string.IsNullOrWhiteSpace(url)) return;
        int decodeSize = GetDpiDecodeSize(img, GetDecodeSize(img));
        if (img.Source is BitmapSource source && source.PixelWidth >= decodeSize)
        {
            string key = ImageCacheService.GetCanonicalCacheKey(url, decodeSize);
            if (string.Equals(img.GetValue(DisplayedKeyProperty) as string, key, StringComparison.Ordinal))
                return;
        }
        LoadImageForElement(img, url, keepCurrent: img.Source != null);
    }

    private static async void LoadImageForElement(Image img, string? url, bool keepCurrent = false)
    {
        if (CacheService == null)
            return;

        if (string.IsNullOrWhiteSpace(url))
        {
            CancelActiveLoad(img);
            img.SetValue(DisplayedKeyProperty, null);
            img.Source = null;
            return;
        }

        int size = GetDecodeSize(img);
        int decodeSize = GetDpiDecodeSize(img, size);
        string canonicalKey = ImageCacheService.GetCanonicalCacheKey(url, decodeSize);

        // 同一张规范化封面已显示在当前控件上（例如网易云 CDN 域名 p1/p2 轮换或列表刷新），直接跳过零闪烁！
        if (img.Source != null &&
            string.Equals(img.GetValue(DisplayedKeyProperty) as string, canonicalKey, StringComparison.Ordinal))
        {
            CancelActiveLoad(img);
            img.BeginAnimation(UIElement.OpacityProperty, null);
            img.Opacity = 1.0;
            return;
        }

        // Cancel any previous in-flight load for this recycled Image control
        CancelActiveLoad(img);

        // 0ms synchronous RAM cache hit
        var cached = CacheService.TryGetCached(url, decodeSize);
        if (cached != null)
        {
            img.BeginAnimation(UIElement.OpacityProperty, null);
            img.Opacity = 1.0;
            img.SetValue(DisplayedKeyProperty, canonicalKey);
            img.Source = cached;
            return;
        }

        // 跨屏换高清时保留旧图，虚拟化换新曲目时清空旧图避免错位
        if (!keepCurrent)
        {
            img.SetValue(DisplayedKeyProperty, null);
            img.Source = null;
        }

        var cts = new CancellationTokenSource();
        img.SetValue(ActiveCtsProperty, cts);

        try
        {
            var bmp = await CacheService.GetImageAsync(url, decodeSize, cts.Token);
            if (!cts.IsCancellationRequested && bmp != null && GetUrl(img) == url && GetDecodeSize(img) == size)
            {
                if (keepCurrent && img.Source != null)
                {
                    img.SetValue(DisplayedKeyProperty, canonicalKey);
                    img.Source = bmp;
                }
                else
                {
                    EnqueueCommit(img, url, size, canonicalKey, bmp);
                }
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

    private static void CancelActiveLoad(Image img)
    {
        if (img.GetValue(ActiveCtsProperty) is CancellationTokenSource oldCts)
        {
            oldCts.Cancel();
            oldCts.Dispose();
            img.SetValue(ActiveCtsProperty, null);
        }
    }

    private static int GetDpiDecodeSize(Visual visual, int logicalSize)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        double scale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        return Math.Min(ImageCacheService.MaxDecodeSize, Math.Max(1, (int)Math.Ceiling(logicalSize * Math.Max(1.0, scale))));
    }

    private static void EnqueueCommit(Image img, string url, int size, string key, BitmapImage bmp)
    {
        PendingCommits.Enqueue((img, url, size, key, bmp));
        if (_drainScheduled)
            return;

        _drainScheduled = true;
        img.Dispatcher.BeginInvoke(DispatcherPriority.Render, DrainPendingCommits);
    }

    private static void DrainPendingCommits()
    {
        int committed = 0;
        while (PendingCommits.Count > 0 && committed < MaxCommitsPerFrame)
        {
            var (img, url, size, key, bmp) = PendingCommits.Dequeue();

            // 已被虚拟化回收并切到别的 URL 时跳过；允许在 Loaded 前直接赋值，彻底消灭“刚解码完却因 !IsLoaded 被丢弃重下”的竞态！
            if (GetUrl(img) != url || GetDecodeSize(img) != size)
                continue;

            img.SetValue(DisplayedKeyProperty, key);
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
                disp.BeginInvoke(DispatcherPriority.Render, DrainPendingCommits);
                return;
            }
        }

        _drainScheduled = false;
    }
}
