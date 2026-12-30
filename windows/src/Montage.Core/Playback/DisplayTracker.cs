namespace Montage.Core.Playback;

/// <summary>Tracks active displays for fair small-library layout and private diagnostics.</summary>
public sealed class DisplayTracker
{
    private readonly Lock _lock = new();
    private readonly HashSet<int> _active = [];
    private int _nextNumber;

    public static DisplayTracker Shared { get; } = new();

    /// <summary>Raised outside the lock, on the thread that called <see cref="SetActive"/>.</summary>
    public event Action? Changed;

    public int ActiveCount
    {
        get { lock (_lock) return _active.Count; }
    }

    public int RegisterInstance()
    {
        lock (_lock) return ++_nextNumber;
    }

    public void SetActive(bool active, int instance)
    {
        bool changed;
        lock (_lock) changed = active ? _active.Add(instance) : _active.Remove(instance);
        if (changed) Changed?.Invoke();
    }
}
