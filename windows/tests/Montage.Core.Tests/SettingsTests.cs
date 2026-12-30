using Montage.Core.Models;
using Montage.Core.Settings;
using Xunit;

namespace Montage.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly MemorySecretStore _secrets = new();

    public void Dispose() => _directory.Dispose();

    private SettingsStore Store() => new(_directory.Path);

    private static SaverSettings Settings() => new(4, 5, false, 8, ImageSourceType.Mixed, true, 3,
        LibrarySelection.Selected(["favorites"]),
        mediaFilter: new MediaFilter { Genres = ["Comedy"], Collections = ["Classics"], UnwatchedOnly = true });

    [Fact]
    public void PresetsRetainLibraryAndMetadataChoices()
    {
        var original = Settings();
        foreach (var preset in Enum.GetValues<PresentationPreset>())
        {
            var applied = original.Applying(preset);
            Assert.Equal(original.LibrarySelection, applied.LibrarySelection);
            Assert.Equal(original.MediaFilter, applied.MediaFilter);
        }
        var poster = original.Applying(PresentationPreset.PosterWall);
        Assert.Equal((2, 6, true, 10d, ImageSourceType.Posters, ArtworkFraming.Fit),
            (poster.Rows, poster.Columns, poster.AutoColumns, poster.RotationInterval, poster.ImageSource, poster.ArtworkFraming));
        var calm = original.Applying(PresentationPreset.Calm);
        Assert.Equal((1, 60d, false, 2d), (calm.Rows * calm.Columns, calm.RotationInterval, calm.ShowTitleReveal, calm.TransitionDuration));
    }

    [Fact]
    public void SettingsBoundNewTimingAndKeepLegacyDefaults()
    {
        var legacy = Settings();
        Assert.Equal(ArtworkFraming.Fill, legacy.ArtworkFraming);
        Assert.Equal(1, legacy.TransitionDuration);
        static SaverSettings Timing(double interval, double title, double transition) =>
            new(1, 1, false, interval, ImageSourceType.Fanart, true, title, LibrarySelection.All, ArtworkFraming.Fit, transition);
        var slow = Timing(999, 999, double.PositiveInfinity);
        Assert.Equal((120d, 1d, 119d), (slow.RotationInterval, slow.TransitionDuration, slow.TitleDisplayDuration));
        var finite = Timing(30, 999, 999);
        Assert.Equal((3d, 27d), (finite.TransitionDuration, finite.TitleDisplayDuration));
        var fast = Timing(2, 3, 3);
        Assert.Equal((1.5, 0.5), (fast.TransitionDuration, fast.TitleDisplayDuration));
    }

    [Fact]
    public void ValidatedSnapshotBoundsNonFiniteValuesAndTitleDuration()
    {
        var settings = new SaverSettings(-1, 999, true, double.PositiveInfinity, ImageSourceType.Mixed, true,
            double.NaN, LibrarySelection.Selected([]));
        Assert.Equal((1, 10, 5d, 2d), (settings.Rows, settings.Columns, settings.RotationInterval, settings.TitleDisplayDuration));
        Assert.False(settings.LibrarySelection.Includes("Movies"));
        var fastest = new SaverSettings(3, 4, false, 2, ImageSourceType.Fanart, true, double.NaN, LibrarySelection.All);
        Assert.Equal(1, fastest.TitleDisplayDuration);
    }

    [Fact]
    public void MissingFileGivesDefaultsWithoutWriting()
    {
        var store = Store();
        Assert.Equal(new SaverSettings(3, 4, false, 5, ImageSourceType.Fanart, true, 2, LibrarySelection.All), store.SettingsSnapshot());
        Assert.Equal(ProviderType.Plex, store.ProviderType);
        Assert.False(store.ShowDebugHud);
        Assert.Null(store.LocalFolder);
        Assert.False(File.Exists(_directory.File("settings.json")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("[1,2]")]
    public void CorruptFileGivesDefaultsAndCanBeRewritten(string content)
    {
        File.WriteAllText(_directory.File("settings.json"), content);
        var store = Store();
        Assert.Equal(3, store.GridRows);
        store.GridRows = 7;
        Assert.Equal(7, Store().GridRows);
    }

    [Fact]
    public void WrongTypedFieldsFallBackIndividually()
    {
        var profile = new ConnectionProfile(ProviderType.Plex, "", "");
        File.WriteAllText(_directory.File("settings.json"), $$"""
            {"GridRows":"nine","GridColumns":7,"ImageSource":3,"ProviderType":null,"ShowDebugHUD":true,
             "PlexFallbackURLs":["a",null],"ArtworkFraming":"sideways","RotationInterval":1e999,
             "LibrarySelection.{{profile.Namespace}}":{"mode":"selected"},
             "MediaFilter.{{profile.Namespace}}":{"genres":null,"favoritesOnly":true},"Future":1}
            """);
        var store = Store();
        Assert.Equal((3, 7, ImageSourceType.Fanart, ProviderType.Plex), (store.GridRows, store.GridColumns, store.ImageSource, store.ProviderType));
        Assert.True(store.ShowDebugHud);
        Assert.Equal(["a"], store.PlexFallbackUrls);
        Assert.Equal(ArtworkFraming.Fill, store.ArtworkFraming);
        Assert.Equal(5, store.SettingsSnapshot().RotationInterval);
        Assert.Equal(LibrarySelection.All, store.LibrarySelectionFor(profile));
        Assert.Equal(new MediaFilter { FavoritesOnly = true }, store.MediaFilterFor(profile));
        store.GridRows = 2;
        Assert.Contains("\"Future\"", File.ReadAllText(_directory.File("settings.json")));
    }

    [Fact]
    public void RuntimeSnapshotSeesAnotherStoresWrites()
    {
        var reader = Store();
        var writer = Store();
        writer.Update(() => { writer.PlexServerUrl = "http://10.1.2.3:32400"; writer.GridRows = 6; });
        Assert.Equal("", reader.PlexServerUrl);
        reader.ShowDebugHud = true; // a write merges rather than clobbers
        Assert.Equal(("http://10.1.2.3:32400", 6), (reader.PlexServerUrl, Store().GridRows));
        reader.Reload();
        Assert.Equal(6, reader.GridRows);
        Assert.Empty(Directory.GetFiles(_directory.Path, "*.tmp"));
    }

    [Fact]
    public void ConcurrentStoresLoseNoWrites()
    {
        // Far fewer Montage processes than this ever run together.
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => Store().SaveMediaFilter(new MediaFilter { Genres = [$"g{i}"] },
            new ConnectionProfile(ProviderType.Plex, "", $"{i}")));
        var store = Store();
        for (var i = 0; i < 40; i++)
            Assert.Equal([$"g{i}"], store.MediaFilterFor(new ConnectionProfile(ProviderType.Plex, "", $"{i}")).Genres);
    }

    // Windows refuses to open a file another handle holds without sharing; .NET does the same elsewhere.
    [Fact]
    public void UnreadableFileIsNeverReplacedWithDefaults()
    {
        var store = Store();
        store.GridRows = 7;
        store.SaveTimeout = TimeSpan.FromMilliseconds(50);
        var path = Path.Combine(_directory.Path, "settings.json");
        var saved = File.ReadAllBytes(path);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(3, Store().GridRows);
            store.Reload();
            Assert.Equal(7, store.GridRows);
            Assert.ThrowsAny<IOException>(() => store.GridRows = 9);
            Assert.Equal(7, store.GridRows);
        }
        Assert.Equal(saved, File.ReadAllBytes(path));
    }

    [Fact]
    public void FailedUpdateIsNotSaved()
    {
        var store = Store();
        Assert.Throws<InvalidOperationException>(() => store.Update(() => { store.GridRows = 9; throw new InvalidOperationException(); }));
        Assert.Equal((3, 3), (store.GridRows, Store().GridRows));
    }

    [Fact]
    public void IdentifiersAreGeneratedOnceAndShared()
    {
        var first = Store();
        var second = Store();
        var client = first.PlexClientIdentifier;
        Assert.True(Guid.TryParse(client, out _));
        Assert.Equal(client, second.PlexClientIdentifier);
        Assert.Equal(client, Store().PlexClientIdentifier);
        Assert.NotEqual(client, first.JellyfinDeviceId);
        Assert.Equal(first.JellyfinDeviceId, Store().JellyfinDeviceId);
    }

    [Fact]
    public void SaveSettingsRoundTrips()
    {
        var store = Store();
        var profile = store.ConnectionProfile;
        store.SaveSettings(Settings(), profile);
        Assert.Equal(Settings(), Store().SettingsSnapshot());
        Assert.Contains("\"mixed\"", File.ReadAllText(_directory.File("settings.json")));
    }

    [Fact]
    public void LibrarySelectionsAreSavedPerConnectionAndKeepExplicitEmpty()
    {
        var one = new ConnectionProfile(ProviderType.Jellyfin, "https://one.invalid", "a");
        var two = new ConnectionProfile(ProviderType.Jellyfin, "https://one.invalid", "b");
        var store = Store();
        store.SaveLibrarySelection(LibrarySelection.Selected([]), one);
        store.SaveLibrarySelection(LibrarySelection.Selected(["movies"]), two);
        Assert.Equal(LibrarySelection.Selected([]), Store().LibrarySelectionFor(one));
        Assert.Equal(LibrarySelection.Selected(["movies"]), Store().LibrarySelectionFor(two));
    }

    [Fact]
    public void FilterPreferencesAreScopedToConnection()
    {
        var first = new ConnectionProfile(ProviderType.Plex, "https://one.invalid", "a");
        var second = new ConnectionProfile(ProviderType.Plex, "https://two.invalid", "a");
        Store().SaveMediaFilter(Settings().MediaFilter, first);
        Assert.Equal(Settings().MediaFilter, Store().MediaFilterFor(first));
        Assert.True(Store().MediaFilterFor(second).IsEmpty);
    }

    [Fact]
    public void CacheProfileSeparatesAccountsAndPreservesPathCase()
    {
        ConnectionProfile Profile(string url, string account) => new(ProviderType.Jellyfin, url, account);
        var first = Profile("HTTPS://EXAMPLE.COM/Jellyfin/", "one");
        Assert.Equal(first, Profile("https://example.com/Jellyfin", "one"));
        Assert.NotEqual(first, Profile("https://example.com/Jellyfin", "two"));
        Assert.NotEqual(first, Profile("https://example.com/jellyfin", "one"));
        Assert.DoesNotContain("example", first.Namespace);
        // Same digest as the Mac for the same identity.
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("plex|id|42"u8)),
            new ConnectionProfile(ProviderType.Plex, "https://a", "42", "id").Namespace);
        Assert.Equal(new ConnectionProfile(ProviderType.Plex, "https://a", "42", "id"), new ConnectionProfile(ProviderType.Plex, "https://b", "42", "id"));
    }

    private CredentialRepository Repository() => new(Store(), _secrets);

    [Fact]
    public void FailedReplacementNeverReactivatesOldTokenOrWritesPlaintext()
    {
        _secrets.Values["Token"] = "old";
        _secrets.FailWrite = true;
        Assert.Throws<CredentialStorageException>(() => Repository().Save("Token", "new"));
        Assert.Equal("", Repository().Read("Token"));
        Assert.DoesNotContain("new", File.ReadAllText(_directory.File("settings.json")));
    }

    [Fact]
    public void FailedLogoutCannotResurrectToken()
    {
        var reader = Repository(); // loaded before the sign-out, as another process would be
        _secrets.Values["Token"] = "old";
        _secrets.FailRemove = true;
        Assert.Throws<CredentialStorageException>(() => Repository().Clear("Token"));
        Assert.Equal("", reader.Read("Token"));
    }

    [Fact]
    public void MismatchedVerificationLeavesTheCredentialDisabled()
    {
        _secrets.Values["Token"] = "old";
        _secrets.IgnoreWrites = true;
        var error = Assert.Throws<CredentialStorageException>(() => Repository().Save("Token", "new"));
        Assert.Equal(CredentialOperation.Verify, error.Operation);
        Assert.Equal("", Repository().Read("Token"));
    }

    [Fact]
    public void SuccessfulSaveReenablesAndEmptyValueClears()
    {
        var repository = Repository();
        repository.Clear("Token");
        repository.Save("Token", "fixture");
        Assert.Equal("fixture", repository.Read("Token"));
        Assert.DoesNotContain("fixture", File.ReadAllText(_directory.File("settings.json")));
        repository.Save("Token", "");
        Assert.False(_secrets.Values.ContainsKey("Token"));
        Assert.Equal("", repository.Read("Token"));
    }

    [Fact]
    public async Task RuntimeSnapshotRejectsEndpointChangeWhileTokenReadIsPending()
    {
        var store = Store();
        store.PlexServerUrl = "https://old-endpoint.invalid";
        store.PlexAccountId = "same-account";
        store.PlexServerId = "same-server";
        var token = new TaskCompletionSource<string>();
        var request = store.LoadConnectionSnapshotAsync((_, _) => token.Task, default);
        Store().PlexServerUrl = "https://new-endpoint.invalid";
        token.SetResult("old-server-token");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    [Fact]
    public async Task RuntimeSnapshotReloadsAndReadsTheProvidersToken()
    {
        var store = Store();
        var writer = Store();
        writer.Update(() =>
        {
            writer.ProviderType = ProviderType.Jellyfin;
            writer.JellyfinServerUrl = "HTTP://10.1.2.3:8096/";
            writer.JellyfinUserId = "user";
        });
        _secrets.Values[CredentialKeys.JellyfinAccessToken] = "fixture-token";
        var snapshot = await store.LoadConnectionSnapshotAsync(new CredentialRepository(store, _secrets), default);
        Assert.Equal(new ConnectionSnapshot(ProviderType.Jellyfin, "http://10.1.2.3:8096", "fixture-token", "user", "user"), snapshot);
    }

    [Fact]
    public async Task LocalSnapshotDoesNotReadServerCredentials()
    {
        var store = Store();
        var folder = new LocalFolderReference(_directory.Path);
        store.ProviderType = ProviderType.Local;
        store.LocalFolder = folder;
        store.LocalFolderIdentity = folder.Identity;
        var snapshot = await store.LoadConnectionSnapshotAsync(
            (_, _) => throw new InvalidOperationException("Local artwork must not read server credentials"), default);
        Assert.Equal((ProviderType.Local, folder, "", folder.Identity),
            (snapshot.Provider, snapshot.LocalFolder, snapshot.Token, snapshot.Profile.AccountId));
    }
}
