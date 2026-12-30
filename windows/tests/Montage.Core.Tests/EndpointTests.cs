using Montage.Core.Networking;
using Xunit;

namespace Montage.Core.Tests;

public class EndpointTests
{
    [Fact]
    public void EndpointPreservesProxyPathCaseAndEscapesQueryValues()
    {
        var endpoint = ServerEndpoint.Parse("  HTTPS://HOST:8096/Jellyfin///  ");
        Assert.Equal("https://host:8096/Jellyfin", endpoint.CanonicalUrl);
        var url = endpoint.BuildUri("/Items/x/Images/Primary?tag=a%2Bb",
            [new("url", "/art?x=1+2&y=a=b"), new("maxWidth", "300")]);
        Assert.Equal("/Jellyfin/Items/x/Images/Primary", url.AbsolutePath);
        Assert.Equal("?tag=a%2Bb&url=%2Fart%3Fx%3D1%2B2%26y%3Da%3Db&maxWidth=300", url.Query);
    }

    [Theory]
    [InlineData("host:8096")]
    [InlineData("ftp://host")]
    [InlineData("https://user:password@host")]
    [InlineData("https://host?token=x")]
    [InlineData("https://host?")]
    [InlineData("https://host/#fragment")]
    [InlineData("https://host:99999")]
    [InlineData("https://host:0")]
    [InlineData("https://host:abc")]
    [InlineData("https://")]
    [InlineData("https://ho st")]
    [InlineData("https://[zz]")]
    [InlineData("https:host")]
    [InlineData("")]
    public void EndpointRejectsInvalidOrCredentialBearingUrls(string value)
    {
        Assert.False(ServerEndpoint.TryParse(value, out _));
        Assert.Equal(MediaNetworkError.InvalidUrl, Assert.Throws<MediaNetworkException>(() => ServerEndpoint.Parse(value)).Error);
    }

    [Fact]
    public void EndpointRejectsOtherOrigins()
    {
        Assert.False(ServerEndpoint.Parse("http://host").IsSecure);
        var endpoint = ServerEndpoint.Parse("https://host");
        foreach (var path in new[] { "https://other/art", "//other/art", "javascript:x", "/a#b" })
            Assert.Throws<MediaNetworkException>(() => endpoint.BuildUri(path));
        Assert.Equal("host", endpoint.BuildUri("\\\\other/art").Host);
    }

    [Theory]
    [InlineData("http://[FD12::1]:32400", "http://[fd12::1]:32400")]
    [InlineData("http://10.1.2.3:80/", "http://10.1.2.3:80")]
    [InlineData("https://Host/a%2Fb/%41/../x", "https://host/a%2Fb/%41/../x")]
    [InlineData("https://host/My Media/é%", "https://host/My%20Media/%C3%A9%25")]
    public void CanonicalFormIsNotRewrittenBySystemUri(string input, string expected)
    {
        var endpoint = ServerEndpoint.Parse(input);
        Assert.Equal(expected, endpoint.CanonicalUrl);
        Assert.Equal(endpoint, ServerEndpoint.Parse(endpoint.CanonicalUrl));
    }

    [Fact]
    public void PathComponentsEscapeEverythingButUnreservedCharacters()
    {
        Assert.Equal("A-z0_9.~%2B%2F%3F%20%25%C3%A9", ServerEndpoint.PathComponent("A-z0_9.~+/? %é"));
        var url = ServerEndpoint.Parse("https://host/base").BuildUri("/Users/" + ServerEndpoint.PathComponent("a+b/c") + "/Items");
        Assert.Equal("/base/Users/a%2Bb%2Fc/Items", url.PathAndQuery);
    }

    [Theory]
    [InlineData("")]
    [InlineData("good\r\nX-Token: bad")]
    [InlineData("bad\"quoted")]
    [InlineData("bad\\slash")]
    [InlineData("a b")]
    [InlineData("é")]
    public void CredentialRejectsHeaderInjection(string value)
    {
        Assert.Equal(MediaNetworkError.InvalidCredential, Assert.Throws<MediaNetworkException>(() => Credential.Validate(value)).Error);
        Assert.Equal("abc-._~123", Credential.Validate("abc-._~123"));
    }
}
