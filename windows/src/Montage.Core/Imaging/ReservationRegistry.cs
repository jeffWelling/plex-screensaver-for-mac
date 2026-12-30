namespace Montage.Core.Imaging;

/// <summary>
/// Ownership is tied to one display assignment, never to an artwork path. Releasing an old or
/// already released lease cannot affect a newer owner.
/// </summary>
public sealed record ReservationLease(Guid Id, string Namespace, string ArtPath, string? TitleKey);

public sealed class ReservationRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, ReservationLease> _leases = [];
    private readonly HashSet<(string, string)> _artwork = [];
    private readonly HashSet<(string, string)> _titles = [];

    public static ReservationRegistry Shared { get; } = new();

    public int Count
    {
        get { lock (_lock) return _leases.Count; }
    }

    /// <summary>Null if the artwork or the title is already held.</summary>
    public ReservationLease? Reserve(string artPath, string? titleKey = null, string cacheNamespace = "default")
    {
        lock (_lock)
        {
            if (_artwork.Contains((cacheNamespace, artPath))
                || (titleKey is not null && _titles.Contains((cacheNamespace, titleKey)))) return null;
            var lease = new ReservationLease(Guid.NewGuid(), cacheNamespace, artPath, titleKey);
            _leases[lease.Id] = lease;
            _artwork.Add((cacheNamespace, artPath));
            if (titleKey is not null) _titles.Add((cacheNamespace, titleKey));
            return lease;
        }
    }

    public void Release(ReservationLease lease)
    {
        lock (_lock)
        {
            if (!_leases.TryGetValue(lease.Id, out var held) || held != lease) return;
            _leases.Remove(lease.Id);
            _artwork.Remove((lease.Namespace, lease.ArtPath));
            if (lease.TitleKey is { } title) _titles.Remove((lease.Namespace, title));
        }
    }
}
