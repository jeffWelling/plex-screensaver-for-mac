using Montage.Core.Imaging;
using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Options;
using Montage.Core.Playback;
using Montage.Core.Plex;
using Montage.Core.Settings;
using Xunit;

namespace Montage.Core.Tests;

internal sealed class FakeOptionsServices : IOptionsServices
{
    public IReadOnlyList<PlexServer> Servers { get; set; } = [];
    public IReadOnlyList<MediaLibrary> Libraries { get; set; } = [];
    public bool SuspendLibraries { get; set; }
    public Exception? FilterFailure { get; set; }
    public TaskCompletionSource<string>? Auth { get; private set; }
    public TaskCompletionSource<IReadOnlyList<MediaLibrary>>? LibraryRequest { get; private set; }
    public List<ConnectionSnapshot> LibraryRequests { get; } = [];
    public List<IReadOnlyCollection<string>> FilterRequests { get; } = [];
    public (string Server, string User, string Password)? SignIn { get; private set; }

    // Like the Swift fake, these ignore cancellation so a late result really does arrive.
    public Task<string> PlexSignInAsync(Func<string, Task> status, CancellationToken ct) => (Auth = new()).Task;

    public Task<string> PlexAccountIdAsync(string token, CancellationToken ct) => Task.FromResult("42");

    public Task<IReadOnlyList<PlexServer>> PlexServersAsync(string token, CancellationToken ct) => Task.FromResult(Servers);

    public Task<IReadOnlyList<MediaLibrary>> LibrariesAsync(ConnectionSnapshot connection, CancellationToken ct)
    {
        LibraryRequests.Add(connection);
        return SuspendLibraries ? (LibraryRequest = new()).Task : Task.FromResult(Libraries);
    }

    public Task<JellyfinAuthResult> JellyfinSignInAsync(string serverUrl, string username, string password,
        CancellationToken ct)
    {
        SignIn = (serverUrl, username, password);
        return Task.FromResult(new JellyfinAuthResult("staged-token", "staged-user"));
    }

    public Task<MediaFilterOptions> FilterOptionsAsync(ConnectionSnapshot connection,
        IReadOnlyCollection<string> libraryIds, CancellationToken ct)
    {
        FilterRequests.Add(libraryIds);
        return FilterFailure is null
            ? Task.FromResult(new MediaFilterOptions(["Drama"], ["Classics"]))
            : Task.FromException<MediaFilterOptions>(FilterFailure);
    }
}

internal sealed class FakeOptionsCredentials : IOptionsCredentials
{
    public Dictionary<string, string> Stored { get; } = new(StringComparer.Ordinal);
    public List<string> Saved { get; } = [];
    public List<string> Cleared { get; } = [];
    public bool FailSave { get; set; }
    public bool FailRead { get; set; }
    public bool SuspendRead { get; set; }
    public TaskCompletionSource<string>? PendingRead { get; private set; }
    public Action? AfterSave { get; set; }

    public Task<string> ReadAsync(string key, CancellationToken ct)
    {
        if (FailRead) return Task.FromException<string>(new CredentialStorageException(CredentialOperation.Read, 5));
        return SuspendRead ? (PendingRead = new()).Task : Task.FromResult(Stored.GetValueOrDefault(key, ""));
    }

    public Task SaveAsync(string key, string value)
    {
        if (FailSave) return Task.FromException(new CredentialStorageException(CredentialOperation.Save, 5));
        Saved.Add(key);
        Stored[key] = value;
        AfterSave?.Invoke();
        return Task.CompletedTask;
    }

    public Task ClearAsync(string key)
    {
        Cleared.Add(key);
        Stored.Remove(key);
        return Task.CompletedTask;
    }
}

internal sealed class FakePreparation : IOfflineArtworkPreparing
{
    public List<bool> RefreshFlags { get; } = [];
    public TaskCompletionSource<OfflineArtworkPreparationResult>? Pending { get; private set; }
    public Func<OfflineArtworkProgress, Task>? Progress { get; private set; }

    public Task<OfflineArtworkReadiness> ReadinessAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, CancellationToken ct) => Task.FromResult(new OfflineArtworkReadiness(3, null));

    public Task<OfflineArtworkPreparationResult> PrepareAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, bool refreshExisting, Func<OfflineArtworkProgress, Task> progress, CancellationToken ct)
    {
        RefreshFlags.Add(refreshExisting);
        Progress = progress;
        return (Pending = new()).Task;
    }

    public void Finish() => Pending!.SetResult(new OfflineArtworkPreparationResult(1, 1, 0, false));
}

internal sealed class FakeOptionsPlatform : IOptionsPlatform
{
    public List<string> Copied { get; } = [];
    public TaskCompletionSource<string?>? Picker { get; private set; }

    public void OpenUrl(Uri url) { }
    public void CopyText(string text) => Copied.Add(text);
    public Task<string?> PickFolderAsync(CancellationToken ct) => (Picker = new()).Task;
    public IReadOnlyList<ConnectedDisplay> Displays { get; } = [new(1920, 1080, 1)];
    public ThermalState ThermalState { get; set; }
    public event Action? DisplaySlept;
    public event Action? ThermalStateChanged;
    public bool HasSubscribers => DisplaySlept is not null || ThermalStateChanged is not null;
    public void Sleep() => DisplaySlept?.Invoke();
    public void Heat(ThermalState state)
    {
        ThermalState = state;
        ThermalStateChanged?.Invoke();
    }
}

