using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Plex;

public sealed class PlexProvider : IMediaProvider
{
    private readonly PlexClient _client;

    public PlexProvider(string serverUrl, string token, INetworkTransport transport, IArtworkCodec codec,
        IReadOnlyList<string>? fallbackUrls = null) =>
        _client = new PlexClient(serverUrl, token, transport, codec, fallbackUrls);

    public string ServerName => "Plex Server";
    public MediaFilterCapabilities FilterCapabilities => ProviderType.Plex.FilterCapabilities();

    public async Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct) =>
        (await _client.FetchLibrariesAsync(ct).ConfigureAwait(false)).Select(l => l.ToMediaLibrary()).ToList();

    public async Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct) =>
        (await _client.FetchAllItemsAsync(libraryId, ct).ConfigureAwait(false)).Select(i => i.ToMediaItem()).ToList();

    public Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct) =>
        _client.FetchImageAsync(path, width, height, ct);
}
