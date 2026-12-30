using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Montage.Core.Networking;
using Montage.Core.Providers;

namespace Montage.Core.Plex;

/// <summary>One advertised address of a Plex server.</summary>
public sealed record PlexConnection(string Uri, bool Local, string? Protocol, string? Address = null,
    int? Port = null, bool? Relay = null)
{
    /// <summary>
    /// <c>includeHttps=1</c> can return only a plex.direct URI. Plex separately advertises the
    /// underlying address and port for direct LAN access. This is an explicit HTTP choice, never
    /// a replacement for the HTTPS URI.
    /// </summary>
    public PlexConnection? DirectLanConnection
    {
        get
        {
            if (!Local || Relay == true || Address is null || Port is not { } port || port is < 1 or > 65535
                || !IsPrivateLanAddress(Address) || !ServerEndpoint.TryParse(Uri, out var endpoint)
                || endpoint.Url.Port != port) return null;
            var authority = endpoint.CanonicalUrl[(endpoint.Url.Scheme.Length + 3)..];
            if (authority.Contains('/')) return null;
            var host = authority.StartsWith('[') ? authority[..(authority.IndexOf(']') + 1)] : authority.Split(':')[0];
            var address = Address.ToLowerInvariant();
            if (!host.EndsWith(".plex.direct", StringComparison.Ordinal) && host != address && host != $"[{address}]") return null;
            var literal = Address.Contains(':') ? $"[{Address}]" : Address;
            return ServerEndpoint.TryParse($"http://{literal}:{port.ToString(CultureInfo.InvariantCulture)}", out var direct)
                ? new PlexConnection(direct.CanonicalUrl, true, "http", Address, port, false) : null;
        }
    }

    private static bool IsPrivateLanAddress(string address)
    {
        if (!address.Contains(':'))
            return Ipv4(address) is { } b
                && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254));
        // IPAddress also accepts brackets, zone identifiers and shorthand IPv4 tails.
        if (address.Any(c => !char.IsAsciiHexDigit(c) && c is not (':' or '.'))) return false;
        if (address.Contains('.') && Ipv4(address[(address.LastIndexOf(':') + 1)..]) is null) return false;
        // Unique-local only. Link-local IPv6 needs an interface identifier, which Plex does not establish.
        return IPAddress.TryParse(address, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6
            && (parsed.GetAddressBytes()[0] & 0xfe) == 0xfc;
    }

    // Exactly four decimal parts; IPAddress.TryParse also takes "10.1", hexadecimal and octal.
    private static byte[]? Ipv4(string address)
    {
        var parts = address.Split('.');
        if (parts.Length != 4) return null;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            if (parts[i].Length is 0 or > 3 || (parts[i].Length > 1 && parts[i][0] == '0')
                || !byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i])) return null;
        }
        return bytes;
    }

    internal static PlexConnection Read(JsonElement value) => new(
        ServerJson.String(value, "uri"), ServerJson.Required(value, "local").GetBoolean(),
        ServerJson.OptionalString(value, "protocol"), ServerJson.OptionalString(value, "address"),
        ServerJson.OptionalInt32(value, "port"), ServerJson.OptionalBool(value, "relay"));
}
