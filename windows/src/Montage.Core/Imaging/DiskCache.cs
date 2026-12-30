using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Settings;

namespace Montage.Core.Imaging;

public sealed record DiskCacheSummary(int Count, long SizeBytes, DateTimeOffset? LastRefresh, DateTimeOffset? LastPreparedDate);

public sealed record CachedArtworkDescriptor(
    string ArtPath, MediaItem Item, ImageSourceType Source, int Width, int Height, DateTimeOffset DownloadedAt);

public sealed record CachedArtwork(
    string ArtPath, IArtworkImage Image, MediaItem Item, ImageSourceType Source, int Width, int Height,
    DateTimeOffset DownloadedAt);

/// <summary>Hands out one <see cref="DiskCache"/> per connection.</summary>
public sealed class DiskCacheCoordinator(IArtworkCodec codec, string cacheDirectory)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DiskCache> _caches = new(StringComparer.Ordinal);

    public DiskCacheCoordinator(IArtworkCodec codec, MontageEnvironment environment)
        : this(codec, environment.CacheDirectory) { }

    public DiskCache CacheFor(string cacheNamespace)
    {
        lock (_lock)
        {
            if (!_caches.TryGetValue(cacheNamespace, out var cache))
                _caches[cacheNamespace] = cache = new DiskCache(cacheNamespace, Path.Combine(cacheDirectory, "artwork-v2"), codec);
            return cache;
        }
    }
}

/// <summary>
/// Persistent, connection-scoped artwork cache. Every transaction reloads the manifest under a
/// file lock, so preview and screensaver processes cannot lose one another's updates. A
/// transaction that cannot run returns an empty result.
/// </summary>
public sealed class DiskCache
{
    public const long DefaultMaxSize = 512 * 1_048_576;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private static readonly Lock ProcessLock = new();
    private readonly string _namespace;
    private readonly string _directory;
    private readonly IArtworkCodec _codec;
    private readonly long _maxSizeBytes;
    private readonly Func<DateTimeOffset> _now;
    // Both belong to the running transaction and are guarded by ProcessLock.
    private Manifest _manifest;
    private byte[]? _persisted;

    /// <param name="directory">Holds one folder per connection.</param>
    public DiskCache(string cacheNamespace, string directory, IArtworkCodec codec, long maxSize = DefaultMaxSize,
        Func<DateTimeOffset>? now = null)
    {
        _namespace = cacheNamespace;
        _directory = Path.Combine(directory, Digest(cacheNamespace));
        _codec = codec;
        _maxSizeBytes = Math.Max(0, maxSize);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _manifest = new Manifest { Namespace = cacheNamespace };
    }

    public static string Filename(string key) => $"{Digest(key)}.jpg";

    public Task<bool> IsFreshAsync() =>
        Transaction(() => _manifest.LastRefresh is { } refreshed && _now() - refreshed < MaxAge, false);

    public Task<int> CountAsync() => Transaction(() => _manifest.Entries.Count, 0);

    public Task<DiskCacheSummary> SummaryAsync() => Transaction(
        () => new DiskCacheSummary(_manifest.Entries.Count, _manifest.Entries.Sum(e => e.Size),
            _manifest.LastRefresh, _manifest.LastPreparedDate),
        new DiskCacheSummary(0, 0, null, null));

    /// <summary>
    /// Only sufficiently large variants satisfy an online request. Stale records remain available
    /// for offline fallback, without becoming fresh just because they have been displayed.
    /// </summary>
    public Task<IArtworkImage?> GetAsync(string key, int width = 0, int height = 0, bool allowStale = true,
        bool allowUndersized = false, CancellationToken ct = default) => Transaction<IArtworkImage?>(() =>
    {
        var candidates = _manifest.Entries.Where(e => e.ArtPath == key
            && (allowUndersized || (e.Width >= width && e.Height >= height))
            && (allowStale || _now() - e.DownloadedAt < MaxAge));
        var ordered = allowUndersized
            ? candidates.OrderByDescending(e => (long)e.Width * e.Height).ToList()
            : candidates.OrderBy(e => (long)e.Width * e.Height).ToList();
        var invalid = new List<Entry>();
        IArtworkImage? image = null;
        foreach (var entry in ordered)
        {
            image = ReadImage(entry, width, height, ct, out var corrupt);
            if (image is not null)
            {
                entry.LastAccess = _now();
                break;
            }
            if (corrupt) invalid.Add(entry);
        }
        foreach (var entry in invalid)
        {
            CacheFiles.TryDelete(PathFor(entry));
            _manifest.Entries.Remove(entry);
        }
        return image;
    }, null);

