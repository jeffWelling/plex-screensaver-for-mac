using System.Diagnostics;
using Montage.Core.Networking;
using Montage.Core.Plex;
using Xunit;
using static Montage.Core.Tests.ScriptedTransport;

namespace Montage.Core.Tests;

public class PlexAuthTests
{
    private const string ClientId = "client-id";
    private const string Ok = "<MediaContainer/>";
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);

    private static PlexAuth Auth(ScriptedTransport transport, TimeSpan? timeout = null) =>
        new(transport, ClientId, timeout, Fast);

    private static ScriptedTransport Discovery(string resources, Func<SentRequest, byte[]> probe) =>
        new(r => r.Url.Host == "plex.tv" ? Bytes(resources) : probe(r));

    private static async Task<PlexServer> Single(ScriptedTransport transport, string token = "account-token") =>
        Assert.Single(await Auth(transport).DiscoverServersAsync(token, default));

    [Fact]
    public async Task DiscoveryUsesReachableSecureConnectionAndStableServerId()
    {
        var transport = Discovery("""
            [{"name":"Home","provides":"server","clientIdentifier":"physical-id","accessToken":"token","connections":[
              {"uri":"https://a.invalid","local":true,"protocol":"https"},
              {"uri":"https://b.invalid","local":false,"protocol":"https"},
              {"uri":"http://c.invalid","local":true,"protocol":"http"}]}]
            """, r => r.Url.Host == "a.invalid" ? throw Fail(MediaNetworkError.Unavailable) : Bytes(Ok));
        var server = await Single(transport, "auth");
        Assert.Equal("physical-id", server.Id);
        Assert.Equal("https://b.invalid", server.Uri);
        Assert.Equal(["https://a.invalid", "http://c.invalid", "https://b.invalid"], server.Connections.Select(c => c.Uri));
        Assert.False(server.IsLocal);
        Assert.Equal("token", server.Token);
        Assert.Equal(
        [
            "https://plex.tv/api/v2/resources?includeHttps=1&includeRelay=0",
            "https://a.invalid/identity",
            "https://b.invalid/identity",
        ], transport.Requests.Select(r => r.Url.AbsoluteUri));
        var list = transport.Requests[0];
        Assert.Equal(("auth", ClientId, "application/json"),
            (list.Header("X-Plex-Token"), list.Header("X-Plex-Client-Identifier"), list.Header("Accept")));
        Assert.All(transport.Requests.Skip(1), r => Assert.Equal("token", r.Header("X-Plex-Token")));
        Assert.DoesNotContain("token", server.ToString());
    }

    [Fact]
    public async Task DiscoveryRetainsLanAddressAndPrefersHttpsWhenProbesFail()
    {
        var transport = Discovery("""
            [{"name":"Shared","provides":"server","clientIdentifier":"shared-id","accessToken":"shared-token","connections":[
              {"uri":"https://remote.invalid:32400","local":false,"protocol":"https"},
              {"uri":"http://192.168.1.20:32400","local":true,"protocol":"http"},
              {"uri":"HTTP://192.168.1.20:32400/","local":true,"protocol":"http"},
              {"uri":"ftp://192.168.1.20:32400","local":true,"protocol":"ftp"}]}]
            """, _ => throw Fail(MediaNetworkError.Unavailable));
        var server = await Single(transport);
        Assert.Equal("https://remote.invalid:32400", server.Uri);
        Assert.Equal("shared-id", server.Id);
        Assert.Equal(["http://192.168.1.20:32400", "https://remote.invalid:32400"], server.Connections.Select(c => c.Uri));
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal("https", r.Url.Scheme));
    }

    [Fact]
    public async Task DiscoveryPrefersReachableSecureLanAndRetainsRemoteChoice()
    {
        var transport = Discovery("""
            [{"name":"Home","provides":"server","connections":[
              {"uri":"https://remote.invalid","local":false,"protocol":"https"},
              {"uri":"https://local.invalid","local":true,"protocol":"https"}]}]
            """, _ => Bytes(Ok));
        var server = await Single(transport);
        Assert.Equal("https://local.invalid", server.Uri);
        Assert.Equal("https://local.invalid", server.Id);
        Assert.True(server.IsLocal);
        Assert.Equal("account-token", server.Token);
        Assert.Equal(["https://local.invalid", "https://remote.invalid"], server.Connections.Select(c => c.Uri));
    }

    [Fact]
    public async Task DiscoveryRetainsHttpOnlyServerWithoutProbingIt()
    {
        var transport = Discovery("""
            [{"name":"Home","provides":"server","connections":[
              {"uri":"http://remote.invalid:32400","local":false,"protocol":"http"},
              {"uri":"http://192.168.1.20:32400","local":true,"protocol":"http"}]},
             {"name":"Player","provides":"client,player","connections":[]},
             {"name":"Unreachable","provides":"server","connections":[]}]
            """, _ => throw new InvalidOperationException("HTTP endpoints must require explicit selection"));
        var server = await Single(transport);
        Assert.Equal("http://192.168.1.20:32400", server.Uri);
        Assert.True(server.IsLocal);
        Assert.Equal(2, server.Connections.Count);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task HttpsOnlyResourceAddsDirectLanChoiceWithoutProbingHttp()
    {
        var transport = Discovery("""
            [{"name":"Home","provides":"server","clientIdentifier":"home-id","accessToken":"server-token","httpsRequired":false,"connections":[
              {"uri":"https://10-11-13-4.server.plex.direct:32400","local":true,"protocol":"https","address":"10.11.13.4","port":32400,"relay":false},
              {"uri":"https://203-0-113-20.server.plex.direct:12345","local":false,"protocol":"https","address":"203.0.113.20","port":12345,"relay":false}]}]
            """, _ => throw Fail(MediaNetworkError.NameResolutionFailed));
        var server = await Single(transport);
        Assert.Equal(("home-id", "server-token"), (server.Id, server.Token));
        Assert.Equal("https://10-11-13-4.server.plex.direct:32400", server.Uri); // DNS failure must not downgrade
        Assert.Equal(
        [
            "https://10-11-13-4.server.plex.direct:32400", "http://10.11.13.4:32400",
            "https://203-0-113-20.server.plex.direct:12345",
        ], server.Connections.Select(c => c.Uri));
        Assert.Equal(3, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal("https", r.Url.Scheme));
    }

    [Fact]
    public async Task DirectLanChoiceHonorsHttpsRequiredAndDeduplicatesAdvertisedHttp()
    {
        var transport = Discovery("""
            [{"name":"Required","provides":"server","httpsRequired":true,"connections":[
              {"uri":"https://192-168-1-20.required.plex.direct:32400","local":true,"address":"192.168.1.20","port":32400}]},
             {"name":"Preferred","provides":"server","connections":[
              {"uri":"https://192-168-1-30.preferred.plex.direct:32400","local":true,"address":"192.168.1.30","port":32400},
              {"uri":"http://192.168.1.30:32400/","local":true,"address":"192.168.1.30","port":32400}]}]
            """, _ => Bytes(Ok));
        var servers = await Auth(transport).DiscoverServersAsync("token", default);
        Assert.Single(servers[0].Connections);
        Assert.Equal(["https://192-168-1-30.preferred.plex.direct:32400", "http://192.168.1.30:32400/"],
            servers[1].Connections.Select(c => c.Uri));
    }

    [Fact]
    public async Task OnlyTheFirstFourSecureConnectionsAreProbedAndRankBeatsSpeed()
    {
        var connections = string.Join(",", "abcde".Select(c => $$"""{"uri":"https://{{c}}.invalid","local":false}"""));
        var second = new TaskCompletionSource();
        var transport = new ScriptedTransport(async (r, _) =>
        {
            if (r.Url.Host == "plex.tv") return Bytes($$"""[{"name":"Home","provides":"server","connections":[{{connections}}]}]""");
            if (r.Url.Host == "a.invalid") throw Fail(MediaNetworkError.Unavailable);
            if (r.Url.Host == "b.invalid") await second.Task;
            else second.TrySetResult(); // b answers only after a lower-ranked probe already has
            return Bytes(Ok);
        });
        Assert.Equal("https://b.invalid", (await Single(transport)).Uri);
        Assert.Equal(["a.invalid", "b.invalid", "c.invalid", "d.invalid"], transport.Requests.Skip(1).Select(r => r.Url.Host));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("""[{"name":"Home","provides":"server"}]""")]
    [InlineData("""[{"name":"Home","provides":"server","connections":[{"uri":"https://a.invalid"}]}]""")]
    public async Task MalformedResourcesAreInvalidResponse(string response)
    {
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
            Auth(new ScriptedTransport(response)).DiscoverServersAsync("token", default));
        Assert.Equal(MediaNetworkError.InvalidResponse, error.Error);
    }

    private static PlexConnection Connection(string? address = "10.11.13.4", int? port = 32400, bool local = true,
        bool? relay = false, string uri = "https://10-11-13-4.server.plex.direct:32400") =>
        new(uri, local, "https", address, port, relay);

    [Fact]
    public void DirectLanConnectionUsesValidatedAdvertisedAddressAndPort()
    {
        Assert.Equal("http://10.11.13.4:32400", Connection().DirectLanConnection?.Uri);
        Assert.Equal("http://[fd12:3456::20]:32400", Connection(address: "fd12:3456::20").DirectLanConnection?.Uri);
        Assert.Equal("http://169.254.20.30:32400", Connection(address: "169.254.20.30").DirectLanConnection?.Uri);
        Assert.Equal("http://10.11.13.4:32400",
            Connection(uri: "https://10.11.13.4:32400").DirectLanConnection?.Uri);
        Assert.Equal("http://10.11.13.4:443",
            Connection(port: 443, uri: "https://x.server.plex.direct").DirectLanConnection?.Uri);
        Assert.Null(Connection(address: null).DirectLanConnection);
        Assert.Null(Connection(port: null).DirectLanConnection);
        Assert.Null(Connection(port: 0).DirectLanConnection);
        Assert.Null(Connection(port: 65536).DirectLanConnection);
        Assert.Null(Connection(port: 12345).DirectLanConnection); // inconsistent advertised ports
        Assert.Null(Connection(local: false).DirectLanConnection);
        Assert.Null(Connection(relay: true).DirectLanConnection);
        Assert.Null(Connection(uri: "https://proxy.example:32400/Plex").DirectLanConnection);
        Assert.Null(Connection(uri: "https://proxy.example:32400").DirectLanConnection);
        Assert.Null(Connection(uri: "https://10-11-13-4.server.plex.direct:32400/base").DirectLanConnection);
        Assert.Null(Connection(uri: "https://10-11-13-4.server.plex.direct.evil.invalid:32400").DirectLanConnection);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("203.0.113.20")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("server.local")]
    [InlineData("10.11.13.4@host")]
    [InlineData("10.11.13.4/path")]
    [InlineData("10.1")]
    [InlineData("10.0x0.0.1")]
    [InlineData("10.011.13.4")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%en0")]
    [InlineData("fd00::1%1")]
    [InlineData("[fd00::1]")]
    [InlineData("fd00::10.1")]
    [InlineData("::ffff:127.0.0.1")]
    public void DirectLanConnectionRejectsAddress(string address) =>
        Assert.Null(Connection(address: address).DirectLanConnection);

    [Fact]
    public async Task PlexAccountIdentityIsStableAcrossTokenRotation()
    {
        var transport = new ScriptedTransport(r => Bytes($$"""{"id":42,"authToken":"{{r.Header("X-Plex-Token")}}"}"""));
        var auth = Auth(transport);
        Assert.Equal("42", await auth.FetchAccountIdAsync("first-token", default));
        Assert.Equal("42", await auth.FetchAccountIdAsync("rotated-token", default));
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r =>
        {
            Assert.Equal("https://plex.tv/api/v2/user", r.Url.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("application/json", r.Header("Accept"));
            Assert.Equal("Montage", r.Header("X-Plex-Product"));
            Assert.Equal(ClientId, r.Header("X-Plex-Client-Identifier"));
        });
    }

    [Fact]
    public async Task PlexAccountIdentityCanonicalizesStringIdsAndRejectsInvalidProfiles()
    {
        Assert.Equal("42", await Auth(new ScriptedTransport("""{"id":"00042"}""")).FetchAccountIdAsync("token", default));
        foreach (var payload in new[] { "{}", """{"id":null}""", """{"id":0}""", """{"id":-1}""", """{"id":1.5}""",
            """{"id":""}""", """{"id":"user"}""", """{"id":"+4"}""", """{"id":true}""" })
        {
            var error = await Assert.ThrowsAsync<MediaNetworkException>(() =>
                Auth(new ScriptedTransport(payload)).FetchAccountIdAsync("token", default));
            Assert.Equal(MediaNetworkError.InvalidResponse, error.Error);
        }
        var denied = new ScriptedTransport(_ => throw Fail(MediaNetworkError.AuthenticationRequired));
        var rejected = await Assert.ThrowsAsync<MediaNetworkException>(() => Auth(denied).FetchAccountIdAsync("expired", default));
        Assert.Equal(MediaNetworkError.AuthenticationRequired, rejected.Error);
    }

    [Fact]
    public async Task PinCreationAndPollingCancellation()
    {
        var transport = new ScriptedTransport("""{"id":1,"code":"1234"}""");
        var auth = new PlexAuth(transport, ClientId);
        var pin = await auth.CreatePinAsync(default);
        Assert.Equal(new PlexPin(1, "1234"), pin);
        var request = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://plex.tv/api/v2/pins?strong=true", request.Url.AbsoluteUri);
        Assert.Equal((ClientId, "Montage", "application/json"),
            (request.Header("X-Plex-Client-Identifier"), request.Header("X-Plex-Product"), request.Header("Accept")));
        using var cancel = new CancellationTokenSource();
        var task = auth.PollForTokenAsync(1, "1234", cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public void AuthUrlCarriesParametersInTheFragment()
    {
        var url = new PlexAuth(new ScriptedTransport(""), "id&1").AuthUrl(new PlexPin(1, "a=b"));
        Assert.Equal("https://app.plex.tv/auth#?clientID=id%261&code=a%3Db&context%5Bdevice%5D%5Bproduct%5D=Montage",
            url.AbsoluteUri);
        Assert.Equal("", url.Query);
    }

    private static async Task AssertTimeout(Task<string> polling)
    {
        var error = await Assert.ThrowsAsync<PlexAuthException>(() => polling);
        Assert.Equal(PlexAuthError.Timeout, error.Error);
        Assert.Equal("Authentication timed out — please try again", error.Message);
    }

    [Fact]
    public async Task PinPollingHasWallClockDeadlineAndCancelsPendingWork()
    {
        var transport = new ScriptedTransport("""{"id":1,"code":"1234"}""");
        var auth = new PlexAuth(transport, ClientId, TimeSpan.FromMilliseconds(20)); // one second between polls
        var started = Stopwatch.GetTimestamp();
        await AssertTimeout(auth.PollForTokenAsync(1, "1234", default));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task PinDeadlineHoldsAgainstARequestThatIgnoresCancellation()
    {
        var never = new TaskCompletionSource<byte[]>();
        var transport = new ScriptedTransport((_, _) => never.Task);
        await AssertTimeout(Auth(transport, TimeSpan.FromMilliseconds(200)).PollForTokenAsync(1, "1234", default));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task PollingRetriesTransientFailuresUntilTheTokenArrives()
    {
        var calls = 0;
        var transport = new ScriptedTransport(_ => ++calls switch
        {
            1 => throw Fail(MediaNetworkError.Unavailable),
            2 => throw Fail(MediaNetworkError.NameResolutionFailed),
            3 => throw Fail(MediaNetworkError.Throttled, Fast),
            4 => Bytes("""{"id":7,"code":"c","authToken":""}"""),
            5 => Bytes("""{"id":7,"code":"c","authToken":null}"""),
            _ => Bytes("""{"id":7,"code":"c","authToken":"claimed"}"""),
        });
        Assert.Equal("claimed", await Auth(transport).PollForTokenAsync(7, "code-1", default));
        Assert.Equal(6, transport.Requests.Count);
        Assert.All(transport.Requests, r =>
        {
            Assert.Equal("https://plex.tv/api/v2/pins/7", r.Url.AbsoluteUri);
            Assert.Equal(("code-1", ClientId), (r.Header("code"), r.Header("X-Plex-Client-Identifier")));
        });
    }

    [Fact]
    public async Task ExpiredPinAndExhaustedAttemptsAreTimeouts()
    {
        var expired = new ScriptedTransport(_ => throw Fail(MediaNetworkError.MissingArtwork));
        await AssertTimeout(Auth(expired).PollForTokenAsync(1, "c", default));
        Assert.Single(expired.Requests);
        var pending = new ScriptedTransport("""{"id":1,"code":"c"}""");
        await AssertTimeout(Auth(pending).PollForTokenAsync(1, "c", default, maxAttempts: 3));
        Assert.Equal(3, pending.Requests.Count);
    }

    [Fact]
    public async Task PollingSurfacesAuthenticationFailure()
    {
        var transport = new ScriptedTransport(_ => throw Fail(MediaNetworkError.AuthenticationRequired));
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => Auth(transport).PollForTokenAsync(1, "c", default));
        Assert.Equal(MediaNetworkError.AuthenticationRequired, error.Error);
    }
}
