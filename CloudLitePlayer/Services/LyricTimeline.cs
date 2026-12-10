using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>Locates the last line at or before the shared 120 ms display lead.</summary>
public static class LyricTimeline
{
    private const long DisplayLeadTicks = 120 * TimeSpan.TicksPerMillisecond;

    // Lines must be sorted by Time, as returned by LrcParser. The hint is optional:
    // steady playback is O(1); seeking, list replacement and stale hints are O(log N).
    public static int FindActiveIndex(IReadOnlyList<LyricLine> lines, TimeSpan position, int hint = -1)
    {
        if (lines.Count == 0)
            return -1;

        long ticks = position.Ticks;
        long cutoff = ticks > long.MaxValue - DisplayLeadTicks ? long.MaxValue : ticks + DisplayLeadTicks;
        if ((uint)hint < (uint)lines.Count && lines[hint].Time.Ticks <= cutoff &&
            (hint == lines.Count - 1 || lines[hint + 1].Time.Ticks > cutoff))
            return hint;

        int low = 0;
        int high = lines.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (lines[mid].Time.Ticks <= cutoff)
                low = mid + 1;
            else
                high = mid;
        }
        return low - 1;
    }
}

public readonly record struct LyricUpdateRange(int From, int To);

/// <summary>Shared main/desktop dirty ranges. Untouched rows retain each view's defaults.</summary>
public sealed class LyricDisplayState
{
    // Do not retain released lyrics when the main window enters low-memory mode.
    private readonly WeakReference<object> _list = new(null!);
    private int _count;
    private int _initializedFrom;
    private int _initializedTo;
    private int _lastIndex = -1;

    // At most five ranges are produced. Their rows may overlap during first-time
    // expansion; setting the same display value twice does not raise a change event.
    public int GetUpdateRanges(object list, int count, int oldIndex, int newIndex, Span<LyricUpdateRange> ranges)
    {
        if (ranges.Length < 5)
            throw new ArgumentException("Five range slots are required.", nameof(ranges));
        int anchor = Math.Max(0, newIndex);
        int other = Math.Max(0, oldIndex);
        int from = Math.Max(0, Math.Min(anchor, other) - 8);
        int to = Math.Min(count - 1, Math.Max(anchor, other) + 8);
        int written = 0;

        // Rebinding can reset the caller's index without resetting the model's values.
        // Preserve that behavior with the original full range on any cache mismatch.
        if (!_list.TryGetTarget(out var previous) || !ReferenceEquals(previous, list) ||
            count != _count || oldIndex < 0 || oldIndex != _lastIndex)
        {
            Add(ranges, ref written, from, to);
            _list.SetTarget(list);
            _count = count;
            _initializedFrom = from;
            _initializedTo = to;
        }
        else
        {
            // Interior rows already have the distant style. Initialize only extensions,
            // then clear the previous halo and apply the new halo using view-specific styles.
            Add(ranges, ref written, from, Math.Min(to, _initializedFrom - 1));
            Add(ranges, ref written, Math.Max(from, _initializedTo + 1), to);
            int oldFrom = Math.Max(from, other - 8);
            int oldTo = Math.Min(to, other + 8);
            Add(ranges, ref written, oldFrom, oldTo);
            int newFrom = Math.Max(from, anchor - 8);
            int newTo = Math.Min(to, anchor + 8);
            Add(ranges, ref written, newFrom, Math.Min(newTo, oldFrom - 1));
            Add(ranges, ref written, Math.Max(newFrom, oldTo + 1), newTo);
            _initializedFrom = Math.Min(_initializedFrom, from);
            _initializedTo = Math.Max(_initializedTo, to);
        }
        _lastIndex = newIndex;
        return written;
    }

    private static void Add(Span<LyricUpdateRange> ranges, ref int written, int from, int to)
    {
        if (from <= to)
            ranges[written++] = new LyricUpdateRange(from, to);
    }
}
