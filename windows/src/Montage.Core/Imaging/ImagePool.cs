using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Playback;
using Montage.Core.Providers;

namespace Montage.Core.Imaging;

public sealed record ImageWithMetadata(
    string ArtPath, IArtworkImage Image, string Title, int? Year, string TitleKey,
    string? LibraryId = null, ReservationLease? Lease = null)
{
    public ImageWithMetadata Reserved(ReservationLease lease) => this with { Lease = lease };
}

public sealed record PoolStats(
    int PoolDepth, int PoolCapacity, int ReservedByThisPool, string LastRefillResult, long QueuedBytes, long QueueByteLimit);

/// <summary>
/// One display's queue of decoded artwork. Safe to call from any thread. The lock is never held
/// across an await, and every continuation re-checks its generation.
/// </summary>
public sealed class ImagePool
{
    public const long QueueByteLimit = 32 * 1_048_576;

    private readonly Lock _lock = new();
    private readonly IMediaProvider _provider;
    private readonly string _namespace;
    private readonly string _reservationNamespace;
    private readonly RecentTitleHistory? _recentHistory;
    private readonly MediaFilter _mediaFilter;
    private readonly ImageSourceType _imageSource;
    private readonly bool _includePostersInMixed;
    private readonly DiskCache? _diskCache;
    private readonly ReservationRegistry _registry;
    private readonly ImageRequestCoalescer _coalescer;
    private readonly TimeSpan _retryInterval;
    private readonly Func<DateTimeOffset> _now;
    private readonly int _requestedPoolSize;
    private readonly ImageCache _cache;

    private Dictionary<string, DateTimeOffset> _recentTitleDates = new(StringComparer.Ordinal);
    private PlaybackRuntimePolicy _runtimePolicy = PlaybackRuntimePolicy.Normal;
    private int _cellWidth;
    private int _cellHeight;
    private Guid _owner = Guid.NewGuid();
    private IReadOnlyList<MediaItem> _mediaItems = [];
    private int[] _shuffledIndices = [];
    private int _currentIndex;
    private readonly List<ImageWithMetadata> _pool = [];
    private int _poolSize;
    private long _queuedBytes;
    private Guid? _activeRefillId;
    private bool _isStopped;
    private string _lastRefillResult = "idle";
    private MediaNetworkError? _lastLoadError;
    private readonly HashSet<string> _invalidArtworkPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ReservationLease> _leases = [];
    private readonly Dictionary<string, DateTimeOffset> _freshUntil = new(StringComparer.Ordinal);
    private DateTimeOffset? _networkRetryAfter;
    private CancellationTokenSource? _refillCancel;
    private int _requestGeneration;
    private CancellationTokenSource? _librariesCancel;
    private CancellationTokenSource? _itemsCancel;
    private int _catalogueGeneration;

    /// <summary>Called on a thread-pool thread when downloaded artwork could not be saved.</summary>
    internal Action? CacheWriteFailed { get; set; }

