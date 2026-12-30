using System.Globalization;
using System.Text.Json.Serialization;

namespace Montage.Core.Models;

/// <summary>A selection matches any value within a category and every enabled category.</summary>
public sealed record MediaFilter
{
    public IReadOnlyList<string> Genres { get; init => field = ValueEquality.Copy(value) ?? []; } = [];
    public IReadOnlyList<string> Collections { get; init => field = ValueEquality.Copy(value) ?? []; } = [];
    public bool FavoritesOnly { get; init; }
    public bool UnwatchedOnly { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Genres.Count == 0 && Collections.Count == 0 && !FavoritesOnly && !UnwatchedOnly;

    public bool Matches(MediaItem item)
    {
        if (!Intersects(Genres, item.Genres) || !Intersects(Collections, item.Collections)) return false;
        if (FavoritesOnly && item.IsFavorite != true) return false;
        if (UnwatchedOnly && item.IsWatched != false) return false;
        return true;
    }

    public IReadOnlyList<MediaItem> Filtered(IEnumerable<MediaItem> items) => items.Where(Matches).ToList();

    /// <summary>Stale selections from another provider never produce an invisible filter.</summary>
    public MediaFilter SupportedBy(MediaFilterCapabilities capabilities) => new()
    {
        Genres = capabilities.SupportsGenres ? Genres : [],
        Collections = capabilities.SupportsCollections ? Collections : [],
        FavoritesOnly = capabilities.SupportsFavorites && FavoritesOnly,
        UnwatchedOnly = capabilities.SupportsUnwatched && UnwatchedOnly,
    };

    private static bool Intersects(IReadOnlyList<string> selected, IReadOnlyList<string>? available)
    {
        if (selected.Count == 0) return true;
        var values = (available ?? []).Select(Normalized).ToHashSet(StringComparer.Ordinal);
        return selected.Any(v => values.Contains(Normalized(v)));
    }

    private static string Normalized(string value) => TextFolding.Fold(value.Trim());

    public bool Equals(MediaFilter? other) =>
        other is not null && FavoritesOnly == other.FavoritesOnly && UnwatchedOnly == other.UnwatchedOnly
        && ValueEquality.Sequence(Genres, other.Genres) && ValueEquality.Sequence(Collections, other.Collections);

    public override int GetHashCode() => HashCode.Combine(
        ValueEquality.SequenceHash(Genres), ValueEquality.SequenceHash(Collections), FavoritesOnly, UnwatchedOnly);
}

public sealed record MediaFilterCapabilities
{
    public bool SupportsGenres { get; init; }
    public bool SupportsCollections { get; init; }
    public bool SupportsFavorites { get; init; }
    public bool SupportsUnwatched { get; init; }
    public bool HasFilters => SupportsGenres || SupportsCollections || SupportsFavorites || SupportsUnwatched;
}

/// <summary>Available filter choices: trimmed, deduplicated and sorted for display.</summary>
public sealed record MediaFilterOptions
{
    public MediaFilterOptions(IEnumerable<string>? genres = null, IEnumerable<string>? collections = null)
    {
        Genres = UniqueSorted(genres);
        Collections = UniqueSorted(collections);
    }

    public IReadOnlyList<string> Genres { get; }
    public IReadOnlyList<string> Collections { get; }

    public static MediaFilterOptions FromItems(IEnumerable<MediaItem> items)
    {
        var list = items.ToList();
        return new(list.SelectMany(i => i.Genres ?? []), list.SelectMany(i => i.Collections ?? []));
    }

    private static IReadOnlyList<string> UniqueSorted(IEnumerable<string>? values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = (values ?? []).Select(v => v.Trim())
            .Where(v => v.Length > 0 && seen.Add(TextFolding.Fold(v))).ToList();
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        result.Sort((a, b) => compare.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering));
        return result.AsReadOnly();
    }

    public bool Equals(MediaFilterOptions? other) =>
        other is not null && ValueEquality.Sequence(Genres, other.Genres) && ValueEquality.Sequence(Collections, other.Collections);

    public override int GetHashCode() =>
        HashCode.Combine(ValueEquality.SequenceHash(Genres), ValueEquality.SequenceHash(Collections));
}
