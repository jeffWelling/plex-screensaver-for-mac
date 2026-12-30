using Montage.Core.Imaging;
using Montage.Core.Models;
using Xunit;

namespace Montage.Core.Tests;

public sealed class DiskCacheTests
{
    private static string Scoped(TempDirectory directory) => Assert.Single(Directory.GetDirectories(directory.Path));

    private static string Artwork(TempDirectory directory) => Assert.Single(Directory.GetFiles(Scoped(directory), "*.jpg"));

    private static Task<IReadOnlyList<CachedArtwork>> Images(DiskCache cache, LibrarySelection? selection = null,
        ImageSourceType source = ImageSourceType.Fanart) =>
        cache.CachedImagesAsync(10, selection ?? LibrarySelection.All, source, 4, 4);

    [Fact]
    public async Task SeparateInstancesMergeManifestUnderFileLock()
    {
        using var directory = new TempDirectory();
        var a = Pipeline.Cache(directory, "account");
        var b = Pipeline.Cache(directory, "account");
        var stored = await Task.WhenAll(a.Store("/a", Pipeline.Item(0, "library-a")), b.Store("/b", Pipeline.Item(1, "library-b")));
        Assert.All(stored, Assert.True);
        var summary = await a.SummaryAsync();
        Assert.Equal(2, summary.Count);
        Assert.Equal(2, (await b.SummaryAsync()).Count);
        Assert.True(summary.SizeBytes > 0);
    }

    [Fact]
    public async Task AccountIsolationAndStrictMetadataLibrarySelection()
    {
        using var directory = new TempDirectory();
        var a = Pipeline.Cache(directory, "account-a");
        var b = Pipeline.Cache(directory, "account-b");
        var item = Pipeline.Item(0, "selected");
        await a.Store("/art", item);
        Assert.Null(await b.GetAsync("/art"));
        Assert.Empty(await Images(a, LibrarySelection.Selected([])));
        Assert.Empty(await Images(a, LibrarySelection.Selected(["other"])));
        var found = Assert.Single(await Images(a, LibrarySelection.Selected(["selected"])));
        Assert.Equal(item, found.Item);
        Assert.Equal(item.TitleKey, found.Item.TitleKey);
    }