    public ImagePool(IMediaProvider provider, ImageSourceType imageSource, int cellWidth, int cellHeight, int poolSize,
        string cacheNamespace = "default", bool includePostersInMixed = true, DiskCache? diskCache = null,
        ReservationRegistry? registry = null, TimeSpan? retryInterval = null, Func<DateTimeOffset>? now = null,
        string? reservationNamespace = null, RecentTitleHistory? recentHistory = null, MediaFilter? mediaFilter = null,
        ImageRequestCoalescer? coalescer = null)
    {
        _provider = provider;
        RequiresNetwork = provider.RequiresNetwork;
        _namespace = cacheNamespace;
        _reservationNamespace = reservationNamespace ?? cacheNamespace;
        _recentHistory = recentHistory;
        _mediaFilter = mediaFilter ?? new MediaFilter();
        _imageSource = imageSource;
        _includePostersInMixed = includePostersInMixed;
        _cellWidth = Math.Clamp(cellWidth, 1, 8192);
        _cellHeight = Math.Clamp(cellHeight, 1, 8192);
        // Count is an early estimate; every enqueue also enforces actual decoded bytes because
        // aspect-fill artwork can exceed the requested cell area.
        _requestedPoolSize = Math.Clamp(poolSize, 1, 24);
        _poolSize = Capacity(_cellWidth, _cellHeight, _requestedPoolSize);
        _cache = new ImageCache(Math.Max(4, _poolSize * 2), QueueByteLimit);
        _diskCache = diskCache;
        _registry = registry ?? ReservationRegistry.Shared;
        _coalescer = coalescer ?? ImageRequestCoalescer.Shared;
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(30);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public bool RequiresNetwork { get; }

    public MediaNetworkError? LastLoadError
    {
        get { lock (_lock) return _lastLoadError; }
    }

    public int CatalogueItemCount
    {
        get { lock (_lock) return _mediaItems.Count; }
    }

    public PoolStats Stats()
    {
        lock (_lock)
            return new PoolStats(_pool.Count, _poolSize, _leases.Count, _lastRefillResult, _queuedBytes, QueueByteLimit);
    }

    /// <summary>
    /// Adopts larger adaptive cells without throwing away displayed reservations or queued
    /// offline fallback. Only unfinished old-size requests are revoked.
    /// </summary>
    public void UpdateRequestSize(int width, int height)
    {
        width = Math.Clamp(width, 1, 8192);
        height = Math.Clamp(height, 1, 8192);
        Guid previousOwner;
        CancellationTokenSource? refill;
        lock (_lock)
        {
            if (_isStopped || (width == _cellWidth && height == _cellHeight)) return;
            previousOwner = _owner;
            refill = RevokeRequests();
            _cellWidth = width;
            _cellHeight = height;
            _poolSize = Capacity(width, height, _requestedPoolSize);
            // One old-size candidate keeps offline startup useful while allowing the next
            // dequeue to trigger replacement work at the new display resolution.
            if (_pool.Count > 1) _pool.RemoveRange(1, _pool.Count - 1);
            _queuedBytes = _pool.Sum(i => i.Image.ByteCost);
            _freshUntil.Clear();
            _cache.Clear();
            _lastRefillResult = "display size changed";
        }
        refill?.Cancel();
        _coalescer.Cancel(previousOwner);
    }

    /// <summary>
    /// Cached and network images enter the same queue and display-time lease system. Metadata is
    /// retained, including strict selected-library filtering.
    /// </summary>
    public async Task<int> RestoreCachedImagesAsync(LibrarySelection selection, CancellationToken ct = default)
    {
        int request;
        lock (_lock)
        {
            if (_isStopped || ct.IsCancellationRequested || _diskCache is null) return 0;
            request = _requestGeneration;
        }
        var dates = _recentHistory is null ? null : await _recentHistory.DatesAsync().ConfigureAwait(false);
        int width, height;
        lock (_lock)
        {
            AdoptDates(dates);
            if (!ActiveRequest(request, ct)) return 0;
            (width, height) = (_cellWidth, _cellHeight);
        }
        var source = _imageSource == ImageSourceType.Mixed && !_includePostersInMixed ? ImageSourceType.Fanart : _imageSource;
        var descriptors = await _diskCache.AvailableArtworkAsync(selection, source, width, height, _mediaFilter,
            requireAdequateSize: false, uniqueTitles: false, ct: ct).ConfigureAwait(false);
        int limit;
        long byteLimit;
        Dictionary<string, DateTimeOffset> recent;
        lock (_lock)
        {
            if (!ActiveRequest(request, ct)) return 0;
            limit = _poolSize;
            byteLimit = Math.Max(0, QueueByteLimit - _queuedBytes);
            recent = new(_recentTitleDates, StringComparer.Ordinal);
        }
        var cached = await _diskCache.CachedImagesAsync(limit, selection, _imageSource, width, height,
            _includePostersInMixed, byteLimit, _mediaFilter, recent, ct).ConfigureAwait(false);
        lock (_lock)
        {
            if (!ActiveRequest(request, ct)) return 0;
            var seen = _pool.Select(i => i.TitleKey).ToHashSet(StringComparer.Ordinal);
            foreach (var record in cached)
            {
                if (!_mediaFilter.Matches(record.Item) || !seen.Add(record.Item.TitleKey)) continue;
                if (_pool.Count >= _poolSize || !Enqueue(Candidate(record.Item, record.ArtPath, record.Image))) break;
            }
            // Keep the entire offline catalogue as metadata, while retaining only a bounded
            // decoded queue. Refreshed item metadata may contain newer artwork paths; each
            // descriptor names the bytes actually on disk.
            var restored = new Dictionary<string, (MediaItem Item, Dictionary<ImageSourceType, string> Paths)>(StringComparer.Ordinal);
            var titleOrder = new List<string>();
            foreach (var record in descriptors)
            {
                var title = record.Item.TitleKey;
                if (!restored.TryGetValue(title, out var known))
                {
                    restored[title] = known = (record.Item, []);
                    titleOrder.Add(title);
                }
                if (record.Item.MediaType == "photo")
                {
                    known.Paths.TryAdd(ImageSourceType.Fanart, record.ArtPath);
                    known.Paths.TryAdd(ImageSourceType.Posters, record.ArtPath);
                }
                else known.Paths.TryAdd(record.Source, record.ArtPath);
            }
            _mediaItems = titleOrder.Select(t => restored[t].Item with { ArtPaths = restored[t].Paths }).ToList();
            ReshuffleIndices();
            _lastRefillResult = $"cached: {_pool.Count}";
            return _pool.Count;
        }
    }

    /// <summary>
    /// A policy notification can revoke a startup restore halfway through. Resume from disk
    /// before considering a server refresh, including when network work is suspended or the
    /// server is unavailable.
    /// </summary>
    public async Task<int> RestoreCachedCatalogueIfNeededAsync(LibrarySelection selection, CancellationToken ct = default)
    {
        bool empty;
        lock (_lock)
        {
            if (_isStopped || _runtimePolicy.PausesPlayback || ct.IsCancellationRequested) return 0;
            empty = _mediaItems.Count == 0;
        }
        if (empty) await RestoreCachedImagesAsync(selection, ct).ConfigureAwait(false);
        return CatalogueItemCount;
    }

    public async Task<int> LoadMediaItemsAsync(LibrarySelection selection, CancellationToken ct = default)
    {
        int generation;
        lock (_lock)
        {
            if (_isStopped || _runtimePolicy.PausesPlayback || ct.IsCancellationRequested) return 0;
            if (!_runtimePolicy.AllowsNetwork && RequiresNetwork) return _mediaItems.Count;
            generation = ++_catalogueGeneration;
        }
        var dates = _recentHistory is null ? null : await _recentHistory.DatesAsync().ConfigureAwait(false);
        CancellationTokenSource? previousLibraries, previousItems;
        var librariesCancel = new CancellationTokenSource();
        lock (_lock)
        {
            AdoptDates(dates);
            if (!Active(generation, ct)) return 0;
            _lastLoadError = null;
            (previousLibraries, previousItems) = (_librariesCancel, _itemsCancel);
            (_librariesCancel, _itemsCancel) = (librariesCancel, null);
        }
        previousLibraries?.Cancel();
        previousItems?.Cancel();

        List<string> libraryIds;
        if (selection is LibrarySelection.SelectedLibraries selected)
            libraryIds = selected.Ids.Order(StringComparer.Ordinal).ToList();
        else
        {
            try
            {
                var token = librariesCancel.Token;
                var libraries = await Task.Run(() => _provider.FetchLibrariesAsync(token)).ConfigureAwait(false);
                libraryIds = libraries.Select(l => l.Id).ToList();
            }
            catch (Exception error)
            {
                lock (_lock)
                {
                    if (!Active(generation, ct)) return 0;
                    RecordLoadError(error);
                    return _mediaItems.Count;
                }
            }
        }

        IReadOnlyList<MediaItem> previous;
        lock (_lock)
        {
            if (!Active(generation, ct)) return 0;
            previous = _mediaItems;
        }
        var allItems = new List<MediaItem>();
        var failedLibraryIds = new HashSet<string>(StringComparer.Ordinal);
        var succeeded = libraryIds.Count == 0;
        foreach (var id in libraryIds)
        {
            var itemsCancel = new CancellationTokenSource();
            lock (_lock)
            {
                if (!Active(generation, ct)) return 0;
                _itemsCancel = itemsCancel;
            }
            try
            {
                var token = itemsCancel.Token;
                var fetched = await Task.Run(() => _provider.FetchItemsAsync(id, token)).ConfigureAwait(false);
                lock (_lock)
                    if (!Active(generation, ct)) return 0;
                var items = fetched.Select(item => item with { LibraryId = id }).ToList();
                if (_diskCache is not null)
                    await _diskCache.RefreshMetadataAsync(items, [id], ct).ConfigureAwait(false);
                lock (_lock)
                    if (!Active(generation, ct)) return 0;
                allItems.AddRange(items);
                succeeded = true;
            }
            catch (Exception error)
            {
                lock (_lock)
                {
                    if (!Active(generation, ct)) return 0;
                    RecordLoadError(error);
                }
                // A transient failure must not erase this library's known catalogue while other
                // libraries are refreshed successfully.
                failedLibraryIds.Add(id);
            }
        }

        var retained = previous.Where(item => item.LibraryId is { } library && failedLibraryIds.Contains(library)).ToList();
        lock (_lock)
        {
            if (!Active(generation, ct) || (!succeeded && retained.Count == 0)) return 0;
            allItems.AddRange(retained);
            _librariesCancel = null;
            _itemsCancel = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            _mediaItems = allItems.Where(item => _mediaFilter.Matches(item) && PathFor(item) is not null
                && seen.Add(item.TitleKey)).ToList();
            // Remove cached candidates excluded by the successfully fetched catalogue.
            var available = _mediaItems.Select(i => i.TitleKey).ToHashSet(StringComparer.Ordinal);
            _pool.RemoveAll(i => !available.Contains(i.TitleKey));
            _queuedBytes = _pool.Sum(i => i.Image.ByteCost);
            ReshuffleIndices();
            return _mediaItems.Count;
        }
    }

    /// <summary>
    /// Call with count 1 to reveal the first image promptly, then fill further slots while the
    /// background queue replenishes. The total queue is bounded.
    /// </summary>
    public async Task<int> PrefillAsync(int? count = null, CancellationToken ct = default)
    {
        var refillId = Guid.NewGuid();
        int target, generation, request;
        lock (_lock)
        {
            if (_isStopped || _runtimePolicy.PausesPlayback || ct.IsCancellationRequested || _activeRefillId is not null
                || _mediaItems.Count == 0) return _pool.Count;
            _activeRefillId = refillId;
            target = Math.Min(Math.Min(_poolSize, Math.Max(0, count ?? _poolSize)),
                Math.Min(_mediaItems.Count, _runtimePolicy.PrefetchLimit ?? _poolSize));
            generation = _catalogueGeneration;
            request = _requestGeneration;
        }
        try
        {
            var attempts = 0;
            var failures = 0;
            while (true)
            {
                (MediaItem Item, string ArtPath) next;
                lock (_lock)
                {
                    if (_pool.Count >= Math.Min(target, _runtimePolicy.PrefetchLimit ?? target)
                        || attempts >= Math.Max(target * 2, _mediaItems.Count) || failures >= 3
                        || !Active(generation, ct) || !ActiveRequest(request, ct)) break;
                    attempts++;
                    if (NextMediaItem() is not { } found) break;
                    next = found;
                    if (Queued(next.Item.TitleKey)) continue;
                }
                var loaded = await LoadImageAsync(next.Item, next.ArtPath, ct).ConfigureAwait(false);
                if (loaded is null)
                {
                    failures++;
                    continue;
                }
                lock (_lock)
                {
                    if (!Active(generation, ct) || !ActiveRequest(request, ct)) return _isStopped ? 0 : _pool.Count;
                    if (!Queued(loaded.TitleKey) && !Enqueue(loaded)) break;
                    failures = 0;
                }
            }
            lock (_lock)
            {
                if (ActiveRequest(request, ct) && _pool.Count > 0 && _lastRefillResult != "offline cache")
                    _lastRefillResult = $"{_pool.Count}/{_poolSize}";
                return _isStopped ? 0 : _pool.Count;
            }
        }
        finally
        {
            lock (_lock)
                if (_activeRefillId == refillId) _activeRefillId = null;
        }
    }

    /// <summary>Reserves the next candidate for display, or returns null and starts a refill.</summary>
    public ImageWithMetadata? TakeImage()
    {
        lock (_lock)
        {
            if (_isStopped || _runtimePolicy.PausesPlayback) return null;
            while (_pool.Count > 0)
            {
                var candidate = _pool[0];
                _pool.RemoveAt(0);
                _queuedBytes -= candidate.Image.ByteCost;
                if (_registry.Reserve(candidate.ArtPath, candidate.TitleKey, _reservationNamespace) is not { } lease) continue;
                _leases[lease.Id] = lease;
                TriggerRefillIfNeeded();
                return candidate.Reserved(lease);
            }
            TriggerRefillIfNeeded();
            return null;
        }
    }

    /// <summary>
    /// Only the renderer can confirm display. Downloads and speculative takes do not poison the
    /// next session's opening selection.
    /// </summary>
    public async Task DidDisplayAsync(ImageWithMetadata item)
    {
        lock (_lock)
        {
            if (_recentHistory is null || item.Lease is not { } lease
                || !_leases.TryGetValue(lease.Id, out var held) || held != lease) return;
            _recentTitleDates[RecentTitleHistory.Digest(item.TitleKey)] = _now();
        }
        await _recentHistory.RecordDisplayedAsync(item.TitleKey).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels optional work immediately; existing visible leases and cached candidates stay
    /// available for lower-energy or cache-only rotation.
    /// </summary>
    public void UpdateRuntimePolicy(PlaybackRuntimePolicy policy)
    {
        Guid? cancelledOwner = null;
        CancellationTokenSource? refill = null, libraries = null, items = null;
        lock (_lock)
        {
            if (_isStopped || _runtimePolicy == policy) return;
            _runtimePolicy = policy;
            if (RequiresNetwork || policy.PausesPlayback)
            {
                cancelledOwner = _owner;
                refill = RevokeRequests();
            }
            if ((!policy.AllowsNetwork && RequiresNetwork) || policy.PausesPlayback)
            {
                _catalogueGeneration++;
                (libraries, items) = (_librariesCancel, _itemsCancel);
                (_librariesCancel, _itemsCancel) = (null, null);
            }
            _lastRefillResult = policy.PausesPlayback ? "paused for temperature"
                : policy.AllowsNetwork ? "energy saving" : "saved artwork only";
        }
        refill?.Cancel();
        libraries?.Cancel();
        items?.Cancel();
        if (cancelledOwner is { } owner) _coalescer.Cancel(owner);
    }

    public void Release(ImageWithMetadata item)
    {
        if (item.Lease is { } lease) Release(lease);
    }

    public void Release(ReservationLease lease)
    {
        lock (_lock)
            if (_leases.Remove(lease.Id)) _registry.Release(lease);
    }

    /// <summary>Cancels all work and returns every lease this pool still holds.</summary>
    public void Stop()
    {
        Guid owner;
        CancellationTokenSource? refill, libraries, items;
        lock (_lock)
        {
            if (_isStopped) return;
            _isStopped = true;
            _catalogueGeneration++;
            owner = _owner;
            refill = RevokeRequests();
            (libraries, items) = (_librariesCancel, _itemsCancel);
            (_librariesCancel, _itemsCancel) = (null, null);
            _pool.Clear();
            _queuedBytes = 0;
            _mediaItems = [];
            _shuffledIndices = [];
            _freshUntil.Clear();
            _invalidArtworkPaths.Clear();
            _cache.Clear();
            foreach (var lease in _leases.Values) _registry.Release(lease);
            _leases.Clear();
            _lastRefillResult = "stopped";
        }
        refill?.Cancel();
        libraries?.Cancel();
        items?.Cancel();
        _coalescer.Cancel(owner);
    }

    // The members below are called with the lock held, apart from LoadImageAsync.

    private static int Capacity(int width, int height, int requested) =>
        (int)Math.Min(requested, Math.Max(1, QueueByteLimit / ((long)width * height * 4)));

    private CancellationTokenSource? RevokeRequests()
    {
        _requestGeneration++;
        _owner = Guid.NewGuid();
        var refill = _refillCancel;
        _refillCancel = null;
        _activeRefillId = null;
        return refill;
    }

    private bool Active(int generation, CancellationToken ct) =>
        !_isStopped && !_runtimePolicy.PausesPlayback && !ct.IsCancellationRequested && _catalogueGeneration == generation;

    private bool ActiveRequest(int generation, CancellationToken ct) =>
        !_isStopped && !_runtimePolicy.PausesPlayback && !ct.IsCancellationRequested && _requestGeneration == generation;

    private void AdoptDates(IReadOnlyDictionary<string, DateTimeOffset>? dates)
    {
        if (dates is not null) _recentTitleDates = new(dates, StringComparer.Ordinal);
    }

    private bool Queued(string titleKey) => _pool.Exists(i => i.TitleKey == titleKey);

    private bool Enqueue(ImageWithMetadata image)
    {
        var cost = image.Image.ByteCost;
        if (cost <= 0 || cost > QueueByteLimit || _pool.Count >= _poolSize || _queuedBytes > QueueByteLimit - cost) return false;
        _pool.Add(image);
        _queuedBytes += cost;
        return true;
    }

    private void TriggerRefillIfNeeded()
    {
        if (_isStopped || _runtimePolicy.PausesPlayback || _activeRefillId is not null || _refillCancel is not null
            || _pool.Count >= Math.Max(1, Math.Min(_poolSize / 2, _runtimePolicy.PrefetchLimit ?? _poolSize))) return;
        var cancel = _refillCancel = new CancellationTokenSource();
        var token = cancel.Token;
        _ = Task.Run(async () =>
        {
            await PrefillAsync(null, token).ConfigureAwait(false);
            lock (_lock)
                if (_refillCancel == cancel) _refillCancel = null;
        });
    }

    private void ReshuffleIndices()
    {
        // Randomize ties, then prefer titles that have not appeared recently. History changes
        // order only; even a one-title library remains usable.
        var dates = _mediaItems
            .Select(i => _recentTitleDates.GetValueOrDefault(RecentTitleHistory.Digest(i.TitleKey))).ToArray();
        var indices = Enumerable.Range(0, _mediaItems.Count).ToArray();
        Random.Shared.Shuffle(indices);
        _shuffledIndices = indices.OrderBy(i => dates[i]).ToArray();
        _currentIndex = 0;
    }

    private (MediaItem, string)? NextMediaItem()
    {
        if (_mediaItems.Count == 0) return null;
        if (_currentIndex >= _shuffledIndices.Length) ReshuffleIndices();
        var item = _mediaItems[_shuffledIndices[_currentIndex++]];
        return PathFor(item) is { } path ? (item, path) : null;
    }

    private string? PathFor(MediaItem item) =>
        ArtworkSelection.Path(item, _imageSource, _cellWidth, _cellHeight, _includePostersInMixed);

    private static ImageWithMetadata Candidate(MediaItem item, string artPath, IArtworkImage image) =>
        new(artPath, image, item.Title, item.Year, item.TitleKey, item.LibraryId);

    private async Task<ImageWithMetadata?> LoadImageAsync(MediaItem item, string artPath, CancellationToken ct)
    {
        int request, width, height;
        Guid requestOwner;
        string cacheKey;
        lock (_lock)
        {
            if (_isStopped || ct.IsCancellationRequested || _invalidArtworkPaths.Contains(artPath)) return null;
            request = _requestGeneration;
            requestOwner = _owner;
            (width, height) = (_cellWidth, _cellHeight);
            cacheKey = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_namespace}|{artPath}|{width}x{height}");
            if (_freshUntil.TryGetValue(cacheKey, out var until) && until > _now() && _cache.Get(cacheKey) is { } held)
                return Candidate(item, artPath, held);
        }
        if (_diskCache is not null
            && await _diskCache.GetAsync(artPath, width, height, allowStale: false, ct: ct).ConfigureAwait(false) is { } fresh)
        {
            lock (_lock)
            {
                if (!ActiveRequest(request, ct)) return null;
                _cache.Set(cacheKey, fresh);
                _freshUntil[cacheKey] = _now() + TimeSpan.FromSeconds(60);
                return Candidate(item, artPath, fresh);
            }
        }
        ImageRequestCoalescer.Ticket? ticket = null;
        lock (_lock)
        {
            if (!ActiveRequest(request, ct)) return null;
            if ((_runtimePolicy.AllowsNetwork || !RequiresNetwork) && !(_networkRetryAfter > _now()))
            {
                var provider = _provider;
                ticket = _coalescer.Join(cacheKey, requestOwner, async token =>
                {
                    var fetched = await provider.FetchImageAsync(artPath, width, height, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return fetched;
                });
            }
        }
        if (ticket is not null)
        {
            try
            {
                var image = await _coalescer.WaitAsync(ticket.Value, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!ActiveRequest(request, ct)) return null;
                    _networkRetryAfter = null;
                    _cache.Set(cacheKey, image);
                    _freshUntil[cacheKey] = _now() + DiskCache.MaxAge;
                }
                if (_diskCache is not null)
                {
                    var source = item.ArtPaths.Where(p => p.Value == artPath).Select(p => (ImageSourceType?)p.Key)
                        .FirstOrDefault() ?? _imageSource;
                    if (!await _diskCache.StoreAsync(artPath, image, item, source, width, height, ct).ConfigureAwait(false)
                        && !ct.IsCancellationRequested) CacheWriteFailed?.Invoke();
                    lock (_lock)
                        if (!ActiveRequest(request, ct)) return null;
                }
                return Candidate(item, artPath, image);
            }
            catch (Exception error)
            {
                lock (_lock)
                {
                    if (!ActiveRequest(request, ct)) return null;
                    RecordImageError(error, artPath);
                }
            }
        }
        lock (_lock)
            if (!ActiveRequest(request, ct)) return null;
        if (_diskCache is not null
            && await _diskCache.GetAsync(artPath, width, height, allowUndersized: true, ct: ct).ConfigureAwait(false) is { } fallback)
        {
            lock (_lock)
            {
                if (!ActiveRequest(request, ct)) return null;
                _lastRefillResult = "offline cache";
                return Candidate(item, artPath, fallback);
            }
        }
        return null;
    }

    private void RecordImageError(Exception error, string artPath)
    {
        _lastRefillResult = ErrorCategory(error);
        switch (Classify(error))
        {
            case MediaNetworkError.MissingArtwork or MediaNetworkError.InvalidImageData:
                _invalidArtworkPaths.Add(artPath);
                break;
            case MediaNetworkError.AuthenticationRequired or MediaNetworkError.InvalidCredential:
                _lastLoadError = MediaNetworkError.AuthenticationRequired;
                _networkRetryAfter = DateTimeOffset.MaxValue;
                break;
            case MediaNetworkError.Throttled:
                var delay = (error as MediaNetworkException)?.RetryAfter ?? _retryInterval;
                _networkRetryAfter = _now() + TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 300));
                break;
            default:
                _networkRetryAfter = _now() + _retryInterval;
                break;
        }
    }

    private void RecordLoadError(Exception error)
    {
        // A later unavailable library must not hide the actionable reconnect requirement
        // returned by an earlier library in the same refresh.
        if (_lastLoadError is MediaNetworkError.AuthenticationRequired or MediaNetworkError.InvalidCredential) return;
        _lastLoadError = Classify(error);
        _lastRefillResult = ErrorCategory(error);
    }

    private static MediaNetworkError Classify(Exception error) => error switch
    {
        MediaNetworkException network => network.Error,
        LocalArtworkException { Error: LocalArtworkError.MissingArtwork } => MediaNetworkError.MissingArtwork,
        HttpRequestException => MediaNetworkError.Unavailable,
        _ => MediaNetworkError.InvalidResponse,
    };

    private static string ErrorCategory(Exception error) => error switch
    {
        MediaNetworkException network => network.Error switch
        {
            MediaNetworkError.AuthenticationRequired or MediaNetworkError.InvalidCredential => "sign in required",
            MediaNetworkError.MissingArtwork or MediaNetworkError.InvalidImageData => "artwork unavailable",
            MediaNetworkError.Throttled => "server busy",
            MediaNetworkError.Unavailable => "offline",
            MediaNetworkError.NameResolutionFailed => "DNS lookup failed",
            _ => "request failed",
        },
        OperationCanceledException => "cancelled",
        HttpRequestException request => $"network: {request.HttpRequestError}",
        _ => "request failed",
    };
}