    public Task<IReadOnlyList<CachedArtwork>> CachedImagesAsync(int limit, LibrarySelection selection,
        ImageSourceType imageSource, int width, int height, bool includePostersInMixed = true,
        long decodedByteLimit = ImagePool.QueueByteLimit, MediaFilter? filter = null,
        IReadOnlyDictionary<string, DateTimeOffset>? recentTitleDates = null, CancellationToken ct = default) =>
        Transaction<IReadOnlyList<CachedArtwork>>(() =>
    {
        var wanted = filter ?? new MediaFilter();
        var preferred = width >= height ? ImageSourceType.Fanart : ImageSourceType.Posters;
        var candidates = _manifest.Entries
            .Where(e => selection.Includes(e.Item.LibraryId) && wanted.Matches(e.Item)
                && (e.Item.MediaType == "photo" || imageSource == e.Source
                    || (imageSource == ImageSourceType.Mixed && (includePostersInMixed || e.Source == ImageSourceType.Fanart))))
            .OrderBy(e => recentTitleDates?.GetValueOrDefault(RecentTitleHistory.Digest(e.Item.TitleKey)) ?? default)
            .ThenByDescending(e => e.Width >= width && e.Height >= height)
            .ThenByDescending(e => imageSource == ImageSourceType.Mixed && e.Source == preferred)
            .ThenByDescending(e => e.LastAccess);
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<CachedArtwork>();
        long decodedBytes = 0;
        var byteLimit = Math.Max(0, decodedByteLimit);
        foreach (var entry in candidates)
        {
            if (ct.IsCancellationRequested || results.Count >= limit || decodedBytes >= byteLimit) break;
            var title = entry.Item.TitleKey;
            if (seenTitles.Contains(title) || ReadImage(entry, width, height, ct, out _) is not { } image) continue;
            var cost = image.ByteCost;
            // Stop before retaining another bitmap beyond the caller's queue budget; a count
            // limit alone can decode many large files.
            if (cost <= 0 || cost > byteLimit - decodedBytes) break;
            decodedBytes += cost;
            seenTitles.Add(title);
            results.Add(new CachedArtwork(entry.ArtPath, image, entry.Item,
                LogicalSource(entry, imageSource, width, height), entry.Width, entry.Height, entry.DownloadedAt));
        }
        return results;
    }, []);

    /// <summary>
    /// Reads image headers without retaining decoded bitmaps. Counts titles, not size variants,
    /// and keeps stale artwork available for offline readiness. Requested dimensions identify
    /// prepared variants; the original source or decoder's pixel limit can legitimately have
    /// fewer actual pixels.
    /// </summary>
    public Task<IReadOnlyList<CachedArtworkDescriptor>> AvailableArtworkAsync(LibrarySelection selection,
        ImageSourceType imageSource, int width, int height, MediaFilter? filter = null,
        bool requireAdequateSize = true, bool uniqueTitles = true, CancellationToken ct = default) =>
        Transaction<IReadOnlyList<CachedArtworkDescriptor>>(() =>
    {
        var wanted = filter ?? new MediaFilter();
        var preferred = width >= height ? ImageSourceType.Fanart : ImageSourceType.Posters;
        var candidates = _manifest.Entries
            .OrderByDescending(e => imageSource == ImageSourceType.Mixed && e.Source == preferred)
            .ThenByDescending(e => e.DownloadedAt);
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CachedArtworkDescriptor>();
        foreach (var entry in candidates)
        {
            if (ct.IsCancellationRequested) break;
            if (!selection.Includes(entry.Item.LibraryId) || !wanted.Matches(entry.Item)
                || !(imageSource == ImageSourceType.Mixed || imageSource == entry.Source || entry.Item.MediaType == "photo")
                || (uniqueTitles && seenTitles.Contains(entry.Item.TitleKey))
                || (requireAdequateSize && (entry.Width < width || entry.Height < height))
                || _codec.ReadDimensions(PathFor(entry)) is null) continue;
            seenTitles.Add(entry.Item.TitleKey);
            result.Add(new CachedArtworkDescriptor(entry.ArtPath, entry.Item,
                LogicalSource(entry, imageSource, width, height), entry.Width, entry.Height, entry.DownloadedAt));
        }
        return result;
    }, []);

