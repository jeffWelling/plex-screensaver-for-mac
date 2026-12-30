using System.Text;
using System.Text.Json;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Plex;
using Montage.Core.Providers;
using Xunit;
using static Montage.Core.Tests.ScriptedTransport;

namespace Montage.Core.Tests;

public class PlexClientTests
{
    private const string NoLibraries = """{"MediaContainer":{"Directory":[]}}""";

    private static PlexClient Client(ScriptedTransport transport, string url = "https://fixture.invalid",
        string token = "token", params string[] fallbacks) =>
        new(url, token, transport, new FakeArtworkCodec(), fallbacks);

    private static PlexMediaItem Item(string json) => ServerJson.Decode(Bytes(json), PlexMediaItem.Read);

    private static string Page(int? total, params string[] keys) => JsonSerializer.Serialize(new
    {
        MediaContainer = new { Metadata = keys.Select(k => new { ratingKey = k, title = $"Item {k}" }), totalSize = total },
    });

    private static void NoTokenInUrls(ScriptedTransport transport, params string[] tokens) =>
        Assert.All(transport.Requests, r => Assert.All(tokens, t => Assert.DoesNotContain(t, r.Url.AbsoluteUri)));

    [Fact]
    public async Task PlexRequestsHeadersAndPaginates()
    {
        var first = Page(501, Enumerable.Range(0, 500).Select(i => $"{i}").ToArray());
        var transport = new ScriptedTransport(r => Bytes(r.Query("X-Plex-Container-Start") == "0" ? first : Page(501, "500")));
        var items = await Client(transport, "https://fixture.invalid/Plex", "secret-token").FetchAllItemsAsync("A+B", default);
        Assert.Equal(501, items.Count);
        Assert.Equal(
        [
            "https://fixture.invalid/Plex/library/sections/A%2BB/all?X-Plex-Container-Start=0&X-Plex-Container-Size=500",
            "https://fixture.invalid/Plex/library/sections/A%2BB/all?X-Plex-Container-Start=500&X-Plex-Container-Size=500",
        ], transport.Requests.Select(r => r.Url.AbsoluteUri));
        Assert.All(transport.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("secret-token", r.Header("X-Plex-Token"));
            Assert.Equal("application/json", r.Header("Accept"));
        });
        NoTokenInUrls(transport, "secret-token");
    }

    [Fact]
    public async Task PlexPaginationContinuesAfterShortPageWhenTotalAdvertisesMore()
    {
        var transport = new ScriptedTransport(r => Bytes(Page(2, r.Query("X-Plex-Container-Start") == "0" ? "1" : "2")));
        var items = await Client(transport).FetchAllItemsAsync("lib", default);
        Assert.Equal(["1", "2"], items.Select(i => i.RatingKey));
        Assert.Equal(["0", "1"], transport.Requests.Select(r => r.Query("X-Plex-Container-Start")));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(null)]
    public async Task PaginationStopsWhenTheServerIgnoresPaging(int? total)
    {
        var page = Page(total, Enumerable.Range(0, 500).Select(i => $"{i}").ToArray());
        var transport = new ScriptedTransport(page);
        Assert.Equal(500, (await Client(transport).FetchAllItemsAsync("lib", default)).Count);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task PaginationRefusesAnEndlessCatalogue()
    {
        var next = 0;
        var transport = new ScriptedTransport(_ => Bytes(Page(int.MaxValue,
            Enumerable.Range(0, 50_000).Select(_ => $"{next++}").ToArray())));
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => Client(transport).FetchAllItemsAsync("lib", default));
        Assert.Equal(MediaNetworkError.OversizedPayload, error.Error);
        Assert.Equal(6, transport.Requests.Count);
    }

    [Fact]
    public async Task PlexFallbackUsesAdvertisedHttpsAndDoesNotFallbackOnAuthFailure()
    {
        var transport = new ScriptedTransport(r => r.Url.Host == "failed.invalid"
            ? throw Fail(MediaNetworkError.Unavailable) : Bytes(NoLibraries));
        await Client(transport, "https://failed.invalid", "token", "http://insecure.invalid", "https://working.invalid")
            .FetchLibrariesAsync(default);
        Assert.Equal(["failed.invalid", "working.invalid"], transport.Requests.Select(r => r.Url.Host));

        var denied = new ScriptedTransport(_ => throw Fail(MediaNetworkError.AuthenticationRequired));
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            Client(denied, "https://failed.invalid", "expired", "https://working.invalid").FetchLibrariesAsync(default));
        Assert.Equal(MediaNetworkError.AuthenticationRequired, error.Error);
        Assert.Single(denied.Requests);
    }

    [Fact]
    public async Task DnsFailureRetriesSecureAlternativeAndRemembersSuccessfulEndpoint()
    {
        var transport = new ScriptedTransport(r => r.Url.Host == "local.plex.direct"
            ? throw Fail(MediaNetworkError.NameResolutionFailed) : Bytes(NoLibraries));
        var client = Client(transport, "https://local.plex.direct:32400", "server-token",
            "http://10.11.13.4:32400", "https://remote.invalid:32400");
        await client.FetchLibrariesAsync(default);
        await client.FetchLibrariesAsync(default);
        Assert.Equal(["local.plex.direct", "remote.invalid", "remote.invalid"], transport.Requests.Select(r => r.Url.Host));
        Assert.All(transport.Requests, r => Assert.Equal(("https", "server-token"), (r.Url.Scheme, r.Header("X-Plex-Token"))));
    }

    [Fact]
    public async Task UnavailableFallbackDoesNotHideSelectedEndpointsDnsErrorOrTryHttp()
    {
        var transport = new ScriptedTransport(r => throw Fail(r.Url.Host == "local.plex.direct"
            ? MediaNetworkError.NameResolutionFailed : MediaNetworkError.Unavailable));
        var client = Client(transport, "https://local.plex.direct:32400", "server-token",
            "https://remote.invalid:32400", "http://10.11.13.4:32400");
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => client.FetchLibrariesAsync(default));
        Assert.Equal(MediaNetworkError.NameResolutionFailed, error.Error);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal("https", r.Url.Scheme));
    }

    [Fact]
    public async Task AuthenticationFailureFromFallbackRemainsActionable()
    {
        var transport = new ScriptedTransport(r => throw Fail(r.Url.Host == "local.plex.direct"
            ? MediaNetworkError.NameResolutionFailed : MediaNetworkError.AuthenticationRequired));
        var client = Client(transport, "https://local.plex.direct:32400", "server-token", "https://remote.invalid:32400");
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => client.FetchLibrariesAsync(default));
        Assert.Equal(MediaNetworkError.AuthenticationRequired, error.Error);
    }

    [Fact]
    public async Task InvalidTokenIsNeverSent()
    {
        var transport = new ScriptedTransport(NoLibraries);
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            Client(transport, token: "bad\r\nX-Other: 1").FetchLibrariesAsync(default));
        Assert.Equal(MediaNetworkError.InvalidCredential, error.Error);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task ProviderConvertsLibrariesAndTranscodesArtwork()
    {
        var transport = new ScriptedTransport(r => r.Url.AbsolutePath.EndsWith("/sections", StringComparison.Ordinal)
            ? Bytes("""{"MediaContainer":{"size":1,"Directory":[{"key":"3","title":"Films","type":"movie","agent":"x"}]}}""")
            : FakeArtworkCodec.Bytes(400, 200));
        IMediaProvider provider = new PlexProvider("https://fixture.invalid", "secret-token", transport, new FakeArtworkCodec());
        Assert.True(provider.RequiresNetwork);
        Assert.Equal("Plex Server", provider.ServerName);
        Assert.Equal([new MediaLibrary("3", "Films", "movie")], await provider.FetchLibrariesAsync(default));
        var image = await provider.FetchImageAsync("/library/metadata/1/art/2", 100, 50, default);
        Assert.Equal((100, 50), (image.PixelWidth, image.PixelHeight));
        Assert.Equal("https://fixture.invalid/photo/:/transcode?url=%2Flibrary%2Fmetadata%2F1%2Fart%2F2&width=100&height=50&minSize=1",
            transport.Requests[1].Url.AbsoluteUri);
        NoTokenInUrls(transport, "secret-token");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"MediaContainer":null}""")]
    [InlineData("""{"MediaContainer":{"Metadata":{}}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"title":"No key"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1"}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[{"ratingKey":"1","title":7}]}}""")]
    [InlineData("""{"MediaContainer":{"Metadata":[null]}}""")]
    public async Task MalformedResponsesAreInvalidResponse(string response)
    {
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            Client(new ScriptedTransport(response)).FetchAllItemsAsync("lib", default));
        Assert.Equal(MediaNetworkError.InvalidResponse, error.Error);
    }

    [Fact]
    public async Task NumericKeysAndStringNumbersDoNotFailThePage()
    {
        var transport = new ScriptedTransport("\uFEFF" + """
            {"MediaContainer":{"totalSize":"1","Metadata":[
              {"ratingKey":55,"title":"A","year":"1982","viewCount":"2","extra":{"a":[1]},"thumb":null}]}}
            """);
        var item = Assert.Single(await Client(transport).FetchAllItemsAsync("lib", default));
        Assert.Equal(("55", 1982, 2), (item.RatingKey, item.Year, item.ViewCount));
        Assert.Null(item.Thumb);
        Assert.Null(Item("""{"ratingKey":"1","title":"B","year":"soon"}""").Year);
    }

    [Fact]
    public void PlexMediaItemConversion()
    {
        var plex = Item("""
            {"ratingKey":"55","title":"Blade Runner","year":1982,
             "art":"/library/metadata/55/art/1","thumb":"/library/metadata/55/thumb/1"}
            """);
        Assert.Equal("/library/metadata/55/art/1", plex.ArtPath(ImageSourceType.Fanart));
        Assert.Equal("/library/metadata/55/thumb/1", plex.ArtPath(ImageSourceType.Posters));
        var item = plex.ToMediaItem();
        Assert.Equal(("55", "Blade Runner", 1982), (item.Id, item.Title, item.Year));
        Assert.Equal("/library/metadata/55/art/1", item.ArtPaths[ImageSourceType.Fanart]);
        Assert.Equal("/library/metadata/55/thumb/1", item.ArtPaths[ImageSourceType.Posters]);
    }

    [Fact]
    public void PlexFanartFallsBackToGrandparentArt()
    {
        var plex = Item("""{"ratingKey":"9","title":"Episode","grandparentArt":"/gp/art","grandparentThumb":"/gp/thumb"}""");
        Assert.Equal("/gp/art", plex.ArtPath(ImageSourceType.Fanart));
        Assert.Equal("/gp/thumb", plex.ArtPath(ImageSourceType.Posters));
    }

    [Fact]
    public void PlexTagsAndUnplayedMovieConvertWithoutInventingFavorites()
    {
        var item = Item("""
            {"ratingKey":"1","title":"Movie","type":"movie","Genre":[{"tag":"Drama"}],"Collection":[{"tag":"Classics"}],"art":"/art"}
            """).ToMediaItem();
        Assert.Equal(["Drama"], item.Genres);
        Assert.Equal(["Classics"], item.Collections);
        Assert.False(item.IsWatched);
        Assert.Null(item.IsFavorite);
        Assert.True(new MediaFilter { Collections = ["Classics"], UnwatchedOnly = true }.Matches(item));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    public void PartlyWatchedPlexSeriesRemainsUnwatched(int watchedEpisodes, bool expected)
    {
        var item = Item($$"""{"ratingKey":"s","title":"Series","type":"show","leafCount":10,"viewedLeafCount":{{watchedEpisodes}}}""").ToMediaItem();
        Assert.Equal(expected, item.IsWatched);
        Assert.Equal("series", item.MediaType);
        Assert.Equal(!expected, new MediaFilter { UnwatchedOnly = true }.Matches(item));
    }

    [Fact]
    public void SeriesWithoutEpisodeCountHasUnknownWatchState()
    {
        var item = Item("""{"ratingKey":"s","title":"Empty series","type":"show"}""").ToMediaItem();
        Assert.Null(item.IsWatched);
        Assert.True(new MediaFilter().Matches(item));
    }
}
