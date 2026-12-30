using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Plex;

public enum PlexAuthError { InvalidUrl, PinCreationFailed, Timeout, ServerDiscoveryFailed }

public sealed class PlexAuthException(PlexAuthError error) : Exception(error switch
{
    PlexAuthError.InvalidUrl => "Invalid URL",
    PlexAuthError.PinCreationFailed => "Failed to create authentication PIN",
    PlexAuthError.Timeout => "Authentication timed out — please try again",
    _ => "Failed to discover Plex servers",
})
{
    public PlexAuthError Error { get; } = error;
}

/// <summary>
/// PIN-based sign-in: creates a PIN, gives the browser address for it, polls for the token, then
/// discovers the account's servers.
/// </summary>
public sealed class PlexAuth
{
    private const string ProductName = "Montage";
    private static readonly TimeSpan MaximumPollingTimeout = TimeSpan.FromSeconds(120);
    private static readonly ServerEndpoint PlexTv = ServerEndpoint.Parse("https://plex.tv");

    private readonly INetworkTransport _transport;
    private readonly string _clientIdentifier;
    private readonly TimeSpan _pollingTimeout;
    private readonly TimeSpan _pollingInterval;

    public PlexAuth(INetworkTransport transport, string clientIdentifier, TimeSpan? pollingTimeout = null,
        TimeSpan? pollingInterval = null)
    {
        _transport = transport;
        _clientIdentifier = clientIdentifier;
        var minimum = TimeSpan.FromMilliseconds(1);
        var timeout = pollingTimeout ?? MaximumPollingTimeout;
        _pollingTimeout = timeout < minimum ? minimum : timeout > MaximumPollingTimeout ? MaximumPollingTimeout : timeout;
        var interval = pollingInterval ?? TimeSpan.FromSeconds(1);
        _pollingInterval = interval < minimum ? minimum : interval;
    }

