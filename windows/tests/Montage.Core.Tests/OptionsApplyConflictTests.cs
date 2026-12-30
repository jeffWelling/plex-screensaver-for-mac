using Montage.Core.Models;
using Montage.Core.Options;
using Montage.Core.Plex;
using Montage.Core.Settings;
using Xunit;

namespace Montage.Core.Tests;

/// <summary>A draft applied after another Options window has saved a different connection.</summary>
public class OptionsApplyConflictTests
{
    private static readonly PlexServer One = new("One", "https://one.invalid", "token-one", false, "id-one", []);
    private static readonly PlexServer Two = new("Two", "https://two.invalid", "token-two", false, "id-two", []);

    private static void Run(Func<OptionsFixture, Task> body) => SingleThreadContext.Run(async () =>
    {
        using var fixture = new OptionsFixture();
        // Saved: server one.
        fixture.Settings.PlexServerUrl = One.Uri;
        fixture.Settings.PlexServerId = "id-one";
        fixture.Credentials.Stored[CredentialKeys.PlexToken] = One.Token;
        fixture.Credentials.Stored[CredentialKeys.PlexAuthToken] = "account";
        await body(fixture);
    });

    private static async Task<OptionsViewModel> Open(OptionsFixture f)
    {
        var model = f.Model(restore: true);
        Assert.True(await SingleThreadContext.WaitUntil(() => !model.IsRestoring));
        return model;
    }

    private static async Task Apply(OptionsViewModel model)
    {
        var closed = false;
        model.Apply(() => closed = true);
        Assert.True(await SingleThreadContext.WaitUntil(() => closed));
    }

    private static void AssertPlex(OptionsFixture f, string url, string? token)
    {
        f.Settings.Reload();
        Assert.Equal(url, f.Settings.PlexServerUrl);
        Assert.Equal(token, f.Credentials.Stored.GetValueOrDefault(CredentialKeys.PlexToken));
    }

    [Fact]
    public void ADisplayChangeKeepsTheServerSavedSince() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.SelectServer(Two);
        await Apply(b);
        a.GridRows = 6;
        await Apply(a);
        AssertPlex(f, Two.Uri, Two.Token);
        Assert.Equal("id-two", f.Settings.PlexServerId);
        Assert.Equal(6, f.Settings.GridRows);
    });

    [Fact]
    public void ADisplayChangeKeepsASignOutSavedSince() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.SignOut();
        await Apply(b);
        a.GridRows = 6;
        await Apply(a);
        AssertPlex(f, "", null);
        Assert.False(f.Credentials.Stored.ContainsKey(CredentialKeys.PlexAuthToken));
        Assert.Equal(6, f.Settings.GridRows);
    });

    [Fact]
    public void ADisplayChangeKeepsAProviderSwitchSavedSince() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.ProviderType = ProviderType.Local;
        await Apply(b);
        a.GridRows = 6;
        await Apply(a);
        f.Settings.Reload();
        Assert.Equal(ProviderType.Local, f.Settings.ProviderType);
    });

    [Fact]
    public void ADisplayChangeKeepsAJellyfinServerSavedSince() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.ProviderType = ProviderType.Jellyfin;
        b.JellyfinServerUrl = "https://jellyfin.invalid";
        b.JellyfinUsername = "name";
        b.JellyfinPassword = "password";
        b.ConnectToJellyfin();
        Assert.True(await SingleThreadContext.WaitUntil(() => b.IsJellyfinConnected));
        await Apply(b);
        a.GridRows = 6;
        await Apply(a);
        f.Settings.Reload();
        Assert.Equal(ProviderType.Jellyfin, f.Settings.ProviderType);
        Assert.Equal("https://jellyfin.invalid", f.Settings.JellyfinServerUrl);
        Assert.Equal("staged-user", f.Settings.JellyfinUserId);
    });

    [Fact]
    public void AProviderSwitchKeepsThePlexServerSavedSince() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.SelectServer(Two);
        await Apply(b);
        a.ProviderType = ProviderType.Local;
        await Apply(a);
        AssertPlex(f, Two.Uri, Two.Token);
        Assert.Equal(ProviderType.Local, f.Settings.ProviderType);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADraftThatChoosesAServerSavesItsAddressAndTokensTogether(bool theSameOne) => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.SelectServer(Two);
        await Apply(b);
        f.Credentials.Stored[CredentialKeys.PlexAuthToken] = "another account";
        var chosen = theSameOne ? One : new PlexServer("Three", "https://three.invalid", "token-three", false, "id-three", []);
        a.SelectServer(chosen);
        await Apply(a);
        AssertPlex(f, chosen.Uri, chosen.Token);
        Assert.Equal("account", f.Credentials.Stored[CredentialKeys.PlexAuthToken]);
    });

    [Fact]
    public void ASignOutStillSignsOutAfterTheServerChanged() => Run(async f =>
    {
        var a = await Open(f);
        var b = await Open(f);
        b.SelectServer(Two);
        await Apply(b);
        a.SignOut();
        await Apply(a);
        AssertPlex(f, "", null);
    });
}