internal sealed class OptionsFixture : IDisposable
{
    // A view model can still be reading its cache when a test ends. Deleting the directory under
    // that read stalls every disk cache in the process, so the caches outlive the tests.
    private static readonly TempDirectory CacheRoot = CreateCacheRoot();

    private static TempDirectory CreateCacheRoot()
    {
        var root = new TempDirectory();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => root.Dispose();
        return root;
    }

    public TempDirectory Directory { get; } = new();
    public SettingsStore Settings { get; }
    public FakeOptionsServices Services { get; } = new();
    public FakeOptionsCredentials Credentials { get; } = new();
    public FakePreparation Preparation { get; } = new();
    public FakeOptionsPlatform Platform { get; } = new();
    public DiskCacheCoordinator Caches { get; }
    public int Notifications { get; private set; }

    public OptionsFixture()
    {
        Settings = new SettingsStore(Directory.Path);
        Caches = new DiskCacheCoordinator(new FakeArtworkCodec(), CacheRoot.Path);
    }

    public OptionsViewModel Model(bool restore = false) => new(Settings,
        new MontageEnvironment("Montage.Tests", Directory.Path, Directory.Path, "1.2.3", "45", "Windows 11 (test)"),
        Services, Credentials, Preparation, Caches, Platform, () => Notifications++, restore);

    /// <summary>The settings file, or null before anything has been written.</summary>
    public string? File() => System.IO.File.Exists(Directory.File("settings.json"))
        ? System.IO.File.ReadAllText(Directory.File("settings.json")) : null;

    public void Dispose() => Directory.Dispose();
}

public class OptionsViewModelTests
{
    private static void Run(Func<OptionsFixture, Task> body) => SingleThreadContext.Run(async () =>
    {
        using var fixture = new OptionsFixture();
        await body(fixture);
    });

    private static async Task Until(Func<bool> condition) => Assert.True(await SingleThreadContext.WaitUntil(condition));

    /// <summary>Lets posted work run before asserting that nothing happened.</summary>
    private static async Task Settle()
    {
        for (var i = 0; i < 20; i++) await Task.Yield();
    }

    private static async Task Apply(OptionsViewModel model)
    {
        var closed = false;
        model.Apply(() => closed = true);
        await Until(() => closed);
    }

    private static void SignIn(OptionsViewModel model, string url = "https://existing.invalid")
    {
        model.PlexServerUrl = url;
        model.PlexToken = "existing-token";
        model.IsSignedIn = true;
    }

    private static PlexServer Server(string name, string uri, string token, string? id = null,
        params PlexConnection[] connections) => new(name, uri, token, false, id, connections);

    private static readonly PlexConnection Local = new("http://192.168.1.20:32400", true, "http");
    private static readonly PlexConnection Remote = new("https://remote.invalid:32400", false, "https");

    private static void InstallJellyfin(SettingsStore settings, string url, string user, string id)
    {
        settings.ProviderType = ProviderType.Jellyfin;
        settings.JellyfinServerUrl = url;
        settings.JellyfinUsername = user;
        settings.JellyfinUserId = id;
    }

    [Fact]
    public void EditedDraftAfterStagedJellyfinAuthenticationCannotPersistTokenToDifferentServer() => Run(async f =>
    {
        InstallJellyfin(f.Settings, "https://installed.invalid", "Installed", "installed-user");
        var model = f.Model();
        model.JellyfinServerUrl = "https://staged-A.invalid";
        model.JellyfinUsername = "StagedAlice";
        model.JellyfinPassword = "test-password";
        model.ConnectToJellyfin();
        await Until(() => model.IsJellyfinConnected);
        model.JellyfinServerUrl = "https://server-B.invalid";
        Assert.False(model.IsJellyfinConnected);
        model.TestConnection();
        await Apply(model);
        Assert.Equal("https://installed.invalid", f.Settings.JellyfinServerUrl);
        Assert.Equal("Installed", f.Settings.JellyfinUsername);
        Assert.Equal("installed-user", f.Settings.JellyfinUserId);
        Assert.DoesNotContain(CredentialKeys.JellyfinAccessToken, f.Credentials.Saved);
        Assert.DoesNotContain(f.Services.LibraryRequests, r => r.ServerUrl.Contains("server-b", StringComparison.OrdinalIgnoreCase));
        var snapshot = await f.Settings.LoadConnectionSnapshotAsync((_, _) => Task.FromResult("installed-token"), default);
        Assert.Equal("https://installed.invalid", snapshot.ServerUrl);
        Assert.Equal("installed-user", snapshot.UserId);
    });

    [Fact]
    public void ReauthenticationOfSameStableUserRetainsExplicitEmptyLibraryChoice() => Run(async f =>
    {
        f.Settings.PlexServerUrl = "https://same-user.invalid";
        f.Settings.PlexAccountId = "42";
        f.Settings.PlexServerId = "physical";
        var original = f.Settings.ConnectionProfile;
        f.Settings.SaveLibrarySelection(LibrarySelection.Selected([]), original);
        f.Services.Servers = [Server("Same server", original.ServerUrl, "rotated-server-token", "physical")];
        var model = f.Model();
        SignIn(model, original.ServerUrl);
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        f.Services.Auth!.SetResult("late-token");
        await Until(() => !model.IsSigningIn);
        Assert.Equal("42", model.CurrentProfile.AccountId);
        Assert.False(model.AllLibraries);
        Assert.Empty(model.SelectedLibraryIds);
        await Apply(model);
        Assert.Equal(LibrarySelection.Selected([]), f.Settings.LibrarySelectionFor(model.CurrentProfile));
    });

