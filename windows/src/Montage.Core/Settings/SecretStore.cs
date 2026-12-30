using System.Globalization;

namespace Montage.Core.Settings;

/// <summary>Token storage (Windows Credential Manager). Failures throw <see cref="CredentialStorageException"/>.</summary>
public interface ISecretStore
{
    /// <summary>Null when no secret is stored.</summary>
    string? Read(string key);
    /// <summary>An empty value removes the secret.</summary>
    void Write(string key, string value);
    /// <summary>Removing a missing secret succeeds.</summary>
    void Remove(string key);
}

public enum CredentialOperation { Read, Save, Remove, Verify }

public sealed class CredentialStorageException(CredentialOperation operation, int status, Exception? innerException = null)
    : Exception(string.Create(CultureInfo.InvariantCulture,
        $"Windows could not {operation.ToString().ToLowerInvariant()} credentials (Credential Manager error {status}). Your credentials were not copied into settings."),
        innerException)
{
    public CredentialOperation Operation { get; } = operation;
    public int Status { get; } = status;
}

public static class CredentialKeys
{
    public const string PlexToken = "PlexToken";
    public const string PlexAuthToken = "PlexAuthToken";
    public const string JellyfinAccessToken = "JellyfinAccessToken";
}
