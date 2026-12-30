using System.Globalization;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;
using Montage.Core.Settings;

namespace Montage.Core.Playback;

/// <summary>Development artwork used instead of the configured connection.</summary>
public sealed record SampleArtworkMode(IMediaProvider Provider, string CacheNamespace);

/// <summary>What one playback controller needs from its host.</summary>
public sealed record MontageControllerDependencies
{
    public required IMontageSurface Surface { get; init; }
    public required SettingsStore Settings { get; init; }
    /// <summary>Must not block the calling thread while reading credentials.</summary>
    public required Func<CancellationToken, Task<ConnectionSnapshot>> LoadConnection { get; init; }
    public required IMediaProviderFactory Providers { get; init; }
    public required DiskCacheCoordinator DiskCaches { get; init; }
    public required Func<string, RecentTitleHistory> CreateHistory { get; init; }
    public required string Version { get; init; }
    public ReservationRegistry Reservations { get; init; } = ReservationRegistry.Shared;
    public ImageRequestCoalescer Coalescer { get; init; } = ImageRequestCoalescer.Shared;
    public DisplayTracker Displays { get; init; } = DisplayTracker.Shared;
    public ConfigurationChangeSignal? ConfigurationChanged { get; init; }
    /// <summary>A thumbnail or live preview: isolated reservations and no recent-title history.</summary>
    public bool IsPreview { get; init; }
    /// <summary>Unsaved settings and connection for the live preview.</summary>
    public (SaverSettings Settings, ConnectionSnapshot Connection)? Preview { get; init; }
    public SampleArtworkMode? Sample { get; init; }
    /// <summary>
    /// Records a failure as an event name and numbers, never text that could name a server, title or
    /// file. May be called on any thread.
    /// </summary>
    public Action<string, long[]>? Log { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// The playback lifecycle. Each start has one immutable settings snapshot and one cancellable run.
/// Create and call on the UI thread, which must have a synchronization context.
/// </summary>
public sealed class MontageController : IDisposable
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromSeconds(300);

    private readonly MontageControllerDependencies _host;
    private readonly IMontageSurface _surface;
    private readonly SynchronizationContext _context;
    private readonly int _instance;

    private bool _started;
    private bool _hostWantsPlayback;
    private bool _displaysAsleep;
    private bool _disposed;
    private PlaybackRuntimePolicy _policy = PlaybackRuntimePolicy.Normal;
    private int _generation;
    private CancellationTokenSource? _runCancel;
    private CancellationTokenSource? _energyCancel;
    private CancellationTokenSource? _geometryCancel;
    private CancellationTokenSource? _statusCancel;
    private CancellationTokenSource? _hudCancel;
    private SaverSettings? _settings;
    private ImagePool? _pool;
    private GridController? _grid;
    private int _rows = 1;
    private int _columns = 1;
    private (int Width, int Height) _requestSize;
    private int _availableItems;

    public MontageController(MontageControllerDependencies dependencies)
    {
        _host = dependencies;
        _surface = dependencies.Surface;
        _context = SynchronizationContext.Current
            ?? throw new InvalidOperationException("Playback needs a synchronization context.");
        _instance = _host.Displays.RegisterInstance();
        _host.Displays.Changed += OnDisplaysChanged;
        if (_host.ConfigurationChanged is { } signal) signal.Changed += OnConfigurationChanged;
    }

    internal GridController? Grid => _grid;
    internal ImagePool? Pool => _pool;

    public void Start()
    {
        if (_disposed) return;
        _hostWantsPlayback = true;
        BeginRun();
    }

    public void Stop()
    {
        _hostWantsPlayback = false;
        EndRun();
    }

    public void SurfaceResized() => ScheduleGeometryRefresh();

    public void DisplaysDidSleep()
    {
        _displaysAsleep = true;
        EndRun();
    }

    public void DisplaysDidWake()
    {
        _displaysAsleep = false;
        BeginRun();
    }

    public void ApplyRuntimePolicy(PlaybackRuntimePolicy policy)
    {
        if (_policy == policy) return;
        var previous = _policy;
        _policy = policy;
        _pool?.UpdateRuntimePolicy(policy);
        _grid?.UpdateRuntimePolicy(policy);
        if (!_started) return;
        if (policy.PausesPlayback)
        {
            Cancel(ref _hudCancel);
            Cancel(ref _statusCancel);
            Cancel(ref _geometryCancel);
            // A version label has lost the timer that would remove it; the debug overlay stays.
            if (!_host.Settings.ShowDebugHud) _surface.RemoveHud();
        }
        else if (previous.PausesPlayback) StartHud(_generation);
        Cancel(ref _runCancel);
        _ = ResumeAsync(previous, policy, _generation, Replace(ref _energyCancel));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _host.Displays.Changed -= OnDisplaysChanged;
        if (_host.ConfigurationChanged is { } signal) signal.Changed -= OnConfigurationChanged;
    }

    private void OnDisplaysChanged() => OnContext(ScheduleGeometryRefresh);

    // Raised on a thread-pool thread. Another process wrote the settings file.
    private void OnConfigurationChanged() => OnContext(() =>
    {
        if (_disposed || _host.Preview is not null) return;
        _host.Settings.Reload();
        Restart();
    });

    private void OnContext(Action action)
    {
        if (SynchronizationContext.Current == _context) action();
        else _context.Post(_ => action(), null);
    }

    private void BeginRun()
    {
        if (!_hostWantsPlayback || _displaysAsleep || _started) return;
        _started = true;
        // Before the new generation, so this display's own arrival does not schedule a geometry refresh.
        if (!_host.IsPreview) _host.Displays.SetActive(true, _instance);
        var run = ++_generation;
        if (_host.Preview is null) _host.Settings.Reload();
        var snapshot = _host.Preview?.Settings ?? _host.Settings.SettingsSnapshot();
        _settings = snapshot;
        BuildGrid(snapshot);
        // Without a connection no request size is ever set; comparing against none would restart
        // on every display change, and two such displays would restart each other forever.
        _requestSize = CellPixels();
        ShowStatus("Starting Montage\u2026");
        if (_policy.PausesPlayback) return;
        _ = RunAsync(snapshot, run, Replace(ref _runCancel));
        StartHud(run);
    }

    private void EndRun()
    {
        if (!_started) return;
        _started = false;
        _generation++;
        _host.Displays.SetActive(false, _instance);
        Cancel(ref _runCancel);
        Cancel(ref _energyCancel);
        Cancel(ref _geometryCancel);
        Cancel(ref _statusCancel);
        Cancel(ref _hudCancel);
        _grid?.StopRotation();
        _grid = null;
        _surface.RemoveGrid();
        _surface.RemoveCover();
        _surface.RemoveStatus();
        _surface.RemoveHud();
        var pool = _pool;
        _pool = null;
        _settings = null;
        _availableItems = 0;
        _requestSize = default;
        pool?.Stop();
    }

    private void Restart()
    {
        if (!_started) return;
        EndRun();
        BeginRun();
    }

    private async Task ResumeAsync(PlaybackRuntimePolicy previous, PlaybackRuntimePolicy policy, int run,
        CancellationToken ct)
    {
        await Task.Yield();
        if (!IsCurrent(run, ct) || _policy != policy || _settings is not { } settings || policy.PausesPlayback) return;
        if (_pool is not { } pool)
        {
            await RunAsync(settings, run, ct);
            return;
        }
        var needsStartupResume = _availableItems == 0 || (_grid?.OccupiedCellCount ?? 0) == 0;
        var cached = await pool.RestoreCachedCatalogueIfNeededAsync(settings.LibrarySelection, ct);
        if (!IsCurrent(run, ct) || _policy != policy) return;
        _availableItems = cached;
        if (needsStartupResume || previous.PausesPlayback || !policy.AllowsNetwork || !previous.AllowsNetwork)
            await RefreshAsync(pool, settings, run, FirstRetry, ct);
        else ScheduleRefresh(policy.RefreshInterval, pool, settings, run, FirstRetry);
    }

    private bool IsCurrent(int run, CancellationToken ct) => _started && _generation == run && !ct.IsCancellationRequested;

    private async Task RunAsync(SaverSettings settings, int run, CancellationToken ct)
    {
        if (!IsCurrent(run, ct) || _policy.PausesPlayback) return;
        try
        {
            IMediaProvider provider;
            ConnectionSnapshot? connection = null;
            string cacheNamespace;
            var sample = _host.Preview is null ? _host.Sample : null;
            if (sample is not null)
            {
                provider = sample.Provider;
                cacheNamespace = sample.CacheNamespace;
            }
            else
            {
                connection = _host.Preview?.Connection ?? await _host.LoadConnection(ct);
                if (!IsCurrent(run, ct)) return;
                if (connection.Provider != ProviderType.Local
                    && (connection.ServerUrl.Length == 0 || connection.Token.Length == 0))
                {
                    ShowStatus("Open Montage Options to connect your media server.");
                    return;
                }
                if (connection.Provider == ProviderType.Jellyfin && connection.UserId.Length == 0)
                {
                    ShowStatus("Open Montage Options to reconnect Jellyfin.");
                    return;
                }
                if (connection.Provider == ProviderType.Local && connection.LocalFolder is null)
                {
                    ShowStatus("Choose an artwork folder in Montage Options.");
                    return;
                }
                cacheNamespace = connection.Profile.Namespace;
                // Opening a folder on a disconnected drive can block.
                var snapshot = connection;
                provider = await Task.Run(() => _host.Providers.Create(snapshot), ct);
            }
            if (!IsCurrent(run, ct) || _policy.PausesPlayback) return;
            if (settings.LibrarySelection is LibrarySelection.SelectedLibraries { Ids.Count: 0 })
            {
                ShowStatus("No libraries selected. Choose a library in Montage Options.");
                return;
            }
            var cache = _host.DiskCaches.CacheFor(cacheNamespace);
            if (connection?.Provider == ProviderType.Local)
            {
                try { await provider.FetchLibrariesAsync(ct); }
                catch (LocalArtworkException)
                {
                    // An unavailable folder is reported only when there is nothing saved to show.
                    var saved = await cache.AvailableArtworkAsync(settings.LibrarySelection, settings.ImageSource,
                        1, 1, new MediaFilter(), requireAdequateSize: false, ct: ct);
                    if (!IsCurrent(run, ct)) return;
                    if (saved.Count == 0) throw;
                }
                if (!IsCurrent(run, ct) || _policy.PausesPlayback) return;
            }
            var (width, height) = CellPixels();
            _requestSize = (width, height);
            var pool = new ImagePool(provider, settings.ImageSource, width, height,
                Math.Min(24, Math.Max(2, _grid?.CellCount ?? 12)), cacheNamespace,
                includePostersInMixed: settings.ImageSource == ImageSourceType.Mixed, diskCache: cache,
                registry: _host.Reservations,
                reservationNamespace: _host.IsPreview
                    ? string.Create(CultureInfo.InvariantCulture, $"{cacheNamespace}.preview.{_instance}")
                    : cacheNamespace,
                recentHistory: _host.IsPreview || sample is not null ? null : _host.CreateHistory(cacheNamespace),
                mediaFilter: settings.MediaFilter.SupportedBy(provider.FilterCapabilities),
                coalescer: _host.Coalescer);
            pool.UpdateRuntimePolicy(_policy);
            var cacheFailureLogged = 0;
            pool.CacheWriteFailed = () =>
            {
                if (Interlocked.Exchange(ref cacheFailureLogged, 1) == 0) _host.Log?.Invoke("cache.write_failed", []);
            };
            _pool = pool;
            // From here the pool belongs to the run, not to this task: a policy change cancels the
            // task and resumes with the same pool, and ending the run stops it.
            var restored = await pool.RestoreCachedImagesAsync(settings.LibrarySelection, ct);
            if (!IsCurrent(run, ct)) return;
            if (restored > 0)
            {
                _availableItems = pool.CatalogueItemCount;
                AdaptGridIfNeeded(settings, _availableItems, pool);
                _grid?.StartRotation(pool);
            }
            await RefreshAsync(pool, settings, run, FirstRetry, ct);
        }
        catch (OperationCanceledException)
        {
            // The run ended, or the connection changed and a change notice will restart it.
        }
        catch (Exception error)
        {
            if (!IsCurrent(run, ct)) return;
            _host.Log?.Invoke($"run.failed.{error.GetType().Name}", [error.HResult]);
            ShowStatus(error.Message + "\nOpen Montage Options to check your connection.");
        }
    }

    /// <summary>Each refresh is finite; retries are separate, cancellable waits.</summary>
    private async Task RefreshAsync(ImagePool pool, SaverSettings settings, int run, TimeSpan retryDelay,
        CancellationToken ct)
    {
        if (!IsCurrent(run, ct) || _policy.PausesPlayback) return;
        var itemCount = await pool.LoadMediaItemsAsync(settings.LibrarySelection, ct);
        if (!IsCurrent(run, ct)) return;
        _availableItems = itemCount;
        var loadError = pool.LastLoadError;
        if (PresentAuthenticationError(loadError)) return;
        if (itemCount > 0)
        {
            AdaptGridIfNeeded(settings, itemCount, pool);
            var filled = await pool.PrefillAsync(1, ct);
            if (!IsCurrent(run, ct)) return;
            if (PresentAuthenticationError(pool.LastLoadError)) return;
            _grid?.StartRotation(pool);
            if (loadError is null && (filled > 0 || (_grid?.OccupiedCellCount ?? 0) > 0))
            {
                _surface.RemoveStatus();
                ScheduleRefresh(_policy.RefreshInterval, pool, settings, run, FirstRetry);
                return;
            }
        }
        if ((_grid?.OccupiedCellCount ?? 0) > 0)
        {
            ShowStatus(_policy.AllowsNetwork ? "Offline \u00b7 showing saved artwork" : "Saving energy \u00b7 showing saved artwork",
                compact: true);
            _ = DismissStatusAsync(TimeSpan.FromSeconds(4), run, Replace(ref _statusCancel));
        }
        else ShowStatus("Artwork is unavailable. Montage will retry automatically.");
        var next = retryDelay * 2;
        _host.Log?.Invoke("connection.retry", [(long)retryDelay.TotalSeconds, itemCount]);
        ScheduleRefresh(retryDelay, pool, settings, run, next < LongestRetry ? next : LongestRetry);
    }

    private bool PresentAuthenticationError(MediaNetworkError? error)
    {
        if (error is not (MediaNetworkError.AuthenticationRequired or MediaNetworkError.InvalidCredential)) return false;
        var hasArtwork = (_grid?.OccupiedCellCount ?? 0) > 0;
        ShowStatus("Sign-in has expired. Reconnect in Montage Options." + (hasArtwork ? " Saved artwork will continue." : ""),
            compact: hasArtwork);
        return true;
    }

    private void ScheduleRefresh(TimeSpan delay, ImagePool pool, SaverSettings settings, int run, TimeSpan retryDelay)
    {
        if ((!_policy.AllowsNetwork && pool.RequiresNetwork) || _policy.PausesPlayback) return;
        if (_policy != PlaybackRuntimePolicy.Normal && delay < _policy.RefreshInterval) delay = _policy.RefreshInterval;
        _ = RefreshAfterAsync(delay, pool, settings, run, retryDelay, Replace(ref _runCancel));
    }

    private async Task RefreshAfterAsync(TimeSpan delay, ImagePool pool, SaverSettings settings, int run,
        TimeSpan retryDelay, CancellationToken ct)
    {
        if (await DelayAsync(delay, ct) && IsCurrent(run, ct))
            await RefreshAsync(pool, settings, run, retryDelay, ct);
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, _host.Time, ct); }
        catch (OperationCanceledException) { return false; }
        return !ct.IsCancellationRequested;
    }

    private void BuildGrid(SaverSettings settings, (int Rows, int Columns)? dimensions = null)
    {
        _grid?.StopRotation();
        (_rows, _columns) = dimensions ?? (settings.Rows, ConfiguredColumns(settings));
        var cells = _surface.BuildGrid(_rows, _columns, settings.ArtworkFraming);
        var grid = new GridController(cells, settings.RotationInterval, settings.ShowTitleReveal,
            settings.TitleDisplayDuration, settings.TransitionDuration, _host.Time);
        _grid = grid;
        grid.UpdateRuntimePolicy(_policy);
        _surface.ShowCover();
        var run = _generation;
        grid.FirstArtwork = () =>
        {
            if (!_started || _generation != run || _grid != grid) return;
            _surface.RemoveStatus();
            _surface.RevealCover(TimeSpan.FromSeconds(_surface.ReduceMotion ? 0.2 : 0.6));
        };
    }

    private int ConfiguredColumns(SaverSettings settings) => settings.AutoColumns
        ? GridLayout.AutoColumns(_surface.Width, _surface.Height, settings.Rows,
            settings.ImageSource == ImageSourceType.Posters ? 2.0 / 3.0 : 16.0 / 9.0)
        : settings.Columns;

    private (int Width, int Height) CellPixels() =>
        (Math.Clamp((int)(_surface.Width / _columns * _surface.Scale), 1, 8192),
            Math.Clamp((int)(_surface.Height / _rows * _surface.Scale), 1, 8192));

    private void AdaptGridIfNeeded(SaverSettings settings, int availableItems, ImagePool pool)
    {
        var dimensions = DesiredDimensions(settings, availableItems);
        if (_grid?.CellCount == dimensions.Rows * dimensions.Columns) return;
        BuildGrid(settings, dimensions);
        _requestSize = CellPixels();
        pool.UpdateRequestSize(_requestSize.Width, _requestSize.Height);
    }

    private (int Rows, int Columns) DesiredDimensions(SaverSettings settings, int availableItems)
    {
        var columns = ConfiguredColumns(settings);
        if (availableItems <= 0) return (settings.Rows, columns);
        return GridLayout.AdaptiveDimensions(settings.Rows, columns, availableItems,
            _host.IsPreview ? 1 : Math.Max(1, _host.Displays.ActiveCount));
    }

    private void ScheduleGeometryRefresh()
    {
        if (!_started || _policy.PausesPlayback || _surface.Width <= 0 || _surface.Height <= 0) return;
        _ = RefreshGeometryAsync(_generation, Replace(ref _geometryCancel));
    }

    private async Task RefreshGeometryAsync(int run, CancellationToken ct)
    {
        if (!await DelayAsync(TimeSpan.FromMilliseconds(400), ct) || !IsCurrent(run, ct) || _settings is not { } settings)
            return;
        var widthChange = Math.Abs(_surface.Width / _columns * _surface.Scale - _requestSize.Width) / Math.Max(1, _requestSize.Width);
        var heightChange = Math.Abs(_surface.Height / _rows * _surface.Scale - _requestSize.Height) / Math.Max(1, _requestSize.Height);
        var desired = DesiredDimensions(settings, _availableItems);
        if (widthChange > 0.2 || heightChange > 0.2
            || (_availableItems > 0 && _grid?.CellCount != desired.Rows * desired.Columns))
            Restart();
    }

    private void ShowStatus(string text, bool compact = false)
    {
        Cancel(ref _statusCancel);
        _surface.ShowStatus(text, compact);
    }

    private async Task DismissStatusAsync(TimeSpan delay, int run, CancellationToken ct)
    {
        if (await DelayAsync(delay, ct) && IsCurrent(run, ct)) _surface.RemoveStatus();
    }

    private void StartHud(int run)
    {
        var debug = _host.Settings.ShowDebugHud;
        if (!debug && !_host.Settings.ShowVersionOverlay) return;
        var ct = Replace(ref _hudCancel);
        _ = debug ? UpdateHudAsync(run, ct) : ShowVersionAsync(run, ct);
    }

    private async Task UpdateHudAsync(int run, CancellationToken ct)
    {
        while (IsCurrent(run, ct))
        {
            var stats = _pool?.Stats();
            _surface.ShowHud(string.Create(CultureInfo.InvariantCulture,
                $"Montage {_host.Version} \u00b7 display {_instance} \u00b7 registry {_host.Reservations.Count}\nPool {stats?.PoolDepth ?? 0}/{stats?.PoolCapacity ?? 0} \u00b7 visible {_grid?.OccupiedCellCount ?? 0}"));
            if (!await DelayAsync(TimeSpan.FromSeconds(5), ct)) return;
        }
    }

    private async Task ShowVersionAsync(int run, CancellationToken ct)
    {
        _surface.ShowHud("Montage " + _host.Version);
        if (await DelayAsync(TimeSpan.FromSeconds(5), ct) && IsCurrent(run, ct)) _surface.RemoveHud();
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        var previous = source;
        source = null;
        previous?.Cancel();
    }

    private static CancellationToken Replace(ref CancellationTokenSource? source)
    {
        var next = new CancellationTokenSource();
        var previous = source;
        source = next;
        previous?.Cancel();
        return next.Token;
    }
}
