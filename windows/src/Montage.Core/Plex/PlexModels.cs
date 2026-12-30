using System.Text.Json;
using Montage.Core.Models;
using Montage.Core.Providers;

namespace Montage.Core.Plex;

public sealed record PlexPin(long Id, string Code, string? AuthToken = null)
{
    public override string ToString() => "PlexPin";

    internal static PlexPin Read(JsonElement value) => new(
        ServerJson.Integer(ServerJson.Required(value, "id")), ServerJson.String(value, "code"),
        ServerJson.OptionalString(value, "authToken"));
}

/// <summary>An entry of plex.tv's resource list. Holds a token.</summary>
internal sealed class PlexResource
{
    public required string Name { get; init; }
    public required string Provides { get; init; }
    public required IReadOnlyList<PlexConnection> Connections { get; init; }
    public string? AccessToken { get; init; }
    public string? ClientIdentifier { get; init; }
    public bool? HttpsRequired { get; init; }

    public static PlexResource Read(JsonElement value) => new()
    {
        Name = ServerJson.String(value, "name"),
        Provides = ServerJson.String(value, "provides"),
        Connections = ServerJson.Array(ServerJson.Required(value, "connections"), PlexConnection.Read),
        AccessToken = ServerJson.OptionalString(value, "accessToken"),
        ClientIdentifier = ServerJson.OptionalString(value, "clientIdentifier"),
        HttpsRequired = ServerJson.OptionalBool(value, "httpsRequired"),
    };
}

public sealed record PlexLibrary(string Key, string Title, string Type)
{
    public MediaLibrary ToMediaLibrary() => new(Key, Title, Type);

    internal static IReadOnlyList<PlexLibrary> ReadSections(JsonElement root) =>
        ServerJson.OptionalArray(ServerJson.Required(root, "MediaContainer"), "Directory", value => new PlexLibrary(
            ServerJson.String(value, "key"), ServerJson.String(value, "title"), ServerJson.String(value, "type"))) ?? [];
}

internal sealed record PlexPage(IReadOnlyList<PlexMediaItem> Items, int? TotalSize)
{
    public static PlexPage Read(JsonElement root)
    {
        var container = ServerJson.Required(root, "MediaContainer");
        return new(ServerJson.OptionalArray(container, "Metadata", PlexMediaItem.Read) ?? [],
            ServerJson.LenientInt32(container, "totalSize"));
    }
}

public sealed record PlexMediaItem
{
    public required string RatingKey { get; init; }
    public required string Title { get; init; }
    public string? Type { get; init; }
    public int? Year { get; init; }
    public string? Thumb { get; init; }
    public string? Art { get; init; }
    public string? ParentThumb { get; init; }
    public string? GrandparentThumb { get; init; }
    public string? GrandparentArt { get; init; }
    public IReadOnlyList<string>? Genres { get; init; }
    public IReadOnlyList<string>? Collections { get; init; }
    public int? ViewCount { get; init; }
    public int? LeafCount { get; init; }
    public int? ViewedLeafCount { get; init; }

    /// <summary>
    /// Plex omits a zero viewCount for unplayed flat items. Series count as watched only when
    /// every episode has been played, not after one episode.
    /// </summary>
    public bool? Watched => Type != "show" ? (ViewCount ?? 0) > 0
        : LeafCount is { } total and > 0 ? (ViewedLeafCount ?? 0) >= total : null;

    public string? ArtPath(ImageSourceType source)
    {
        if (source == ImageSourceType.Fanart) return Art ?? GrandparentArt;
        if (source == ImageSourceType.Posters) return Thumb ?? ParentThumb ?? GrandparentThumb;
        var options = new[] { Art, GrandparentArt, Thumb, ParentThumb, GrandparentThumb }.OfType<string>().ToArray();
        return options.Length == 0 ? null : options[Random.Shared.Next(options.Length)];
    }

    public MediaItem ToMediaItem()
    {
        var paths = new Dictionary<ImageSourceType, string>();
        if (ArtPath(ImageSourceType.Fanart) is { } fanart) paths[ImageSourceType.Fanart] = fanart;
        if (ArtPath(ImageSourceType.Posters) is { } poster) paths[ImageSourceType.Posters] = poster;
        return new MediaItem
        {
            Id = RatingKey,
            Title = Title,
            Year = Year,
            ArtPaths = paths,
            MediaType = Type is null ? null : Type == "show" ? "series" : Type.ToLowerInvariant(),
            Genres = Genres,
            Collections = Collections,
            IsWatched = Watched,
        };
    }

    internal static PlexMediaItem Read(JsonElement value)
    {
        var ratingKey = ServerJson.Required(value, "ratingKey");
        return new()
        {
            RatingKey = ratingKey.ValueKind == JsonValueKind.Number ? ratingKey.GetRawText() : ServerJson.Text(ratingKey),
            Title = ServerJson.String(value, "title"),
            Type = ServerJson.OptionalString(value, "type"),
            Year = ServerJson.LenientInt32(value, "year"),
            Thumb = ServerJson.OptionalString(value, "thumb"),
            Art = ServerJson.OptionalString(value, "art"),
            ParentThumb = ServerJson.OptionalString(value, "parentThumb"),
            GrandparentThumb = ServerJson.OptionalString(value, "grandparentThumb"),
            GrandparentArt = ServerJson.OptionalString(value, "grandparentArt"),
            Genres = ServerJson.OptionalArray(value, "Genre", Tag),
            Collections = ServerJson.OptionalArray(value, "Collection", Tag),
            ViewCount = ServerJson.LenientInt32(value, "viewCount"),
            LeafCount = ServerJson.LenientInt32(value, "leafCount"),
            ViewedLeafCount = ServerJson.LenientInt32(value, "viewedLeafCount"),
        };
    }

    private static string Tag(JsonElement value) => ServerJson.String(value, "tag");
}
