using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Montage.Core.Networking;

/// <summary>
/// A validated origin plus an optional reverse-proxy base path. Only the scheme and host are
/// case-insensitive: <c>/Jellyfin</c> and <c>/jellyfin</c> may be different routes.
/// </summary>
public sealed partial class ServerEndpoint : IEquatable<ServerEndpoint>
{
    // System.Uri would unescape and remove dot segments; everything here is escaped by hand instead.
    private static readonly UriCreationOptions Verbatim = new() { DangerousDisablePathAndQueryCanonicalization = true };
    private const string PathCharacters = "-._~!$&'()*+,;=:@/";

    private ServerEndpoint(Uri url, string canonical)
    {
        Url = url;
        CanonicalUrl = canonical;
    }

    public Uri Url { get; }
    public string CanonicalUrl { get; }
    public bool IsSecure => Url.Scheme == Uri.UriSchemeHttps;

    public static ServerEndpoint Parse(string text) =>
        TryParse(text, out var endpoint) ? endpoint : throw new MediaNetworkException(MediaNetworkError.InvalidUrl);

    public static bool TryParse(string? text, [NotNullWhen(true)] out ServerEndpoint? endpoint)
    {
        endpoint = null;
        var match = AbsoluteUrl().Match((text ?? "").Trim());
        if (!match.Success) return false;
        var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
        var host = match.Groups["host"].Value.ToLowerInvariant();
        if (!IsValidHost(host)) return false;
        var authority = host;
        if (match.Groups["port"] is { Success: true, Length: > 0 } portText)
        {
            if (!int.TryParse(portText.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is < 1 or > 65535) return false;
            authority += ":" + port.ToString(CultureInfo.InvariantCulture);
        }
        var path = EscapePath(match.Groups["path"].Value).TrimEnd('/');
        var canonical = $"{scheme}://{authority}{path}";
        if (!Uri.TryCreate(canonical, Verbatim, out var url)) return false;
        endpoint = new ServerEndpoint(url, canonical);
        return true;
    }

    /// <summary>
    /// Appends a server-relative path, which may carry its own query. Absolute and
    /// scheme-relative paths are rejected.
    /// </summary>
    public Uri BuildUri(string path, IEnumerable<KeyValuePair<string, string?>>? query = null)
    {
        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('#') || SchemePrefix().IsMatch(path))
            throw new MediaNetworkException(MediaNetworkError.InvalidUrl);
        var question = path.IndexOf('?');
        var relative = question < 0 ? path : path[..question];
        var items = new List<KeyValuePair<string, string?>>();
        if (question >= 0)
        {
            foreach (var part in path[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = part.IndexOf('=');
                items.Add(equals < 0
                    ? new(Uri.UnescapeDataString(part), null)
                    : new(Uri.UnescapeDataString(part[..equals]), Uri.UnescapeDataString(part[(equals + 1)..])));
            }
        }
        if (query is not null) items.AddRange(query);

        var result = new StringBuilder(CanonicalUrl).Append('/').Append(EscapePath(relative).TrimStart('/'));
        var separator = '?';
        foreach (var (name, value) in items)
        {
            result.Append(separator).Append(Uri.EscapeDataString(name));
            if (value is not null) result.Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return Uri.TryCreate(result.ToString(), Verbatim, out var url)
            ? url : throw new MediaNetworkException(MediaNetworkError.InvalidUrl);
    }

    /// <summary>Escapes a value for use as one path segment.</summary>
    public static string PathComponent(string value) => Uri.EscapeDataString(value);

    private static bool IsValidHost(string host)
    {
        if (host.StartsWith('['))
            return host.EndsWith(']') && IPAddress.TryParse(host[1..^1], out var address)
                && address.AddressFamily == AddressFamily.InterNetworkV6 && !host.Contains('%');
        return host.Length > 0 && !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "<>\"\\^`{|}[]@:%".Contains(c));
    }

    // Keeps valid characters and existing %XX escapes, and encodes everything else as UTF-8.
    private static string EscapePath(string path)
    {
        var result = new StringBuilder(path.Length);
        Span<byte> utf8 = stackalloc byte[4];
        for (var i = 0; i < path.Length;)
        {
            var c = path[i];
            if (char.IsAsciiLetterOrDigit(c) || PathCharacters.Contains(c)
                || (c == '%' && i + 2 < path.Length && char.IsAsciiHexDigit(path[i + 1]) && char.IsAsciiHexDigit(path[i + 2])))
            {
                result.Append(c);
                i++;
                continue;
            }
            Rune.DecodeFromUtf16(path.AsSpan(i), out var rune, out var used);
            var length = rune.EncodeToUtf8(utf8);
            foreach (var b in utf8[..length]) result.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            i += used;
        }
        return result.ToString();
    }

    public bool Equals(ServerEndpoint? other) => other is not null && CanonicalUrl == other.CanonicalUrl;
    public override bool Equals(object? obj) => Equals(obj as ServerEndpoint);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(CanonicalUrl);
    public override string ToString() => CanonicalUrl;

    // User info, a query and a fragment cannot match.
    [GeneratedRegex(@"\A(?<scheme>[Hh][Tt][Tt][Pp][Ss]?)://(?<host>\[[^\]/?#@]*\]|[^:/?#@\[\]]*)(?::(?<port>[0-9]*))?(?<path>/[^?#]*)?\z")]
    private static partial Regex AbsoluteUrl();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9+.\-]*:")]
    private static partial Regex SchemePrefix();
}
