namespace CloudLitePlayer.Bridge;

// 按条目数和曲目数双重限制。单个超大歌单可独占缓存，仍然完整返回。
internal sealed class LibraryCache<T>(int capacity, int budget, Func<T, int> weight) where T : struct
{
    private readonly Dictionary<string, (T Value, int Weight, long Used)> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private long _clock;
    private int _total;

    public string[] Keys { get { lock (_gate) return _items.Keys.ToArray(); } }

    public KeyValuePair<string, T>[] ToArray()
    {
        lock (_gate) return _items.Select(p => KeyValuePair.Create(p.Key, p.Value.Value)).ToArray();
    }

    public bool ContainsKey(string key)
    {
        lock (_gate) return _items.ContainsKey(key);
    }

    public bool TryGetValue(string key, out T value)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out var item)) { value = default; return false; }
            _items[key] = (item.Value, item.Weight, ++_clock);
            value = item.Value;
            return true;
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
            if (_items.Remove(key, out var item)) _total -= item.Weight;
    }

    public T this[string key]
    {
        set
        {
            lock (_gate)
            {
                Remove(key);
                int cost = weight(value);
                while (_items.Count > 0 && (_items.Count >= capacity || _total + cost > budget))
                    Remove(_items.MinBy(p => p.Value.Used).Key);
                _items[key] = (value, cost, ++_clock);
                _total += cost;
            }
        }
    }
}
