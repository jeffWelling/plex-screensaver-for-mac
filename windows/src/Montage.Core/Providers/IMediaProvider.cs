using Montage.Core.Imaging;
using Montage.Core.Models;

namespace Montage.Core.Providers;

public interface IMediaProvider
{
    string ServerName { get; }

    /// <summary>Thermal policies may suspend server requests while allowing local file work.</summary>
    bool RequiresNetwork => true;

    MediaFilterCapabilities FilterCapabilities => new();

    Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct);

    Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct);

    Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct);

    /// <summary>Discovers choices only in the selected libraries.</summary>
    async Task<MediaFilterOptions> FetchFilterOptionsAsync(IReadOnlyCollection<string> libraryIds, CancellationToken ct)
    {
        var capabilities = FilterCapabilities;
        if (!capabilities.HasFilters) return new MediaFilterOptions();
        var items = new List<MediaItem>();
        foreach (var id in libraryIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            items.AddRange(await FetchItemsAsync(id, ct));
        }
        ct.ThrowIfCancellationRequested();
        var options = MediaFilterOptions.FromItems(items);
        return new MediaFilterOptions(capabilities.SupportsGenres ? options.Genres : [],
            capabilities.SupportsCollections ? options.Collections : []);
    }
}

public interface IMediaProviderFactory
{
    IMediaProvider Create(ConnectionSnapshot connection);
}
