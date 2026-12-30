using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Jellyfin;

public sealed class JellyfinProvider : IMediaProvider
{
    private readonly JellyfinClient _client;

    public JellyfinProvider(string serverUrl, string accessToken, string userId, INetworkTransport transport,
        IArtworkCodec codec, string deviceId, string version) =>
        _client = new JellyfinClient(serverUrl, accessToken, userId, transport, codec, deviceId, version);

    public string ServerName => "Jellyfin Server";
    public MediaFilterCapabilities FilterCapabilities => ProviderType.Jellyfin.FilterCapabilities();

    public async Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct) =>
        (await _client.FetchLibrariesAsync(ct).ConfigureAwait(false)).Select(l => l.ToMediaLibrary()).ToList();

    public async Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct) =>
        (await _client.FetchAllItemsAsync(libraryId, ct).ConfigureAwait(false)).Select(i => i.ToMediaItem()).ToList();

    public Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct) =>
        _client.FetchImageAsync(path, width, height, ct);
}
