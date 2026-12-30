using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Montage.Core.Networking;

namespace Montage.Core.Models;

/// <summary>
/// Library choices and cache ownership follow the physical server and account, even when
/// discovery chooses a different advertised endpoint. Equality is by <see cref="Namespace"/>.
/// </summary>
public sealed record ConnectionProfile
{
    public ConnectionProfile(ProviderType provider, string serverUrl, string accountId, string serverId = "")
    {
        Provider = provider;
        ServerUrl = ServerEndpoint.TryParse(serverUrl, out var endpoint) ? endpoint.CanonicalUrl : serverUrl.Trim();
        AccountId = accountId;
        ServerId = serverId;
    }

    public ProviderType Provider { get; }
    public string ServerUrl { get; }
    public string AccountId { get; }
    public string ServerId { get; }

    [JsonIgnore]
    public string Namespace
    {
        get
        {
            var provider = Provider.ToString().ToLowerInvariant();
            var identity = $"{provider}|{(ServerId.Length == 0 ? ServerUrl : ServerId)}|{AccountId}";
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
    }

    public bool Equals(ConnectionProfile? other) => other is not null && Namespace == other.Namespace;

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Namespace);
}
