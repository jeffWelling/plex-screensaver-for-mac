using System.Text.Json.Serialization;

namespace Montage.Core.Models;

[JsonConverter(typeof(CamelCaseEnumConverter<ImageSourceType>))]
public enum ImageSourceType { Fanart, Posters, Mixed }

[JsonConverter(typeof(CamelCaseEnumConverter<ProviderType>))]
public enum ProviderType { Plex, Jellyfin, Local }

[JsonConverter(typeof(CamelCaseEnumConverter<ArtworkFraming>))]
public enum ArtworkFraming { Fill, Fit }

[JsonConverter(typeof(CamelCaseEnumConverter<PresentationPreset>))]
public enum PresentationPreset { Mosaic, PosterWall, Calm }

public static class EnumExtensions
{
    public static string DisplayName(this ImageSourceType value) => value switch
    {
        ImageSourceType.Fanart => "Backgrounds",
        ImageSourceType.Posters => "Posters",
        _ => "Both",
    };

    public static string DisplayName(this ProviderType value) => value switch
    {
        ProviderType.Plex => "Plex",
        ProviderType.Jellyfin => "Jellyfin",
        _ => "Local Folder",
    };

    public static string DisplayName(this ArtworkFraming value) =>
        value == ArtworkFraming.Fill ? "Fill frame" : "Show full artwork";

    public static string DisplayName(this PresentationPreset value) => value switch
    {
        PresentationPreset.Mosaic => "Mosaic",
        PresentationPreset.PosterWall => "Poster Wall",
        _ => "Calm",
    };

    public static MediaFilterCapabilities FilterCapabilities(this ProviderType value) => value switch
    {
        ProviderType.Plex => new() { SupportsGenres = true, SupportsCollections = true, SupportsUnwatched = true },
        ProviderType.Jellyfin => new() { SupportsGenres = true, SupportsFavorites = true, SupportsUnwatched = true },
        _ => new(),
    };
}
