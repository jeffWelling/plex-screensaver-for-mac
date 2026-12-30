using Montage.Core.Models;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

public sealed class PlaybackLeftoverTests
{
    [Fact]
    public void MixedArtworkUsesCellShapeAndFallsBackWithoutChangingExplicitSource()
    {
        var item = new MediaItem { Id = "a", Title = "Artwork", ArtPaths = Pipeline.Art("/wide", "/portrait") };
        Assert.Equal("/wide", ArtworkSelection.Path(item, ImageSourceType.Mixed, 160, 90));
        Assert.Equal("/portrait", ArtworkSelection.Path(item, ImageSourceType.Mixed, 90, 160));
        Assert.Equal("/portrait", ArtworkSelection.Path(item, ImageSourceType.Posters, 160, 90));
        Assert.Equal("/wide", ArtworkSelection.Path(item, ImageSourceType.Mixed, 90, 160, includePostersInMixed: false));
        var poster = new MediaItem { Id = "b", Title = "Poster", ArtPaths = Pipeline.Art(posters: "/poster") };
        Assert.Equal("/poster", ArtworkSelection.Path(poster, ImageSourceType.Mixed, 160, 90));
        Assert.Null(ArtworkSelection.Path(poster, ImageSourceType.Fanart, 160, 90));
    }

    [Fact]
    public void NetworkProvidersRequireNetworkByDefault()
    {
        IMediaProvider provider = new SampleMediaProvider(new FakeArtworkCodec());
        Assert.True(provider.RequiresNetwork);
    }
}
