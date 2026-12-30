using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Plex;
using Montage.Core.Playback;
using Montage.Core.Providers;
using Montage.Core.Settings;

namespace Montage.Core.Options;

/// <summary>
/// The Options window's draft: nothing is saved until <see cref="Apply"/>. Create and use it on
/// one thread with a <see cref="SynchronizationContext"/>; events from the platform and from
/// preparation are posted back to it.
/// </summary>
public sealed class OptionsViewModel : INotifyPropertyChanged, IDisposable
{
    private sealed record JellyfinMetadata(string ServerUrl, string Username, string UserId)
    {
        public ConnectionProfile Profile => new(ProviderType.Jellyfin, ServerUrl, UserId);
    }

    private sealed record StagedJellyfin(JellyfinMetadata Metadata, string Token);

    private readonly SettingsStore _settings;
    private readonly MontageEnvironment _environment;
    private readonly IOptionsServices _services;
    private readonly IOptionsCredentials _credentials;
    private readonly IOfflineArtworkPreparing _preparation;
    private readonly DiskCacheCoordinator _caches;
    private readonly IOptionsPlatform _platform;
    private readonly Action _notifyConfigurationChanged;
    private readonly SynchronizationContext _context;

    private readonly HashSet<string> _dirtyCredentials = new(StringComparer.Ordinal);
    private readonly HashSet<string> _credentialsToClear = new(StringComparer.Ordinal);
    private readonly HashSet<ConnectionProfile> _cacheProfilesToClear = [];
    private readonly Dictionary<ConnectionProfile, LibrarySelection> _profileSelections = [];
    private readonly Dictionary<ConnectionProfile, MediaFilter> _profileFilters = [];

    private string? _pendingAuthToken;
    private string? _pendingPlexAccountId;
    private string _jellyfinToken = "";
    private string _jellyfinUserId = "";
    private JellyfinMetadata _installedJellyfin;
    private StagedJellyfin? _stagedJellyfin;
    private bool _updatesConnectionInternally;
    private string _plexAccountId = "";
    private string _plexServerId = "";
    private IReadOnlyList<string> _plexFallbackUrls = [];
    private bool _disconnectedJellyfin;

    // What was on disk when the draft was loaded. Apply writes only what the draft changed, so it
    // never puts an address beside a token that another process saved for a different server.
    private ProviderType _loadedProvider;
    private PlexBinding _loadedPlex;
    private (LocalFolderReference? Folder, string Identity) _loadedFolder;

    private readonly record struct PlexBinding(string Url, string AccountId, string ServerId,
        IReadOnlyList<string> Fallbacks)
    {
        public bool Matches(PlexBinding other) => Url == other.Url && AccountId == other.AccountId
            && ServerId == other.ServerId && Fallbacks.SequenceEqual(other.Fallbacks);
    }

    private CancellationTokenSource? _filterTask;
    private CancellationTokenSource? _folderPick;
    private CancellationTokenSource? _operationTask;
    private CancellationTokenSource? _restoreTask;
    private CancellationTokenSource? _cacheTask;
    private CancellationTokenSource? _diagnosticTask;
    private int _cacheOperation;
    private int _generation;
    private bool _draftCheckPending;
    private SaverSettings _checkedSettings;
    private LibrarySelection _checkedSelection;
    private bool _disposed;

