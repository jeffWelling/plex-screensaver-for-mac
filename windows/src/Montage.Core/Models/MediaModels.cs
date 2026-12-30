using System.Globalization;
using System.Text.Json.Serialization;

namespace Montage.Core.Models;

/// <summary>Provider-agnostic media library. Type is "movies", "tvshows" or "music".</summary>
public sealed record MediaLibrary(string Id, string Name, string Type);

/// <summary>Provider-agnostic media item with artwork paths.</summary>
public sealed record MediaItem
{
    private readonly IReadOnlyDictionary<ImageSourceType, string> _artPaths = new Dictionary<ImageSourceType, string>();

    public required string Id { get; init; }
    public required string Title { get; init; }
    public int? Year { get; init; }
    public IReadOnlyDictionary<ImageSourceType, string> ArtPaths
    {
        get => _artPaths;
        init => _artPaths = value is null ? new Dictionary<ImageSourceType, string>() : new Dictionary<ImageSourceType, string>(value);
    }
    public string? LibraryId { get; init; }
    /// <summary>Keeps movies, series, albums and artists with the same title separate.</summary>
    public string? MediaType { get; init; }
    public IReadOnlyList<string>? Genres { get; init => field = ValueEquality.Copy(value); }
    public IReadOnlyList<string>? Collections { get; init => field = ValueEquality.Copy(value); }
    public bool? IsFavorite { get; init; }
    public bool? IsWatched { get; init; }

    /// <summary>A random available path for Mixed, unless posters are excluded.</summary>
    public string? ArtPath(ImageSourceType source, bool includePostersInMixed = true)
    {
        if (source != ImageSourceType.Mixed) return ArtPaths.GetValueOrDefault(source);
        if (!includePostersInMixed) return ArtPaths.GetValueOrDefault(ImageSourceType.Fanart);
        return ArtPaths.Count == 0 ? null : ArtPaths.Values.ElementAt(Random.Shared.Next(ArtPaths.Count));
    }

    /// <summary>Identity for title-level uniqueness across duplicate editions.</summary>
    [JsonIgnore]
    public string TitleKey
    {
        get
        {
            // Photos with the same camera file name in different folders are distinct artwork.
            if (MediaType == "photo") return $"photo|{Id}";
            var identity = $"{Title.Trim().ToLowerInvariant()}|{Year?.ToString(CultureInfo.InvariantCulture)}";
            return string.IsNullOrEmpty(MediaType) ? identity : $"{MediaType.ToLowerInvariant()}|{identity}";
        }
    }

    public bool Equals(MediaItem? other) =>
        other is not null && Id == other.Id && Title == other.Title && Year == other.Year
        && LibraryId == other.LibraryId && MediaType == other.MediaType
        && IsFavorite == other.IsFavorite && IsWatched == other.IsWatched
        && ValueEquality.Sequence(Genres, other.Genres) && ValueEquality.Sequence(Collections, other.Collections)
        && ArtPaths.Count == other.ArtPaths.Count
        && ArtPaths.All(p => other.ArtPaths.TryGetValue(p.Key, out var path) && path == p.Value);

    public override int GetHashCode() => HashCode.Combine(Id, Title, Year, LibraryId, MediaType, ArtPaths.Count);
}
