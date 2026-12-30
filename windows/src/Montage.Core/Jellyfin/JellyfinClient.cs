using System.Globalization;
using Montage.Core.Imaging;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Jellyfin;

public sealed class JellyfinClient
{
    private readonly string _serverUrl;
    private readonly string _accessToken;
    private readonly string _userId;
    private readonly INetworkTransport _transport;
    private readonly IArtworkCodec _codec;
    private readonly string _deviceId;
    private readonly string _version;

    public JellyfinClient(string serverUrl, string accessToken, string userId, INetworkTransport transport,
        IArtworkCodec codec, string deviceId, string version)
    {
        _serverUrl = serverUrl;
        _accessToken = accessToken;
        _userId = userId;
        _transport = transport;
        _codec = codec;
        _deviceId = deviceId;
        _version = version;
    }

    public async Task<IReadOnlyList<JellyfinLibrary>> FetchLibrariesAsync(CancellationToken ct)
    {
        var data = await RequestJsonAsync($"/Users/{ServerEndpoint.PathComponent(_userId)}/Views", [], ct).ConfigureAwait(false);
        return ServerJson.Decode(data, JellyfinLibrary.ReadViews);
    }

    public async Task<IReadOnlyList<JellyfinItem>> FetchAllItemsAsync(string libraryId, CancellationToken ct)
    {
        const int pageSize = 500;
        var startIndex = 0;
        var items = new List<JellyfinItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var path = $"/Users/{ServerEndpoint.PathComponent(_userId)}/Items";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var data = await RequestJsonAsync(path,
            [
                new("ParentId", libraryId),
                new("Recursive", "true"),
                new("IncludeItemTypes", "Movie,Series,MusicAlbum"),
                new("Fields", "PrimaryImageAspectRatio,Genres"),
                new("EnableUserData", "true"),
                new("StartIndex", startIndex.ToString(CultureInfo.InvariantCulture)),
                new("Limit", pageSize.ToString(CultureInfo.InvariantCulture)),
            ], ct).ConfigureAwait(false);
            var page = ServerJson.Decode(data, JellyfinPage.Read);
            var fresh = page.Items.Where(item => seen.Add(item.Id)).ToList();
            items.AddRange(fresh);
            startIndex += page.Items.Count;
            if (page.Items.Count == 0 || fresh.Count == 0 || startIndex >= page.TotalRecordCount) return items;
            if (startIndex > 250_000) throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
        }
    }

    public async Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct)
    {
        using var request = Request(path,
        [
            new("maxWidth", width.ToString(CultureInfo.InvariantCulture)),
            new("maxHeight", height.ToString(CultureInfo.InvariantCulture)),
            new("format", "Jpg"),
            new("quality", "90"),
        ]);
        var data = await _transport.SendAsync(request, HttpTransport.MaximumImageBytes, ct).ConfigureAwait(false);
        return await Task.Run(() => _codec.Decode(data, width, height, ct), ct).ConfigureAwait(false);
    }

    private async Task<byte[]> RequestJsonAsync(string path, KeyValuePair<string, string?>[] query, CancellationToken ct)
    {
        using var request = Request(path, query);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage Request(string path, KeyValuePair<string, string?>[] query)
    {
        var url = ServerEndpoint.Parse(_serverUrl).BuildUri(path, query);
        var authorization = JellyfinAuth.AuthorizationHeader(_deviceId, _version, _accessToken);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return request;
    }
}
