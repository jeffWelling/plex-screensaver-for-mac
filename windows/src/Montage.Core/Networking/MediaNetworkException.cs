using System.Globalization;

namespace Montage.Core.Networking;

public enum MediaNetworkError
{
    InvalidUrl, InvalidCredential, AuthenticationRequired, MissingArtwork, Throttled, Unavailable,
    NameResolutionFailed, HttpError, InvalidResponse, InvalidImageData, OversizedPayload,
}

/// <summary>Errors keep recovery decisions independent of Plex/Jellyfin wording.</summary>
public sealed class MediaNetworkException : Exception
{
    public MediaNetworkException(MediaNetworkError error, TimeSpan? retryAfter = null, int? statusCode = null,
        Exception? innerException = null) : base(Describe(error, statusCode), innerException)
    {
        Error = error;
        RetryAfter = retryAfter;
        StatusCode = statusCode;
    }

    public MediaNetworkError Error { get; }
    public TimeSpan? RetryAfter { get; }
    public int? StatusCode { get; }

    /// <summary>Throws the typed error for any non-2xx response.</summary>
    public static void Check(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        switch (status)
        {
            case >= 200 and <= 299: return;
            case 401 or 403: throw new MediaNetworkException(MediaNetworkError.AuthenticationRequired, statusCode: status);
            case 404 or 410: throw new MediaNetworkException(MediaNetworkError.MissingArtwork, statusCode: status);
            case 429: throw new MediaNetworkException(MediaNetworkError.Throttled, ParseRetryAfter(response), status);
            case >= 500 and <= 599: throw new MediaNetworkException(MediaNetworkError.Unavailable, statusCode: status);
            default: throw new MediaNetworkException(MediaNetworkError.HttpError, statusCode: status);
        }
    }

    // Seconds only, as on macOS; an HTTP date is ignored.
    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("Retry-After", out var values)) return null;
        if (!double.TryParse(values.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds)) return null;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
    }

    private static string Describe(MediaNetworkError error, int? status) => error switch
    {
        MediaNetworkError.InvalidUrl => "Enter a valid http:// or https:// server URL without credentials, a query, or a fragment.",
        MediaNetworkError.InvalidCredential => "The saved credential is invalid. Please sign in again.",
        MediaNetworkError.AuthenticationRequired => "Your media server rejected the credential. Please sign in again.",
        MediaNetworkError.MissingArtwork => "This artwork is no longer available.",
        MediaNetworkError.Throttled => "The media server is busy. Montage will retry shortly.",
        MediaNetworkError.Unavailable => "The media server is currently unreachable.",
        MediaNetworkError.NameResolutionFailed => "The server hostname could not be resolved. For Plex on your LAN, choose a direct IP connection in Change server.",
        MediaNetworkError.HttpError => string.Create(CultureInfo.InvariantCulture, $"The media server returned HTTP {status}."),
        MediaNetworkError.InvalidResponse => "The media server returned an unexpected response.",
        MediaNetworkError.InvalidImageData => "The media server returned invalid artwork.",
        _ => "The media server response exceeds Montage's size limit.",
    };
}
