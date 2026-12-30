namespace Montage.Core.Plex;

/// <summary>A discovered Plex server with its access token.</summary>
public sealed record PlexServer
{
    public PlexServer(string name, string uri, string token, bool isLocal, string? id = null,
        IReadOnlyList<PlexConnection>? connections = null)
    {
        Name = name;
        Uri = uri;
        Token = token;
        IsLocal = isLocal;
        Id = id ?? uri;
        Connections = connections ?? [];
    }

    public string Name { get; }
    public string Uri { get; }
    public string Token { get; }
    public bool IsLocal { get; }
    public string Id { get; }
    public IReadOnlyList<PlexConnection> Connections { get; }

    // The generated record text would include the token and server address.
    public override string ToString() => "PlexServer";
}
