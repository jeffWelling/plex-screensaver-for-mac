using System.Text.Json;
using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;
using Xunit;
using static Montage.Core.Tests.ScriptedTransport;

namespace Montage.Core.Tests;

public class JellyfinTests
{
    private const string Header =
        "MediaBrowser Client=\"Montage\", Device=\"Windows PC\", DeviceId=\"device-1\", Version=\"9.8.7\"";

    private static JellyfinClient Client(ScriptedTransport transport, string userId = "user") =>
        new("https://fixture.invalid/Jellyfin", "secret-token", userId, transport, new FakeArtworkCodec(), "device-1", "9.8.7");

    private static JellyfinItem Item(string json) => ServerJson.Decode(Bytes(json), JellyfinItem.Read);

    private static string Page(int total, params string[] ids) => JsonSerializer.Serialize(new
    {
        Items = ids.Select(id => new { Id = id, Name = id, Type = "Movie" }), TotalRecordCount = total,
    });

    [Fact]
    public async Task JellyfinRequestEscapingAndAuthorization()
    {
        var transport = new ScriptedTransport("""{"Items":[],"TotalRecordCount":0}""");
        await Client(transport, "user+one").FetchAllItemsAsync("lib+1&other", default);
        var request = Assert.Single(transport.Requests);
        Assert.Equal("https://fixture.invalid/Jellyfin/Users/user%2Bone/Items?ParentId=lib%2B1%26other&Recursive=true"
            + "&IncludeItemTypes=Movie%2CSeries%2CMusicAlbum&Fields=PrimaryImageAspectRatio%2CGenres"
            + "&EnableUserData=true&StartIndex=0&Limit=500", request.Url.AbsoluteUri);
        Assert.Equal($"{Header}, Token=\"secret-token\"", request.Header("Authorization"));
        Assert.Equal("application/json", request.Header("Accept"));
    }

    [Fact]
    public async Task PaginationAdvancesByTheReturnedCountAndStopsOnRepeats()
    {
        var transport = new ScriptedTransport(r => Bytes(r.Query("StartIndex") == "0" ? Page(5, "a", "b") : Page(5, "c")));
        var items = await Client(transport).FetchAllItemsAsync("lib", default);
        Assert.Equal(["a", "b", "c"], items.Select(i => i.Id));
        Assert.Equal(["0", "2", "3"], transport.Requests.Select(r => r.Query("StartIndex")));
    }

    [Fact]
    public async Task ProviderFetchesViewsAndArtworkWithTheTokenOnlyInTheHeader()
    {
        var transport = new ScriptedTransport(r => r.Url.AbsolutePath.EndsWith("/Views", StringComparison.Ordinal)
            ? Bytes("""
                {"Items":[{"Id":"1","Name":"Films","Type":"CollectionFolder","CollectionType":"movies","Extra":1},
                          {"Id":"2","Name":"Other","Type":"UserView","CollectionType":null}],"TotalRecordCount":2}
                """)
            : FakeArtworkCodec.Bytes(300, 450));
        IMediaProvider provider = new JellyfinProvider("https://fixture.invalid/Jellyfin", "secret-token", "u",
            transport, new FakeArtworkCodec(), "device-1", "9.8.7");
        Assert.True(provider.RequiresNetwork);
        Assert.Equal("Jellyfin Server", provider.ServerName);
        Assert.Equal([new MediaLibrary("1", "Films", "movies"), new MediaLibrary("2", "Other", "userview")],
            await provider.FetchLibrariesAsync(default));
        var image = await provider.FetchImageAsync("/Items/a/Images/Primary?tag=a%2Bb", 100, 150, default);
        Assert.Equal((100, 150), (image.PixelWidth, image.PixelHeight));
        Assert.Equal("https://fixture.invalid/Jellyfin/Users/u/Views", transport.Requests[0].Url.AbsoluteUri);
        Assert.Equal("https://fixture.invalid/Jellyfin/Items/a/Images/Primary?tag=a%2Bb&maxWidth=100&maxHeight=150&format=Jpg&quality=90",
            transport.Requests[1].Url.AbsoluteUri);
        Assert.All(transport.Requests, r =>
        {
            Assert.Equal($"{Header}, Token=\"secret-token\"", r.Header("Authorization"));
            Assert.DoesNotContain("secret-token", r.Url.AbsoluteUri);
        });
    }

