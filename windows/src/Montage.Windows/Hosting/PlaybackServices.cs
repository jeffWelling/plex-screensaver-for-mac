using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Playback;
using Montage.Core.Providers;
using Montage.Core.Settings;
using Montage.Windows.Imaging;
using Montage.Windows.IO;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;
using Montage.Windows.Security;

namespace Montage.Windows.Hosting;

/// <summary>The services every playback session in this process shares. Use on the UI thread.</summary>
public sealed class PlaybackServices : IDisposable
{
    private readonly MontageEnvironment _environment;
    private readonly PowerMonitor _power;
    private readonly ThermalMonitor _thermal;
    private readonly DevelopmentOptions? _development;
    private readonly HttpTransport _transport = new();
    private readonly WicArtworkCodec _codec = new();
    private readonly SettingsStore _settings;
    private readonly CredentialRepository _credentials;
    private readonly DiskCacheCoordinator _diskCaches;
    private readonly MediaProviderFactory _providers;
    private readonly MontageLog _log;
    // Never used to notify, so changes made by Options in this process arrive too.
    private readonly ConfigurationChangeSignal _changes;

    /// <param name="development">Null outside /w.</param>
    public PlaybackServices(MontageEnvironment environment, PowerMonitor power, ThermalMonitor thermal,
        DevelopmentOptions? development = null)
    {
        _environment = environment;
        _power = power;
        _thermal = thermal;
        _development = development;
        _settings = new SettingsStore(environment);
        _credentials = new CredentialRepository(_settings, new CredentialManagerSecretStore(environment.Module));
        _diskCaches = new DiskCacheCoordinator(_codec, environment);
        _providers = new MediaProviderFactory(_transport, _codec, new WindowsContainedFileReader(),
            _settings.JellyfinDeviceId, environment.Version);
        _changes = new ConfigurationChangeSignal(environment.DataDirectory);
        _log = new MontageLog(environment.DataDirectory);
    }

    // Shared with Options, which runs in this process.
    internal HttpTransport Transport => _transport;
    internal CredentialRepository Credentials => _credentials;
    internal DiskCacheCoordinator DiskCaches => _diskCaches;
    internal MediaProviderFactory Providers => _providers;

    public IPlaybackSession CreateSession(MontageSurfaceView surface, bool isPreview)
    {
        SampleArtworkMode? sample = null;
        // Read each time, so the development window's switches apply to the next session.
        if (_development is { UseInstalledSettings: false } options)
            sample = new SampleArtworkMode(
                new SampleMediaProvider(_codec, options.SimulateOffline, TimeSpan.FromSeconds(options.SimulatedLatency)),
                _environment.Module + ".sample-v1");
        return Create(surface, isPreview, null, sample);
    }

    /// <summary>The live preview in Options, showing unsaved settings.</summary>
    public IPlaybackSession CreateArtworkPreview(MontageSurfaceView surface, SaverSettings settings,
        ConnectionSnapshot connection) => Create(surface, true, (settings, connection), null);

    private Session Create(MontageSurfaceView surface, bool isPreview,
        (SaverSettings, ConnectionSnapshot)? preview, SampleArtworkMode? sample) =>
        new(new MontageController(new MontageControllerDependencies
        {
            Surface = surface,
            Settings = _settings,
            LoadConnection = ct => _settings.LoadConnectionSnapshotAsync(_credentials, ct),
            Providers = _providers,
            DiskCaches = _diskCaches,
            CreateHistory = cacheNamespace => new RecentTitleHistory(cacheNamespace, _environment.CacheDirectory),
            Version = _environment.Version,
            ConfigurationChanged = _changes,
            IsPreview = isPreview,
            Preview = preview,
            Sample = sample,
            Log = _log.Write,
        }), surface, _power, _thermal);

    public void Dispose()
    {
        _changes.Dispose();
        _transport.Dispose();
    }

    private sealed class Session : IPlaybackSession
    {
        private readonly MontageController _controller;
        private readonly MontageSurfaceView _surface;
        private readonly PowerMonitor _power;
        private readonly ThermalMonitor _thermal;
        private bool _disposed;

        public Session(MontageController controller, MontageSurfaceView surface, PowerMonitor power, ThermalMonitor thermal)
        {
            _controller = controller;
            _surface = surface;
            _power = power;
            _thermal = thermal;
            _power.BatterySaverChanged += OnPolicyChanged;
            _thermal.Changed += OnPolicyChanged;
            ApplyPolicy();
        }

        public void Start() => _controller.Start();
        public void Stop() => _controller.Stop();
        public void SurfaceResized() => _controller.SurfaceResized();
        public void DisplaysDidSleep() => _controller.DisplaysDidSleep();
        public void DisplaysDidWake() => _controller.DisplaysDidWake();

        // The thermal monitor raises its event on a thread-pool thread.
        private void OnPolicyChanged()
        {
            if (_surface.Dispatcher.CheckAccess()) ApplyPolicy();
            else _surface.Dispatcher.BeginInvoke(ApplyPolicy);
        }

        private void ApplyPolicy()
        {
            if (!_disposed)
                _controller.ApplyRuntimePolicy(PlaybackRuntimePolicy.Resolve(_power.BatterySaver, _thermal.State));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _power.BatterySaverChanged -= OnPolicyChanged;
            _thermal.Changed -= OnPolicyChanged;
            _controller.Dispose();
        }
    }
}
