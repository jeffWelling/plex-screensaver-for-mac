using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Options;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

public sealed class OfflineArtworkPreparationTests : IDisposable
{
    private sealed class Factory(IMediaProvider? provider) : IMediaProviderFactory
    {
        public IMediaProvider Create(ConnectionSnapshot connection) =>
            provider ?? throw new InvalidOperationException("Readiness must not build a provider.");
    }

    private readonly TempDirectory _directory = new();
    private DiskCache _cache;

    public OfflineArtworkPreparationTests() => _cache = Pipeline.Cache(_directory);

    public void Dispose() => _directory.Dispose();

    private static ConnectionSnapshot Connection { get; } =
        new(ProviderType.Jellyfin, "https://test.invalid", "fixture", "u", "u");

    private static SaverSettings Settings(LibrarySelection? selection = null, ImageSourceType source = ImageSourceType.Fanart,
        MediaFilter? filter = null) =>
        new(3, 4, false, 5, source, true, 2, selection ?? LibrarySelection.All, mediaFilter: filter);

    private static PipelineProvider Provider(params MediaItem[] items) => new(new Dictionary<string, IReadOnlyList<MediaItem>> { ["a"] = items })
    {
        FilterCapabilities = new() { SupportsGenres = true, SupportsCollections = true, SupportsFavorites = true, SupportsUnwatched = true },
    };

    private OfflineArtworkPreparation Service(PipelineProvider? provider, int maximumTitles = 200,
        Func<SaverSettings, int, ImageDimensions, ImageDimensions>? resolve = null) =>
        new(new Factory(provider), _ => _cache, resolve, maximumTitles);

    private static Task<OfflineArtworkPreparationResult> Prepare(OfflineArtworkPreparation service, SaverSettings? settings = null,
        int width = 16, int height = 16, bool refresh = false, CancellationToken ct = default,
        Func<OfflineArtworkProgress, Task>? progress = null) =>
        service.PrepareAsync(Connection, settings ?? Settings(), width, height, refresh, progress ?? (_ => Task.CompletedTask), ct);

    private static Task<OfflineArtworkReadiness> Readiness(OfflineArtworkPreparation service, SaverSettings? settings = null) =>
        service.ReadinessAsync(Connection, settings ?? Settings(), 16, 16, default);

    private static MediaItem Tagged(int index) => Pipeline.Item(index, "a");