    public OptionsViewModel(SettingsStore settings, MontageEnvironment environment, IOptionsServices services,
        IOptionsCredentials credentials, IOfflineArtworkPreparing preparation, DiskCacheCoordinator caches,
        IOptionsPlatform platform, Action notifyConfigurationChanged, bool restoreCredentials = true)
    {
        _settings = settings;
        _environment = environment;
        _services = services;
        _credentials = credentials;
        _preparation = preparation;
        _caches = caches;
        _platform = platform;
        _notifyConfigurationChanged = notifyConfigurationChanged;
        _context = SynchronizationContext.Current
            ?? throw new InvalidOperationException("Options needs a synchronization context.");

        settings.Reload();
        var saved = settings.SettingsSnapshot();
        _gridRows = saved.Rows;
        _gridColumns = saved.Columns;
        _gridAutoColumns = saved.AutoColumns;
        _rotationInterval = saved.RotationInterval;
        _imageSource = saved.ImageSource;
        _artworkFraming = saved.ArtworkFraming;
        _transitionDuration = saved.TransitionDuration;
        _showTitleReveal = saved.ShowTitleReveal;
        _titleDisplayDuration = saved.TitleDisplayDuration;
        LocalFolder = settings.LocalFolder;
        LocalFolderIdentity = settings.LocalFolderIdentity;
        LocalFolderName = LocalFolder?.DisplayName ?? "";
        _providerType = settings.ProviderType;
        _plexServerUrl = settings.PlexServerUrl;
        SelectedServerUri = _plexServerUrl;
        _plexAccountId = settings.PlexAccountId;
        _plexServerId = settings.PlexServerId;
        _plexFallbackUrls = settings.PlexFallbackUrls;
        _jellyfinServerUrl = settings.JellyfinServerUrl;
        _jellyfinUsername = settings.JellyfinUsername;
        _jellyfinUserId = settings.JellyfinUserId;
        _installedJellyfin = new(_jellyfinServerUrl, _jellyfinUsername, _jellyfinUserId);
        _loadedProvider = _providerType;
        _loadedPlex = new(_plexServerUrl, _plexAccountId, _plexServerId, _plexFallbackUrls);
        _loadedFolder = (LocalFolder, LocalFolderIdentity);
        LoadSelection(CurrentProfile);
        _checkedSettings = DraftSettings;
        _checkedSelection = CurrentSelection;

        platform.DisplaySlept += OnDisplaySlept;
        platform.ThermalStateChanged += OnThermalStateChanged;
        if (restoreCredentials) Restore();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ===== Draft fields =====

    private string _plexServerUrl;
    public string PlexServerUrl
    {
        get => _plexServerUrl;
        set { if (Set(ref _plexServerUrl, value)) ConnectionInputChanged(ProviderType.Plex); }
    }

    private string _plexToken = "";
    public string PlexToken { get => _plexToken; internal set => Set(ref _plexToken, value); }

    private int _gridRows;
    public int GridRows { get => _gridRows; set => SetDraft(ref _gridRows, value); }

    private int _gridColumns;
    public int GridColumns { get => _gridColumns; set => SetDraft(ref _gridColumns, value); }

    private bool _gridAutoColumns;
    public bool GridAutoColumns { get => _gridAutoColumns; set => SetDraft(ref _gridAutoColumns, value); }

    private double _rotationInterval;
    public double RotationInterval
    {
        get => _rotationInterval;
        set
        {
            if (!SetDraft(ref _rotationInterval, value)) return;
            TitleDisplayDuration = Math.Min(TitleDisplayDuration, Math.Max(0.5, value - TransitionDuration));
            TransitionDuration = Math.Min(TransitionDuration, value - 0.5);
        }
    }

    private ImageSourceType _imageSource;
    public ImageSourceType ImageSource { get => _imageSource; set => SetDraft(ref _imageSource, value); }

    private ArtworkFraming _artworkFraming;
    public ArtworkFraming ArtworkFraming { get => _artworkFraming; set => SetDraft(ref _artworkFraming, value); }

    private double _transitionDuration;
    public double TransitionDuration
    {
        get => _transitionDuration;
        set
        {
            if (!SetDraft(ref _transitionDuration, value)) return;
            TitleDisplayDuration = Math.Min(TitleDisplayDuration, Math.Max(0.5, RotationInterval - value));
        }
    }

    private bool _showTitleReveal;
    public bool ShowTitleReveal { get => _showTitleReveal; set => SetDraft(ref _showTitleReveal, value); }

    private double _titleDisplayDuration;
    public double TitleDisplayDuration { get => _titleDisplayDuration; set => SetDraft(ref _titleDisplayDuration, value); }

    private MediaFilter _mediaFilter = new();
    public MediaFilter MediaFilter { get => _mediaFilter; set => SetDraft(ref _mediaFilter, value); }

    private bool _allLibraries = true;
    public bool AllLibraries { get => _allLibraries; set => SetDraft(ref _allLibraries, value); }

    private HashSet<string> _selectedLibraryIds = new(StringComparer.Ordinal);
    public IReadOnlyCollection<string> SelectedLibraryIds
    {
        get => _selectedLibraryIds;
        set
        {
            if (_selectedLibraryIds.SetEquals(value)) return;
            _selectedLibraryIds = new(value, StringComparer.Ordinal);
            Raise();
            ScheduleDraftCheck();
        }
    }

    private ProviderType _providerType;
    public ProviderType ProviderType
    {
        get => _providerType;
        set
        {
            var old = _providerType;
            if (!Set(ref _providerType, value)) return;
            ProviderChanged(old);
            ScheduleDraftCheck();
        }
    }

    private string _jellyfinServerUrl;
    public string JellyfinServerUrl
    {
        get => _jellyfinServerUrl;
        set { if (Set(ref _jellyfinServerUrl, value)) ConnectionInputChanged(ProviderType.Jellyfin); }
    }

    private string _jellyfinUsername;
    public string JellyfinUsername
    {
        get => _jellyfinUsername;
        set { if (Set(ref _jellyfinUsername, value)) ConnectionInputChanged(ProviderType.Jellyfin); }
    }

    private string _jellyfinPassword = "";
    /// <summary>Held only while the field is on screen or a sign-in is running; never saved.</summary>
    public string JellyfinPassword { get => _jellyfinPassword; set => Set(ref _jellyfinPassword, value); }

    // ===== Status =====

    private MediaFilterOptions _filterOptions = new();
    public MediaFilterOptions FilterOptions { get => _filterOptions; private set => Set(ref _filterOptions, value); }

    private string _filterStatus = "";
    public string FilterStatus { get => _filterStatus; private set => Set(ref _filterStatus, value); }

    private LocalFolderReference? _localFolder;
    public LocalFolderReference? LocalFolder { get => _localFolder; private set => Set(ref _localFolder, value); }
    public string LocalFolderIdentity { get; private set; }

    private string _localFolderName = "";
    public string LocalFolderName { get => _localFolderName; private set => Set(ref _localFolderName, value); }

    private IReadOnlyList<MediaLibrary> _discoveredLibraries = [];
    public IReadOnlyList<MediaLibrary> DiscoveredLibraries
    {
        get => _discoveredLibraries;
        internal set => Set(ref _discoveredLibraries, value);
    }

    private bool _isSigningIn;
    public bool IsSigningIn { get => _isSigningIn; private set => Set(ref _isSigningIn, value); }

    private string _signInStatus = "";
    public string SignInStatus { get => _signInStatus; private set => Set(ref _signInStatus, value); }

    private bool _isSignedIn;
    public bool IsSignedIn { get => _isSignedIn; internal set => Set(ref _isSignedIn, value); }

    private IReadOnlyList<PlexServer> _discoveredServers = [];
    public IReadOnlyList<PlexServer> DiscoveredServers
    {
        get => _discoveredServers;
        private set => Set(ref _discoveredServers, value);
    }

    public string SelectedServerUri { get; private set; }

    private bool _isJellyfinConnected;
    public bool IsJellyfinConnected { get => _isJellyfinConnected; private set => Set(ref _isJellyfinConnected, value); }

    private bool _isJellyfinConnecting;
    public bool IsJellyfinConnecting { get => _isJellyfinConnecting; private set => Set(ref _isJellyfinConnecting, value); }

    private string _jellyfinStatus = "";
    public string JellyfinStatus { get => _jellyfinStatus; private set => Set(ref _jellyfinStatus, value); }

    private OptionsConnectionState _connectionState = OptionsConnectionState.Idle;
    public OptionsConnectionState ConnectionState { get => _connectionState; private set => Set(ref _connectionState, value); }

    private string _storageMessage = "";
    public string StorageMessage { get => _storageMessage; private set => Set(ref _storageMessage, value); }

    private bool _isApplying;
    public bool IsApplying { get => _isApplying; private set => Set(ref _isApplying, value); }

    private bool _isPreviewing;
    public bool IsPreviewing { get => _isPreviewing; private set => Set(ref _isPreviewing, value); }

    private string _previewMessage = "";
    public string PreviewMessage { get => _previewMessage; private set => Set(ref _previewMessage, value); }

    private bool _isRestoring;
    public bool IsRestoring { get => _isRestoring; private set => Set(ref _isRestoring, value); }

    private string _diagnosticSummary = "";
    public string DiagnosticSummary { get => _diagnosticSummary; private set => Set(ref _diagnosticSummary, value); }

    private string _cacheMessage = "";
    public string CacheMessage { get => _cacheMessage; private set => Set(ref _cacheMessage, value); }

    private bool _isManagingCache;
    public bool IsManagingCache { get => _isManagingCache; private set => Set(ref _isManagingCache, value); }

    private OfflineArtworkReadiness _offlineReadiness = OfflineArtworkReadiness.Empty;
    public OfflineArtworkReadiness OfflineReadiness { get => _offlineReadiness; private set => Set(ref _offlineReadiness, value); }

    private OfflineArtworkProgress? _preparationProgress;
    public OfflineArtworkProgress? PreparationProgress
    {
        get => _preparationProgress;
        private set => Set(ref _preparationProgress, value);
    }

    private string _preparationMessage = "";
    public string PreparationMessage { get => _preparationMessage; private set => Set(ref _preparationMessage, value); }

    public string AuthToken { get; private set; } = "";

    // ===== Derived =====

    public bool IsTesting => ConnectionState.Kind == OptionsConnectionKind.Testing;
    public string TestMessage => ConnectionState.Message;

    public bool IsConnected => ProviderType switch
    {
        ProviderType.Plex => IsSignedIn,
        ProviderType.Jellyfin => IsJellyfinConnected,
        _ => LocalFolder is not null,
    };

    public MediaFilterCapabilities FilterCapabilities => ProviderType.FilterCapabilities();

    public bool UsesHttp =>
        ProviderType != ProviderType.Local
        && ServerEndpoint.TryParse(ProviderType == ProviderType.Plex ? PlexServerUrl : JellyfinServerUrl, out var endpoint)
        && !endpoint.IsSecure;

    public ConnectionProfile CurrentProfile => ProfileFor(ProviderType);

    public LibrarySelection CurrentSelection =>
        AllLibraries ? LibrarySelection.All : LibrarySelection.Selected(_selectedLibraryIds);

    public ConnectionSnapshot CurrentConnection
    {
        get
        {
            var profile = CurrentProfile;
            var token = ProviderType switch
            {
                ProviderType.Plex => PlexToken,
                ProviderType.Jellyfin => _jellyfinToken,
                _ => "",
            };
            return new ConnectionSnapshot(ProviderType, profile.ServerUrl, token,
                ProviderType == ProviderType.Jellyfin ? _jellyfinUserId : "", profile.AccountId, profile.ServerId,
                ProviderType == ProviderType.Plex ? _plexFallbackUrls : null,
                ProviderType == ProviderType.Local ? LocalFolder : null);
        }
    }

    public SaverSettings DraftSettings => new(GridRows, GridColumns, GridAutoColumns, RotationInterval, ImageSource,
        ShowTitleReveal, TitleDisplayDuration, CurrentSelection, ArtworkFraming, TransitionDuration,
        MediaFilter.SupportedBy(FilterCapabilities));

    public static string ConnectionLabel(PlexConnection connection)
    {
        var secure = ServerEndpoint.TryParse(connection.Uri, out var endpoint) && endpoint.IsSecure;
        if (connection.Local) return secure ? "Local network · HTTPS" : "Direct LAN (HTTP) · Unencrypted";
        return secure ? "Remote · HTTPS" : "Remote · HTTP · Unencrypted";
    }

    // ===== Libraries and filters =====

    public bool IsLibrarySelected(string id) => AllLibraries || _selectedLibraryIds.Contains(id);

    public void SetLibrarySelected(string id, bool selected)
    {
        if (AllLibraries)
        {
            AllLibraries = false;
            SelectedLibraryIds = DiscoveredLibraries.Select(l => l.Id).ToList();
        }
        var ids = new HashSet<string>(_selectedLibraryIds, StringComparer.Ordinal);
        if (selected) ids.Add(id);
        else ids.Remove(id);
        SelectedLibraryIds = ids;
    }

    public void SetGenre(string genre, bool selected) =>
        MediaFilter = MediaFilter with { Genres = Toggled(MediaFilter.Genres, genre, selected) };

    public void SetCollection(string collection, bool selected) =>
        MediaFilter = MediaFilter with { Collections = Toggled(MediaFilter.Collections, collection, selected) };

    private static List<string> Toggled(IReadOnlyList<string> values, string value, bool selected)
    {
        var result = values.Where(v => v != value).ToList();
        if (selected) result.Add(value);
        return result;
    }

    public void RefreshFilterOptions()
    {
        _filterTask?.Cancel();
        var connection = CurrentConnection;
        if (!IsConnected || ProviderType == ProviderType.Local)
        {
            FilterOptions = new MediaFilterOptions();
            return;
        }
        var selection = CurrentSelection;
        var libraryIds = DiscoveredLibraries.Where(l => selection.Includes(l.Id)).Select(l => l.Id).ToList();
        FilterStatus = "Loading available filters…";
        _filterTask = Start(async ct =>
        {
            try
            {
                var options = await _services.FilterOptionsAsync(connection, libraryIds, ct);
                if (ct.IsCancellationRequested || !CurrentProfile.Equals(connection.Profile)) return;
                FilterOptions = options;
                FilterStatus = "";
            }
            catch (Exception)
            {
                if (ct.IsCancellationRequested || !CurrentProfile.Equals(connection.Profile)) return;
                FilterStatus = "Available filters could not be loaded. Your saved choices are preserved.";
            }
        });
    }

    // ===== Connection =====

    private ConnectionProfile ProfileFor(ProviderType provider) => provider switch
    {
        ProviderType.Plex => new(ProviderType.Plex, PlexServerUrl, _plexAccountId, _plexServerId),
        ProviderType.Jellyfin => new(ProviderType.Jellyfin, JellyfinServerUrl, _jellyfinUserId),
        _ => new(ProviderType.Local, "", LocalFolderIdentity),
    };

    // Profile equality ignores the address of a server with an identifier; a request must not.
    private bool IsCurrent(ConnectionProfile profile) =>
        CurrentProfile.Equals(profile) && CurrentProfile.ServerUrl == profile.ServerUrl;

    private void LoadSelection(ConnectionProfile profile)
    {
        MediaFilter = (_profileFilters.GetValueOrDefault(profile) ?? _settings.MediaFilterFor(profile))
            .SupportedBy(profile.Provider.FilterCapabilities());
        var selection = _profileSelections.GetValueOrDefault(profile) ?? _settings.LibrarySelectionFor(profile);
        AllLibraries = selection is not LibrarySelection.SelectedLibraries;
        SelectedLibraryIds = selection is LibrarySelection.SelectedLibraries selected ? selected.Ids.ToList() : [];
    }

    private void RememberChoices(ConnectionProfile profile)
    {
        _profileSelections[profile] = CurrentSelection;
        _profileFilters[profile] = MediaFilter;
    }

    private void CancelOperations()
    {
        _generation++;
        _operationTask?.Cancel();
        _restoreTask?.Cancel();
        _filterTask?.Cancel();
        IsSigningIn = false;
        IsJellyfinConnecting = false;
        IsRestoring = false;
        ConnectionState = OptionsConnectionState.Idle;
    }

    public void CancelPendingOperations()
    {
        var canceledPlexSignIn = IsSigningIn || _pendingAuthToken is not null;
        var canceledJellyfinSignIn = IsJellyfinConnecting;
        CancelOperations();
        _cacheTask?.Cancel();
        _diagnosticTask?.Cancel();
        _folderPick?.Cancel();
        _folderPick = null;
        ForgetPendingSignIn();
        DiscoveredServers = [];
        JellyfinPassword = "";
        IsSignedIn = PlexServerUrl.Length > 0 && PlexToken.Length > 0;
        if (canceledPlexSignIn) SignInStatus = "Sign-in canceled";
        if (canceledJellyfinSignIn) JellyfinStatus = "Connection canceled";
        _cacheOperation++;
        IsManagingCache = false;
        PreparationProgress = null;
    }

    private void ForgetPendingSignIn()
    {
        _pendingAuthToken = null;
        _pendingPlexAccountId = null;
    }

    private bool Accepts(int generation, ProviderType provider, CancellationToken ct) =>
        generation == _generation && provider == ProviderType && !ct.IsCancellationRequested;

    private void ConnectionInputChanged(ProviderType provider)
    {
        if (_updatesConnectionInternally) return;
        CancelArtworkPreparation();
        CloseArtworkPreview();
        if (provider == ProviderType.Jellyfin)
        {
            var bound = _stagedJellyfin?.Metadata ?? _installedJellyfin;
            if (Canonical(JellyfinServerUrl) != Canonical(bound.ServerUrl) || JellyfinUsername != bound.Username)
            {
                // Draft fields never retarget an existing or newly authenticated credential. Only
                // a successful sign-in establishes a new binding.
                _jellyfinToken = "";
                _jellyfinUserId = "";
                _stagedJellyfin = null;
                _dirtyCredentials.Remove(CredentialKeys.JellyfinAccessToken);
                IsJellyfinConnected = false;
                DiscoveredLibraries = [];
                JellyfinStatus = "Connection details changed. Connect again.";
            }
        }
        if (provider == ProviderType && (IsRestoring || IsTesting || IsJellyfinConnecting))
        {
            CancelOperations();
            DiscoveredLibraries = [];
            if (provider == ProviderType.Jellyfin) JellyfinStatus = "Connection details changed. Connect again.";
        }
    }

    private static string Canonical(string url) =>
        ServerEndpoint.TryParse(url, out var endpoint) ? endpoint.CanonicalUrl : url;

    private void ProviderChanged(ProviderType oldProvider)
    {
        RememberChoices(ProfileFor(oldProvider));
        CancelArtworkPreparation();
        CloseArtworkPreview();
        FilterOptions = new MediaFilterOptions();
        FilterStatus = "";
        CancelOperations();
        DiscoveredLibraries = [];
        JellyfinPassword = "";
        ForgetPendingSignIn();
        DiscoveredServers = [];
        LoadSelection(CurrentProfile);
        if (IsConnected) TestConnection();
        else Restore();
    }

    /// <summary>"Try again" after a credential could not be read.</summary>
    public void RetryCredentials() => Restore();

    private void Restore()
    {
        if (ProviderType == ProviderType.Local)
        {
            TestConnection();
            return;
        }
        string[] keys = ProviderType == ProviderType.Plex
            ? [CredentialKeys.PlexToken, CredentialKeys.PlexAuthToken]
            : [CredentialKeys.JellyfinAccessToken];
        // A staged sign-in or sign-out outranks what is saved, which may belong to another server.
        if (_credentialsToClear.Overlaps(keys) || _dirtyCredentials.Overlaps(keys)) return;
        CancelOperations();
        var id = _generation;
        var provider = ProviderType;
        var original = CurrentProfile;
        var originalUsername = JellyfinUsername;
        IsRestoring = true;
        _restoreTask = Start(async ct =>
        {
            try
            {
                if (provider == ProviderType.Plex)
                {
                    var serverToken = await _credentials.ReadAsync(CredentialKeys.PlexToken, ct);
                    var accountToken = await _credentials.ReadAsync(CredentialKeys.PlexAuthToken, ct);
                    if (!Accepts(id, provider, ct) || !IsCurrent(original)) return;
                    PlexToken = serverToken;
                    AuthToken = accountToken;
                    IsSignedIn = serverToken.Length > 0 && PlexServerUrl.Length > 0;
                }
                else
                {
                    var token = await _credentials.ReadAsync(CredentialKeys.JellyfinAccessToken, ct);
                    if (!Accepts(id, provider, ct) || !IsCurrent(original) || JellyfinUsername != originalUsername) return;
                    _jellyfinToken = token;
                    IsJellyfinConnected = token.Length > 0 && _jellyfinUserId.Length > 0 && JellyfinServerUrl.Length > 0;
                }
                IsRestoring = false;
                StorageMessage = "";
                LoadSelection(CurrentProfile);
                if (IsConnected) TestConnection();
                else RefreshDiagnostics();
            }
            catch (Exception error)
            {
                if (!Accepts(id, provider, ct)) return;
                IsRestoring = false;
                StorageMessage = error.Message;
            }
        });
    }

    public void SignInWithPlex()
    {
        if (ProviderType != ProviderType.Plex) return;
        CancelOperations();
        ForgetPendingSignIn();
        var id = _generation;
        IsSigningIn = true;
        SignInStatus = "Opening browser…";
        _operationTask = Start(async ct =>
        {
            try
            {
                var token = await _services.PlexSignInAsync(message => OnContext(() =>
                {
                    if (Accepts(id, ProviderType.Plex, ct)) SignInStatus = message;
                }), ct);
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                SignInStatus = "Confirming your Plex account…";
                var accountId = await _services.PlexAccountIdAsync(token, ct);
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                SignInStatus = "Discovering servers…";
                var servers = await _services.PlexServersAsync(token, ct);
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                IsSigningIn = false;
                DiscoveredServers = servers;
                if (servers.Count > 0)
                {
                    _pendingAuthToken = token;
                    _pendingPlexAccountId = accountId;
                    IsSignedIn = false;
                }
                SignInStatus = servers.Count == 0 ? "No Plex servers found" : "Select a server connection";
                if (servers.Count == 1 && servers[0].Connections.Count <= 1) SelectServer(servers[0]);
            }
            catch (Exception error)
            {
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                IsSigningIn = false;
                SignInStatus = error.Message;
            }
        });
    }

    public void SelectServer(PlexServer server, PlexConnection? connection = null)
    {
        var uri = connection?.Uri ?? server.Uri;
        if (connection is not null && !server.Connections.Any(c => c.Uri == uri)) return;
        RememberChoices(CurrentProfile);
        CancelOperations();
        if (_pendingAuthToken is { } authToken && _pendingPlexAccountId is { } accountId)
        {
            AuthToken = authToken;
            _plexAccountId = accountId;
            _dirtyCredentials.Add(CredentialKeys.PlexAuthToken);
            _credentialsToClear.Remove(CredentialKeys.PlexAuthToken);
            ForgetPendingSignIn();
        }
        PlexServerUrl = uri;
        PlexToken = server.Token;
        SelectedServerUri = uri;
        _plexServerId = server.Id;
        _plexFallbackUrls = server.Connections.Select(c => c.Uri).ToList();
        _dirtyCredentials.Add(CredentialKeys.PlexToken);
        _credentialsToClear.Remove(CredentialKeys.PlexToken);
        IsSignedIn = true;
        SignInStatus = $"Connected to {server.Name}";
        LoadSelection(CurrentProfile);
        TestConnection();
        ScheduleDraftCheck();
    }

    public void ChangeServer()
    {
        if (AuthToken.Length == 0)
        {
            SignInWithPlex();
            return;
        }
        CancelOperations();
        DiscoveredLibraries = [];
        var id = _generation;
        var token = AuthToken;
        IsSigningIn = true;
        SignInStatus = "Discovering servers…";
        _operationTask = Start(async ct =>
        {
            try
            {
                var servers = await _services.PlexServersAsync(token, ct);
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                DiscoveredServers = servers;
                IsSigningIn = false;
                IsSignedIn = false;
                SignInStatus = servers.Count == 0 ? "No Plex servers found" : "Select a server connection";
            }
            catch (Exception error)
            {
                if (!Accepts(id, ProviderType.Plex, ct)) return;
                IsSigningIn = false;
                SignInStatus = error.Message;
            }
        });
    }

    /// <summary>Staged: saved credentials and artwork are removed only by <see cref="Apply"/>.</summary>
    public void SignOut() => Disconnect(ProviderType.Plex);

    public void DisconnectJellyfin() => Disconnect(ProviderType.Jellyfin);

    private void Disconnect(ProviderType provider)
    {
        _cacheProfilesToClear.Add(ProfileFor(provider));
        if (provider == ProviderType.Jellyfin) _cacheProfilesToClear.Add(_installedJellyfin.Profile);
        CancelOperations();
        CancelArtworkPreparation();
        CloseArtworkPreview();
        ForgetPendingSignIn();
        DiscoveredLibraries = [];
        DiscoveredServers = [];
        string[] keys = provider == ProviderType.Plex
            ? [CredentialKeys.PlexToken, CredentialKeys.PlexAuthToken]
            : [CredentialKeys.JellyfinAccessToken];
        _credentialsToClear.UnionWith(keys);
        _dirtyCredentials.ExceptWith(keys);
        if (provider == ProviderType.Plex)
        {
            PlexToken = "";
            AuthToken = "";
            IsSignedIn = false;
            PlexServerUrl = "";
            SelectedServerUri = "";
            _plexAccountId = "";
            _plexServerId = "";
            _plexFallbackUrls = [];
            SignInStatus = "Sign-out will take effect when you apply changes.";
        }
        else
        {
            _jellyfinToken = "";
            _jellyfinUserId = "";
            JellyfinPassword = "";
            IsJellyfinConnected = false;
            _stagedJellyfin = null;
            _disconnectedJellyfin = true;
            JellyfinStatus = "Disconnect will take effect when you apply changes.";
        }
        StorageMessage = "";
        ScheduleDraftCheck();
    }

    public void ConnectToJellyfin()
    {
        if (ProviderType != ProviderType.Jellyfin) return;
        if (JellyfinUsername.Length == 0 || JellyfinPassword.Length == 0)
        {
            JellyfinStatus = "Enter a username and password";
            return;
        }
        string server;
        try { server = ServerEndpoint.Parse(JellyfinServerUrl).CanonicalUrl; }
        catch (MediaNetworkException error)
        {
            JellyfinStatus = error.Message;
            return;
        }
        CancelOperations();
        var id = _generation;
        var username = JellyfinUsername;
        var password = JellyfinPassword;
        IsJellyfinConnecting = true;
        JellyfinStatus = "Connecting…";
        _operationTask = Start(async ct =>
        {
            try
            {
                var result = await _services.JellyfinSignInAsync(server, username, password, ct);
                if (!Accepts(id, ProviderType.Jellyfin, ct) || username != JellyfinUsername
                    || Canonical(JellyfinServerUrl) != server) return;
                IsJellyfinConnecting = false;
                _updatesConnectionInternally = true;
                JellyfinServerUrl = server;
                _jellyfinToken = result.AccessToken;
                _jellyfinUserId = result.UserId;
                _stagedJellyfin = new(new(server, username, result.UserId), result.AccessToken);
                _updatesConnectionInternally = false;
                _dirtyCredentials.Add(CredentialKeys.JellyfinAccessToken);
                _credentialsToClear.Remove(CredentialKeys.JellyfinAccessToken);
                _disconnectedJellyfin = false;
                IsJellyfinConnected = true;
                JellyfinStatus = "Connected";
                JellyfinPassword = "";
                LoadSelection(CurrentProfile);
                TestConnection();
                ScheduleDraftCheck();
            }
            catch (Exception error)
            {
                if (!Accepts(id, ProviderType.Jellyfin, ct)) return;
                IsJellyfinConnecting = false;
                JellyfinPassword = "";
                JellyfinStatus = error.Message;
            }
        });
    }

    public void TestConnection()
    {
        var connection = CurrentConnection;
        if (!IsConnected || (connection.Provider != ProviderType.Local
            && (connection.ServerUrl.Length == 0 || connection.Token.Length == 0)))
        {
            ConnectionState = OptionsConnectionState.Failed("Sign in to load your libraries");
            return;
        }
        CancelOperations();
        var id = _generation;
        var profile = connection.Profile;
        ConnectionState = OptionsConnectionState.Testing;
        _operationTask = Start(async ct =>
        {
            try
            {
                var libraries = await _services.LibrariesAsync(connection, ct);
                if (!Accepts(id, connection.Provider, ct) || !IsCurrent(profile)) return;
                DiscoveredLibraries = libraries;
                if (!AllLibraries)
                {
                    var available = libraries.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
                    SelectedLibraryIds = _selectedLibraryIds.Where(available.Contains).ToList();
                }
                ConnectionState = OptionsConnectionState.Connected(libraries.Count);
                RefreshDiagnostics();
                RefreshFilterOptions();
            }
            catch (Exception error)
            {
                if (!Accepts(id, connection.Provider, ct) || !IsCurrent(profile)) return;
                ConnectionState = OptionsConnectionState.Failed(error.Message);
                RefreshDiagnostics();
            }
        });
    }

    // ===== Local folder =====

    public async void ChooseLocalFolder()
    {
        // A second request only brings the open picker forward.
        if (_folderPick is { } open)
        {
            await _platform.PickFolderAsync(open.Token);
            return;
        }
        var pick = _folderPick = new CancellationTokenSource();
        var id = _generation;
        string? path;
        try { path = await _platform.PickFolderAsync(pick.Token); }
        catch (Exception error)
        {
            if (_folderPick != pick) return;
            _folderPick = null;
            if (error is not OperationCanceledException) StorageMessage = error.Message;
            return;
        }
        if (_folderPick != pick) return;
        _folderPick = null;
        if (path is null || _generation != id || ProviderType != ProviderType.Local) return;
        StageLocalFolder(path);
    }

    public void StageLocalFolder(string path)
    {
        LocalFolderReference folder;
        try { folder = LocalArtworkFolder.Create(path); }
        catch (LocalArtworkException error)
        {
            StorageMessage = error.Message;
            return;
        }
        RememberChoices(CurrentProfile);
        CancelOperations();
        CancelArtworkPreparation();
        CloseArtworkPreview();
        LocalFolder = folder;
        LocalFolderIdentity = folder.Identity;
        LocalFolderName = folder.DisplayName;
        LoadSelection(CurrentProfile);
        TestConnection();
        ScheduleDraftCheck();
    }

    // ===== Apply and cancel =====

    /// <summary>One explicit save, notify and close. A failure keeps the window open.</summary>
    public void Apply(Action onSuccess)
    {
        if (IsApplying) return;
        CancelPendingOperations();
        CloseArtworkPreview();
        IsApplying = true;
        StorageMessage = "";
        var draftProfile = CurrentProfile;
        var staged = _stagedJellyfin is { } candidate
            && Canonical(JellyfinServerUrl) == candidate.Metadata.ServerUrl
            && JellyfinUsername == candidate.Metadata.Username && _jellyfinUserId == candidate.Metadata.UserId
            && _jellyfinToken == candidate.Token ? candidate : null;
        var jellyfin = staged?.Metadata
            ?? (_disconnectedJellyfin ? _installedJellyfin with { UserId = "" } : _installedJellyfin);
        var profile = ProviderType == ProviderType.Jellyfin ? jellyfin.Profile : CurrentProfile;
        var sameBinding = draftProfile.Equals(profile) && draftProfile.ServerUrl == profile.ServerUrl;
        var selection = sameBinding ? CurrentSelection
            : _profileSelections.GetValueOrDefault(profile) ?? _settings.LibrarySelectionFor(profile);
        var pending = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CredentialKeys.PlexToken] = PlexToken,
            [CredentialKeys.PlexAuthToken] = AuthToken,
            [CredentialKeys.JellyfinAccessToken] = staged?.Token ?? "",
        };
        var clearKeys = _credentialsToClear.Order(StringComparer.Ordinal).ToList();
        var clearProfiles = _cacheProfilesToClear.ToList();
        var plex = new PlexBinding(PlexServerUrl, _plexAccountId, _plexServerId, _plexFallbackUrls);
        var (folder, folderIdentity, provider) = (LocalFolder, LocalFolderIdentity, ProviderType);
        string[] plexKeys = [CredentialKeys.PlexToken, CredentialKeys.PlexAuthToken];
        var plexChanged = !plex.Matches(_loadedPlex)
            || _dirtyCredentials.Overlaps(plexKeys) || _credentialsToClear.Overlaps(plexKeys);
        var jellyfinChanged = staged is not null || _disconnectedJellyfin;
        var folderChanged = (folder, folderIdentity) != _loadedFolder;
        var providerChanged = provider != _loadedProvider || provider switch
        {
            ProviderType.Plex => plexChanged,
            ProviderType.Jellyfin => jellyfinChanged,
            _ => folderChanged,
        };
        var dirtyKeys = _dirtyCredentials
            .Where(k => k != CredentialKeys.JellyfinAccessToken || staged is not null).ToList();
        // A chosen server is written whole: its untouched tokens may have been replaced on disk.
        var saveKeys = dirtyKeys
            .Concat(_dirtyCredentials.Overlaps(plexKeys) ? plexKeys.Where(k => pending[k].Length > 0) : [])
            .Distinct().Order(StringComparer.Ordinal).ToList();
        var filters = new Dictionary<ConnectionProfile, MediaFilter>(_profileFilters)
        {
            [profile] = sameBinding ? MediaFilter
                : _profileFilters.GetValueOrDefault(profile) ?? _settings.MediaFilterFor(profile),
        };
        var selections = new Dictionary<ConnectionProfile, LibrarySelection>(_profileSelections) { [profile] = selection };
        var saved = new SaverSettings(GridRows, GridColumns, GridAutoColumns, RotationInterval, ImageSource,
            ShowTitleReveal, TitleDisplayDuration, selection, ArtworkFraming, TransitionDuration, filters[profile]);