    [Fact]
    public async Task SmallVariantCannotSatisfyLargeRequestButLargeCanSatisfySmall()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0), 4);
        Assert.Null(await cache.GetAsync("/art", 8, 8));
        await cache.Store("/art", Pipeline.Item(0), 8);
        var adequate = await cache.GetAsync("/art", 6, 6);
        Assert.Equal(2, await cache.CountAsync());
        Assert.True(adequate!.PixelWidth >= 6 && adequate.PixelHeight >= 6);
    }

    [Fact]
    public async Task AccessDoesNotMakeStaleArtworkFreshAndOfflineFallbackRemains()
    {
        using var directory = new TempDirectory();
        var clock = new ManualClock();
        var cache = Pipeline.Cache(directory, now: () => clock.Now);
        await cache.Store("/art", Pipeline.Item(0));
        var downloadedAt = (await cache.SummaryAsync()).LastRefresh;
        Assert.True(await cache.IsFreshAsync());
        clock.Advance(DiskCache.MaxAge + TimeSpan.FromSeconds(100));
        Assert.Null(await cache.GetAsync("/art", 8, 8, allowStale: false));
        Assert.NotNull(await cache.GetAsync("/art", 8, 8));
        Assert.False(await cache.IsFreshAsync());
        Assert.Equal(downloadedAt, (await cache.SummaryAsync()).LastRefresh);
    }

    [Fact]
    public async Task OrphanFilesAndCorruptArtworkAreRemoved()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        var orphan = Path.Combine(Scoped(directory), "orphan.jpg");
        var temporary = Path.Combine(Scoped(directory), "manifest.json.dead.tmp");
        File.WriteAllBytes(orphan, new byte[32]);
        File.WriteAllBytes(temporary, new byte[32]);
        await cache.SummaryAsync();
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(temporary));
        var artwork = Artwork(directory);
        File.WriteAllText(artwork, "corrupt");
        Assert.Null(await cache.GetAsync("/art"));
        Assert.Equal(0, await cache.CountAsync());
        Assert.False(File.Exists(artwork));
    }

    [Fact]
    public async Task RestoredMetadataUsesSameOwnedPoolAndNoNetwork()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        var item = Pipeline.Item(0, "lib");
        await cache.Store("/art", item);
        var registry = new ReservationRegistry();
        var provider = new PipelineProvider();
        var pool = Pipeline.Pool(provider, width: 4, cache: cache, registry: registry);
        Assert.Equal(1, await pool.RestoreCachedImagesAsync(LibrarySelection.Selected(["lib"])));
        var image = pool.TakeImage()!;
        Assert.Equal((item.Title, item.Year), (image.Title, image.Year));
        Assert.NotNull(image.Lease);
        Assert.Empty(provider.Requests);
        pool.Release(image);
        pool.Stop();
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task CancelledReadDoesNotDeleteValidArtwork()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        Assert.Null(await cache.GetAsync("/art", 4, 4, ct: new CancellationToken(true)));
        Assert.Equal(1, await cache.CountAsync());
        Assert.NotNull(await cache.GetAsync("/art", 4, 4));
    }

    [Fact]
    public async Task SourceSelectionFiltersCachedArtwork()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        var poster = new MediaItem { Id = "poster", Title = "Poster", ArtPaths = Pipeline.Art(posters: "/poster") };
        await cache.Store("/poster", poster, source: ImageSourceType.Posters);
        Assert.Empty(await Images(cache));
        Assert.Single(await Images(cache, source: ImageSourceType.Mixed));
    }

    [Fact]
    public void FilenameIsDeterministic()
    {
        Assert.Equal(DiskCache.Filename("/library/metadata/123/art"), DiskCache.Filename("/library/metadata/123/art"));
        Assert.EndsWith(".jpg", DiskCache.Filename("/library/metadata/123/art"));
        Assert.NotEqual(DiskCache.Filename("/library/metadata/123/art"), DiskCache.Filename("/library/metadata/999/art"));
    }

    [Fact]
    public async Task CoordinatorSharesOneCachePerConnectionUnderTheCacheDirectory()
    {
        using var directory = new TempDirectory();
        var coordinator = new DiskCacheCoordinator(new FakeArtworkCodec(), directory.Path);
        Assert.Same(coordinator.CacheFor("a"), coordinator.CacheFor("a"));
        Assert.NotSame(coordinator.CacheFor("a"), coordinator.CacheFor("b"));
        await coordinator.CacheFor("a").Store("/art", Pipeline.Item(0));
        Assert.Single(Directory.GetFiles(Path.Combine(directory.Path, "artwork-v2"), "*.jpg", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ManifestFilenamesCannotEscapeTheDirectory()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        var outside = directory.File("outside.jpg");
        File.WriteAllBytes(outside, FakeArtworkCodec.Bytes(8, 8));
        var manifest = Path.Combine(Scoped(directory), "manifest.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(DiskCache.Filename("/art|8x8"), "../outside.jpg"));
        Assert.Equal(0, await cache.CountAsync());
        await cache.ClearAsync();
        Assert.True(File.Exists(outside));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"version\":2,\"namespace\":\"test\",\"entries\":[null]}")]
    [InlineData("{\"version\":2,\"namespace\":\"test\",\"entries\":[{\"artPath\":null}]}")]
    [InlineData("{\"version\":2,\"namespace\":\"test\",\"entries\":null}")]
    public async Task MalformedManifestStartsOverWithoutThrowing(string content)
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        var artwork = Artwork(directory);
        File.WriteAllText(Path.Combine(Scoped(directory), "manifest.json"), content);
        Assert.Equal(0, await cache.CountAsync());
        Assert.False(File.Exists(artwork));
        Assert.True(await cache.Store("/art", Pipeline.Item(0)));
    }

    [Fact]
    public async Task UnchangedTransactionsDoNotRewriteTheManifest()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        Assert.Equal(0, await cache.CountAsync());
        var manifest = Path.Combine(Scoped(directory), "manifest.json");
        Assert.False(File.Exists(manifest));
        await cache.Store("/art", Pipeline.Item(0, "lib"));
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(manifest, stamp);
        await cache.SummaryAsync();
        await cache.AvailableArtworkAsync(LibrarySelection.All, ImageSourceType.Fanart, 4, 4);
        await cache.RefreshMetadataAsync([Pipeline.Item(0, "lib")], ["lib"]);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(manifest));
        await cache.MarkPreparationCompletedAsync();
        Assert.NotEqual(stamp, File.GetLastWriteTimeUtc(manifest));
    }

    // Windows refuses access to a file another handle holds; the exclusive handle stands in for that.
    [Fact]
    public async Task HeldManifestNeverDiscardsTheCache()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        using (new FileStream(Path.Combine(Scoped(directory), "manifest.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, await cache.CountAsync());
        }
        Assert.Equal(1, await cache.CountAsync());
        Assert.NotNull(await cache.GetAsync("/art"));
    }

    [Fact]
    public async Task HeldArtworkIsSkippedRatherThanDeleted()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        using (new FileStream(Artwork(directory), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(await cache.GetAsync("/art", 4, 4));
        }
        Assert.NotNull(await cache.GetAsync("/art", 4, 4));
    }

    [Fact]
    public async Task EvictionKeepsTheMostRecentlyUsedWithinNinetyPercent()
    {
        using var directory = new TempDirectory();
        var clock = new ManualClock();
        // Each fake JPEG is 12 bytes: the third passes 30, and eviction trims to 27.
        var cache = Pipeline.Cache(directory, maxSize: 30, now: () => clock.Now);
        foreach (var key in new[] { "/a", "/b" })
        {
            await cache.Store(key, Pipeline.Item(0));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.NotNull(await cache.GetAsync("/a"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await cache.Store("/c", Pipeline.Item(0)));
        Assert.NotNull(await cache.GetAsync("/a"));
        Assert.Null(await cache.GetAsync("/b"));
        Assert.Equal(24, (await cache.SummaryAsync()).SizeBytes);
    }

    [Fact]
    public async Task DeletedCacheDirectoryIsRecreatedWithoutStalling()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        Directory.Delete(directory.Path, recursive: true);
        var limit = TimeSpan.FromSeconds(2);
        Assert.Null(await cache.GetAsync("/art").WaitAsync(limit));
        Directory.Delete(directory.Path, recursive: true);
        Assert.True(await cache.Store("/art", Pipeline.Item(0)).WaitAsync(limit));
        Assert.NotNull(await cache.GetAsync("/art").WaitAsync(limit));
    }

    // The directory can vanish after a transaction has created it and before it takes the lock.
    [Fact]
    public void LockingInAMissingDirectoryFailsAtOnce()
    {
        using var directory = new TempDirectory();
        var missing = Path.Combine(directory.Path, "gone");
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<DirectoryNotFoundException>(() => CacheFiles.Lock(Path.Combine(missing, "manifest.lock")));
        Assert.False(CacheFiles.TryWrite(Path.Combine(missing, "manifest.json"), [1]));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task LockHeldByAnotherProcessIsWaitedFor()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0));
        var held = new FileStream(Path.Combine(Scoped(directory), "manifest.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var count = cache.CountAsync();
        await Task.Delay(100);
        Assert.False(count.IsCompleted);
        held.Dispose();
        Assert.Equal(1, await count);
    }

    [Fact]
    public async Task ManifestRoundTripsEveryMetadataField()
    {
        using var directory = new TempDirectory();
        var item = new MediaItem
        {
            Id = "x", Title = "One", Year = 1999, ArtPaths = Pipeline.Art("/a", "/p"), LibraryId = "lib",
            MediaType = "movie", Genres = ["Drama"], Collections = ["Classics"], IsFavorite = true, IsWatched = false,
        };
        await Pipeline.Cache(directory).Store("/a", item);
        Assert.Equal(item, Assert.Single(await Images(Pipeline.Cache(directory))).Item);
    }
}
