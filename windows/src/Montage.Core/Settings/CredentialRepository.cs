namespace Montage.Core.Settings;

/// <summary>
/// Logout tombstones are written before deletion. A failed deletion must never resurrect a
/// token, and a failed replacement must never reactivate an old one. Calls block; use
/// <c>Task.Run</c> from the UI thread.
/// </summary>
public sealed class CredentialRepository(SettingsStore settings, ISecretStore secrets)
{
    private const int InvalidData = 13; // ERROR_INVALID_DATA

    /// <summary>Empty when there is no usable secret.</summary>
    public string Read(string key) => settings.IsCredentialDisabled(key) ? "" : secrets.Read(key) ?? "";

    public void Save(string key, string value)
    {
        if (value.Length == 0) { Clear(key); return; }
        settings.SetCredentialDisabled(key, true);
        secrets.Write(key, value);
        if (secrets.Read(key) != value) throw new CredentialStorageException(CredentialOperation.Verify, InvalidData);
        settings.SetCredentialDisabled(key, false);
    }

    public void Clear(string key)
    {
        settings.SetCredentialDisabled(key, true);
        secrets.Remove(key);
    }
}