    [Fact]
    public async Task FailedRefreshPreservesOfflineArtworkAndDownloadDate()
    {
        await _cache.Store("/art/0", Tagged(0), 16);
        var before = await _cache.SummaryAsync();
        var provider = Provider(Tagged(0));
        provider.Image = (_, _, _) => throw new MediaNetworkException(MediaNetworkError.Unavailable);
        var result = await Prepare(Service(provider), refresh: true);
        var after = await _cache.SummaryAsync();
        Assert.Equal(1, result.Failed);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.LastRefresh, after.LastRefresh);
        Assert.Null(after.LastPreparedDate);
        Assert.NotNull(await _cache.GetAsync("/art/0", 16, 16));
    }

    [Fact]
    public async Task PreparationHonorsSelectedLibrariesFiltersAndSource()
    {
        var keep = new MediaItem { Id = "keep", Title = "Keep", ArtPaths = Pipeline.Art("/keep", "/poster"), Genres = ["Drama"], IsFavorite = true, IsWatched = false };
        var exclude = new MediaItem { Id = "exclude", Title = "Exclude", ArtPaths = Pipeline.Art("/exclude"), Genres = ["Comedy"], IsFavorite = true, IsWatched = false };
        var provider = new PipelineProvider(new Dictionary<string, IReadOnlyList<MediaItem>> { ["selected"] = [keep, exclude], ["other"] = Pipeline.Items(2) })
        {
            FilterCapabilities = Provider().FilterCapabilities,
        };
        var service = Service(provider);
        var chosen = Settings(LibrarySelection.Selected(["selected"]), ImageSourceType.Posters,
            new MediaFilter { Genres = ["Drama"], FavoritesOnly = true, UnwatchedOnly = true });
        var result = await Prepare(service, chosen);
        var ready = await Readiness(service, chosen);
        Assert.Equal(["/poster"], provider.Paths);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, ready.ReadyTitles);
        Assert.NotNull(ready.LastPreparedDate);
    }

    [Fact]
    public async Task CancellationRejectsLateImageWithoutMarkingPreparationComplete()
    {
        var provider = Provider(Pipeline.Items(2));
        provider.Suspend = (_, _) => true;
        using var cancel = new CancellationTokenSource();
        var task = Prepare(Service(provider), ct: cancel.Token);
        Assert.True(await SingleThreadContext.WaitUntil(() => provider.IsSuspended));
        cancel.Cancel();
        provider.Finish(16, 16);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        var summary = await _cache.SummaryAsync();
        Assert.Equal(0, summary.Count);
        Assert.Null(summary.LastPreparedDate);
    }

    [Fact]
    public async Task BoundedRepeatedPreparationContinuesWithUnpreparedTitles()
    {
        var provider = Provider(Pipeline.Items(3));
        var service = Service(provider, maximumTitles: 1);
        var progress = new List<OfflineArtworkProgress>();
        var first = await Prepare(service, progress: p => { progress.Add(p); return Task.CompletedTask; });
        var second = await Prepare(service);
        var ready = await Readiness(service);
        Assert.True(first.Limited);
        Assert.True(second.Limited);
        Assert.Equal(2, provider.Paths.Distinct().Count());
        Assert.Equal(2, ready.ReadyTitles);
        Assert.Equal([new OfflineArtworkProgress(1, 1, 1)], progress);
    }

    [Fact]
    public async Task ReadinessCountsUniqueMatchingTitlesAtRequestedSize()
    {
        MediaItem Item(string id, string library, string? posters = null) => new()
        {
            Id = id, Title = id, ArtPaths = Pipeline.Art($"/{id}", posters), LibraryId = library, Genres = ["Drama"], IsFavorite = true, IsWatched = false,
        };
        await _cache.Store("/a", Item("a", "selected", "/poster"), 16);
        await _cache.Store("/poster", Item("a", "selected", "/poster"), 16, ImageSourceType.Posters);
        await _cache.Store("/small", Item("small", "selected"), 4);
        await _cache.Store("/other", Item("other", "unselected"), 16);
        var settings = Settings(LibrarySelection.Selected(["selected"]), ImageSourceType.Mixed,
            new MediaFilter { Genres = ["Drama"], FavoritesOnly = true, UnwatchedOnly = true });
        Assert.Equal(1, (await Readiness(Service(null), settings)).ReadyTitles);
    }

    [Fact]
    public async Task SuccessfulCatalogRefreshUpdatesFilterMetadataWithoutRemovingArtwork()
    {
        var old = new MediaItem { Id = "a", Title = "A", ArtPaths = Pipeline.Art("/a"), LibraryId = "a", IsFavorite = true, IsWatched = false };
        await _cache.Store("/a", old, 16);
        var provider = Provider(old with { LibraryId = null, IsFavorite = false, IsWatched = true });
        var service = Service(provider);
        var chosen = Settings(filter: new MediaFilter { FavoritesOnly = true, UnwatchedOnly = true });
        await Prepare(service, chosen, refresh: true);
        Assert.Equal(0, (await Readiness(service, chosen)).ReadyTitles);
        Assert.Equal(1, await _cache.CountAsync());
        Assert.Empty(provider.Paths);
    }

    [Fact]
    public async Task MixedPreparationKeepsBothOrientationsWithinTheTitleBudget()
    {
        var provider = Provider(new MediaItem { Id = "both", Title = "Both", ArtPaths = Pipeline.Art("/wide", "/portrait") });
        var result = await Prepare(Service(provider, maximumTitles: 1), Settings(source: ImageSourceType.Mixed), 16, 8);
        Assert.Equal((1, 2), (result.Checked, result.Downloaded));
        Assert.Equal(["/wide", "/portrait"], provider.Paths);
        Assert.Equal(2, await _cache.CountAsync());
    }

    [Fact]
    public async Task PreparationResolvesRequestSizeAfterKnowingEligibleCatalogCount()
    {
        var service = Service(Provider(Pipeline.Items(3)), resolve: (_, count, _) => new(count == 3 ? 24 : 1, 24));
        await Prepare(service, width: 4, height: 4);
        var records = await _cache.AvailableArtworkAsync(LibrarySelection.All, ImageSourceType.Fanart, 24, 24);
        Assert.Equal(3, records.Count);
        Assert.All(records, r => Assert.Equal((24, 24), (r.Width, r.Height)));
    }

    [Fact]
    public async Task SharedPhotoPathRetainsExplicitArtworkSource()
    {
        var service = Service(Provider(new MediaItem { Id = "photo", Title = "Photo", ArtPaths = Pipeline.Art("/photo", "/photo") }));
        await Prepare(service);
        Assert.Equal(1, (await Readiness(service)).ReadyTitles);
    }

    [Fact]
    public async Task AlreadyPreparedCatalogDoesNotOfferAnEndlessAdditionalBatch()
    {
        for (var i = 0; i < 3; i++) await _cache.Store($"/art/{i}", Tagged(i), 16);
        var provider = Provider(Pipeline.Items(3));
        var result = await Prepare(Service(provider, maximumTitles: 1));
        Assert.True(result.AlreadyPrepared);
        Assert.Equal(3, result.MatchingTitles);
        Assert.Equal((0, 0, false), (result.Checked, result.Downloaded, result.Limited));
        Assert.Contains("already prepared", result.Message);
        Assert.DoesNotContain("run it again", result.Message);
        Assert.Empty(provider.Paths);
    }

    [Fact]
    public async Task EmptySelectionHasNoMatchingArtworkInsteadOfClaimingAlreadyPrepared()
    {
        var result = await Prepare(Service(Provider(Pipeline.Items(2))), Settings(LibrarySelection.Selected([])));
        Assert.False(result.AlreadyPrepared);
        Assert.Equal((0, 0, false), (result.MatchingTitles, result.Checked, result.Limited));
        Assert.Contains("No artwork matches", result.Message);
    }

    [Fact]
    public async Task RefreshStillChecksPreparedTitlesWithinItsBoundedBatch()
    {
        for (var i = 0; i < 3; i++) await _cache.Store($"/art/{i}", Tagged(i), 16);
        var provider = Provider(Pipeline.Items(3));
        var result = await Prepare(Service(provider, maximumTitles: 1), refresh: true);
        Assert.False(result.AlreadyPrepared);
        Assert.True(result.Limited);
        Assert.Equal((1, 1), (result.Checked, result.Downloaded));
        Assert.Single(provider.Paths);
    }

    [Fact]
    public async Task QuotaEvictionDoesNotCountAnUnsavedDownloadOrMarkCompleted()
    {
        _cache = Pipeline.Cache(_directory, maxSize: 0);
        var provider = Provider(Pipeline.Items(1));
        var result = await Prepare(Service(provider));
        var summary = await _cache.SummaryAsync();
        Assert.Single(provider.Paths);
        Assert.Equal((0, 1), (result.Downloaded, result.Failed));
        Assert.Equal(0, summary.Count);
        Assert.Null(summary.LastPreparedDate);
    }

    private sealed record Unencodable : IArtworkImage
    {
        public int PixelWidth => 0;
        public int PixelHeight => 0;
        public long ByteCost => 0;
    }

    private sealed class RejectingCodec : IArtworkCodec
    {
        private readonly FakeArtworkCodec _inner = new();
        public IReadOnlySet<string> SupportedFileExtensions => _inner.SupportedFileExtensions;
        public IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct) => _inner.Decode(data, width, height, ct);
        public byte[]? EncodeJpeg(IArtworkImage image) => image is Unencodable ? null : _inner.EncodeJpeg(image);
        public ImageDimensions? ReadDimensions(string path) => _inner.ReadDimensions(path);
        public IArtworkImage CreateFromBgra(int width, int height, byte[] pixels) => _inner.CreateFromBgra(width, height, pixels);
    }

    [Fact]
    public async Task FailedReplacementEncodingKeepsExistingOfflineImageAndReportsFailure()
    {
        _cache = new DiskCache("test", _directory.Path, new RejectingCodec());
        Assert.True(await _cache.Store("/art/0", Tagged(0), 16));
        await _cache.MarkPreparationCompletedAsync(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000));
        var before = await _cache.SummaryAsync();
        var provider = Provider(Tagged(0));
        provider.Image = (_, _, _) => new Unencodable();
        var result = await Prepare(Service(provider), refresh: true);
        var after = await _cache.SummaryAsync();
        Assert.Equal((0, 1), (result.Downloaded, result.Failed));
        Assert.Equal(before.LastRefresh, after.LastRefresh);
        Assert.Equal(before.LastPreparedDate, after.LastPreparedDate);
        Assert.NotNull(await _cache.GetAsync("/art/0", 16, 16));
    }

    [Fact]
    public async Task UnwritableCacheLocationReportsFailureWithoutCompletionMarker()
    {
        var file = _directory.File("not-a-directory");
        File.WriteAllText(file, "not a directory");
        _cache = new DiskCache("test", file, new FakeArtworkCodec());
        var result = await Prepare(Service(Provider(Pipeline.Items(1))));
        Assert.Equal((0, 1), (result.Downloaded, result.Failed));
        Assert.Null((await _cache.SummaryAsync()).LastPreparedDate);
    }

    [Fact]
    public void DisplayDimensionsUsePixelsOfTheLargestCell()
    {
        var displays = new[] { new ConnectedDisplay(3840, 2160, 2), new ConnectedDisplay(1920, 1080, 1) };
        Assert.Equal(new ImageDimensions(960, 720), DisplayDimensions.Request(Settings(), displays));
    }

    [Fact]
    public void DisplayDimensionsGrowWhenASmallCollectionReducesTheGrid()
    {
        var displays = new[] { new ConnectedDisplay(1920, 1080, 1) };
        Assert.Equal(new ImageDimensions(1920, 1080), DisplayDimensions.Request(Settings(), displays, availableItems: 1));
    }

    [Fact]
    public void DisplayDimensionsFitColumnsInPointsAndFallBackWithoutDisplays()
    {
        var auto = new SaverSettings(2, 4, true, 5, ImageSourceType.Posters, true, 2, LibrarySelection.All);
        // 1080/(1920/2 * 2/3) rounds to 2 columns on a portrait display.
        Assert.Equal(new ImageDimensions(1080, 1920), DisplayDimensions.Request(auto, [new ConnectedDisplay(2160, 3840, 2)]));
        Assert.Equal(new ImageDimensions(960, 540), DisplayDimensions.Request(auto, []));
        Assert.Equal(new ImageDimensions(7, 9), DisplayDimensions.Request(auto, [], fallback: new(7, 9)));
    }
}
