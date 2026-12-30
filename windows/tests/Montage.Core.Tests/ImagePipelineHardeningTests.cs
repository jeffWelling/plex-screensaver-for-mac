using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Xunit;

namespace Montage.Core.Tests;

public sealed class ImagePipelineHardeningTests
{
    private static PipelineProvider Partial() => new(new Dictionary<string, IReadOnlyList<MediaItem>>
    {
        ["a"] = [Item("a")],
        ["b"] = [Item("b")],
    });

    private static MediaItem Item(string id) =>
        new() { Id = id, Title = $"Movie {id}", Year = 2026, ArtPaths = Pipeline.Art($"/{id}"), LibraryId = id };

    [Fact]
    public async Task QueueBudgetUsesActualBitmapCostRatherThanRequestedCellArea()
    {
        // Far more artwork than the tiny requested cell, as extreme aspect-fill sources can be.
        var artwork = new FakeArtworkImage(2048, 2048);
        var pool = Pipeline.Pool(new PipelineProvider(Pipeline.Items(6)) { Image = (_, _, _) => artwork }, 24);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        var filled = await pool.PrefillAsync();
        var stats = pool.Stats();
        Assert.Equal(ImagePool.QueueByteLimit / artwork.ByteCost, filled);
        Assert.True(filled > 0);
        Assert.Equal(filled * artwork.ByteCost, stats.QueuedBytes);
        Assert.True(stats.QueuedBytes <= stats.QueueByteLimit);
        pool.Stop();
        Assert.Equal(0, pool.Stats().QueuedBytes);
    }

