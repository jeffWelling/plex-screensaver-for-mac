using System.Net.Http.Headers;
using System.Text.Json;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Jellyfin;

/// <summary>Username and password sign-in.</summary>
public sealed class JellyfinAuth
{
    private readonly INetworkTransport _transport;
    private readonly string _deviceId;
    private readonly string _version;

    public JellyfinAuth(INetworkTransport transport, string deviceId, string version)
    {
        _transport = transport;
        _deviceId = deviceId;
        _version = version;
    }

    public static string AuthorizationHeader(string deviceId, string version, string? token = null)
    {
        var value = $"MediaBrowser Client=\"Montage\", Device=\"Windows PC\", DeviceId=\"{Credential.Validate(deviceId)}\", Version=\"{Credential.Validate(version)}\"";
        return token is null ? value : $"{value}, Token=\"{Credential.Validate(token)}\"";
    }

    /// <summary>The password is sent only for this request and never persisted.</summary>
    public async Task<JellyfinAuthResult> AuthenticateAsync(string serverUrl, string username, string password,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            ServerEndpoint.Parse(serverUrl).BuildUri("/Users/AuthenticateByName"));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", AuthorizationHeader(_deviceId, _version));
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, string> { ["Username"] = username, ["Pw"] = password }));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var data = await _transport.SendAsync(request, HttpTransport.MaximumJsonBytes, ct).ConfigureAwait(false);
        var result = ServerJson.Decode(data, JellyfinAuthResult.Read);
        Credential.Validate(result.AccessToken);
        if (result.UserId.Length == 0) throw new MediaNetworkException(MediaNetworkError.InvalidResponse);
        return result;
    }
}