    [Fact]
    public void EndpointChangeAndProviderSwitchKeepLatestPhysicalServerLibraryChoice() => Run(async f =>
    {
        f.Services.Libraries = [new("first", "First", "movies"), new("latest", "Latest", "movies")];
        var model = f.Model();
        model.SelectServer(Server("Same", "https://endpoint-A.invalid", "A", "physical"));
        model.AllLibraries = false;
        model.SelectedLibraryIds = ["first"];
        model.SelectServer(Server("Same", "https://endpoint-B.invalid", "B", "physical"));
        model.AllLibraries = false;
        model.SelectedLibraryIds = ["latest"];
        model.ProviderType = ProviderType.Jellyfin;
        model.ProviderType = ProviderType.Plex;
        await Apply(model);
        Assert.Equal(LibrarySelection.Selected(["latest"]), f.Settings.LibrarySelectionFor(model.CurrentProfile));
        Assert.Equal("https://endpoint-B.invalid", model.PlexServerUrl);
    });

    [Fact]
    public void ExplicitLocalConnectionPreservesPhysicalServerChoicesAndPersistsOnApply() => Run(async f =>
    {
        f.Settings.PlexServerUrl = Remote.Uri;
        f.Settings.PlexAccountId = "42";
        f.Settings.PlexServerId = "physical";
        var profile = f.Settings.ConnectionProfile;
        f.Services.Libraries = [new("movies", "Movies", "movies")];
        var model = f.Model();
        var server = Server("Home", Remote.Uri, "server-token", "physical", Local, Remote);
        model.SelectServer(server);
        model.AllLibraries = false;
        model.SelectedLibraryIds = ["movies"];
        var filter = new MediaFilter { Genres = ["Comedy"], Collections = ["Favorites"], UnwatchedOnly = true };
        model.MediaFilter = filter;

        model.SelectServer(server, Local);

        Assert.Equal(Local.Uri, model.PlexServerUrl);
        Assert.Equal(Local.Uri, model.SelectedServerUri);
        Assert.Equal(Local.Uri, model.CurrentConnection.ServerUrl);
        Assert.Equal("physical", model.CurrentConnection.ServerId);
        Assert.Equal("server-token", model.CurrentConnection.Token);
        Assert.Equal([Local.Uri, Remote.Uri], model.CurrentConnection.FallbackUrls);
        Assert.Equal(profile, model.CurrentProfile);
        Assert.Equal(LibrarySelection.Selected(["movies"]), model.CurrentSelection);
        Assert.Equal(filter, model.MediaFilter);
        Assert.True(model.UsesHttp);
        Assert.Equal(Remote.Uri, f.Settings.PlexServerUrl); // still a draft

        await Apply(model);
        Assert.Equal(Local.Uri, f.Settings.PlexServerUrl);
        Assert.Equal("physical", f.Settings.PlexServerId);
        Assert.Equal([Local.Uri, Remote.Uri], f.Settings.PlexFallbackUrls);
        Assert.Equal(LibrarySelection.Selected(["movies"]), f.Settings.LibrarySelectionFor(profile));
        Assert.Equal(filter, f.Settings.MediaFilterFor(profile));
        Assert.Equal([CredentialKeys.PlexToken], f.Credentials.Saved);
        Assert.Equal(1, f.Notifications);
    });

    [Fact]
    public void DefaultServerSelectionUsesRecommendedEndpointInsteadOfFirstConnection() => Run(f =>
    {
        var model = f.Model();
        model.SelectServer(Server("Home", Remote.Uri, "server-token", "id", Local, Remote));
        Assert.Equal(Remote.Uri, model.PlexServerUrl);
        Assert.Equal(Remote.Uri, model.SelectedServerUri);
        Assert.Equal([Local.Uri, Remote.Uri], model.CurrentConnection.FallbackUrls);
        Assert.False(model.UsesHttp);
        model.CancelPendingOperations();
        return Task.CompletedTask;
    });

    [Fact]
    public void SingleServerWithMultipleConnectionsWaitsForExplicitChoiceAndRetainsAccountToken() => Run(async f =>
    {
        var server = Server("Home", Remote.Uri, "server-token", "id", Local, Remote);
        f.Services.Servers = [server];
        var model = f.Model();
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        f.Services.Auth!.SetResult("late-token");
        await Until(() => !model.IsSigningIn);

        Assert.False(model.IsSignedIn);
        Assert.Equal(["id"], model.DiscoveredServers.Select(s => s.Id));
        Assert.Equal("", model.AuthToken); // staged until an endpoint is chosen
        Assert.Empty(f.Credentials.Saved);

        model.SelectServer(server, Local);

        Assert.True(model.IsSignedIn);
        Assert.Equal(Local.Uri, model.PlexServerUrl);
        Assert.Equal("late-token", model.AuthToken);
        Assert.Equal("server-token", model.PlexToken);
        Assert.Equal("42", model.CurrentProfile.AccountId);
        Assert.Equal("id", model.CurrentProfile.ServerId);
        model.CancelPendingOperations();
    });

