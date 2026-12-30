using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

/// <summary>The pool tests from the Mac's playback and pure logic suites.</summary>
public sealed class ImagePoolTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private static PlaybackRuntimePolicy Policy(ThermalState state, bool lowPower = false) =>
        PlaybackRuntimePolicy.Resolve(lowPower, state);

    private RecentTitleHistory History(string account, Func<DateTimeOffset>? now = null) =>
        new(account, _directory.Path, now);

    [Fact]
    public async Task LowPowerLimitsPrefill()
    {
        var provider = new PipelineProvider(Pipeline.Items(10));
        var pool = Pipeline.Pool(provider, 8);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        pool.UpdateRuntimePolicy(Policy(ThermalState.Nominal, lowPower: true));
        Assert.Equal(1, await pool.PrefillAsync());
        Assert.Single(provider.Requests);
        pool.Stop();
    }

    [Fact]
    public async Task CriticalPolicyCancelsLateNetworkResultAndBlocksNewRequests()
    {
        var provider = new PipelineProvider(Pipeline.Items(5)) { Suspend = (_, _) => true };
        var pool = Pipeline.Pool(provider, 2);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        var pending = pool.PrefillAsync();
        Assert.True(await SingleThreadContext.WaitUntil(() => provider.IsSuspended));
        pool.UpdateRuntimePolicy(Policy(ThermalState.Critical));
        Assert.True(provider.SuspendedToken.IsCancellationRequested);
        provider.Finish();
        await pending;
        Assert.Equal(0, pool.Stats().PoolDepth);
        Assert.Equal("paused for temperature", pool.Stats().LastRefillResult);
        Assert.Null(pool.TakeImage());
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        Assert.Single(provider.Requests);
        Assert.Equal(1, provider.CatalogRequests);
        pool.Stop();
    }

    [Fact]
    public async Task HistoryPrefersUnseenTitlesAndRecordsOnlyConfirmedDisplays()
    {
        var history = History("account");
        var items = Pipeline.Items(6);
        foreach (var item in items[..^1]) await history.RecordDisplayedAsync(item.TitleKey);
        var pool = Pipeline.Pool(new PipelineProvider(items), 1, history: history);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        var taken = pool.TakeImage()!;
        Assert.Equal(items[^1].TitleKey, taken.TitleKey);
        var digest = RecentTitleHistory.Digest(taken.TitleKey);
        Assert.DoesNotContain(digest, (await history.DatesAsync()).Keys);
        await pool.DidDisplayAsync(taken);
        Assert.Contains(digest, (await history.DatesAsync()).Keys);
        pool.Stop();
    }

    [Fact]
    public async Task HistoryNeverStarvesTinyLibraries()
    {
        var history = History("small");
        var item = Pipeline.Item(0);
        await history.RecordDisplayedAsync(item.TitleKey);
        var pool = Pipeline.Pool(new PipelineProvider(item), 1, history: history);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(1, await pool.PrefillAsync());
        Assert.NotNull(pool.TakeImage());
        pool.Stop();
    }

    [Fact]
    public async Task PreviewReservationScopeDoesNotBlockProductionArtwork()
    {
        var registry = new ReservationRegistry();
        var provider = new PipelineProvider(Pipeline.Items(1));
        ImagePool Pool(string? scope) => new(provider, ImageSourceType.Fanart, 8, 8, 1, "same-account",
            registry: registry, reservationNamespace: scope, coalescer: new ImageRequestCoalescer());
        var normal = Pool(null);
        var preview = Pool("same-account.preview");
        foreach (var pool in new[] { normal, preview })
        {
            await pool.LoadMediaItemsAsync(LibrarySelection.All);
            await pool.PrefillAsync();
        }
        Assert.NotNull(normal.TakeImage());
        Assert.NotNull(preview.TakeImage());
        Assert.Equal(2, registry.Count);
        normal.Stop();
        preview.Stop();
    }

    [Fact]
    public async Task CachedStartupPrefersUnseenTitleBeforeDecodingQueue()
    {
        var history = History("account");
        var cache = Pipeline.Cache(_directory, "account");
        var items = Pipeline.Items(5);
        foreach (var item in items) await cache.Store(item.ArtPaths[ImageSourceType.Fanart], item);
        foreach (var item in items[1..]) await history.RecordDisplayedAsync(item.TitleKey);
        var provider = new PipelineProvider(items);
        var pool = Pipeline.Pool(provider, 1, cache: cache, history: history);
        Assert.Equal(1, await pool.RestoreCachedImagesAsync(LibrarySelection.All));
        Assert.Equal(items[0].TitleKey, pool.TakeImage()!.TitleKey);
        Assert.Empty(provider.Requests);
        pool.Stop();
    }

    [Fact]
    public async Task OfflineCatalogueRotatesBeyondDecodedQueueAndUsesStoredRevisionPath()
    {
        var cache = Pipeline.Cache(_directory, "offline");
        var items = Pipeline.Items(12).Select(i => i with { LibraryId = "library" }).ToList();
        foreach (var item in items) await cache.Store(item.ArtPaths[ImageSourceType.Fanart], item);
        // Metadata refresh must not turn old but usable JPEGs into unreachable files.
        await cache.RefreshMetadataAsync(
            items.Select(i => i with { ArtPaths = Pipeline.Art("/new-revision/" + i.Id) }).ToList(), ["library"]);
        var provider = new PipelineProvider();
        var pool = Pipeline.Pool(provider, 2, cache: cache);
        pool.UpdateRuntimePolicy(Policy(ThermalState.Serious));
        Assert.Equal(2, await pool.RestoreCachedImagesAsync(LibrarySelection.All));
        Assert.Equal(12, pool.CatalogueItemCount);
        var shown = new HashSet<string>();
        Assert.True(await SingleThreadContext.WaitUntil(() =>
        {
            if (pool.TakeImage() is { } item)
            {
                Assert.StartsWith("/art/", item.ArtPath);
                shown.Add(item.TitleKey);
                pool.Release(item);
            }
            return shown.Count > 2;
        }));
        Assert.Empty(provider.Requests);
        pool.Stop();
    }

    [Fact]
    public async Task PolicyChangeDuringStartupCacheReadRestoresOfflinePlayback()
    {
        var cache = Pipeline.Cache(_directory, "startup");
        foreach (var item in Pipeline.Items(5)) await cache.Store(item.ArtPaths[ImageSourceType.Fanart], item);
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var block = 1;
        // The history clock is read inside its transaction, which holds the restore part way.
        var history = History("startup", () =>
        {
            if (Interlocked.Exchange(ref block, 0) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return DateTimeOffset.UtcNow;
        });
        var provider = new PipelineProvider();
        var pool = Pipeline.Pool(provider, 2, cache: cache, history: history);
        using var cancel = new CancellationTokenSource();
        var initial = pool.RestoreCachedImagesAsync(LibrarySelection.All, cancel.Token);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        pool.UpdateRuntimePolicy(Policy(ThermalState.Serious));
        cancel.Cancel();
        release.Set();
        Assert.Equal(0, await initial);
        Assert.Equal(5, await pool.RestoreCachedCatalogueIfNeededAsync(LibrarySelection.All));
        await Pipeline.TakeAsync(pool);
        Assert.Empty(provider.Requests);
        Assert.Equal(0, provider.CatalogRequests);
        pool.Stop();
    }

    [Fact]
    public async Task OfflineMixedCatalogueKeepsBothSourcesWhenCellAspectChanges()
    {
        var cache = Pipeline.Cache(_directory, "mixed");
        var item = new MediaItem { Id = "a", Title = "Both sources", ArtPaths = Pipeline.Art("/background", "/poster") };
        await cache.Store("/background", item);
        await cache.Store("/poster", item, source: ImageSourceType.Posters);
        var provider = new PipelineProvider();
        var pool = Pipeline.Pool(provider, 1, 4, 8, ImageSourceType.Mixed, cache);
        pool.UpdateRuntimePolicy(Policy(ThermalState.Serious));
        await pool.RestoreCachedImagesAsync(LibrarySelection.All);
        Assert.Equal(1, pool.CatalogueItemCount);
        var first = pool.TakeImage()!;
        Assert.Equal("/poster", first.ArtPath);
        pool.Release(first);
        pool.UpdateRequestSize(8, 4);
        Assert.True(await SingleThreadContext.WaitUntil(() =>
        {
            if (pool.TakeImage() is not { } next) return false;
            pool.Release(next);
            return next.ArtPath == "/background";
        }));
        Assert.Empty(provider.Requests);
        pool.Stop();
    }

    [Fact]
    public async Task LocalReadingContinuesInSeriousThermalStateButCriticalPausesIt()
    {
        var provider = new PipelineProvider(Pipeline.Items(5)) { RequiresNetwork = false };
        var pool = Pipeline.Pool(provider);
        pool.UpdateRuntimePolicy(Policy(ThermalState.Serious));
        Assert.Equal(5, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        Assert.Equal(1, await pool.PrefillAsync());
        Assert.Single(provider.Requests);
        pool.UpdateRuntimePolicy(Policy(ThermalState.Critical));
        await pool.PrefillAsync();
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Single(provider.Requests);
        Assert.Equal(1, provider.CatalogRequests);
        pool.Stop();
    }

    [Fact]
    public async Task MissingLocalFileDoesNotPutOtherArtworkIntoNetworkBackoff()
    {
        var provider = new PipelineProvider(Pipeline.Items(5))
        {
            RequiresNetwork = false,
            Image = (path, w, h) => path == "/art/0"
                ? throw new LocalArtworkException(LocalArtworkError.MissingArtwork)
                : new FakeArtworkImage(w, h),
        };
        var pool = Pipeline.Pool(provider);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(4, await pool.PrefillAsync());
        // A missing file is remembered, not retried.
        for (var i = 0; i < 3; i++)
        {
            pool.Release(pool.TakeImage()!);
            await pool.PrefillAsync();
        }
        Assert.True(provider.Paths.Count(p => p == "/art/0") <= 1);
        pool.Stop();
    }

    [Fact]
    public async Task CachedPhotoWorksUnderOppositeArtworkPreset()
    {
        var cache = Pipeline.Cache(_directory, "photo");
        var photo = new MediaItem { Id = "photo", Title = "A photo", ArtPaths = Pipeline.Art("opaque", "opaque"), MediaType = "photo" };
        await cache.Store("opaque", photo);
        var provider = new PipelineProvider { RequiresNetwork = false };
        var pool = Pipeline.Pool(provider, 1, source: ImageSourceType.Posters, cache: cache);
        await pool.RestoreCachedImagesAsync(LibrarySelection.All);
        var first = pool.TakeImage()!;
        Assert.Equal("opaque", first.ArtPath);
        pool.Release(first);
        Assert.True(await SingleThreadContext.WaitUntil(() => pool.Stats().PoolDepth == 1));
        Assert.Empty(provider.Requests);
        pool.Stop();
    }

    [Fact]
    public async Task FreshDiskArtworkAvoidsTheNetworkAndDownloadsAreStored()
    {
        var cache = Pipeline.Cache(_directory, "warm");
        var provider = new PipelineProvider(Pipeline.Items(1));
        var first = Pipeline.Pool(provider, cache: cache);
        await first.LoadMediaItemsAsync(LibrarySelection.All);
        await first.PrefillAsync();
        first.Stop();
        var second = Pipeline.Pool(provider, cache: cache);
        await second.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(1, await second.PrefillAsync());
        Assert.Single(provider.Requests);
        second.Stop();
    }

    [Fact]
    public async Task MixedPoolHonorsPosterPreference()
    {
        MediaItem[] items =
        [
            new() { Id = "1", Title = "Fanart item", Year = 2000, ArtPaths = Pipeline.Art("/f", "/p") },
            new() { Id = "2", Title = "Poster only", Year = 2001, ArtPaths = Pipeline.Art(posters: "/p2") },
        ];
        foreach (var (include, expected) in new[] { (false, 1), (true, 2) })
        {
            var pool = new ImagePool(new PipelineProvider(items), ImageSourceType.Mixed, 4, 4, 2, includePostersInMixed: include,
                registry: new ReservationRegistry());
            Assert.Equal(expected, await pool.LoadMediaItemsAsync(LibrarySelection.All));
            pool.Stop();
        }
    }

    [Fact]
    public async Task LoadMediaItemsDedupesByTitleYear()
    {
        MediaItem Movie(string id, string title, int year) => new() { Id = id, Title = title, Year = year, ArtPaths = Pipeline.Art("/" + id) };
        var provider = new PipelineProvider(new Dictionary<string, IReadOnlyList<MediaItem>>
        {
            ["movies"] = [Movie("a", "Inception", 2010), Movie("c", "Arrival", 2016)],
            ["movies4k"] = [Movie("b", "Inception", 2010)],
        });
        var pool = Pipeline.Pool(provider);
        Assert.Equal(2, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        pool.Stop();
    }
}
