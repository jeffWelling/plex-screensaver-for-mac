using Montage.Core.Models;

namespace Montage.Core.Settings;

public static class ConnectionSnapshotLoading
{
    public static Task<ConnectionSnapshot> LoadConnectionSnapshotAsync(this SettingsStore settings,
        CredentialRepository credentials, CancellationToken ct) =>
        settings.LoadConnectionSnapshotAsync((key, token) => Task.Run(() => credentials.Read(key), token), ct);

    /// <summary>
    /// Throws <see cref="OperationCanceledException"/> if the connection changes while the token
    /// is being read, so a token is never paired with another server.
    /// </summary>
    public static async Task<ConnectionSnapshot> LoadConnectionSnapshotAsync(this SettingsStore settings,
        Func<string, CancellationToken, Task<string>> readCredential, CancellationToken ct)
    {
        settings.Reload();
        var profile = settings.ConnectionProfile;
        var folder = profile.Provider == ProviderType.Local ? settings.LocalFolder : null;
        var token = profile.Provider == ProviderType.Local ? "" : await readCredential(
            profile.Provider == ProviderType.Plex ? CredentialKeys.PlexToken : CredentialKeys.JellyfinAccessToken, ct);
        ct.ThrowIfCancellationRequested();
        settings.Reload();
        var current = settings.ConnectionProfile;
        if (current != profile || current.ServerUrl != profile.ServerUrl
            || (profile.Provider == ProviderType.Local && settings.LocalFolder != folder))
            throw new OperationCanceledException("The connection changed while it was being loaded.");
        return new ConnectionSnapshot(profile.Provider, profile.ServerUrl, token,
            profile.Provider == ProviderType.Jellyfin ? profile.AccountId : "", profile.AccountId, profile.ServerId,
            profile.Provider == ProviderType.Plex ? settings.PlexFallbackUrls : null, folder);
    }
}