    [Fact]
    public void ServerSelectionRejectsConnectionNotAdvertisedByThatServer() => Run(f =>
    {
        var model = f.Model();
        var server = Server("Home", Remote.Uri, "server-token", "id", Remote);
        model.SelectServer(server);
        var profile = model.CurrentProfile;
        model.AllLibraries = false;
        model.SelectedLibraryIds = ["movies"];

        model.SelectServer(server, new PlexConnection("http://unrelated.invalid:32400", true, "http"));

        Assert.Equal(Remote.Uri, model.PlexServerUrl);
        Assert.Equal(Remote.Uri, model.SelectedServerUri);
        Assert.Equal("server-token", model.PlexToken);
        Assert.Equal(profile, model.CurrentProfile);
        Assert.Equal([Remote.Uri], model.CurrentConnection.FallbackUrls);
        Assert.Equal(LibrarySelection.Selected(["movies"]), model.CurrentSelection);
        model.CancelPendingOperations();
        return Task.CompletedTask;
    });

    [Fact]
    public void EditingServerDuringRestoreNeverSendsSavedTokenToEditedServer() => Run(async f =>
    {
        InstallJellyfin(f.Settings, "https://server-A.invalid", "Alice", "account-A");
        f.Credentials.SuspendRead = true;
        var model = f.Model(restore: true);
        await Until(() => f.Credentials.PendingRead is not null);
        Assert.True(model.IsRestoring);
        model.JellyfinServerUrl = "https://server-B.invalid";
        model.JellyfinUsername = "Bob";
        Assert.False(model.IsRestoring);
        f.Credentials.PendingRead!.SetResult("account-A-token");
        await Settle();
        model.TestConnection();
        await Settle();
        Assert.False(model.IsJellyfinConnected);
        Assert.Equal("https://server-B.invalid", model.JellyfinServerUrl);
        Assert.Empty(f.Services.LibraryRequests);
        await Apply(model);
        Assert.Equal("https://server-A.invalid", f.Settings.JellyfinServerUrl);
        Assert.Equal("Alice", f.Settings.JellyfinUsername);
        Assert.Equal("account-A", f.Settings.JellyfinUserId);
        var snapshot = await f.Settings.LoadConnectionSnapshotAsync((_, _) => Task.FromResult("account-A-token"), default);
        Assert.Equal("https://server-a.invalid", snapshot.ServerUrl);
        Assert.Equal("account-A", snapshot.UserId);
    });

