namespace Montage.Core.Imaging;

/// <summary>
/// A strict process-wide decoded-image budget with explicit LRU eviction, shared by every
/// display. Each instance additionally limits what it keeps alive. Visible cells are a separate
/// working set.
/// </summary>
public sealed class ImageCache
{
    public const long ProcessLimitBytes = 96 * 1_048_576;

    private sealed class Entry
    {
        public required IArtworkImage Image;
        public required long Touched;
        public readonly HashSet<ImageCache> Owners = [];
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static long _totalBytes;
    private static long _sequence;

    private readonly int _countLimit;
    private readonly long _totalCostLimit;

    public ImageCache(int countLimit = 24, long totalCostLimit = 32 * 1_048_576)
    {
        _countLimit = Math.Max(1, countLimit);
        _totalCostLimit = Math.Clamp(totalCostLimit, 1, ProcessLimitBytes);
    }

    public static long RetainedBytes
    {
        get { lock (Gate) return _totalBytes; }
    }

    public IArtworkImage? Get(string key)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out var entry)) return null;
            entry.Touched = ++_sequence;
            entry.Owners.Add(this);
            return entry.Image;
        }
    }

    public void Set(string key, IArtworkImage image)
    {
        var cost = image.ByteCost;
        if (cost < 0 || cost > _totalCostLimit) return;
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var entry))
            {
                _totalBytes -= entry.Image.ByteCost;
                entry.Image = image;
                entry.Touched = ++_sequence;
            }
            else Entries[key] = entry = new Entry { Image = image, Touched = ++_sequence };
            entry.Owners.Add(this);
            _totalBytes += cost;

            var owned = Entries.Where(p => p.Value.Owners.Contains(this)).OrderBy(p => p.Value.Touched).ToList();
            var count = owned.Count;
            var total = owned.Sum(p => p.Value.Image.ByteCost);
            foreach (var (oldKey, old) in owned)
            {
                if (count <= _countLimit && total <= _totalCostLimit) break;
                Disown(oldKey, old);
                count--;
                total -= old.Image.ByteCost;
            }
            while (_totalBytes > ProcessLimitBytes && Entries.Count > 0)
            {
                var (oldestKey, oldest) = Entries.MinBy(p => p.Value.Touched);
                Entries.Remove(oldestKey);
                _totalBytes -= oldest.Image.ByteCost;
            }
        }
    }

    public void Clear()
    {
        lock (Gate)
        {
            foreach (var (key, entry) in Entries.Where(p => p.Value.Owners.Contains(this)).ToList())
                Disown(key, entry);
        }
    }

    private void Disown(string key, Entry entry)
    {
        entry.Owners.Remove(this);
        if (entry.Owners.Count > 0) return;
        Entries.Remove(key);
        _totalBytes -= entry.Image.ByteCost;
    }
}
