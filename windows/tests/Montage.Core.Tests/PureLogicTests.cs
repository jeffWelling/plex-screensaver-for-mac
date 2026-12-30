using Montage.Core.Models;
using Montage.Core.Playback;
using Xunit;

namespace Montage.Core.Tests;

public class PureLogicTests
{
    [Fact]
    public void RevealDisabledWithoutHeadroom() =>
        Assert.Equal((false, 0d), GridLayout.ResolveReveal(1.2, 1.0, true, 2.0));

    [Fact]
    public void RevealDurationClampedToHeadroom() =>
        Assert.Equal((true, 4d), GridLayout.ResolveReveal(5.0, 1.0, true, 10.0));

    [Fact]
    public void RevealRespectsDisableFlag()
    {
        Assert.Equal((false, 0d), GridLayout.ResolveReveal(10, 1, false, 2));
        Assert.Equal((false, 0d), GridLayout.ResolveReveal(double.NaN, 1, true, 2));
    }

    [Fact]
    public void AutoColumnsWidescreenFanart() => Assert.Equal(2, GridLayout.AutoColumns(1920, 1080, 2, 16.0 / 9.0));

    [Fact]
    public void AutoColumnsPortraitPosters() => Assert.Equal(3, GridLayout.AutoColumns(1080, 1920, 3, 2.0 / 3.0));

    [Fact]
    public void AutoColumnsGuardsAndClamps()
    {
        Assert.Equal(1, GridLayout.AutoColumns(0, 100, 3, 1.77));
        Assert.Equal(GridLayout.AutoColumns(100, 100, 1, 1.77), GridLayout.AutoColumns(100, 100, 0, 1.77));
        Assert.Equal(20, GridLayout.AutoColumns(100_000, 100, 1, 16.0 / 9.0));
    }

    [Fact]
    public void AdaptiveDimensionsShrinkSmallLibraries()
    {
        Assert.Equal((3, 4), GridLayout.AdaptiveDimensions(3, 4, 100, 1));
        Assert.Equal((1, 1), GridLayout.AdaptiveDimensions(3, 4, 1, 1));
        Assert.Equal((1, 1), GridLayout.AdaptiveDimensions(3, 4, 0, 2));
        var (rows, columns) = GridLayout.AdaptiveDimensions(3, 4, 10, 2);
        Assert.True(rows * columns <= 4);
    }

    [Fact]
    public void DisplayTrackerReportsOnlyChanges()
    {
        var tracker = new DisplayTracker();
        var changes = new List<int>();
        tracker.Changed += () => changes.Add(tracker.ActiveCount);
        var first = tracker.RegisterInstance();
        var second = tracker.RegisterInstance();
        tracker.SetActive(true, first);
        tracker.SetActive(true, first);
        tracker.SetActive(true, second);
        tracker.SetActive(false, first);
        tracker.SetActive(false, first);
        Assert.NotEqual(first, second);
        Assert.Equal([1, 2, 1], changes);
    }

    [Fact]
    public void EnergyPolicyRestrictsOptionalWorkAndCriticalStatePausesEverything()
    {
        Assert.Equal(PlaybackRuntimePolicy.Normal, PlaybackRuntimePolicy.Resolve(false, ThermalState.Nominal));
        var low = PlaybackRuntimePolicy.Resolve(true, ThermalState.Nominal);
        Assert.Equal(1, low.PrefetchLimit);
        Assert.Equal(TimeSpan.FromSeconds(15), low.MinimumRotationInterval);
        Assert.True(low.RefreshInterval > PlaybackRuntimePolicy.Normal.RefreshInterval);
        Assert.Equal(low, PlaybackRuntimePolicy.Resolve(false, ThermalState.Fair));
        var serious = PlaybackRuntimePolicy.Resolve(false, ThermalState.Serious);
        Assert.False(serious.AllowsNetwork);
        Assert.False(serious.PausesPlayback);
        var critical = PlaybackRuntimePolicy.Resolve(true, ThermalState.Critical);
        Assert.True(critical.PausesPlayback);
        Assert.False(critical.AllowsNetwork);
    }

    [Fact]
    public void MediaItemArtPathAndTitleKey()
    {
        var item = new MediaItem { Id = "1", Title = "The Matrix", Year = 1999, ArtPaths = Both() };
        Assert.Equal("/f", item.ArtPath(ImageSourceType.Fanart));
        Assert.Equal("/p", item.ArtPath(ImageSourceType.Posters));
        Assert.Equal("the matrix|1999", item.TitleKey);
        Assert.Equal("solo title|", new MediaItem { Id = "2", Title = "  Solo Title " }.TitleKey);
        Assert.Equal("movie|the matrix|1999", (item with { MediaType = "Movie" }).TitleKey);
        Assert.Equal("photo|1", (item with { MediaType = "photo" }).TitleKey);
    }

    [Fact]
    public void MixedArtPathComesFromAvailablePaths()
    {
        var item = new MediaItem { Id = "1", Title = "T", ArtPaths = Both() };
        for (var i = 0; i < 20; i++) Assert.Contains(item.ArtPath(ImageSourceType.Mixed), new[] { "/f", "/p" });
        Assert.Null(new MediaItem { Id = "2", Title = "None" }.ArtPath(ImageSourceType.Mixed));
    }

    [Fact]
    public void MixedArtPathExcludesPostersByDefault()
    {
        var item = new MediaItem { Id = "1", Title = "T", ArtPaths = Both() };
        Assert.Equal("/f", item.ArtPath(ImageSourceType.Mixed, includePostersInMixed: false));
        var poster = new MediaItem { Id = "2", Title = "Poster only", ArtPaths = new Dictionary<ImageSourceType, string> { [ImageSourceType.Posters] = "/p2" } };
        Assert.Null(poster.ArtPath(ImageSourceType.Mixed, includePostersInMixed: false));
    }

    private static Dictionary<ImageSourceType, string> Both() =>
        new() { [ImageSourceType.Fanart] = "/f", [ImageSourceType.Posters] = "/p" };
}