    [Fact]
    public void CloseDuringAuthenticationCancelsPromptAndPreservesExistingConnection() => Run(async f =>
    {
        var model = f.Model();
        SignIn(model);
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        await Apply(model);
        Assert.False(model.IsSigningIn);
        Assert.Equal("Sign-in canceled", model.SignInStatus);
        Assert.Equal("https://existing.invalid", model.PlexServerUrl);
        Assert.Equal("existing-token", model.PlexToken);
        Assert.Empty(f.Credentials.Saved);
        f.Services.Auth!.SetResult("late-token");
        await Settle();
        Assert.Equal("", model.AuthToken);
        Assert.Empty(model.DiscoveredServers);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingUnselectedNewAccountDoesNotSavePartialCredentials(bool cancel) => Run(async f =>
    {
        f.Services.Servers = [Server("One", "https://one.invalid", "one"), Server("Two", "https://two.invalid", "two")];
        var model = f.Model();
        SignIn(model);
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        f.Services.Auth!.SetResult("late-token");
        await Until(() => !model.IsSigningIn);
        Assert.Equal(2, model.DiscoveredServers.Count);
        Assert.Equal("", model.AuthToken);
        if (cancel) model.Cancel(() => { });
        else await Apply(model);
        Assert.Equal("https://existing.invalid", model.PlexServerUrl);
        Assert.Equal("existing-token", model.PlexToken);
        Assert.Empty(f.Credentials.Saved);
    });

    [Fact]
    public void CompletedServerSelectionSavesMatchingAccountAndServerTokens() => Run(async f =>
    {
        f.Services.Servers = [Server("One", "https://one.invalid", "one"), Server("Two", "https://two.invalid", "two")];
        var model = f.Model();
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        f.Services.Auth!.SetResult("late-token");
        await Until(() => !model.IsSigningIn);
        model.SelectServer(f.Services.Servers[1]);
        Assert.Equal("late-token", model.AuthToken);
        Assert.Equal("two", model.PlexToken);
        await Apply(model);
        Assert.Equal("late-token", f.Credentials.Stored[CredentialKeys.PlexAuthToken]);
        Assert.Equal("two", f.Credentials.Stored[CredentialKeys.PlexToken]);
        Assert.Equal(2, f.Credentials.Saved.Count);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProviderSwitchRejectsLateAuthentication(bool signOut) => Run(async f =>
    {
        var model = f.Model();
        model.SignInWithPlex();
        await Until(() => f.Services.Auth is not null);
        if (signOut) model.SignOut(); // the Mac's SignOutRejectsLateAuthentication
        else model.ProviderType = ProviderType.Jellyfin;
        f.Services.Servers = [Server("One", "https://one.invalid", "one")];
        f.Services.Auth!.SetResult("late-token");
        await Settle();
        Assert.Equal("", model.AuthToken);
        Assert.False(model.IsSignedIn);
        Assert.Empty(model.DiscoveredServers);
    });

    [Fact]
    public void OpeningOptionsDoesNotRewritePersistedValues() => Run(async f =>
    {
        f.Settings.GridRows = 42; // out of range: the draft clamps it, the file keeps it
        var before = f.File();
        var model = f.Model(restore: true);
        await Settle();
        Assert.Equal(10, model.GridRows);
        Assert.Equal(before, f.File());
    });

    [Fact]
    public void ProviderSwitchRejectsLateLibraries() => Run(async f =>
    {
        f.Services.SuspendLibraries = true;
        var model = f.Model();
        SignIn(model, "https://example.com");
        model.TestConnection();
        await Until(() => f.Services.LibraryRequest is not null);
        model.ProviderType = ProviderType.Jellyfin;
        f.Services.LibraryRequest!.SetResult([new("old", "Old account library", "movies")]);
        await Settle();
        Assert.Empty(model.DiscoveredLibraries);
        Assert.NotEqual(OptionsConnectionState.Connected(1), model.ConnectionState);
    });

    [Fact]
    public void UncheckingEveryLibraryProducesExplicitEmptySelection() => Run(f =>
    {
        var model = f.Model();
        model.DiscoveredLibraries = [new("a", "A", "movies"), new("b", "B", "movies")];
        model.SetLibrarySelected("a", false);
        Assert.Equal(["b"], model.SelectedLibraryIds);
        model.SetLibrarySelected("b", false);
        Assert.False(model.AllLibraries);
        Assert.Empty(model.SelectedLibraryIds);
        return Task.CompletedTask;
    });

    [Fact]
    public void StorageFailureKeepsOptionsOpenAndReportsActionableError() => Run(async f =>
    {
        f.Credentials.FailSave = true;
        var model = f.Model();
        model.SelectServer(Server("Test", "https://example.com", "test-token"));
        var dismissed = false;
        model.Apply(() => dismissed = true);
        await Until(() => !model.IsApplying);
        Assert.False(dismissed);
        Assert.Contains("Credential Manager", model.StorageMessage);
        Assert.Equal("", f.Settings.PlexServerUrl);
        Assert.Equal(0, f.Notifications);
    });

    [Fact]
    public void TryAgainAfterAFailedSaveKeepsTheStagedSignIn() => Run(async f =>
    {
        f.Credentials.Stored[CredentialKeys.PlexToken] = "old-servers-token";
        f.Credentials.FailSave = true;
        var model = f.Model();
        model.SelectServer(Server("Test", "https://new.invalid", "new-token"));
        model.Apply(() => { });
        await Until(() => !model.IsApplying);
        model.RetryCredentials();
        await Settle();
        Assert.Equal("new-token", model.CurrentConnection.Token);
    });

    [Fact]
    public void SettingsSaveFailureKeepsOptionsOpenAndWithdrawsTheRetargetedToken() => Run(async f =>
    {
        var model = f.Model();
        model.SelectServer(Server("Test", "https://example.com", "test-token"));
        // A directory where the file belongs makes the settings unreadable and unwritable.
        f.Settings.SaveTimeout = TimeSpan.FromMilliseconds(50);
        f.Credentials.AfterSave = () => System.IO.Directory.CreateDirectory(f.Directory.File("settings.json"));
        var dismissed = false;
        model.Apply(() => dismissed = true);
        await Until(() => !model.IsApplying);
        Assert.False(dismissed);
        Assert.StartsWith("Montage could not save your settings.", model.StorageMessage);
        Assert.Equal([CredentialKeys.PlexToken], f.Credentials.Cleared);
        Assert.Equal(0, f.Notifications);

        // Applying again once the file is writable saves the token again.
        System.IO.Directory.Delete(f.Directory.File("settings.json"));
        f.Credentials.AfterSave = null;
        await Apply(model);
        Assert.Equal("test-token", f.Credentials.Stored[CredentialKeys.PlexToken]);
        Assert.Equal("https://example.com", f.Settings.PlexServerUrl);
    });

    [Fact]
    public void CancelDiscardsDraftAndReopeningRestoresSavedValues() => Run(async f =>
    {
        var first = f.Model();
        var rows = first.GridRows;
        first.GridRows = 9;
        var dismissed = false;
        first.Cancel(() => dismissed = true);
        await Settle();
        Assert.True(dismissed);
        Assert.Equal(rows, f.Model().GridRows);
        Assert.Null(f.File());
    });

    [Fact]
    public void CancelDiscardsSettingsAndStagedSignOutWithoutCredentialWrites() => Run(async f =>
    {
        var model = f.Model();
        SignIn(model);
        model.GridRows = 8;
        model.ArtworkFraming = ArtworkFraming.Fit;
        model.MediaFilter = new MediaFilter { Genres = ["Drama"] };
        model.SignOut();
        Assert.False(model.IsSignedIn);
        Assert.Equal("Sign-out will take effect when you apply changes.", model.SignInStatus);
        var dismissed = false;
        model.Cancel(() => dismissed = true);
        await Settle();
        Assert.True(dismissed);
        Assert.Empty(f.Credentials.Saved);
        Assert.Empty(f.Credentials.Cleared);
        Assert.Null(f.File());
    });

    [Fact]
    public void ApplyingASignOutClearsBothTokensAndThatConnectionsArtwork() => Run(async f =>
    {
        f.Settings.PlexServerUrl = "https://gone.invalid";
        f.Settings.PlexAccountId = "42";
        var cache = f.Caches.CacheFor(f.Settings.ConnectionProfile.Namespace);
        Assert.True(await cache.Store("/art/1", Pipeline.Item(1)));
        var model = f.Model();
        model.SignOut();
        Assert.Equal(1, await cache.CountAsync());
        await Apply(model);
        Assert.Equal([CredentialKeys.PlexAuthToken, CredentialKeys.PlexToken], f.Credentials.Cleared);
        Assert.Equal(0, await cache.CountAsync());
        Assert.Equal("", f.Settings.PlexServerUrl);
    });

    [Fact]
    public void PresetsModifyPresentationButKeepLibrariesAndFilters() => Run(f =>
    {
        var model = f.Model();
        model.AllLibraries = false;
        model.SelectedLibraryIds = ["private-library"];
        model.MediaFilter = new MediaFilter { Genres = ["Drama"], UnwatchedOnly = true };
        var profile = model.CurrentProfile;
        var filter = model.MediaFilter;
        model.ApplyPreset(PresentationPreset.Calm);
        Assert.Equal((1, 1, 60.0), (model.GridRows, model.GridColumns, model.RotationInterval));
        Assert.False(model.ShowTitleReveal);
        Assert.Equal(ArtworkFraming.Fit, model.ArtworkFraming);
        Assert.Equal(2, model.TransitionDuration);
        Assert.Equal(PresentationPreset.Calm, model.ActivePreset);
        Assert.Equal(LibrarySelection.Selected(["private-library"]), model.CurrentSelection);
        Assert.Equal(filter, model.MediaFilter);
        Assert.Equal(profile, model.CurrentProfile);
        model.ApplyPreset(PresentationPreset.PosterWall);
        Assert.Equal(ImageSourceType.Posters, model.ImageSource);
        Assert.True(model.GridAutoColumns);
        Assert.Equal(filter, model.MediaFilter);
        Assert.Equal(PresentationPreset.PosterWall, model.ActivePreset);
        model.GridRows = 7;
        Assert.Null(model.ActivePreset);
        return Task.CompletedTask;
    });

    [Fact]
    public void ShorterTimingPullsDependentDurationsWithIt() => Run(f =>
    {
        var model = f.Model();
        model.RotationInterval = 30;
        model.TransitionDuration = 3;
        model.TitleDisplayDuration = 20;
        model.RotationInterval = 2;
        Assert.Equal((1.5, 0.5), (model.TransitionDuration, model.TitleDisplayDuration));
        return Task.CompletedTask;
    });

    private static async Task<OptionsViewModel> Preparing(OptionsFixture f, bool refresh = false)
    {
        var model = f.Model();
        SignIn(model, "https://refresh.invalid");
        if (refresh) model.RefreshArtwork();
        else model.PrepareForOffline();
        await Until(() => f.Preparation.Pending is not null);
        Assert.True(model.IsManagingCache);
        return model;
    }

    [Fact]
    public void RefreshUsesReplacementModeAndCanceledLateCompletionDoesNotPublish() => Run(async f =>
    {
        var model = await Preparing(f, refresh: true);
        model.CancelArtworkPreparation();
        var message = model.PreparationMessage;
        f.Preparation.Finish();
        await Settle();
        await f.Preparation.Progress!(new(1, 1, 1));
        Assert.Equal([true], f.Preparation.RefreshFlags);
        Assert.False(model.IsManagingCache);
        Assert.Null(model.PreparationProgress);
        Assert.Equal(message, model.PreparationMessage);
    });

    [Fact]
    public void ProgressFromAThreadPoolThreadIsPublishedOnTheViewModelsThread() => Run(async f =>
    {
        var model = await Preparing(f);
        var thread = Environment.CurrentManagedThreadId;
        var publishedOn = 0;
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.PreparationProgress)) publishedOn = Environment.CurrentManagedThreadId;
        };
        await Task.Run(() => f.Preparation.Progress!(new(1, 4, 1)));
        Assert.Equal(thread, publishedOn);
        Assert.Equal("1 of 4 titles checked · 1 images downloaded", model.PreparationMessage);
        f.Preparation.Finish();
        await Until(() => !model.IsManagingCache);
        Assert.Equal("Checked 1 titles · 1 images downloaded.", model.PreparationMessage);
    });

    [Fact]
    public void DisplaySleepCancelsBulkPreparation() => Run(async f =>
    {
        var model = await Preparing(f);
        model.ShowArtworkPreview();
        await Task.Run(f.Platform.Sleep);
        await Until(() => !model.IsManagingCache);
        Assert.Contains("display sleeps", model.PreparationMessage);
        Assert.False(model.IsPreviewing);
        f.Preparation.Finish();
    });

    [Fact]
    public void SeriousHeatCancelsPreparationAndRefusesANewOne() => Run(async f =>
    {
        var model = await Preparing(f);
        await Task.Run(() => f.Platform.Heat(ThermalState.Fair));
        await Settle();
        Assert.True(model.IsManagingCache);
        await Task.Run(() => f.Platform.Heat(ThermalState.Serious));
        await Until(() => !model.IsManagingCache);
        Assert.Equal("Preparation canceled while the PC cools down. Downloaded artwork was kept.", model.PreparationMessage);
        model.PrepareForOffline();
        Assert.Equal("Let the PC cool down before preparing artwork.", model.PreparationMessage);
        Assert.Single(f.Preparation.RefreshFlags);
    });

    [Fact]
    public void CancelDiscardsStagedLocalFolder() => Run(async f =>
    {
        using var folder = new TempDirectory();
        var model = f.Model();
        model.ProviderType = ProviderType.Local;
        model.StageLocalFolder(folder.Path);
        Assert.NotNull(model.LocalFolder);
        Assert.Equal(System.IO.Path.GetFileName(folder.Path), model.LocalFolderName);
        Assert.Equal(model.LocalFolder!.Identity, model.CurrentProfile.AccountId);
        model.Cancel(() => { });
        await Settle();
        Assert.Null(f.File());
    });

    [Fact]
    public void ApplySavesTheChosenFolderWithoutCredentials() => Run(async f =>
    {
        using var folder = new TempDirectory();
        var model = f.Model();
        model.ProviderType = ProviderType.Local;
        model.ChooseLocalFolder();
        f.Platform.Picker!.SetResult(folder.Path);
        await Until(() => model.LocalFolder is not null);
        await Apply(model);
        Assert.Equal(ProviderType.Local, f.Settings.ProviderType);
        Assert.Equal(model.LocalFolder, f.Settings.LocalFolder);
        Assert.Equal(model.LocalFolderIdentity, f.Settings.LocalFolderIdentity);
        Assert.Empty(f.Credentials.Saved);
    });

    [Fact]
    public void FolderChosenAfterSwitchingSourceIsIgnored() => Run(async f =>
    {
        using var folder = new TempDirectory();
        var model = f.Model();
        model.ProviderType = ProviderType.Local;
        model.ChooseLocalFolder();
        model.ProviderType = ProviderType.Plex;
        f.Platform.Picker!.SetResult(folder.Path);
        await Settle();
        Assert.Null(model.LocalFolder);
    });

    [Fact]
    public void CancelHidesEmbeddedPreviewWithoutSaving() => Run(f =>
    {
        var model = f.Model();
        model.ShowArtworkPreview();
        Assert.False(model.IsPreviewing); // nothing to show before signing in
        SignIn(model);
        model.ShowArtworkPreview();
        Assert.True(model.IsPreviewing);
        model.Cancel(() => { });
        Assert.False(model.IsPreviewing);
        Assert.Null(f.File());
        return Task.CompletedTask;
    });

    [Fact]
    public void UnreadableCredentialsOfferARetry() => Run(async f =>
    {
        f.Settings.PlexServerUrl = "https://saved.invalid";
        f.Credentials.Stored[CredentialKeys.PlexToken] = "saved-token";
        f.Credentials.FailRead = true;
        var model = f.Model(restore: true);
        await Until(() => model.StorageMessage.Length > 0);
        Assert.False(model.IsRestoring);
        Assert.False(model.IsSignedIn);
        f.Credentials.FailRead = false;
        model.RetryCredentials();
        await Until(() => model.ConnectionState.Kind == OptionsConnectionKind.Connected);
        Assert.Equal("", model.StorageMessage);
        Assert.Equal("saved-token", model.CurrentConnection.Token);
    });

    [Fact]
    public void PasswordIsClearedAfterSignInAndWhenLeavingTheSource() => Run(async f =>
    {
        var model = f.Model();
        model.ProviderType = ProviderType.Jellyfin;
        model.JellyfinServerUrl = "https://jelly.invalid/";
        model.JellyfinUsername = "Alice";
        model.JellyfinPassword = "secret";
        model.ConnectToJellyfin();
        await Until(() => model.IsJellyfinConnected);
        Assert.Equal(("https://jelly.invalid", "Alice", "secret"), f.Services.SignIn);
        Assert.Equal("", model.JellyfinPassword);
        model.JellyfinPassword = "typed again";
        model.ProviderType = ProviderType.Plex;
        Assert.Equal("", model.JellyfinPassword);
        await Apply(model);
        Assert.DoesNotContain("secret", f.File()!);
    });

    [Fact]
    public void ChangingLibrariesReloadsTheAvailableFilters() => Run(async f =>
    {
        f.Services.Libraries = [new("a", "A", "movies"), new("b", "B", "movies")];
        var model = f.Model();
        model.SelectServer(Server("Test", "https://example.com", "test-token"));
        await Until(() => model.FilterOptions.Genres.Count > 0);
        model.SetLibrarySelected("a", false);
        await Until(() => f.Services.FilterRequests[^1].SequenceEqual(["b"]));
        f.Services.FilterFailure = new InvalidOperationException("no");
        model.RefreshFilterOptions();
        await Until(() => model.FilterStatus == "Available filters could not be loaded. Your saved choices are preserved.");
    });

    [Fact]
    public void DiagnosticsCarryNoAddressTitleOrCredential() => Run(async f =>
    {
        f.Services.Libraries = [new("lib-secret", "Family Films", "movies")];
        var model = f.Model();
        model.SelectServer(Server("Basement Server", "https://private-host.invalid", "private-token"));
        await Until(() => model.DiagnosticSummary.Length > 0);
        model.CopyDiagnostics();
        var text = Assert.Single(f.Platform.Copied);
        Assert.Equal("Montage 1.2.3 (45)\nWindows 11 (test)\nProvider: Plex\nGrid: 3 × 4\nArtwork: Backgrounds\n"
            + "Cache: 0 images · 0 bytes\nCredential storage: Windows Credential Manager\n", text);
        Assert.Equal(3, model.OfflineReadiness.ReadyTitles);
    });

    [Fact]
    public void DisposeStopsListeningToThePlatform() => Run(f =>
    {
        var model = f.Model();
        Assert.True(f.Platform.HasSubscribers);
        model.Dispose();
        Assert.False(f.Platform.HasSubscribers);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("https://a.invalid", true, "Local network · HTTPS")]
    [InlineData("http://10.0.0.2:32400", true, "Direct LAN (HTTP) · Unencrypted")]
    [InlineData("https://a.invalid", false, "Remote · HTTPS")]
    [InlineData("http://a.invalid", false, "Remote · HTTP · Unencrypted")]
    public void ConnectionsAreLabeledByReachAndEncryption(string uri, bool local, string label) =>
        Assert.Equal(label, OptionsViewModel.ConnectionLabel(new PlexConnection(uri, local, null)));
}

public class ArtworkPreviewControllerTests
{
    private sealed class Session(SaverSettings settings, ConnectionSnapshot connection) : IArtworkPreviewSession
    {
        public SaverSettings Settings => settings;
        public ConnectionSnapshot Connection => connection;
        public bool Running { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? StartFailure { get; init; }
        public void Start()
        {
            if (StartFailure is not null) throw StartFailure;
            Running = true;
        }
        public void Stop() => Running = false;
        public void Dispose() => Disposed = true;
    }

    private static readonly SaverSettings Draft = new(1, 1, false, 60, ImageSourceType.Fanart, false, 2,
        LibrarySelection.Selected([]), ArtworkFraming.Fit);
    private static readonly ConnectionSnapshot Connection = new(ProviderType.Plex, "", "", "", "preview-test");

    private static (ArtworkPreviewController, List<Session>) Make()
    {
        var sessions = new List<Session>();
        var controller = new ArtworkPreviewController((settings, connection) =>
        {
            sessions.Add(new Session(settings, connection));
            return sessions[^1];
        }, error => Assert.Fail(error.Message), TimeSpan.FromMilliseconds(20));
        return (controller, sessions);
    }

    [Fact]
    public void EmbeddedPreviewUsesDraftAndStopsWhenDismantled() => SingleThreadContext.Run(() =>
    {
        var (controller, sessions) = Make();
        controller.Mount(Draft, Connection);
        var session = Assert.Single(sessions);
        Assert.True(session.Running);
        Assert.Same(Draft, session.Settings);
        controller.Stop();
        Assert.False(session.Running);
        Assert.True(session.Disposed);
        Assert.Null(controller.Session);
        return Task.CompletedTask;
    });

    [Fact]
    public void EmbeddedPreviewCanRemountAndRejectPendingUpdatesAfterStop() => SingleThreadContext.Run(async () =>
    {
        var (controller, sessions) = Make();
        controller.Mount(Draft, Connection);
        controller.Update(Draft.Applying(PresentationPreset.PosterWall), Connection);
        controller.Stop();
        await Task.Delay(100);
        Assert.False(Assert.Single(sessions).Running);
        controller.Mount(Draft, Connection);
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[1].Running);
        controller.Stop();
    });

    [Fact]
    public void ASessionThatCannotBeMadeOrStartedIsReportedAndDisposed() => SingleThreadContext.Run(() =>
    {
        var failures = new List<string>();
        var session = new Session(Draft, Connection) { StartFailure = new InvalidOperationException("no start") };
        var unstartable = new ArtworkPreviewController((_, _) => session, e => failures.Add(e.Message));
        unstartable.Mount(Draft, Connection);
        Assert.True(session.Disposed);
        Assert.Null(unstartable.Session);

        var unmakeable = new ArtworkPreviewController((_, _) => throw new InvalidOperationException("no session"),
            e => failures.Add(e.Message));
        unmakeable.Mount(Draft, Connection);
        Assert.Null(unmakeable.Session);
        Assert.Equal(["no start", "no session"], failures);
        return Task.CompletedTask;
    });

    [Fact]
    public void ARestartThatFailsIsReportedInsteadOfThrown() => SingleThreadContext.Run(async () =>
    {
        var failures = new List<string>();
        var sessions = new List<Session>();
        var controller = new ArtworkPreviewController((settings, connection) =>
        {
            if (sessions.Count > 0) throw new InvalidOperationException("no restart");
            sessions.Add(new Session(settings, connection));
            return sessions[0];
        }, e => failures.Add(e.Message), TimeSpan.FromMilliseconds(20));
        controller.Mount(Draft, Connection);
        controller.Update(Draft.Applying(PresentationPreset.PosterWall), Connection);
        Assert.True(await SingleThreadContext.WaitUntil(() => failures.Count == 1));
        Assert.True(sessions[0].Disposed);
        Assert.Null(controller.Session);
    });

    [Fact]
    public void EditsAreCoalescedIntoOneRestartWithTheLatestDraft() => SingleThreadContext.Run(async () =>
    {
        var (controller, sessions) = Make();
        controller.Mount(Draft, Connection);
        controller.Update(Draft, Connection); // unchanged
        controller.Update(Draft.Applying(PresentationPreset.PosterWall), Connection);
        controller.Update(Draft.Applying(PresentationPreset.Mosaic), Connection);
        Assert.True(sessions[0].Running); // the old picture stays until the edit settles
        Assert.True(await SingleThreadContext.WaitUntil(() => sessions.Count == 2));
        await Task.Delay(100);
        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[0].Disposed);
        Assert.Equal(Draft.Applying(PresentationPreset.Mosaic), sessions[1].Settings);
        controller.Stop();
    });
}
