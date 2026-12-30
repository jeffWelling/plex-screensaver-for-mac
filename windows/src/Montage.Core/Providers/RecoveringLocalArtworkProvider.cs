using Montage.Core.Imaging;
using Montage.Core.Models;

namespace Montage.Core.Providers;

/// <summary>
/// Reopens the chosen folder during finite catalogue refreshes. A disconnected folder leaves only
/// its reference here while the caller continues using existing disk artwork.
/// </summary>
public sealed class RecoveringLocalArtworkProvider : IMediaProvider
{
    private readonly object _gate = new();
    private readonly LocalFolderReference _folder;
    private readonly Func<LocalFolderReference, IMediaProvider> _makeProvider;
    private IMediaProvider? _provider;
    private int _generation;

    public RecoveringLocalArtworkProvider(LocalFolderReference folder,
        Func<LocalFolderReference, IMediaProvider> makeProvider, IMediaProvider? initialProvider = null)
    {
        _folder = folder;
        _makeProvider = makeProvider;
        _provider = initialProvider;
    }

    public string ServerName => "Local artwork";
    public bool RequiresNetwork => false;
    public MediaFilterCapabilities FilterCapabilities => new();

    public Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct) =>
        CatalogueAsync(provider => provider.FetchLibrariesAsync(ct), ct);

    public Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct) =>
        CatalogueAsync(provider => provider.FetchItemsAsync(libraryId, ct), ct);

    public async Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Reopening for every failed image would repeatedly traverse an absent folder.
        // The next finite catalogue refresh owns that retry instead.
        IMediaProvider current;
        int generation;
        lock (_gate)
        {
            current = _provider ?? throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);
            generation = _generation;
        }
        try
        {
            var image = await current.FetchImageAsync(path, width, height, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return image;
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || error is OperationCanceledException
                || error is LocalArtworkException { Error: LocalArtworkError.ChooseFolderAgain or LocalArtworkError.InvalidFolder })
                Invalidate(generation);
            throw;
        }
    }

    private async Task<T> CatalogueAsync<T>(Func<IMediaProvider, Task<T>> fetch, CancellationToken ct)
    {
        var (current, generation) = await Task.Run(() => OpenForCatalogue(ct), ct).ConfigureAwait(false);
        try
        {
            var result = await fetch(current).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            Invalidate(generation);
            throw;
        }
    }

    private (IMediaProvider, int) OpenForCatalogue(CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_provider is { } existing) return (existing, _generation);
            var created = _makeProvider(_folder);
            // Canceled during folder resolution: do not keep it after Options closes.
            ct.ThrowIfCancellationRequested();
            _provider = created;
            return (created, ++_generation);
        }
    }

    private void Invalidate(int generation)
    {
        // A late failure from an earlier provider cannot discard a successful reconnection.
        lock (_gate)
        {
            if (_generation != generation) return;
            _provider = null;
            _generation++;
        }
    }
}
