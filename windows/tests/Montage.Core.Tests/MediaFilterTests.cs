using System.Text.Json;
using System.Text.Json.Nodes;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

public class MediaFilterTests
{
    private sealed class MetadataFixtureProvider : IMediaProvider
    {
        public List<string> Requested { get; } = [];
        public string ServerName => "Fixture";
        public MediaFilterCapabilities FilterCapabilities => ProviderType.Plex.FilterCapabilities();
        public Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MediaLibrary>>([]);
        public Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requested.Add(libraryId);
            return Task.FromResult<IReadOnlyList<MediaItem>>([new MediaItem
            {
                Id = libraryId, Title = libraryId, Genres = [libraryId == "a" ? "Drama" : "Comedy"],
                Collections = [$"Collection {libraryId}"],
            }]);
        }
        public Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct) =>
            Task.FromResult<IArtworkImage>(new FakeArtworkImage(width, height));
    }

    [Fact]
    public void OldCachedCatalogueDecodesWithoutMetadata()
    {
        var original = new MediaItem { Id = "x", Title = "Old", Year = 2000, ArtPaths = new Dictionary<ImageSourceType, string> { [ImageSourceType.Fanart] = "/art" } };
        var json = JsonSerializer.SerializeToNode(original, MontageJson.Options)!.AsObject();
        foreach (var key in new[] { "genres", "collections", "isFavorite", "isWatched" }) json.Remove(key);
        var item = json.Deserialize<MediaItem>(MontageJson.Options)!;
        Assert.True(new MediaFilter().Matches(item));
        Assert.Null(item.IsWatched);
        Assert.False(new MediaFilter { UnwatchedOnly = true }.Matches(item));
        Assert.False(new MediaFilter { FavoritesOnly = true }.Matches(item));
    }

    [Fact]
    public void FilterCombinesCategoriesAndAcceptsAnySelectedValueWithinEach()
    {
        var item = new MediaItem { Id = "1", Title = "One", Genres = ["Science Fiction", "Drama"], Collections = ["Classics"], IsFavorite = true, IsWatched = false };
        Assert.True(new MediaFilter { Genres = ["comedy", " science fiction "], Collections = ["classics"], FavoritesOnly = true, UnwatchedOnly = true }.Matches(item));
        Assert.False(new MediaFilter { Genres = ["Science Fiction"], Collections = ["Holiday"] }.Matches(item));
        Assert.False(new MediaFilter { Genres = ["Comedy"] }.Matches(item));
        Assert.Equal(["1"], new MediaFilter { Collections = ["Classics"] }.Filtered([item]).Select(i => i.Id));
    }

    [Fact]
    public void UnsupportedSelectionsAreRemovedForProvider()
    {
        var filter = new MediaFilter { Genres = ["Drama"], Collections = ["Classics"], FavoritesOnly = true, UnwatchedOnly = true };
        Assert.True(filter.SupportedBy(new()).IsEmpty);
        var plex = filter.SupportedBy(ProviderType.Plex.FilterCapabilities());
        Assert.False(plex.FavoritesOnly);
        Assert.Equal(["Classics"], plex.Collections);
        var jellyfin = filter.SupportedBy(ProviderType.Jellyfin.FilterCapabilities());
        Assert.True(jellyfin.FavoritesOnly);
        Assert.Empty(jellyfin.Collections);
        Assert.False(ProviderType.Local.FilterCapabilities().HasFilters);
    }

    [Fact]
    public void ChoicesAreTrimmedSortedAndDeduplicated()
    {
        var options = new MediaFilterOptions([" Drama ", "drama", "", "Comedy"], ["Été", "ete", "Classics"]);
        Assert.Equal(["Comedy", "Drama"], options.Genres);
        Assert.Equal(2, options.Collections.Count);
        Assert.Equal(["Part 2", "part 10"], new MediaFilterOptions(["part 10", "Part 2"]).Genres);
    }

    [Fact]
    public async Task ChoiceDiscoveryOnlyQueriesSelectedLibrariesOnce()
    {
        var fixture = new MetadataFixtureProvider();
        IMediaProvider provider = fixture;
        var options = await provider.FetchFilterOptionsAsync(["a", "a"], default);
        Assert.Equal(["Drama"], options.Genres);
        Assert.Equal(["Collection a"], options.Collections);
        Assert.Equal(["a"], fixture.Requested);
        Assert.Equal(new MediaFilterOptions(), await provider.FetchFilterOptionsAsync([], default));
    }

    [Fact]
    public void MetadataRoundTripsInDiskCatalogue()
    {
        var item = new MediaItem
        {
            Id = "x", Title = "One", Genres = ["Drama"], Collections = ["Classics"], IsFavorite = true, IsWatched = false,
            ArtPaths = new Dictionary<ImageSourceType, string> { [ImageSourceType.Posters] = "/p" },
        };
        var json = JsonSerializer.Serialize(item, MontageJson.Options);
        Assert.Contains("\"posters\":\"/p\"", json);
        Assert.DoesNotContain("titleKey", json, StringComparison.OrdinalIgnoreCase);
        var decoded = JsonSerializer.Deserialize<MediaItem>(json, MontageJson.Options)!;
        Assert.Equal(item, decoded);
        Assert.Equal(item.GetHashCode(), decoded.GetHashCode());
        Assert.True(new MediaFilter { Genres = ["Drama"], Collections = ["Classics"], FavoritesOnly = true, UnwatchedOnly = true }.Matches(decoded));
    }
}
