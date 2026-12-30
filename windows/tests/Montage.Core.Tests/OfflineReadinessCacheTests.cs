using Montage.Core.Imaging;
using Montage.Core.Models;
using Xunit;

namespace Montage.Core.Tests;

public sealed class OfflineReadinessCacheTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly DiskCache _cache;

    public OfflineReadinessCacheTests() => _cache = Pipeline.Cache(_directory, "readiness");

    public void Dispose() => _directory.Dispose();

    private static MediaItem Item(string id, string library = "lib", bool watched = false) => new()
    {
        Id = id, Title = $"Title {id}", Year = 2000, ArtPaths = Pipeline.Art($"/{id}", $"/{id}/poster"), LibraryId = library,
        Genres = ["Comedy"], Collections = ["Classics"], IsFavorite = true, IsWatched = watched,
    };

    private Task<IReadOnlyList<CachedArtworkDescriptor>> Available(ImageSourceType source = ImageSourceType.Fanart,
        int size = 8, LibrarySelection? selection = null, MediaFilter? filter = null, bool adequate = true) =>
        _cache.AvailableArtworkAsync(selection ?? LibrarySelection.All, source, size, size, filter, adequate);

    [Fact]
    public async Task ReadinessCountsUsableTitlesForCurrentSelectionAndFilter()
    {
        await _cache.Store("/a", Item("a"), 16);
        await _cache.Store("/a/poster", Item("a"), 16, ImageSourceType.Posters);
        await _cache.Store("/b", Item("b", "other"), 16);
        await _cache.Store("/c", Item("c", watched: true), 16);
        var ready = await Available(ImageSourceType.Mixed, selection: LibrarySelection.Selected(["lib"]),
            filter: new MediaFilter { UnwatchedOnly = true });
        Assert.Equal(["a"], ready.Select(a => a.Item.Id));
        Assert.Empty(await Available(ImageSourceType.Mixed, selection: LibrarySelection.Selected([])));
    }

    [Fact]
    public async Task ReadinessDistinguishesSmallOfflineFallbackFromAdequateArtwork()
    {
        await _cache.Store("/a", Item("a"), 4);
        Assert.Empty(await Available());
        Assert.Single(await Available(adequate: false));
    }

    [Fact]
    public async Task ReadinessRejectsCorruptFilesWithoutRetainingBitmaps()
    {
        await _cache.Store("/a", Item("a"), 16);
        var file = Assert.Single(Directory.GetFiles(_directory.Path, DiskCache.Filename("/a|16x16"), SearchOption.AllDirectories));
        File.WriteAllText(file, "invalid image");
        Assert.Empty(await Available());
    }

    [Fact]
    public async Task CatalogRefreshPreservesArtworkAndUpdatesOfflineFilters()
    {
        await _cache.Store("/a", Item("a"), 16);
        var before = await _cache.SummaryAsync();
        await _cache.RefreshMetadataAsync([Item("a", watched: true)], ["lib"]);
        var after = await _cache.SummaryAsync();
        Assert.Equal(before.SizeBytes, after.SizeBytes);
        Assert.Equal(before.LastRefresh, after.LastRefresh);
        Assert.Single(await Available());
        Assert.Empty(await Available(filter: new MediaFilter { UnwatchedOnly = true }));
        Assert.NotNull(await _cache.GetAsync("/a", 8, 8));
    }

    [Fact]
    public async Task OfflineQueueHonorsFilterAndRecentHistory()
    {
        await _cache.Store("/a", Item("a", watched: true), 16);
        await _cache.Store("/b", Item("b"), 16);
        await _cache.Store("/c", Item("c"), 16);
        var queue = await _cache.CachedImagesAsync(2, LibrarySelection.All, ImageSourceType.Fanart, 8, 8,
            filter: new MediaFilter { UnwatchedOnly = true },
            recentTitleDates: new Dictionary<string, DateTimeOffset>
            {
                [RecentTitleHistory.Digest(Item("c").TitleKey)] = DateTimeOffset.UtcNow,
            });
        Assert.Equal(["b", "c"], queue.Select(a => a.Item.Id));
    }

    [Fact]
    public async Task PreparedLowResolutionOriginalRemainsOfflineReady()
    {
        await _cache.Store("/a", Item("a"), 4, requested: 16);
        // An original image cannot acquire detail through repeated downloads.
        Assert.Single(await Available(size: 16));
    }

    [Fact]
    public async Task LocalPhotoPreparedUnderPostersWorksWithBackgrounds()
    {
        var photo = new MediaItem
        {
            Id = "photo", Title = "Photo", ArtPaths = Pipeline.Art("photo-key", "photo-key"), LibraryId = "local", MediaType = "photo",
        };
        await _cache.Store("photo-key", photo, 16, ImageSourceType.Posters);
        Assert.Equal(ImageSourceType.Fanart, Assert.Single(await Available()).Source);
        Assert.Single(await _cache.CachedImagesAsync(2, LibrarySelection.All, ImageSourceType.Fanart, 8, 8));
    }

    [Fact]
    public async Task CanceledStoreAndCompletionDoNotWrite()
    {
        var cancelled = new CancellationToken(true);
        Assert.False(await _cache.StoreAsync("/a", new FakeArtworkImage(16, 16), Item("a"), ImageSourceType.Fanart, 16, 16, cancelled));
        await _cache.MarkPreparationCompletedAsync(ct: cancelled);
        var summary = await _cache.SummaryAsync();
        Assert.Equal(0, summary.Count);
        Assert.Null(summary.LastPreparedDate);
    }

    [Fact]
    public async Task PreparationTimestampPersistsAcrossCacheInstances()
    {
        var date = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        await _cache.MarkPreparationCompletedAsync(date);
        var reloaded = Pipeline.Cache(_directory, "readiness");
        Assert.Equal(date, (await reloaded.SummaryAsync()).LastPreparedDate);
        await reloaded.ClearAsync();
        Assert.Null((await _cache.SummaryAsync()).LastPreparedDate);
    }
}