    public async Task<PlexPin> CreatePinAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "/api/v2/pins", [new("strong", "true")]);
        request.Headers.TryAddWithoutValidation("X-Plex-Product", ProductName);
        var data = await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
        return ServerJson.Decode(data, PlexPin.Read);
    }

    /// <summary>The address to open in the browser. Plex reads the parameters from the fragment.</summary>
    public Uri AuthUrl(PlexPin pin) => new("https://app.plex.tv/auth#?"
        + $"clientID={Uri.EscapeDataString(_clientIdentifier)}&code={Uri.EscapeDataString(pin.Code)}"
        + $"&{Uri.EscapeDataString("context[device][product]")}={ProductName}");

    /// <summary>Returns once the user completes sign-in; throws <see cref="PlexAuthException"/> at the deadline.</summary>
    public async Task<string> PollForTokenAsync(long pinId, string code, CancellationToken ct, int maxAttempts = 120)
    {
        ct.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_pollingTimeout);
        try
        {
            // WaitAsync holds the deadline even against a request that ignores cancellation.
            return await PollUntilClaimedAsync(pinId, code, maxAttempts, started, deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new PlexAuthException(PlexAuthError.Timeout);
        }
    }

    private async Task<string> PollUntilClaimedAsync(long pinId, string code, int maxAttempts, long started,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < Math.Clamp(maxAttempts, 0, 120); attempt++)
        {
            // Elapsed time includes a system sleep, which the cancellation timer may not.
            if (Stopwatch.GetElapsedTime(started) >= _pollingTimeout) throw new PlexAuthException(PlexAuthError.Timeout);
            ct.ThrowIfCancellationRequested();
            await Task.Delay(_pollingInterval, ct).ConfigureAwait(false);

            using var request = Request(HttpMethod.Get, $"/api/v2/pins/{pinId.ToString(CultureInfo.InvariantCulture)}");
            request.Headers.TryAddWithoutValidation("code", Credential.Validate(code));
            byte[] data;
            try
            {
                data = await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
            }
            catch (MediaNetworkException error)
                when (error.Error is MediaNetworkError.Unavailable or MediaNetworkError.NameResolutionFailed)
            {
                continue;
            }
            catch (MediaNetworkException error) when (error.Error == MediaNetworkError.MissingArtwork)
            {
                throw new PlexAuthException(PlexAuthError.Timeout); // the PIN has expired
            }
            catch (MediaNetworkException error) when (error.Error == MediaNetworkError.Throttled)
            {
                var wait = error.RetryAfter ?? TimeSpan.FromSeconds(2);
                await Task.Delay(wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait, ct).ConfigureAwait(false);
                continue;
            }
            if (ServerJson.Decode(data, PlexPin.Read).AuthToken is { Length: > 0 } token) return token;
        }
        throw new PlexAuthException(PlexAuthError.Timeout);
    }

    /// <summary>The signed-in account, independently of its rotating token.</summary>
    public async Task<string> FetchAccountIdAsync(string authToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = Request(HttpMethod.Get, "/api/v2/user");
        request.Headers.TryAddWithoutValidation("X-Plex-Product", ProductName);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Credential.Validate(authToken));
        var data = await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ServerJson.Decode(data, AccountId);
    }

    // Only the nonsecret identifier is read. It may be a number or a string of digits.
    private static string AccountId(JsonElement root)
    {
        var value = ServerJson.Required(root, "id");
        ulong id = 0;
        if (value.ValueKind == JsonValueKind.String)
            _ = ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id);
        else if (value.ValueKind == JsonValueKind.Number)
            _ = value.TryGetUInt64(out id);
        return id > 0 ? id.ToString(CultureInfo.InvariantCulture)
            : throw new MediaNetworkException(MediaNetworkError.InvalidResponse);
    }

    /// <summary>Owned and shared Plex Media Servers available to the account.</summary>
    public async Task<IReadOnlyList<PlexServer>> DiscoverServersAsync(string authToken, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "/api/v2/resources", [new("includeHttps", "1"), new("includeRelay", "0")]);
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Credential.Validate(authToken));
        var data = await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
        var resources = ServerJson.Decode(data, root => ServerJson.Array(root, PlexResource.Read));

        var servers = new List<PlexServer>();
        foreach (var resource in resources.Where(r => r.Provides.Split(',').Contains("server")))
        {
            ct.ThrowIfCancellationRequested();
            var token = Credential.Validate(resource.AccessToken ?? authToken);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var directLan = resource.HttpsRequired == true ? []
                : resource.Connections.Select(c => c.DirectLanConnection).OfType<PlexConnection>();
            // Keep every advertised endpoint for explicit selection, including HTTP LAN addresses
            // when a remote HTTPS connection also exists.
            var ranked = resource.Connections.Concat(directLan)
                .Where(c => ServerEndpoint.TryParse(c.Uri, out var endpoint) && seen.Add(endpoint.CanonicalUrl))
                .OrderByDescending(c => c.Local)
                .ThenByDescending(IsSecure)
                .ThenBy(c => c.Uri, StringComparer.Ordinal)
                .ToList();
            var secure = ranked.Where(IsSecure).ToList();
            // Prefer HTTPS automatically and never send credentials to HTTP during discovery.
            // HTTP choices use the Options warning.
            if ((secure.FirstOrDefault() ?? ranked.FirstOrDefault()) is not { } first) continue;
            var reachable = secure.Count == 0 ? null
                : await ReachableConnectionAsync(secure.Take(4).ToList(), token, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var selected = reachable ?? first;
            servers.Add(new PlexServer(resource.Name, selected.Uri, token, selected.Local, resource.ClientIdentifier, ranked));
        }
        return servers;
    }

    private static bool IsSecure(PlexConnection connection) =>
        ServerEndpoint.TryParse(connection.Uri, out var endpoint) && endpoint.IsSecure;

    /// <summary>Probes together; the best-ranked one that answers wins, not the fastest.</summary>
    private async Task<PlexConnection?> ReachableConnectionAsync(IReadOnlyList<PlexConnection> connections,
        string token, CancellationToken ct)
    {
        var probes = await Task.WhenAll(connections.Select(async connection =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    ServerEndpoint.Parse(connection.Uri).BuildUri("/identity"));
                request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
                await _transport.SendAsync(request, 64 * 1024, timeout.Token).ConfigureAwait(false);
                return connection;
            }
            catch (Exception error) when (error is MediaNetworkException or OperationCanceledException)
            {
                return null;
            }
        })).ConfigureAwait(false);
        return probes.FirstOrDefault(c => c is not null);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, KeyValuePair<string, string?>[]? query = null)
    {
        var request = new HttpRequestMessage(method, PlexTv.BuildUri(path, query));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", _clientIdentifier);
        return request;
    }
}
