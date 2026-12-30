using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Providers;

namespace Montage.Core.Options;

/// <summary>
/// Sequential downloads bound memory and network use. A successful replacement is written
/// atomically by <see cref="DiskCache"/>; failed or cancelled refreshes never clear previous
/// artwork. The selected connection is immutable for the whole run. Work and progress callbacks
/// run on the thread pool.
/// </summary>
public sealed class OfflineArtworkPreparation(
    IMediaProviderFactory providers,
    Func<string, DiskCache> caches,
    Func<SaverSettings, int, ImageDimensions, ImageDimensions>? resolveDimensions = null,
    int maximumTitles = 200) : IOfflineArtworkPreparing
{
    private readonly int _maximumTitles = Math.Clamp(maximumTitles, 1, 200);
    private readonly Func<SaverSettings, int, ImageDimensions, ImageDimensions> _resolve =
        resolveDimensions ?? ((_, _, requested) => requested);

    /// <param name="displays">Read on a thread-pool thread.</param>
    public static OfflineArtworkPreparation ForConnectedDisplays(IMediaProviderFactory providers,
        DiskCacheCoordinator caches, Func<IReadOnlyList<ConnectedDisplay>> displays) =>
        new(providers, caches.CacheFor,
            (settings, count, requested) => DisplayDimensions.Request(settings, displays(), count, requested));

    public Task<OfflineArtworkReadiness> ReadinessAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, CancellationToken ct) => Task.Run(async () =>
    {
        var cache = caches(connection.Profile.Namespace);
        var filter = settings.MediaFilter.SupportedBy(connection.Provider.FilterCapabilities());
        var known = await cache.AvailableArtworkAsync(settings.LibrarySelection, settings.ImageSource, 1, 1,
            filter, requireAdequateSize: false, ct: ct);
        var size = _resolve(settings, known.Count, new ImageDimensions(width, height));
        var artwork = await cache.AvailableArtworkAsync(settings.LibrarySelection, settings.ImageSource,
            size.Width, size.Height, filter, ct: ct);
        var summary = await cache.SummaryAsync();
        return new OfflineArtworkReadiness(artwork.Count, summary.LastPreparedDate);
    });

    public Task<OfflineArtworkPreparationResult> PrepareAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, bool refreshExisting, Func<OfflineArtworkProgress, Task> progress, CancellationToken ct) =>
        Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var provider = providers.Create(connection);
        var cache = caches(connection.Profile.Namespace);
        var libraryIds = settings.LibrarySelection is LibrarySelection.SelectedLibraries selected
            ? selected.Ids.Order(StringComparer.Ordinal).ToList()
            : (await provider.FetchLibrariesAsync(ct)).Select(l => l.Id).ToList();
        var items = new List<MediaItem>();
        foreach (var library in libraryIds)
        {
            ct.ThrowIfCancellationRequested();
            var fetched = await provider.FetchItemsAsync(library, ct);
            ct.ThrowIfCancellationRequested();
            var tagged = fetched.Select(item => item with { LibraryId = library }).ToList();
            await cache.RefreshMetadataAsync(tagged, [library], ct);
            items.AddRange(tagged);
        }
        var filter = settings.MediaFilter.SupportedBy(provider.FilterCapabilities);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matching = items.Where(item => filter.Matches(item)
            && ArtworkSelection.Path(item, settings.ImageSource, width, height) is not null && seen.Add(item.TitleKey)).ToList();
        var size = _resolve(settings, matching.Count, new ImageDimensions(width, height));

        Task<IReadOnlyList<CachedArtworkDescriptor>> Cached(ImageSourceType source) =>
            cache.AvailableArtworkAsync(settings.LibrarySelection, source, size.Width, size.Height, filter, ct: ct);

        var available = await Cached(settings.ImageSource);
        var readyVariants = available;
        if (settings.ImageSource == ImageSourceType.Mixed)
            readyVariants = [.. await Cached(ImageSourceType.Fanart), .. await Cached(ImageSourceType.Posters)];
        var readyPaths = readyVariants.Select(a => a.ArtPath).ToHashSet(StringComparer.Ordinal);
        var ready = matching.Where(item => Variants(item, settings.ImageSource, size).All(v => readyPaths.Contains(v.Path)))
            .Select(item => item.TitleKey).ToHashSet(StringComparer.Ordinal);
        var dates = available.ToDictionary(a => a.Item.TitleKey, a => a.DownloadedAt, StringComparer.Ordinal);
        // Already prepared titles sort last, so bounded repeated runs progress through a large
        // library rather than fetching its first 200 forever.
        var candidates = matching.Where(item => refreshExisting || !ready.Contains(item.TitleKey))
            .OrderBy(item => ready.Contains(item.TitleKey))
            .ThenBy(item => dates.GetValueOrDefault(item.TitleKey))
            .ThenBy(item => item.TitleKey, StringComparer.Ordinal)
            .ToList();
        int completed = 0, downloaded = 0, failed = 0;
        foreach (var item in candidates.Take(_maximumTitles))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (path, source) in Variants(item, settings.ImageSource, size))
            {
                ct.ThrowIfCancellationRequested();
                if (!refreshExisting && readyPaths.Contains(path)) continue;
                try
                {
                    var image = await provider.FetchImageAsync(path, size.Width, size.Height, ct);
                    ct.ThrowIfCancellationRequested();
                    var stored = await cache.StoreAsync(path, image, item, source, size.Width, size.Height, ct);
                    ct.ThrowIfCancellationRequested();
                    if (stored) downloaded++;
                    else failed++;
                }
                catch (Exception)
                {
                    ct.ThrowIfCancellationRequested();
                    failed++;
                }
            }
            completed++;
            await progress(new OfflineArtworkProgress(completed, Math.Min(_maximumTitles, candidates.Count), downloaded));
        }
        ct.ThrowIfCancellationRequested();
        if (failed == 0) await cache.MarkPreparationCompletedAsync(ct: ct);
        return new OfflineArtworkPreparationResult(completed, downloaded, failed, candidates.Count > _maximumTitles,
            matching.Count, !refreshExisting && matching.Count > 0 && candidates.Count == 0);
    });

    /// <summary>The artwork a title needs: one image, or both orientations for Both.</summary>
    private static IReadOnlyList<(string Path, ImageSourceType Source)> Variants(
        MediaItem item, ImageSourceType source, ImageDimensions size)
    {
        if (ArtworkSelection.Path(item, source, size.Width, size.Height) is not { } path) return [];
        if (source != ImageSourceType.Mixed) return [(path, source)];
        var preferred = size.Width >= size.Height ? ImageSourceType.Fanart : ImageSourceType.Posters;
        var other = preferred == ImageSourceType.Fanart ? ImageSourceType.Posters : ImageSourceType.Fanart;
        if (item.ArtPaths.GetValueOrDefault(preferred) != path) (preferred, other) = (other, preferred);
        return item.ArtPaths.TryGetValue(other, out var alternate) && alternate != path
            ? [(path, preferred), (alternate, other)]
            : [(path, preferred)];
    }
}
