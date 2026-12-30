using Montage.Core.Imaging;
using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Plex;

namespace Montage.Core.Providers;

public sealed class MediaProviderFactory : IMediaProviderFactory
{
    private readonly INetworkTransport _transport;
    private readonly IArtworkCodec _codec;
    private readonly IContainedFileReader _reader;
    private readonly string _jellyfinDeviceId;
    private readonly string _appVersion;

    public MediaProviderFactory(INetworkTransport transport, IArtworkCodec codec, IContainedFileReader reader,
        string jellyfinDeviceId, string appVersion)
    {
        _transport = transport;
        _codec = codec;
        _reader = reader;
        _jellyfinDeviceId = jellyfinDeviceId;
        _appVersion = appVersion;
    }

    /// <summary>
    /// Throws for an invalid server address or no chosen folder. An unavailable folder still gives
    /// a provider: cached artwork keeps playing and catalogue refreshes retry it.
    /// </summary>
    public IMediaProvider Create(ConnectionSnapshot connection)
    {
        switch (connection.Provider)
        {
            case ProviderType.Plex:
                return new PlexProvider(ServerEndpoint.Parse(connection.ServerUrl).CanonicalUrl, connection.Token,
                    _transport, _codec, connection.FallbackUrls);
            case ProviderType.Jellyfin:
                return new JellyfinProvider(ServerEndpoint.Parse(connection.ServerUrl).CanonicalUrl, connection.Token,
                    connection.UserId, _transport, _codec, _jellyfinDeviceId, _appVersion);
            default:
                var folder = connection.LocalFolder
                    ?? throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);
                LocalArtworkProvider Open(LocalFolderReference reference) => new(reference, _codec, _reader);
                LocalArtworkProvider? opened = null;
                try { opened = Open(folder); }
                catch (LocalArtworkException) { }
                return new RecoveringLocalArtworkProvider(folder, Open, opened);
        }
    }
}
