using System.Text.Json;
using Montage.Core.Models;
using Xunit;

namespace Montage.Core.Tests;

public class ModelTests
{
    [Fact]
    public void RecordsWithCollectionsHaveValueEquality()
    {
        var first = LibrarySelection.Selected(["b", "a"]);
        var second = LibrarySelection.Selected(["a", "b"]);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, LibrarySelection.All);
        Assert.NotEqual(first, LibrarySelection.Selected(["a"]));
        Assert.Equal(new MediaFilter { Genres = ["x"] }, new MediaFilter { Genres = new List<string> { "x" } });
        Assert.Equal(new MediaFilter { Genres = ["x"] }.GetHashCode(), new MediaFilter { Genres = ["x"] }.GetHashCode());
        ConnectionSnapshot Snapshot() => new(ProviderType.Plex, "https://h", "secret", "", "a", fallbackUrls: ["https://i"]);
        Assert.Equal(Snapshot(), Snapshot());
        Assert.DoesNotContain("secret", Snapshot().ToString());
    }

    [Fact]
    public void SelectionsIncludeOnlyWhatWasChosen()
    {
        Assert.True(LibrarySelection.All.Includes(null));
        Assert.False(LibrarySelection.Selected([]).Includes("Movies"));
        Assert.False(LibrarySelection.Selected(["a"]).Includes(null));
        Assert.True(LibrarySelection.Selected(["a"]).Includes("a"));
        Assert.False(LibrarySelection.Selected(["a"]).Includes("A"));
    }

    [Theory]
    [InlineData(ImageSourceType.Fanart, "\"fanart\"")]
    [InlineData(ImageSourceType.Posters, "\"posters\"")]
    [InlineData(ImageSourceType.Mixed, "\"mixed\"")]
    public void EnumsAreCamelCaseStringsEvenWithDefaultOptions(ImageSourceType value, string json)
    {
        Assert.Equal(json, JsonSerializer.Serialize(value));
        Assert.Equal(value, JsonSerializer.Deserialize<ImageSourceType>(json));
        var map = new Dictionary<ImageSourceType, int> { [value] = 1 };
        var text = JsonSerializer.Serialize(map);
        Assert.Equal("{" + json + ":1}", text);
        Assert.Equal(1, JsonSerializer.Deserialize<Dictionary<ImageSourceType, int>>(text)![value]);
    }

    [Fact]
    public void DisplayNamesMatchTheMac()
    {
        Assert.Equal(["Backgrounds", "Posters", "Both"], Enum.GetValues<ImageSourceType>().Select(v => v.DisplayName()));
        Assert.Equal(["Plex", "Jellyfin", "Local Folder"], Enum.GetValues<ProviderType>().Select(v => v.DisplayName()));
        Assert.Equal(["Fill frame", "Show full artwork"], Enum.GetValues<ArtworkFraming>().Select(v => v.DisplayName()));
        Assert.Equal(["Mosaic", "Poster Wall", "Calm"], Enum.GetValues<PresentationPreset>().Select(v => v.DisplayName()));
    }

    [Fact]
    public void MixedSelectionPrefersTheCellShapeAndFallsBack()
    {
        var both = Item(new() { [ImageSourceType.Fanart] = "/f", [ImageSourceType.Posters] = "/p" });
        Assert.Equal("/f", ArtworkSelection.Path(both, ImageSourceType.Mixed, 10, 10));
        Assert.Equal("/p", ArtworkSelection.Path(both, ImageSourceType.Mixed, 9, 10));
        var poster = Item(new() { [ImageSourceType.Posters] = "/p" });
        Assert.Equal("/p", ArtworkSelection.Path(poster, ImageSourceType.Mixed, 20, 10));
        Assert.Null(ArtworkSelection.Path(poster, ImageSourceType.Fanart, 20, 10));
        Assert.Null(ArtworkSelection.Path(poster, ImageSourceType.Mixed, 20, 10, includePostersInMixed: false));
    }

    [Fact]
    public void LocalFolderHasANameAndAStableOpaqueIdentity()
    {
        using var directory = new TempDirectory();
        var folder = new LocalFolderReference(directory.Path);
        Assert.Equal(System.IO.Path.GetFileName(directory.Path), folder.DisplayName);
        Assert.Equal(folder.Identity, new LocalFolderReference(directory.Path + System.IO.Path.DirectorySeparatorChar).Identity);
        Assert.Matches("^[0-9a-f]{64}$", folder.Identity);
    }

    private static MediaItem Item(Dictionary<ImageSourceType, string> paths) => new() { Id = "1", Title = "T", ArtPaths = paths };
}