    /// <summary>
    /// Updates metadata after a successful catalog fetch without deleting the artwork that still
    /// makes an unavailable server usable offline.
    /// </summary>
    public Task RefreshMetadataAsync(IReadOnlyList<MediaItem> items, IReadOnlyCollection<string> libraryIds,
        CancellationToken ct = default) => ct.IsCancellationRequested ? Task.CompletedTask : Transaction(() =>
    {
        if (ct.IsCancellationRequested) return false;
        var libraries = libraryIds.ToHashSet(StringComparer.Ordinal);
        var catalog = new Dictionary<(string, string), MediaItem>();
        foreach (var item in items)
            if (item.LibraryId is { } library && libraries.Contains(library))
                catalog[(library, item.Id)] = item;
        foreach (var entry in _manifest.Entries)
            if (entry.Item.LibraryId is { } library && catalog.TryGetValue((library, entry.Item.Id), out var item))
                entry.Item = item;
        return true;
    }, false);

    public Task MarkPreparationCompletedAsync(DateTimeOffset? date = null, CancellationToken ct = default) =>
        ct.IsCancellationRequested ? Task.CompletedTask : Transaction(() =>
        {
            if (ct.IsCancellationRequested) return false;
            _manifest.LastPreparedDate = date ?? _now();
            return true;
        }, false);

