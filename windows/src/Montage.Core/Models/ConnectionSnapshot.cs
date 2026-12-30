namespace Montage.Core.Models;

/// <summary>Everything needed to build a provider. Holds a token: never persist or log it.</summary>
public sealed record ConnectionSnapshot
{
    public ConnectionSnapshot(ProviderType provider, string serverUrl, string token, string userId, string accountId,
        string serverId = "", IReadOnlyList<string>? fallbackUrls = null, LocalFolderReference? localFolder = null)
    {
        Provider = provider;
        ServerUrl = serverUrl;
        Token = token;
        UserId = userId;
        AccountId = accountId;
        ServerId = serverId;
        FallbackUrls = ValueEquality.Copy(fallbackUrls) ?? [];
        LocalFolder = localFolder;
    }

    public ProviderType Provider { get; }
    public string ServerUrl { get; }
    public string Token { get; }
    public string UserId { get; }
    public string AccountId { get; }
    public string ServerId { get; }
    public IReadOnlyList<string> FallbackUrls { get; }
    public LocalFolderReference? LocalFolder { get; }
    public ConnectionProfile Profile => new(Provider, ServerUrl, AccountId, ServerId);

    public bool Equals(ConnectionSnapshot? other) =>
        other is not null && Provider == other.Provider && ServerUrl == other.ServerUrl && Token == other.Token
        && UserId == other.UserId && AccountId == other.AccountId && ServerId == other.ServerId
        && ValueEquality.Sequence(FallbackUrls, other.FallbackUrls) && LocalFolder == other.LocalFolder;

    public override int GetHashCode() => HashCode.Combine(Provider, ServerUrl, UserId, AccountId, ServerId, LocalFolder);

    // The generated record text would include the token and server address.
    public override string ToString() => $"ConnectionSnapshot({Provider})";
}
