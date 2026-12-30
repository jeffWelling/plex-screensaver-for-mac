using System.Text.Json;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Jellyfin;

public sealed record JellyfinAuthResult(string AccessToken, string UserId)
{
    // The generated record text would include the token.
    public override string ToString() => "JellyfinAuthResult";

    internal static JellyfinAuthResult Read(JsonElement root)
    {
        var user = ServerJson.Required(root, "User");
        _ = ServerJson.String(user, "Name");
        return new(ServerJson.String(root, "AccessToken"), ServerJson.String(user, "Id"));
    }
}

public sealed record JellyfinLibrary(string Id, string Name, string? CollectionType, string Type)
{
    public MediaLibrary ToMediaLibrary() => new(Id, Name, CollectionType ?? Type.ToLowerInvariant());

    internal static IReadOnlyList<JellyfinLibrary> ReadViews(JsonElement root)
    {
        _ = ServerJson.Int32(ServerJson.Required(root, "TotalRecordCount"));
        return ServerJson.Array(ServerJson.Required(root, "Items"), value => new JellyfinLibrary(
            ServerJson.String(value, "Id"), ServerJson.String(value, "Name"),
            ServerJson.OptionalString(value, "CollectionType"), ServerJson.String(value, "Type")));
    }
}

internal sealed record JellyfinPage(IReadOnlyList<JellyfinItem> Items, int TotalRecordCount)
{
    public static JellyfinPage Read(JsonElement root) => new(
        ServerJson.Array(ServerJson.Required(root, "Items"), JellyfinItem.Read),
        ServerJson.Int32(ServerJson.Required(root, "TotalRecordCount")));
}

public sealed record JellyfinItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public int? ProductionYear { get; init; }
    public string? PrimaryImageTag { get; init; }
    public string? BackdropImageTag { get; init; }
    public IReadOnlyList<string>? Genres { get; init; }
    public bool? IsFavorite { get; init; }
    public bool? Played { get; init; }

    public MediaItem ToMediaItem()
    {
        var id = ServerEndpoint.PathComponent(Id);
        var paths = new Dictionary<ImageSourceType, string>();
        if (PrimaryImageTag is { } primary)
            paths[ImageSourceType.Posters] = $"/Items/{id}/Images/Primary?tag={ServerEndpoint.PathComponent(primary)}";
        if (BackdropImageTag is { } backdrop)
            paths[ImageSourceType.Fanart] = $"/Items/{id}/Images/Backdrop/0?tag={ServerEndpoint.PathComponent(backdrop)}";
        var type = Type.ToLowerInvariant();
        return new MediaItem
        {
            Id = Id,
            Title = Name,
            Year = ProductionYear,
            ArtPaths = paths,
            MediaType = type == "musicalbum" ? "album" : type,
            Genres = Genres,
            IsFavorite = IsFavorite,
            IsWatched = Played,
        };
    }

    internal static JellyfinItem Read(JsonElement value)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ServerJson.Optional(value, "ImageTags") is { } images)
            foreach (var image in images.EnumerateObject()) tags[image.Name] = ServerJson.Text(image.Value);
        var userData = ServerJson.Optional(value, "UserData");
        return new()
        {
            Id = ServerJson.String(value, "Id"),
            Name = ServerJson.String(value, "Name"),
            Type = ServerJson.String(value, "Type"),
            ProductionYear = ServerJson.OptionalInt32(value, "ProductionYear"),
            PrimaryImageTag = tags.GetValueOrDefault("Primary"),
            BackdropImageTag = ServerJson.OptionalArray(value, "BackdropImageTags", ServerJson.Text)?.FirstOrDefault(),
            Genres = ServerJson.OptionalArray(value, "Genres", ServerJson.Text),
            IsFavorite = userData is { } favorite ? ServerJson.OptionalBool(favorite, "IsFavorite") : null,
            Played = userData is { } played ? ServerJson.OptionalBool(played, "Played") : null,
        };
    }
}