    [Fact]
    public async Task JellyfinAuthSendsJsonAndPreservesProxyPath()
    {
        var transport = new ScriptedTransport("""{"User":{"Id":"u","Name":"Test"},"AccessToken":"abc","SessionInfo":{}}""");
        var result = await new JellyfinAuth(transport, "device-1", "9.8.7")
            .AuthenticateAsync("https://fixture.invalid/Jellyfin", "name", "temporary", default);
        Assert.Equal(("abc", "u"), (result.AccessToken, result.UserId));
        Assert.DoesNotContain("abc", result.ToString());
        var request = Assert.Single(transport.Requests);
        Assert.Equal("https://fixture.invalid/Jellyfin/Users/AuthenticateByName", request.Url.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("""{"Username":"name","Pw":"temporary"}""", System.Text.Encoding.UTF8.GetString(request.Body!));
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal(Header, request.Header("Authorization"));
    }

    [Theory]
    [InlineData("{}", MediaNetworkError.InvalidResponse)]
    [InlineData("""{"User":{"Id":"u","Name":"n"}}""", MediaNetworkError.InvalidResponse)]
    [InlineData("""{"User":{"Id":"u"},"AccessToken":"abc"}""", MediaNetworkError.InvalidResponse)]
    [InlineData("""{"User":{"Id":"","Name":"n"},"AccessToken":"abc"}""", MediaNetworkError.InvalidResponse)]
    [InlineData("""{"User":{"Id":"u","Name":"n"},"AccessToken":"a b"}""", MediaNetworkError.InvalidCredential)]
    public async Task UnusableSignInResponsesAreRejected(string response, MediaNetworkError expected)
    {
        var auth = new JellyfinAuth(new ScriptedTransport(response), "d", "1");
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            auth.AuthenticateAsync("https://fixture.invalid", "n", "p", default));
        Assert.Equal(expected, error.Error);
    }

    [Theory]
    [InlineData("""{"Items":[]}""")]
    [InlineData("""{"TotalRecordCount":0}""")]
    [InlineData("""{"Items":[{"Id":"1","Name":"n"}],"TotalRecordCount":1}""")]
    [InlineData("""{"Items":[{"Id":1,"Name":"n","Type":"Movie"}],"TotalRecordCount":1}""")]
    [InlineData("""{"Items":[{"Id":"1","Name":"n","Type":"Movie","Genres":[null]}],"TotalRecordCount":1}""")]
    public async Task MalformedPagesAreInvalidResponse(string response)
    {
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            Client(new ScriptedTransport(response)).FetchAllItemsAsync("lib", default));
        Assert.Equal(MediaNetworkError.InvalidResponse, error.Error);
    }

    [Fact]
    public void JellyfinArtworkIdentityChangesWithTag()
    {
        var first = Item("""{"Id":"a","Name":"A","Type":"Movie","ImageTags":{"Primary":"v1"},"BackdropImageTags":["b1"]}""").ToMediaItem();
        var changed = Item("""{"Id":"a","Name":"A","Type":"Movie","ImageTags":{"Primary":"v2"},"BackdropImageTags":["b2"]}""").ToMediaItem();
        Assert.NotEqual(first.ArtPaths[ImageSourceType.Posters], changed.ArtPaths[ImageSourceType.Posters]);
        Assert.Equal("/Items/a/Images/Backdrop/0?tag=b1", first.ArtPaths[ImageSourceType.Fanart]);
    }

    [Fact]
    public void JellyfinItemConversion()
    {
        var item = Item("""
            {"Id":"abc","Name":"Dune","Type":"Movie","ProductionYear":2021,
             "ImageTags":{"Primary":"tag"},"BackdropImageTags":["bd0"]}
            """).ToMediaItem();
        Assert.Equal(("abc", "Dune", 2021, "movie"), (item.Id, item.Title, item.Year, item.MediaType));
        Assert.Equal("/Items/abc/Images/Primary?tag=tag", item.ArtPaths[ImageSourceType.Posters]);
        Assert.Equal("/Items/abc/Images/Backdrop/0?tag=bd0", item.ArtPaths[ImageSourceType.Fanart]);
        Assert.Equal("album", Item("""{"Id":"m","Name":"M","Type":"MusicAlbum"}""").ToMediaItem().MediaType);
    }

    [Fact]
    public void JellyfinItemWithoutBackdropHasNoFanart()
    {
        var item = Item("""{"Id":"x","Name":"NoArt","Type":"Movie","ImageTags":{"Primary":"t"},"BackdropImageTags":[]}""").ToMediaItem();
        Assert.False(item.ArtPaths.ContainsKey(ImageSourceType.Fanart));
        Assert.Equal("/Items/x/Images/Primary?tag=t", item.ArtPaths[ImageSourceType.Posters]);
    }

    [Fact]
    public void JellyfinGenreFavoriteAndWatchMetadataConvert()
    {
        var item = Item("""
            {"Id":"1","Name":"Movie","Type":"Movie","Genres":["Drama"],"UserData":{"IsFavorite":true,"Played":false}}
            """).ToMediaItem();
        Assert.Equal(["Drama"], item.Genres);
        Assert.True(item.IsFavorite);
        Assert.False(item.IsWatched);
        Assert.True(new MediaFilter { Genres = ["Drama"], FavoritesOnly = true, UnwatchedOnly = true }.Matches(item));
    }
}