        _context.Post(async _ =>
        {
            var written = new List<string>();
            try
            {
                foreach (var key in clearKeys) await _credentials.ClearAsync(key);
                foreach (var key in saveKeys)
                {
                    await _credentials.SaveAsync(key, pending[key]);
                    if (dirtyKeys.Contains(key)) written.Add(key);
                }
                try
                {
                    _settings.Update(() =>
                    {
                        // Whatever is left alone keeps what is on disk now, under this same lock.
                        if (plexChanged)
                        {
                            _settings.PlexServerUrl = plex.Url;
                            _settings.PlexAccountId = plex.AccountId;
                            _settings.PlexServerId = plex.ServerId;
                            _settings.PlexFallbackUrls = plex.Fallbacks;
                        }
                        if (jellyfinChanged)
                        {
                            _settings.JellyfinServerUrl = jellyfin.ServerUrl;
                            _settings.JellyfinUsername = jellyfin.Username;
                            _settings.JellyfinUserId = jellyfin.UserId;
                        }
                        if (providerChanged) _settings.ProviderType = provider;
                        if (folderChanged)
                        {
                            _settings.LocalFolder = folder;
                            _settings.LocalFolderIdentity = folderIdentity;
                        }
                        foreach (var (key, filter) in filters) _settings.SaveMediaFilter(filter, key);
                        foreach (var (key, choice) in selections) _settings.SaveLibrarySelection(choice, key);
                        _settings.SaveSettings(saved, profile);
                    });
                }
                catch (Exception)
                {
                    await RollBackAsync(written, plex.Url, jellyfin);
                    throw;
                }
                (_loadedProvider, _loadedPlex, _loadedFolder) = (provider, plex, (folder, folderIdentity));
                _installedJellyfin = jellyfin;
                _stagedJellyfin = null;
                _updatesConnectionInternally = true;
                JellyfinServerUrl = jellyfin.ServerUrl;
                JellyfinUsername = jellyfin.Username;
                _jellyfinUserId = jellyfin.UserId;
                _updatesConnectionInternally = false;
                foreach (var cleared in clearProfiles) await _caches.CacheFor(cleared.Namespace).ClearAsync();
                _dirtyCredentials.Clear();
                _credentialsToClear.Clear();
                _cacheProfilesToClear.Clear();
                _disconnectedJellyfin = false;
                IsApplying = false;
                _notifyConfigurationChanged();
            }
            catch (Exception error)
            {
                IsApplying = false;
                StorageMessage = error is IOException or UnauthorizedAccessException
                    ? "Montage could not save your settings. " + error.Message : error.Message;
                return;
            }
            onSuccess();
        }, null);
    }

    // A token just saved for a new address must not be left paired with the old one still on disk.
    private async Task RollBackAsync(List<string> written, string plexUrl, JellyfinMetadata jellyfin)
    {
        foreach (var key in written)
        {
            var retargeted = key == CredentialKeys.JellyfinAccessToken
                ? _settings.JellyfinServerUrl != jellyfin.ServerUrl || _settings.JellyfinUserId != jellyfin.UserId
                : _settings.PlexServerUrl != plexUrl;
            if (!retargeted) continue;
            try { await _credentials.ClearAsync(key); }
            catch (Exception) { } // the failure that started this is the one to report
        }
    }

    public void Cancel(Action onClose)
    {
        if (IsApplying) return;
        CancelPendingOperations();
        CloseArtworkPreview();
        onClose();
    }

    // ===== Offline artwork and diagnostics =====

    public void RefreshDiagnostics()
    {
        var profile = CurrentProfile;
        var id = _generation;
        _diagnosticTask?.Cancel();
        _diagnosticTask = Start(ct => ReadDiagnosticsAsync(profile, id, ct));
    }

    private async Task ReadDiagnosticsAsync(ConnectionProfile profile, int generation, CancellationToken ct)
    {
        try
        {
            var summary = await _caches.CacheFor(profile.Namespace).SummaryAsync();
            var settings = DraftSettings;
            var size = DisplayDimensions.Request(settings, _platform.Displays);
            var readiness = await _preparation.ReadinessAsync(CurrentConnection, settings, size.Width, size.Height, ct);
            if (ct.IsCancellationRequested || _generation != generation || !IsCurrent(profile)
                || DraftSettings != settings) return;
            OfflineReadiness = readiness;
            CacheMessage = string.Create(CultureInfo.InvariantCulture,
                $"{summary.Count} images · {ByteCount(summary.SizeBytes)}");
            var columns = GridAutoColumns ? "auto" : GridColumns.ToString(CultureInfo.InvariantCulture);
            DiagnosticSummary = string.Create(CultureInfo.InvariantCulture,
                $"Montage {_environment.Version} ({_environment.Build})\n{_environment.OsDescription}\nProvider: {profile.Provider.DisplayName()}\nGrid: {GridRows} × {columns}\nArtwork: {ImageSource.DisplayName()}\nCache: {CacheMessage}\nCredential storage: Windows Credential Manager\n");
        }
        catch (Exception) { } // the previous figures stay; nothing here is actionable
    }

    internal static string ByteCount(long bytes) => bytes switch
    {
        < 1000 => string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes"),
        < 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:0} KB"),
        < 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:0.##} GB"),
    };

    /// <summary>Refresh keeps working offline images until replacements download.</summary>
    public void RefreshArtwork() => BeginArtworkPreparation(refreshExisting: true);

    public void PrepareForOffline() => BeginArtworkPreparation(refreshExisting: false);

    public void CancelArtworkPreparation(string? reason = null)
    {
        if (IsManagingCache) PreparationMessage = reason ?? "Preparation canceled. Downloaded artwork was kept.";
        _cacheTask?.Cancel();
        _cacheOperation++;
        IsManagingCache = false;
        PreparationProgress = null;
    }

    public void ClearCache()
    {
        var profile = CurrentProfile;
        CancelArtworkPreparation();
        _diagnosticTask?.Cancel();
        var operation = _cacheOperation;
        IsManagingCache = true;
        _cacheTask = Start(async ct =>
        {
            if (!IsCurrent(profile) || _cacheOperation != operation) return;
            await _caches.CacheFor(profile.Namespace).ClearAsync();
            if (ct.IsCancellationRequested || !IsCurrent(profile) || _cacheOperation != operation) return;
            IsManagingCache = false;
            _notifyConfigurationChanged();
            await ReadDiagnosticsAsync(profile, _generation, ct);
        });
    }

    private bool IsHot => _platform.ThermalState is ThermalState.Serious or ThermalState.Critical;

    private void BeginArtworkPreparation(bool refreshExisting)
    {
        if (!IsConnected)
        {
            PreparationMessage = "Connect before preparing artwork.";
            return;
        }
        if (IsHot)
        {
            PreparationMessage = "Let the PC cool down before preparing artwork.";
            return;
        }
        CancelArtworkPreparation();
        _diagnosticTask?.Cancel();
        var operation = _cacheOperation;
        var connection = CurrentConnection;
        var profile = connection.Profile;
        var settings = DraftSettings;
        var size = DisplayDimensions.Request(settings, _platform.Displays);
        IsManagingCache = true;
        PreparationMessage = "Loading selected artwork…";
        _cacheTask = Start(async ct =>
        {
            bool Stale() => ct.IsCancellationRequested || _cacheOperation != operation || !CurrentProfile.Equals(profile);
            try
            {
                var result = await _preparation.PrepareAsync(connection, settings, size.Width, size.Height,
                    refreshExisting, progress => OnContext(() =>
                    {
                        if (Stale()) return;
                        PreparationProgress = progress;
                        PreparationMessage = string.Create(CultureInfo.InvariantCulture,
                            $"{progress.Completed} of {progress.Total} titles checked · {progress.Downloaded} images downloaded");
                    }), ct);
                if (Stale()) return;
                PreparationMessage = result.Message;
            }
            catch (Exception error)
            {
                if (Stale()) return;
                PreparationMessage = $"Unable to refresh: {error.Message}. Cached artwork is still available.";
            }
            if (_cacheOperation != operation) return;
            IsManagingCache = false;
            PreparationProgress = null;
            await ReadDiagnosticsAsync(profile, _generation, ct);
        });
    }

    public void ApplyPreset(PresentationPreset preset)
    {
        var settings = DraftSettings.Applying(preset);
        GridRows = settings.Rows;
        GridColumns = settings.Columns;
        GridAutoColumns = settings.AutoColumns;
        ImageSource = settings.ImageSource;
        RotationInterval = settings.RotationInterval;
        ShowTitleReveal = settings.ShowTitleReveal;
        TitleDisplayDuration = settings.TitleDisplayDuration;
        ArtworkFraming = settings.ArtworkFraming;
        TransitionDuration = settings.TransitionDuration;
        RefreshDiagnostics();
    }

    /// <summary>The preset the draft's presentation matches, or null.</summary>
    public PresentationPreset? ActivePreset
    {
        get
        {
            var draft = DraftSettings;
            foreach (var preset in Enum.GetValues<PresentationPreset>())
                if (draft.Applying(preset) == draft) return preset;
            return null;
        }
    }

    public void ShowArtworkPreview()
    {
        if (!IsConnected && !IsPreviewing) return;
        PreviewMessage = "";
        IsPreviewing = !IsPreviewing;
    }

    /// <summary>Turns the preview off and says why, keeping the draft.</summary>
    public void PreviewFailed()
    {
        CloseArtworkPreview();
        PreviewMessage = "The live preview could not be shown.";
    }

    public void CloseArtworkPreview() => IsPreviewing = false;

    public void CopyDiagnostics()
    {
        if (DiagnosticSummary.Length == 0) return;
        try { _platform.CopyText(DiagnosticSummary); }
        catch (Exception) { StorageMessage = "Windows could not copy the diagnostics. Try again."; }
    }

    // ===== Plumbing =====

    public void Dispose()
    {
        if (_disposed) return;
        _platform.DisplaySlept -= OnDisplaySlept;
        _platform.ThermalStateChanged -= OnThermalStateChanged;
        CancelPendingOperations();
        CloseArtworkPreview();
        _disposed = true;
    }

    private void OnDisplaySlept() => _context.Post(_ =>
    {
        if (_disposed) return;
        CancelArtworkPreparation("Preparation canceled while the display sleeps. Downloaded artwork was kept.");
        CloseArtworkPreview();
    }, null);

    private void OnThermalStateChanged() => _context.Post(_ =>
    {
        if (!_disposed && IsHot)
            CancelArtworkPreparation("Preparation canceled while the PC cools down. Downloaded artwork was kept.");
    }, null);

    // The body starts after the caller has finished changing state, and not at all if canceled first.
    private CancellationTokenSource Start(Func<CancellationToken, Task> body)
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        _context.Post(async _ =>
        {
            if (!token.IsCancellationRequested) await body(token);
        }, null);
        return source;
    }

    private Task OnContext(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _context.Post(_ =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        }, null);
        return done.Task;
    }

    // The window shows the outcome of the whole change, so what follows from a draft edit waits
    // until the current call has finished.
    private void ScheduleDraftCheck()
    {
        if (_draftCheckPending || _checkedSettings is null) return;
        _draftCheckPending = true;
        _context.Post(_ =>
        {
            _draftCheckPending = false;
            if (_disposed) return;
            var settings = DraftSettings;
            var selection = CurrentSelection;
            var settingsChanged = settings != _checkedSettings;
            var selectionChanged = selection != _checkedSelection;
            (_checkedSettings, _checkedSelection) = (settings, selection);
            if (settingsChanged) RefreshDiagnostics();
            if (selectionChanged) RefreshFilterOptions();
        }, null);
    }

    private bool SetDraft<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (!Set(ref field, value, name)) return false;
        ScheduleDraftCheck();
        return true;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new(name));
}
