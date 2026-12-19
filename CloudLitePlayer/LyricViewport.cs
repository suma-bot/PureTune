using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace CloudLitePlayer;

// Only the effects are windowed. Keep layout, hit testing and lyric animations intact.
public sealed class LyricViewport : DependencyObject
{
    public static readonly DependencyProperty NearProperty = DependencyProperty.RegisterAttached(
        "Near", typeof(bool), typeof(LyricViewport),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetNear(DependencyObject element) => (bool)element.GetValue(NearProperty);
    public static void SetNear(DependencyObject element, bool value) => element.SetValue(NearProperty, value);

    public static readonly DependencyProperty BrowsingProperty = DependencyProperty.RegisterAttached(
        "Browsing", typeof(bool), typeof(LyricViewport),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetBrowsing(DependencyObject element) => (bool)element.GetValue(BrowsingProperty);
    public static void SetBrowsing(DependencyObject element, bool value) => element.SetValue(BrowsingProperty, value);

    internal IEnumerable<FrameworkElement> NearRows => _current;
    private bool _browsing;
    internal bool Browsing
    {
        get => _browsing;
        set
        {
            if (_browsing == value) return;
            _browsing = value;
            foreach (var row in _current) SetBrowsing(row, value);
        }
    }
    private readonly ScrollViewer _viewer;
    private readonly ItemsControl _items;
    private readonly double _margin;
    private HashSet<FrameworkElement> _current = [], _next = [];
    private bool _pending;

    public LyricViewport(ScrollViewer viewer, ItemsControl items, double margin)
    {
        _viewer = viewer;
        _items = items;
        _margin = margin;
        viewer.ScrollChanged += (_, _) => Refresh();
        items.Loaded += (_, _) => Refresh();
        items.SizeChanged += (_, _) => Refresh();
        items.IsVisibleChanged += (_, _) => QueueRefresh();
        items.ItemContainerGenerator.ItemsChanged += (_, _) => QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_pending) return;
        _pending = true;
        _items.Dispatcher.InvokeAsync(() => { _pending = false; Refresh(); }, DispatcherPriority.Loaded);
    }

    private void Refresh()
    {
        if (_items.IsVisible && _items.IsLoaded && _viewer.ViewportHeight > 0)
        {
            // Both lyric templates use an untransformed vertical stack; wave offsets are on children.
            double top = -_items.TranslatePoint(default, _viewer).Y - _margin;
            double bottom = top + _viewer.ViewportHeight + 2 * _margin;
            var generator = _items.ItemContainerGenerator;
            int lo = 0, hi = _items.Items.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (generator.ContainerFromIndex(mid) is not FrameworkElement row) return;
                if (LayoutInformation.GetLayoutSlot(row).Bottom < top) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo; i < _items.Items.Count; i++)
            {
                if (generator.ContainerFromIndex(i) is not FrameworkElement row ||
                    LayoutInformation.GetLayoutSlot(row).Top > bottom) break;
                _next.Add(row);
                if (!_current.Contains(row))
                {
                    SetNear(row, true);
                    if (_browsing) SetBrowsing(row, true);
                }
            }
        }
        foreach (var row in _current)
            if (!_next.Contains(row))
            {
                row.ClearValue(NearProperty);
                if (_browsing) row.ClearValue(BrowsingProperty);
            }
        (_current, _next) = (_next, _current);
        _next.Clear();
    }
}
