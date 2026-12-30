using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Plex;
using Montage.Core.Providers;
using Montage.Core.Settings;

namespace Montage.Core.Options;

/// <summary>The server requests Options makes. Called on the view model's context.</summary>
public interface IOptionsServices
{
    /// <summary>Opens the browser, then waits for the user to finish signing in. Returns the account token.</summary>
    Task<string> PlexSignInAsync(Func<string, Task> status, CancellationToken ct);
    Task<string> PlexAccountIdAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<PlexServer>> PlexServersAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<MediaLibrary>> LibrariesAsync(ConnectionSnapshot connection, CancellationToken ct);
    Task<JellyfinAuthResult> JellyfinSignInAsync(string serverUrl, string username, string password, CancellationToken ct);
    Task<MediaFilterOptions> FilterOptionsAsync(ConnectionSnapshot connection, IReadOnlyCollection<string> libraryIds,
        CancellationToken ct) => Task.FromResult(new MediaFilterOptions());
}

/// <summary>The identifiers are read only when a request needs them, so opening Options writes nothing.</summary>
public sealed class DefaultOptionsServices(
    INetworkTransport transport, IMediaProviderFactory providers, Func<string> plexClientIdentifier,
    Func<string> jellyfinDeviceId, string version, Action<Uri> openUrl) : IOptionsServices
{
    public async Task<string> PlexSignInAsync(Func<string, Task> status, CancellationToken ct)
    {
        var auth = Plex();
        var pin = await auth.CreatePinAsync(ct);
        ct.ThrowIfCancellationRequested();
        openUrl(auth.AuthUrl(pin));
        await status("Waiting for you to sign in…");
        return await auth.PollForTokenAsync(pin.Id, pin.Code, ct);
    }

    public Task<string> PlexAccountIdAsync(string token, CancellationToken ct) => Plex().FetchAccountIdAsync(token, ct);

    public Task<IReadOnlyList<PlexServer>> PlexServersAsync(string token, CancellationToken ct) =>
        Plex().DiscoverServersAsync(token, ct);

    public Task<IReadOnlyList<MediaLibrary>> LibrariesAsync(ConnectionSnapshot connection, CancellationToken ct) =>
        Task.Run(() => providers.Create(connection).FetchLibrariesAsync(ct), ct);

    public Task<JellyfinAuthResult> JellyfinSignInAsync(string serverUrl, string username, string password,
        CancellationToken ct) =>
        new JellyfinAuth(transport, jellyfinDeviceId(), version).AuthenticateAsync(serverUrl, username, password, ct);

    public Task<MediaFilterOptions> FilterOptionsAsync(ConnectionSnapshot connection,
        IReadOnlyCollection<string> libraryIds, CancellationToken ct) =>
        Task.Run(() => providers.Create(connection).FetchFilterOptionsAsync(libraryIds, ct), ct);

    private PlexAuth Plex() => new(transport, plexClientIdentifier());
}

public interface IOptionsCredentials
{
    /// <summary>Empty when there is no usable secret.</summary>
    Task<string> ReadAsync(string key, CancellationToken ct);
    Task SaveAsync(string key, string value);
    Task ClearAsync(string key);
}

/// <summary>Windows Credential Manager, off the UI thread.</summary>
public sealed class RepositoryOptionsCredentials(CredentialRepository repository) : IOptionsCredentials
{
    public Task<string> ReadAsync(string key, CancellationToken ct) => Task.Run(() => repository.Read(key), ct);
    public Task SaveAsync(string key, string value) => Task.Run(() => repository.Save(key, value));
    public Task ClearAsync(string key) => Task.Run(() => repository.Clear(key));
}

public enum OptionsConnectionKind { Idle, Testing, Connected, Failed }

public sealed record OptionsConnectionState(OptionsConnectionKind Kind, int Libraries = 0, string Error = "")
{
    public static OptionsConnectionState Idle { get; } = new(OptionsConnectionKind.Idle);
    public static OptionsConnectionState Testing { get; } = new(OptionsConnectionKind.Testing);
    public static OptionsConnectionState Connected(int libraries) => new(OptionsConnectionKind.Connected, libraries);
    public static OptionsConnectionState Failed(string error) => new(OptionsConnectionKind.Failed, Error: error);

    public string Message => Kind switch
    {
        OptionsConnectionKind.Idle => "Ready to test connection",
        OptionsConnectionKind.Testing => "Loading libraries…",
        OptionsConnectionKind.Connected => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Connected · {Libraries} {(Libraries == 1 ? "library" : "libraries")}"),
        _ => Error,
    };
}