    /// <summary>
    /// True only if this exact variant was written, survived the quota and has a readable header.
    /// An older fallback image must not hide a failed replacement.
    /// </summary>
    public Task<bool> StoreAsync(string key, IArtworkImage image, MediaItem item, ImageSourceType source,
        int width, int height, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (ct.IsCancellationRequested || _codec.EncodeJpeg(image) is not { } jpeg) return false;
        return await Transaction(() =>
        {
            if (ct.IsCancellationRequested) return false;
            var filename = Filename($"{key}|{width}x{height}");
            var path = Path.Combine(_directory, filename);
            if (!CacheFiles.TryWrite(path, jpeg)) return false;
            _manifest.Entries.RemoveAll(e => e.Filename == filename);
            _manifest.Entries.Add(new Entry
            {
                ArtPath = key, Filename = filename, Size = jpeg.Length, Width = width, Height = height,
                Source = source, Item = item, DownloadedAt = _now(), LastAccess = _now(),
            });
            _manifest.LastRefresh = _now();
            EvictIfNeeded();
            // An unsaved entry would be removed as an orphan by the next transaction.
            return Save() && _manifest.Entries.Exists(e => e.Filename == filename)
                && _codec.ReadDimensions(path) is not null;
        }, false);
    });

    public Task ClearAsync() => Transaction(() =>
    {
        foreach (var entry in _manifest.Entries) CacheFiles.TryDelete(PathFor(entry));
        _manifest = new Manifest { Namespace = _namespace };
        return true;
    }, false);

    private Task<T> Transaction<T>(Func<T> body, T fallback) => Task.Run(() =>
    {
        lock (ProcessLock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                using var fileLock = CacheFiles.Lock(Path.Combine(_directory, "manifest.lock"));
                ReloadAndReconcile();
                var result = body();
                Save();
                return result;
            }
            catch (Exception error) when (CacheFiles.IsFileError(error)) { return fallback; }
        }
    });

    private void ReloadAndReconcile()
    {
        // A manifest that exists but cannot be read throws, so a passing refusal never discards the cache.
        _persisted = CacheFiles.Read(ManifestPath);
        _manifest = Parse(_persisted) ?? new Manifest { Namespace = _namespace };
        _manifest.Entries.RemoveAll(entry => !IsValid(entry) || !File.Exists(PathFor(entry)));
        foreach (var entry in _manifest.Entries)
        {
            try { entry.Size = new FileInfo(PathFor(entry)).Length; }
            catch (Exception error) when (CacheFiles.IsFileError(error)) { }
        }
        var known = _manifest.Entries.Select(e => e.Filename).ToHashSet(StringComparer.Ordinal);
        // Missing or corrupt manifests never leave orphan artwork consuming space. Temporary
        // files are left by a process that died mid-write.
        foreach (var file in Directory.GetFiles(_directory))
        {
            var extension = Path.GetExtension(file);
            if (extension == ".tmp" || (extension == ".jpg" && !known.Contains(Path.GetFileName(file))))
                CacheFiles.TryDelete(file);
        }
        EvictIfNeeded();
    }

    private Manifest? Parse(byte[]? data)
    {
        if (data is null) return null;
        try
        {
            var loaded = JsonSerializer.Deserialize<Manifest>(data, MontageJson.Options);
            return loaded is { Version: 2, Entries: not null } && loaded.Namespace == _namespace ? loaded : null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException
                                      or ArgumentException)
        {
            return null;
        }
    }

    // A malformed manifest must not escape this connection's directory.
    private static bool IsValid(Entry? entry) =>
        entry is { ArtPath: not null, Item: { Id: not null, Title: not null } }
        && entry.Filename == Filename($"{entry.ArtPath}|{entry.Width}x{entry.Height}")
        && entry.Width is >= 1 and <= 8192 && entry.Height is >= 1 and <= 8192 && entry.Size >= 0;

    private bool Save()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(_manifest, MontageJson.Options);
        if (_persisted is null
                ? _manifest is { Entries.Count: 0, LastRefresh: null, LastPreparedDate: null }
                : data.AsSpan().SequenceEqual(_persisted)) return true;
        if (!CacheFiles.TryWrite(ManifestPath, data)) return false;
        _persisted = data;
        return true;
    }

    private void EvictIfNeeded()
    {
        var bytes = _manifest.Entries.Sum(e => e.Size);
        if (bytes <= _maxSizeBytes) return;
        var target = _maxSizeBytes * 9 / 10;
        var oldest = _manifest.Entries.OrderBy(e => e.LastAccess).ToList();
        foreach (var entry in oldest)
        {
            if (bytes <= target) break;
            bytes -= entry.Size;
            CacheFiles.TryDelete(PathFor(entry));
            _manifest.Entries.Remove(entry);
        }
    }

    /// <summary>Sets <paramref name="corrupt"/> only when the bytes are unusable, not merely unavailable.</summary>
    private IArtworkImage? ReadImage(Entry entry, int width, int height, CancellationToken ct, out bool corrupt)
    {
        corrupt = false;
        var path = PathFor(entry);
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: > ArtworkDecodePlan.MaximumEncodedBytes })
            {
                corrupt = true;
                return null;
            }
            if (CacheFiles.Read(path) is not { } data) return null;
            if (width <= 0 || height <= 0)
            {
                if (_codec.ReadDimensions(path) is not { } source)
                {
                    corrupt = true;
                    return null;
                }
                if (width <= 0) width = Math.Min(ArtworkDecodePlan.MaximumDecodedSide, source.Width);
                if (height <= 0) height = Math.Min(ArtworkDecodePlan.MaximumDecodedSide, source.Height);
            }
            return _codec.Decode(data, width, height, ct);
        }
        catch (MediaNetworkException)
        {
            corrupt = !ct.IsCancellationRequested;
            return null;
        }
        catch (Exception error) when (error is OperationCanceledException || CacheFiles.IsFileError(error)) { return null; }
    }

    private static ImageSourceType LogicalSource(Entry entry, ImageSourceType requested, int width, int height)
    {
        if (entry.Item.MediaType != "photo") return entry.Source;
        if (requested != ImageSourceType.Mixed) return requested;
        return width >= height ? ImageSourceType.Fanart : ImageSourceType.Posters;
    }

    private string ManifestPath => Path.Combine(_directory, "manifest.json");

    private string PathFor(Entry entry) => Path.Combine(_directory, entry.Filename);

    private static string Digest(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16);

    private sealed class Manifest
    {
        public int Version { get; set; } = 2;
        public string Namespace { get; set; } = "";
        public DateTimeOffset? LastRefresh { get; set; }
        public DateTimeOffset? LastPreparedDate { get; set; }
        public List<Entry> Entries { get; set; } = [];
    }

    private sealed class Entry
    {
        public string ArtPath { get; set; } = "";
        public string Filename { get; set; } = "";
        public long Size { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public ImageSourceType Source { get; set; }
        public MediaItem Item { get; set; } = null!;
        public DateTimeOffset DownloadedAt { get; set; }
        public DateTimeOffset LastAccess { get; set; }
    }
}
