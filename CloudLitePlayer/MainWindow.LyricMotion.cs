using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private const double LyricAnchor = 0.30;
    private const double RestScale = 0.93;
    private readonly LyricViewport _lyricViewport;
    private readonly DispatcherTimer _browseTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private readonly Dictionary<int, LyricMotion> _motions = new(24);
    private readonly List<int> _departed = new(24);
    private double? _pendingLyricOffset;
    private long _springTick;
    private bool _springHooked;

    // Closed-form solution for unit mass. X is displacement from the new equilibrium.
    private struct Spring
    {
        internal double X, Velocity, Delay;

        internal bool Advance(double dt, double stiffness, double damping, double tolerance)
        {
            if (X == 0 && Velocity == 0) return false;
            if (Delay > 0)
            {
                double held = Math.Min(Delay, dt);
                Delay -= held;
                dt -= held;
                if (dt <= 0) return true;
            }
            double decay = damping * 0.5;
            double omega = Math.Sqrt(stiffness - decay * decay);
            var (sin, cos) = Math.SinCos(omega * dt);
            double envelope = Math.Exp(-decay * dt);
            double s = sin / omega;
            double initial = X;
            X = envelope * (initial * cos + (Velocity + decay * initial) * s);
            Velocity = envelope * (Velocity * cos - (decay * Velocity + stiffness * initial) * s);
            if (Math.Abs(X) >= tolerance || Math.Abs(Velocity) >= tolerance * (0.5 / 0.15)) return true;
            X = Velocity = 0;
            return false;
        }
    }

    private sealed class LyricMotion(TranslateTransform move, ScaleTransform scale)
    {
        internal readonly TranslateTransform Move = move;
        internal readonly ScaleTransform Scale = scale;
        internal Spring Offset, Zoom;
        internal double TargetScale = RestScale;

        internal void Snap(double target)
        {
            Offset = Zoom = default;
            Move.Y = 0;
            TargetScale = Scale.ScaleX = Scale.ScaleY = target;
        }

        internal bool Advance(double dt)
        {
            if (Offset.X == 0 && Offset.Velocity == 0 && Zoom.X == 0 && Zoom.Velocity == 0) return false;
            bool moving = Offset.Advance(dt, 135, 18, 0.15);
            bool scaling = Zoom.Advance(dt, 260, 31, 0.0012);
            if (Move.Y != Offset.X) Move.Y = Offset.X;
            double size = TargetScale + Zoom.X;
            if (Scale.ScaleX != size) Scale.ScaleX = Scale.ScaleY = size;
            return moving || scaling;
        }
    }

    private void LyricsViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double height = e.NewSize.Height;
        if (height <= 0) return;
        LyricTopSpace.Height = Math.Ceiling(height * LyricAnchor);
        LyricBottomSpace.Height = Math.Ceiling(height * (1 - LyricAnchor));
        if (!_lyricsBound || !_isLyricsViewOpen || _initialLyricLayout) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_lyricsBound && _isLyricsViewOpen && !_browseTimer.IsEnabled && _activeLyricIndex >= 0)
                ScrollLyricToCenter(_activeLyricIndex, immediate: true);
        }, DispatcherPriority.Loaded);
    }

    private void ScrollLyricToCenter(int index, bool immediate = false)
    {
        if (!_lyricsBound || _browseTimer.IsEnabled || MainWindowHidden || !_isLyricsViewOpen ||
            LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row ||
            row.ActualHeight <= 0 || LyricsScrollViewer.ViewportHeight <= 0) return;

        immediate |= !CanAnimateLyrics || _isDraggingSlider;
        var viewer = LyricsScrollViewer;
        // Align the row top edge to the upper-third anchor so wrapped/translated lines never jump vertically.
        double offset = viewer.VerticalOffset;
        double desired = offset + row.TranslatePoint(default, viewer).Y
                         - viewer.ViewportHeight * LyricAnchor;
        double dpi = VisualTreeHelper.GetDpi(viewer).DpiScaleY;
        double target = Math.Clamp(Math.Round(desired * dpi) / dpi, 0, viewer.ScrollableHeight);
        // Several seeks can be queued before the scroll viewer processes its next layout.
        double delta = target - (_pendingLyricOffset ?? offset);
        _pendingLyricOffset = target;
        viewer.ScrollToVerticalOffset(target);

        // Cover the viewport and its entire spring excursion even when the nearby rows are short.
        int first = Math.Max(0, index - (int)Math.Ceiling((viewer.ViewportHeight * LyricAnchor + 410) / 83));
        int last = Math.Min(_lyrics.Count - 1, index + (int)Math.Ceiling((viewer.ViewportHeight * (1 - LyricAnchor) + 410) / 83));
        _departed.Clear();
        foreach (var (i, motion) in _motions)
        {
            if (i >= first && i <= last) continue;
            motion.Snap(RestScale);
            _departed.Add(i);
        }
        foreach (int i in _departed) _motions.Remove(i);

        long now = Stopwatch.GetTimestamp();
        bool running = false;
        for (int i = first; i <= last; i++)
        {
            if (!_motions.TryGetValue(i, out var motion))
            {
                if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                    continue;
                var (scale, move) = GetLyricRowTransforms(container);
                if (scale == null || move == null) continue;
                motion = new LyricMotion(move, scale);
                _motions.Add(i, motion);
            }
            double size = i == index ? 1 : RestScale;
            if (immediate)
            {
                motion.Snap(size);
                continue;
            }

            // Compensate the layout scroll without losing any in-flight velocity.
            ref var y = ref motion.Offset;
            y.X = Math.Clamp(y.X + delta, -380, 380);
            if (Math.Abs(delta) > 0.01)
            {
                double delay = i >= index ? Math.Min(0.280, (i - index) * 0.038) : Math.Min(0.160, (index - i) * 0.026);
                // A new beat can shorten an existing delay but should never keep a row suspended.
                y.Delay = Math.Abs(y.Velocity) > 0.5 ? 0 : y.Delay > 0 ? Math.Min(y.Delay, delay) : delay;
            }
            motion.Move.Y = y.X;
            motion.Zoom.X = motion.Scale.ScaleX - size;
            motion.TargetScale = size;
            running |= y.X != 0 || y.Velocity != 0 || motion.Zoom.X != 0 || motion.Zoom.Velocity != 0;
        }
        if (!running) { UnhookSprings(); return; }
        _lyricScrollAnimUntilTicks = now + (long)(Stopwatch.Frequency * 0.84);
        _springTick = now;
        if (_springHooked) return;
        _springHooked = true;
        CompositionTarget.Rendering += RenderLyricSprings;
    }

    private void RenderLyricSprings(object? sender, EventArgs e)
    {
        if (!CanAnimateLyrics || !_lyricsBound)
        {
            ClearLyricWaveTransforms();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(_springTick, now).TotalSeconds;
        _springTick = now;
        bool running = false;
        foreach (var motion in _motions.Values) running |= motion.Advance(dt);
        if (_breaks.Length > 0 && !_isDraggingSlider) UpdateBreath(_player.Position);
        if (!running) UnhookSprings();
    }

    private void UnhookSprings()
    {
        if (!_springHooked) return;
        CompositionTarget.Rendering -= RenderLyricSprings;
        _springHooked = false;
    }

    private void SettleLyricMotion()
    {
        EndLyricBrowse(false);
        StopWheelRendering();
        UnhookSprings();
        foreach (var (i, motion) in _motions) motion.Snap(i == _activeLyricIndex ? 1 : RestScale);
    }

    private void ClearLyricWaveTransforms()
    {
        UnhookSprings();
        foreach (var motion in _motions.Values) motion.Snap(RestScale);
        _motions.Clear();
    }

    private static readonly DoubleAnimation LyricFade = FreezeEase(new DoubleAnimation
    {
        From = 1, Duration = TimeSpan.FromMilliseconds(240), FillBehavior = FillBehavior.Stop,
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
    });

    private void FadePreviousLine(int index)
    {
        if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row &&
            LyricViewport.GetNear(row) && FindDescendant<StackPanel>(row) is { } text)
            text.BeginAnimation(OpacityProperty, LyricFade);
    }

    private void EndLyricBrowse(bool follow)
    {
        if (!_browseTimer.IsEnabled) return;
        _browseTimer.Stop();
        StopWheelRendering();
        _lyricViewport.Browsing = false;
        if (!follow || !_lyricsBound || !_isLyricsViewOpen) return;
        if (_activeLyricIndex >= 0) ScrollLyricToCenter(_activeLyricIndex);
        else LyricsScrollViewer.ScrollToTop();
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isLyricsViewOpen || _browseTimer.IsEnabled || !_lyricsBound) return;
            var blurIn = new DoubleAnimation { From = 0, Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop };
            blurIn.Freeze();
            foreach (var row in _lyricViewport.NearRows)
            {
                if (FindDescendant<StackPanel>(row) is not { } text) continue;
                text.BeginAnimation(OpacityProperty, LyricFade);
                if (text.Effect is BlurEffect { IsFrozen: false } effect)
                    effect.BeginAnimation(BlurEffect.RadiusProperty, blurIn);
            }
        }, DispatcherPriority.Loaded);
    }
}