    [Fact]
    public async Task DiskRestorationStopsDecodingAtItsDecodedByteBudget()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        for (var i = 0; i < 4; i++) await cache.Store($"/art/{i}", Pipeline.Item(i), 512);
        var budget = new FakeArtworkImage(512, 512).ByteCost * 2;
        var cached = await cache.CachedImagesAsync(24, LibrarySelection.All, ImageSourceType.Fanart, 512, 512,
            decodedByteLimit: budget);
        Assert.Equal(2, cached.Count);
        Assert.True(cached.Sum(c => c.Image.ByteCost) <= budget);
    }

    [Fact]
    public async Task ResizeCancelsOldSizeResultAndPreservesDisplayedLease()
    {
        var provider = new PipelineProvider(Pipeline.Items(6));
        var registry = new ReservationRegistry();
        var pool = Pipeline.Pool(provider, 2, registry: registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync(1);
        provider.Suspend = (_, width) => width == 8;
        var onScreen = pool.TakeImage()!;
        Assert.True(await SingleThreadContext.WaitUntil(() => provider.IsSuspended));
        pool.UpdateRequestSize(32, 16);
        Assert.True(provider.SuspendedToken.IsCancellationRequested);
        Assert.Equal(1, registry.Count);
        Assert.Equal(1, await pool.PrefillAsync(1));
        provider.Finish(8, 8);
        // Let the deliberately non-cooperative old request run its cancellation path.
        await Task.Delay(20);
        Assert.Equal(1, pool.Stats().PoolDepth);
        var resized = pool.TakeImage()!;
        Assert.Equal((32, 16), (resized.Image.PixelWidth, resized.Image.PixelHeight));
        pool.Release(onScreen);
        pool.Release(resized);
        pool.Stop();
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task ResizeKeepsOneQueuedFallbackInsteadOfBlankingOfflineDisplay()
    {
        var pool = Pipeline.Pool(new PipelineProvider(Pipeline.Items(6)), 3);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        pool.UpdateRequestSize(128, 128);
        Assert.Equal(1, pool.Stats().PoolDepth);
        Assert.NotNull(pool.TakeImage());
        pool.Stop();
    }

    [Fact]
    public async Task OfflineFallbackAllowsLargestUndersizedVariantWithoutWeakeningOnlineChecks()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        await cache.Store("/art", Pipeline.Item(0), 8);
        await cache.Store("/art", Pipeline.Item(0), 16);
        Assert.Null(await cache.GetAsync("/art", 64, 64, allowStale: false));
        Assert.Equal(16, (await cache.GetAsync("/art", 64, 64, allowUndersized: true))!.PixelWidth);
    }

    [Fact]
    public async Task PartialRefreshPreservesOnlyFailedLibraryCatalogueAndTypedError()
    {
        var provider = Partial();
        var pool = Pipeline.Pool(provider, 2);
        Assert.Equal(2, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        provider.FailedLibraries["b"] = new MediaNetworkException(MediaNetworkError.Unavailable);
        Assert.Equal(2, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        Assert.Equal(MediaNetworkError.Unavailable, pool.LastLoadError);
        await pool.PrefillAsync();
        string?[] libraries = [pool.TakeImage()!.LibraryId, pool.TakeImage()!.LibraryId];
        Assert.Equal(["a", "b"], libraries.Order());
        pool.Stop();
    }

    [Fact]
    public async Task SuccessfulEmptyLibraryRemovesOldItemsWhileFailedLibraryIsRetained()
    {
        var provider = Partial();
        var pool = Pipeline.Pool(provider, 2);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        provider.EmptyLibraries.Add("a");
        provider.FailedLibraries["b"] = new MediaNetworkException(MediaNetworkError.Unavailable);
        Assert.Equal(1, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        pool.Stop();
    }

    [Fact]
    public async Task AuthenticationFailureTakesPriorityOverLaterUnavailableLibrary()
    {
        var provider = Partial();
        var pool = Pipeline.Pool(provider, 2);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        provider.FailedLibraries["a"] = new MediaNetworkException(MediaNetworkError.AuthenticationRequired);
        provider.FailedLibraries["b"] = new MediaNetworkException(MediaNetworkError.Unavailable);
        Assert.Equal(2, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        Assert.Equal(MediaNetworkError.AuthenticationRequired, pool.LastLoadError);
        Assert.Equal("sign in required", pool.Stats().LastRefillResult);
        pool.Stop();
    }

    [Fact]
    public async Task FirstLargeCandidateFitsTheQueueInsteadOfLeavingTheScreenBlack()
    {
        // The decoder's 8 MP cap must stay within one queue's budget.
        var largest = new FakeArtworkImage(ArtworkDecodePlan.MaximumDecodedPixels / 2000, 2000);
        var pool = Pipeline.Pool(new PipelineProvider(Pipeline.Items(2)) { Image = (_, _, _) => largest }, 24, 8192);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(1, await pool.PrefillAsync(1));
        Assert.NotNull(pool.TakeImage());
        pool.Stop();
    }

    [Theory]
    [InlineData(MediaNetworkError.Throttled, 120, "server busy")]
    [InlineData(MediaNetworkError.Unavailable, 30, "offline")]
    [InlineData(MediaNetworkError.NameResolutionFailed, 30, "DNS lookup failed")]
    public async Task NetworkBackoffHoldsUntilTheRetryTime(MediaNetworkError error, int seconds, string category)
    {
        var clock = new ManualClock();
        var provider = new PipelineProvider(Pipeline.Items(5))
        {
            Image = (_, _, _) => throw new MediaNetworkException(error,
                error == MediaNetworkError.Throttled ? TimeSpan.FromSeconds(120) : null),
        };
        var pool = new ImagePool(provider, ImageSourceType.Fanart, 8, 8, 4, Guid.NewGuid().ToString(),
            registry: new ReservationRegistry(), now: () => clock.Now);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        Assert.Single(provider.Requests);
        Assert.Equal(category, pool.Stats().LastRefillResult);
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        await pool.PrefillAsync();
        Assert.Single(provider.Requests);
        clock.Advance(TimeSpan.FromSeconds(2));
        await pool.PrefillAsync();
        Assert.Equal(2, provider.Requests.Count);
        pool.Stop();
    }

    [Fact]
    public async Task RejectedCredentialStopsNetworkRequestsForGood()
    {
        var clock = new ManualClock();
        var provider = new PipelineProvider(Pipeline.Items(5))
        {
            Image = (_, _, _) => throw new MediaNetworkException(MediaNetworkError.AuthenticationRequired),
        };
        var pool = new ImagePool(provider, ImageSourceType.Fanart, 8, 8, 4, Guid.NewGuid().ToString(),
            registry: new ReservationRegistry(), now: () => clock.Now);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        clock.Advance(TimeSpan.FromDays(30));
        await pool.PrefillAsync();
        Assert.Single(provider.Requests);
        Assert.Equal(MediaNetworkError.AuthenticationRequired, pool.LastLoadError);
        pool.Stop();
    }

    [Fact]
    public async Task InvalidArtworkIsNotRequestedAgain()
    {
        var provider = new PipelineProvider(Pipeline.Items(1))
        {
            Image = (_, _, _) => throw new MediaNetworkException(MediaNetworkError.InvalidImageData),
        };
        var pool = Pipeline.Pool(provider);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        await pool.PrefillAsync();
        Assert.Single(provider.Requests);
        pool.Stop();
    }
}
