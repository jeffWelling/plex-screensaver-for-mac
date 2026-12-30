using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

/// <summary>A provider whose catalogue, failures and timing the test controls.</summary>
public sealed class PipelineProvider : IMediaProvider
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IReadOnlyList<MediaItem>> _libraries;
    private readonly List<(string Path, int Width, int Height)> _requests = [];
    private TaskCompletionSource<IArtworkImage>? _pending;
    private int _catalogRequests;

    public PipelineProvider(params MediaItem[] items) : this(new Dictionary<string, IReadOnlyList<MediaItem>> { ["lib"] = items }) { }

    public PipelineProvider(Dictionary<string, IReadOnlyList<MediaItem>> libraries) => _libraries = libraries;

    public string ServerName => "Fixture";
    public bool RequiresNetwork { get; init; } = true;
    public MediaFilterCapabilities FilterCapabilities { get; init; } = new();

    /// <summary>Replaces the default image of the requested size. It may throw.</summary>
    public Func<string, int, int, IArtworkImage>? Image { get; set; }

    /// <summary>The next matching request waits for <see cref="Finish"/> and ignores cancellation.</summary>
    public Func<string, int, bool>? Suspend { get; set; }

    public Dictionary<string, Exception> FailedLibraries { get; } = [];
    public HashSet<string> EmptyLibraries { get; } = [];

    public IReadOnlyList<(string Path, int Width, int Height)> Requests
    {
        get { lock (_lock) return _requests.ToList(); }
    }

    public IReadOnlyList<string> Paths => Requests.Select(r => r.Path).ToList();
    public int CatalogRequests => Volatile.Read(ref _catalogRequests);
    public bool IsSuspended { get { lock (_lock) return _pending is not null; } }
    public CancellationToken SuspendedToken { get; private set; }

    public Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _catalogRequests);
        return Task.FromResult<IReadOnlyList<MediaLibrary>>(
            _libraries.Keys.Order(StringComparer.Ordinal).Select(id => new MediaLibrary(id, id, "movies")).ToList());
    }

    public Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct)
    {
        if (FailedLibraries.TryGetValue(libraryId, out var error)) throw error;
        return Task.FromResult<IReadOnlyList<MediaItem>>(EmptyLibraries.Contains(libraryId) ? [] : _libraries[libraryId]);
    }

    public Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct)
    {
        lock (_lock)
        {
            _requests.Add((path, width, height));
            if (Suspend?.Invoke(path, width) == true)
            {
                Suspend = null;
                SuspendedToken = ct;
                _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _pending.Task;
            }
        }
        return Task.FromResult(Image?.Invoke(path, width, height) ?? new FakeArtworkImage(width, height));
    }

    public void Finish(int width = 4, int height = 4)
    {
        TaskCompletionSource<IArtworkImage>? pending;
        lock (_lock) (pending, _pending) = (_pending, null);
        pending!.SetResult(new FakeArtworkImage(width, height));
    }
}

public sealed class ManualClock
{
    private long _ticks = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcTicks;

    public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan interval) => Interlocked.Add(ref _ticks, interval.Ticks);
}

public static class Pipeline
{
    public static MediaItem Item(int index, string? library = null) => new()
    {
        Id = $"id{index}", Title = $"Movie {index}", Year = 2000 + index, LibraryId = library,
        ArtPaths = Art($"/art/{index}"),
    };

    public static MediaItem[] Items(int count) => Enumerable.Range(0, count).Select(i => Item(i)).ToArray();

    public static Dictionary<ImageSourceType, string> Art(string? fanart = null, string? posters = null)
    {
        var paths = new Dictionary<ImageSourceType, string>();
        if (fanart is not null) paths[ImageSourceType.Fanart] = fanart;
        if (posters is not null) paths[ImageSourceType.Posters] = posters;
        return paths;
    }

    public static DiskCache Cache(TempDirectory directory, string cacheNamespace = "test",
        long maxSize = DiskCache.DefaultMaxSize, Func<DateTimeOffset>? now = null) =>
        new(cacheNamespace, directory.Path, new FakeArtworkCodec(), maxSize, now);

    public static Task<bool> Store(this DiskCache cache, string key, MediaItem item, int size = 8,
        ImageSourceType source = ImageSourceType.Fanart, int? requested = null) =>
        cache.StoreAsync(key, new FakeArtworkImage(size, size), item, source, requested ?? size, requested ?? size);

    /// <summary>A pool with private reservation and download registries, so tests cannot interfere.</summary>
    public static ImagePool Pool(PipelineProvider provider, int size = 4, int width = 8, int? height = null,
        ImageSourceType source = ImageSourceType.Fanart, DiskCache? cache = null, ReservationRegistry? registry = null,
        RecentTitleHistory? history = null, string? cacheNamespace = null) =>
        new(provider, source, width, height ?? width, size, cacheNamespace ?? Guid.NewGuid().ToString("N"),
            diskCache: cache, registry: registry ?? new ReservationRegistry(), recentHistory: history,
            coalescer: new ImageRequestCoalescer());

    /// <summary>Takes until the pool's background refill supplies a candidate.</summary>
    public static async Task<ImageWithMetadata> TakeAsync(ImagePool pool)
    {
        ImageWithMetadata? taken = null;
        Assert.True(await SingleThreadContext.WaitUntil(() => (taken = pool.TakeImage()) is not null));
        return taken!;
    }
}
