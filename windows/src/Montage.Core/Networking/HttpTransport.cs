using System.Net;

namespace Montage.Core.Networking;

public interface INetworkTransport
{
    /// <summary>Returns the body of a 2xx response; otherwise throws <see cref="MediaNetworkException"/>.</summary>
    Task<byte[]> SendAsync(HttpRequestMessage request, long maximumBytes, CancellationToken ct);
}

/// <summary>
/// Persists no cookies, HTTP credentials or artwork. Never forwards tokens to another origin,
/// follows an HTTPS downgrade, or changes the system's certificate validation.
/// </summary>
public sealed class HttpTransport : INetworkTransport, IDisposable
{
    public const long MaximumImageBytes = 16 * 1024 * 1024;
    public const long MaximumJsonBytes = 32 * 1024 * 1024;
    private const int MaximumRedirects = 10;

    private readonly HttpMessageInvoker _client;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _totalTimeout;

    public HttpTransport(TimeSpan? idleTimeout = null, TimeSpan? totalTimeout = null)
        : this(CreateHandler(), idleTimeout, totalTimeout) { }

    internal HttpTransport(HttpMessageHandler handler, TimeSpan? idleTimeout = null, TimeSpan? totalTimeout = null)
    {
        _client = new HttpMessageInvoker(handler);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(15);
        _totalTimeout = totalTimeout ?? TimeSpan.FromSeconds(45);
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        AllowAutoRedirect = false,
        MaxConnectionsPerServer = 4,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        AutomaticDecompression = DecompressionMethods.All,
    };

    public async Task<byte[]> SendAsync(HttpRequestMessage request, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (maximumBytes <= 0) throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
        var origin = request.RequestUri;
        if (origin is null || !origin.IsAbsoluteUri || (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps))
            throw new MediaNetworkException(MediaNetworkError.InvalidUrl);

        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(_totalTimeout);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        try
        {
            var current = request;
            for (var redirects = 0; ; redirects++)
            {
                idle.CancelAfter(_idleTimeout);
                using var response = await _client.SendAsync(current, idle.Token).ConfigureAwait(false);
                if (redirects < MaximumRedirects && RedirectTarget(response, current.RequestUri!) is { } target
                    && AllowsRedirect(origin, target))
                {
                    current = Redirected(current, target, response.StatusCode);
                    continue;
                }
                MediaNetworkException.Check(response);
                return await ReadBodyAsync(response.Content, maximumBytes, idle, _idleTimeout).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The request was canceled.", error, ct);
        }
        catch (OperationCanceledException error)
        {
            throw new MediaNetworkException(MediaNetworkError.Unavailable, innerException: error);
        }
        catch (HttpRequestException error)
        {
            throw new MediaNetworkException(error.HttpRequestError == HttpRequestError.NameResolutionError
                ? MediaNetworkError.NameResolutionFailed : MediaNetworkError.Unavailable, innerException: error);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            throw new MediaNetworkException(MediaNetworkError.Unavailable, innerException: error);
        }
    }

    internal static bool AllowsRedirect(Uri original, Uri target) =>
        original.Scheme == target.Scheme && original.Host == target.Host && original.Port == target.Port;

    private static Uri? RedirectTarget(HttpResponseMessage response, Uri current)
    {
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return null;
        var location = response.Headers.Location;
        if (location is null) return null;
        if (location.IsAbsoluteUri) return location;
        return Uri.TryCreate(current, location, out var target) ? target : null;
    }

    private static HttpRequestMessage Redirected(HttpRequestMessage previous, Uri target, HttpStatusCode status)
    {
        // As browsers and URLSession do: 301/302 turn POST into GET, 303 turns anything but HEAD into GET.
        var toGet = status == HttpStatusCode.SeeOther ? previous.Method != HttpMethod.Head
            : status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found && previous.Method == HttpMethod.Post;
        var next = new HttpRequestMessage(toGet ? HttpMethod.Get : previous.Method, target)
        {
            Content = toGet ? null : previous.Content,
            Version = previous.Version,
        };
        foreach (var header in previous.Headers.NonValidated)
            next.Headers.TryAddWithoutValidation(header.Key, (IEnumerable<string>)header.Value);
        return next;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContent content, long maximumBytes,
        CancellationTokenSource idle, TimeSpan idleTimeout)
    {
        // Content-Length is absent once the handler decompresses, so the loop enforces the cap too.
        if (content.Headers.ContentLength > maximumBytes) throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
        using var stream = await content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            idle.CancelAfter(idleTimeout);
            var count = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            if (count == 0) break;
            if (body.Length + count > maximumBytes) throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
            body.Write(buffer, 0, count);
        }
        idle.Token.ThrowIfCancellationRequested();
        return body.ToArray();
    }

    public void Dispose() => _client.Dispose();
}
