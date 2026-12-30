namespace Montage.Core.Models;

/// <summary>Both artwork types remain available, with a predictable framing preference.</summary>
public static class ArtworkSelection
{
    public static string? Path(MediaItem item, ImageSourceType source, int width, int height, bool includePostersInMixed = true)
    {
        if (source != ImageSourceType.Mixed) return item.ArtPaths.GetValueOrDefault(source);
        if (!includePostersInMixed) return item.ArtPaths.GetValueOrDefault(ImageSourceType.Fanart);
        var preferred = width >= height ? ImageSourceType.Fanart : ImageSourceType.Posters;
        var fallback = preferred == ImageSourceType.Fanart ? ImageSourceType.Posters : ImageSourceType.Fanart;
        return item.ArtPaths.GetValueOrDefault(preferred) ?? item.ArtPaths.GetValueOrDefault(fallback);
    }
}
