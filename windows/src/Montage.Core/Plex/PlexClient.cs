using System.Globalization;
using Montage.Core.Imaging;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Plex;

public sealed class PlexClient
{
    private readonly object _gate = new();
    private string _serverUrl;
    private readonly IReadOnlyList<string> _fallbackUrls;
    private readonly string _token;
    private readonly INetworkTransport _transport;
    private readonly IArtworkCodec _codec;

    public PlexClient(string serverUrl, string token, INetworkTransport transport, IArtworkCodec codec,
        IReadOnlyList<string>? fallbackUrls = null)
    {
        _serverUrl = serverUrl;
        _token = token;
        _transport = transport;
        _codec = codec;
        _fallbackUrls = fallbackUrls?.ToArray() ?? [];
    }

    public async Task<IReadOnlyList<PlexLibrary>> FetchLibrariesAsync(CancellationToken ct)
    {
        var data = await RequestAsync("/library/sections", [], HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
        return ServerJson.Decode(data, PlexLibrary.ReadSections);
    }

    public async Task<IReadOnlyList<PlexMediaItem>> FetchAllItemsAsync(string sectionId, CancellationToken ct)
    {
        const int pageSize = 500;
        var offset = 0;
        var result = new List<PlexMediaItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var path = $"/library/sections/{ServerEndpoint.PathComponent(sectionId)}/all";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var data = await RequestAsync(path,
            [
                new("X-Plex-Container-Start", offset.ToString(CultureInfo.InvariantCulture)),
                new("X-Plex-Container-Size", pageSize.ToString(CultureInfo.InvariantCulture)),
            ], HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
            var page = ServerJson.Decode(data, PlexPage.Read);
            var fresh = page.Items.Where(item => seen.Add(item.RatingKey)).ToList();
            result.AddRange(fresh);
            offset += page.Items.Count;
            // Some Plex versions ignore pagination. Detect repeats rather than issuing requests
            // forever or duplicating the whole catalogue.
            if (page.Items.Count == 0 || fresh.Count == 0 || (page.TotalSize is null && page.Items.Count < pageSize)
                || offset >= (page.TotalSize ?? int.MaxValue))
                return result;
            if (offset > 250_000) throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
        }
    }

    public async Task<IArtworkImage> FetchImageAsync(string imagePath, int width, int height, CancellationToken ct)
    {
        var data = await RequestAsync("/photo/:/transcode",
        [
            new("url", imagePath),
            new("width", width.ToString(CultureInfo.InvariantCulture)),
            new("height", height.ToString(CultureInfo.InvariantCulture)),
            new("minSize", "1"),
        ], HttpTransport.MaximumImageBytes, ct).ConfigureAwait(false);
        return await Task.Run(() => _codec.Decode(data, width, height, ct), ct).ConfigureAwait(false);
    }

    private async Task<byte[]> RequestAsync(string path, KeyValuePair<string, string?>[] query, long maximumBytes,
        CancellationToken ct)
    {
        string active;
        lock (_gate) active = _serverUrl;
        // Fallbacks are advertised connections to the same physical server. An explicitly
        // configured HTTP origin may upgrade, but an HTTPS origin can never silently downgrade.
        var endpoints = new List<ServerEndpoint> { ServerEndpoint.Parse(active) };
        foreach (var value in _fallbackUrls)
            if (ServerEndpoint.TryParse(value, out var fallback) && fallback.IsSecure && !endpoints.Contains(fallback))
                endpoints.Add(fallback);
        var credential = Credential.Validate(_token);
        MediaNetworkException? primaryFailure = null;
        MediaNetworkException? lastFailure = null;
        for (var index = 0; index < endpoints.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoints[index].BuildUri(path, query));
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("X-Plex-Token", credential);
            try
            {
                var data = await _transport.SendAsync(request, maximumBytes, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_gate) _serverUrl = endpoints[index].CanonicalUrl;
                return data;
            }
            catch (MediaNetworkException error)
                when (error.Error is MediaNetworkError.Unavailable or MediaNetworkError.NameResolutionFailed)
            {
                if (index == 0) primaryFailure = error;
                lastFailure = error;
            }
        }
        // A remote fallback being offline must not hide why the selected LAN hostname failed;
        // the user can explicitly choose its direct IP instead.
        throw new MediaNetworkException(primaryFailure?.Error == MediaNetworkError.NameResolutionFailed
            ? MediaNetworkError.NameResolutionFailed
            : lastFailure?.Error ?? MediaNetworkError.Unavailable);
    }
}
