using System.IO.Compression;
using System.Net;
using System.Text;
using Montage.Core.Networking;
using Xunit;

namespace Montage.Core.Tests;

public class TransportTests
{
    private static readonly byte[] Ok = "ok"u8.ToArray();

    private static HttpRequestMessage Get(string url) => new(HttpMethod.Get, url);

    private static async Task<MediaNetworkException> Fails(Task task) => await Assert.ThrowsAsync<MediaNetworkException>(() => task);

    [Theory]
    [InlineData(401, MediaNetworkError.AuthenticationRequired)]
    [InlineData(403, MediaNetworkError.AuthenticationRequired)]
    [InlineData(404, MediaNetworkError.MissingArtwork)]
    [InlineData(410, MediaNetworkError.MissingArtwork)]
    [InlineData(500, MediaNetworkError.Unavailable)]
    [InlineData(302, MediaNetworkError.HttpError)]
    [InlineData(418, MediaNetworkError.HttpError)]
    public async Task TypedStatusErrors(int status, MediaNetworkError expected)
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, $"{status} X", []));
        using var transport = new HttpTransport();
        var error = await Fails(transport.SendAsync(Get(server.Origin), 10, default));
        Assert.Equal(expected, error.Error);
        Assert.Equal(status, error.StatusCode);
    }

    [Theory]
    [InlineData("900", 300.0)]
    [InlineData("0", 1.0)]
    [InlineData("12.5", 12.5)]
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT", null)]
    public async Task RetryAfterIsBounded(string header, double? seconds)
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "429 Busy", [], "Retry-After: " + header));
        using var transport = new HttpTransport();
        var error = await Fails(transport.SendAsync(Get(server.Origin), 10, default));
        Assert.Equal(MediaNetworkError.Throttled, error.Error);
        Assert.Equal(seconds, error.RetryAfter?.TotalSeconds);
    }

    [Fact]
    public void BoundedCookielessHandlerAndRedirectPolicy()
    {
        using var handler = HttpTransport.CreateHandler();
        Assert.False(handler.UseCookies);
        Assert.Null(handler.Credentials);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(4, handler.MaxConnectionsPerServer);
        Assert.Equal(TimeSpan.FromSeconds(15), handler.ConnectTimeout);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        var origin = new Uri("https://host:443/a");
        Assert.True(HttpTransport.AllowsRedirect(origin, new Uri("https://host/b")));
        Assert.False(HttpTransport.AllowsRedirect(origin, new Uri("http://host:443/b")));
        Assert.False(HttpTransport.AllowsRedirect(origin, new Uri("https://other:443/b")));
        Assert.False(HttpTransport.AllowsRedirect(origin, new Uri("https://host:444/b")));
    }

    [Fact]
    public async Task SendsTheBuiltTargetUnchanged()
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "200 OK", Ok));
        using var transport = new HttpTransport();
        var url = ServerEndpoint.Parse(server.Origin + "/Base").BuildUri("/a/%2E%2E/%41?x=%2B", [new("y", "a+b c")]);
        Assert.Equal(Ok, await transport.SendAsync(new(HttpMethod.Get, url), 10, default));
        Assert.Equal("/Base/a/%2E%2E/%41?x=%2B&y=a%2Bb%20c", server.Requests.Single().Target);
    }

    [Theory]
    [InlineData("/next")]
    [InlineData("absolute")]
    public async Task FollowsSameOriginRedirectsWithHeaders(string kind)
    {
        LoopbackServer? self = null;
        using var server = new LoopbackServer((request, stream, _) => request.Target == "/start"
            ? LoopbackServer.Respond(stream, "302 Found", [], "Location: " + (kind == "absolute" ? self!.Origin + "/next" : kind))
            : LoopbackServer.Respond(stream, "200 OK", Ok));
        self = server;
        using var transport = new HttpTransport();
        var request = new HttpRequestMessage(HttpMethod.Get, ServerEndpoint.Parse(server.Origin).BuildUri("/start"));
        request.Headers.Add("X-Plex-Token", "token");
        Assert.Equal(Ok, await transport.SendAsync(request, 10, default));
        Assert.Equal(["/start", "/next"], server.Requests.Select(r => r.Target));
        Assert.Contains("X-Plex-Token: token", server.Requests[1].Head);
    }

    [Theory]
    [InlineData("307 Temporary Redirect", "POST", "{}")]
    [InlineData("302 Found", "GET", "")]
    public async Task RedirectedPostFollowsStatusRules(string status, string method, string body)
    {
        using var server = new LoopbackServer((request, stream, _) => request.Target == "/start"
            ? LoopbackServer.Respond(stream, status, [], "Location: /next")
            : LoopbackServer.Respond(stream, "200 OK", Ok));
        using var transport = new HttpTransport();
        var request = new HttpRequestMessage(HttpMethod.Post, server.Origin + "/start") { Content = new StringContent("{}") };
        await transport.SendAsync(request, 10, default);
        Assert.StartsWith(method + " /next", server.Requests[1].Line);
        Assert.Equal(body, server.Requests[1].Body);
    }

    [Fact]
    public async Task NeverFollowsAnotherOrigin()
    {
        using var other = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "200 OK", Ok));
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "302 Found", [], "Location: " + other.Origin + "/x"));
        using var transport = new HttpTransport();
        var error = await Fails(transport.SendAsync(Get(server.Origin), 10, default));
        Assert.Equal((MediaNetworkError.HttpError, 302), (error.Error, error.StatusCode));
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task StopsAfterTenRedirects()
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "302 Found", [], "Location: /again"));
        using var transport = new HttpTransport();
        Assert.Equal(MediaNetworkError.HttpError, (await Fails(transport.SendAsync(Get(server.Origin), 10, default))).Error);
        Assert.Equal(11, server.Requests.Count);
    }

    [Fact]
    public async Task EnforcesTheByteCap()
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "200 OK", new byte[11]));
        using var transport = new HttpTransport();
        Assert.Equal(11, (await transport.SendAsync(Get(server.Origin), 11, default)).Length);
        Assert.Equal(MediaNetworkError.OversizedPayload, (await Fails(transport.SendAsync(Get(server.Origin), 10, default))).Error);
        Assert.Equal(MediaNetworkError.OversizedPayload, (await Fails(transport.SendAsync(Get(server.Origin), 0, default))).Error);
    }

    [Fact]
    public async Task CapAppliesAfterDecompression()
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(new byte[100_000]);
        var body = compressed.ToArray();
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "200 OK", body, "Content-Encoding: gzip"));
        using var transport = new HttpTransport();
        Assert.True(body.Length < 1000);
        Assert.Equal(MediaNetworkError.OversizedPayload, (await Fails(transport.SendAsync(Get(server.Origin), 1000, default))).Error);
        Assert.Equal(100_000, (await transport.SendAsync(Get(server.Origin), 100_000, default)).Length);
    }

    [Fact]
    public async Task DoesNotKeepCookies()
    {
        using var server = new LoopbackServer((_, stream, _) => LoopbackServer.Respond(stream, "200 OK", Ok, "Set-Cookie: a=b"));
        using var transport = new HttpTransport();
        await transport.SendAsync(Get(server.Origin), 10, default);
        await transport.SendAsync(Get(server.Origin), 10, default);
        Assert.DoesNotContain("Cookie:", server.Requests[1].Head);
    }

    private static LoopbackServer Stalled(TaskCompletionSource? received = null) => new(async (_, stream, stop) =>
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nx"), stop);
        received?.TrySetResult();
        await Task.Delay(Timeout.Infinite, stop);
    });

    [Fact]
    public async Task IdleReadTimeoutIsUnavailable()
    {
        using var server = Stalled();
        using var transport = new HttpTransport(idleTimeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal(MediaNetworkError.Unavailable, (await Fails(transport.SendAsync(Get(server.Origin), 1000, default))).Error);
    }

    [Fact]
    public async Task TotalTimeoutIsUnavailable()
    {
        using var server = Stalled();
        using var transport = new HttpTransport(totalTimeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal(MediaNetworkError.Unavailable, (await Fails(transport.SendAsync(Get(server.Origin), 1000, default))).Error);
    }

    [Fact]
    public async Task UserCancellationStaysCancellation()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = Stalled(received);
        using var transport = new HttpTransport();
        using var cancel = new CancellationTokenSource();
        var pending = transport.SendAsync(Get(server.Origin), 1000, cancel.Token);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(Get(server.Origin), 1000, cancel.Token));
    }

    [Fact]
    public async Task TruncatedBodyAndRefusedConnectionAreUnavailable()
    {
        using var server = new LoopbackServer((_, stream, _) =>
            stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nx"u8.ToArray()).AsTask());
        using var transport = new HttpTransport();
        Assert.Equal(MediaNetworkError.Unavailable, (await Fails(transport.SendAsync(Get(server.Origin), 1000, default))).Error);
        var origin = server.Origin;
        server.Dispose();
        Assert.Equal(MediaNetworkError.Unavailable, (await Fails(transport.SendAsync(Get(origin), 1000, default))).Error);
    }

    private sealed class Failing(HttpRequestError error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(error));
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, MediaNetworkError.NameResolutionFailed)]
    [InlineData(HttpRequestError.SecureConnectionError, MediaNetworkError.Unavailable)]
    public async Task MapsConnectionFailures(HttpRequestError failure, MediaNetworkError expected)
    {
        using var transport = new HttpTransport(new Failing(failure));
        Assert.Equal(expected, (await Fails(transport.SendAsync(Get("https://fixture.invalid"), 10, default))).Error);
    }
}
