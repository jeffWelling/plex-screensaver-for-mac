using System.Windows.Threading;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;

namespace Montage.Windows.Hosting;

/// <summary>A surface and its session, wired to size, scale and power changes.</summary>
internal sealed class PlaybackPane : IDisposable
{
    private readonly PowerMonitor _power;
    private readonly PlaybackSessionFactory _factory;
    private readonly bool _isPreview;
    private IPlaybackSession? _session;
    private bool _disposed;

    public PlaybackPane(PlaybackSessionFactory factory, IAccessibilityState accessibility, PowerMonitor power, bool isPreview)
    {
        _factory = factory;
        _power = power;
        _isPreview = isPreview;
        Surface = new MontageSurfaceView(accessibility);
        Surface.Resized += OnResized;
        Surface.ScaleChanged += OnResized;
        _power.DisplaySlept += OnSleep;
        _power.DisplayWoke += OnWake;
    }

    public MontageSurfaceView Surface { get; }

    /// <summary>Starts once the surface has its size.</summary>
    public void Start() => Surface.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (_disposed || _session is not null) return;
        _session = _factory(Surface, _isPreview);
        _session.Start();
        if (_power.DisplaysAsleep) _session.DisplaysDidSleep();
    });

    public void Restart()
    {
        End();
        Start();
    }

    private void OnResized() => _session?.SurfaceResized();
    private void OnSleep() => _session?.DisplaysDidSleep();
    private void OnWake() => _session?.DisplaysDidWake();

    private void End()
    {
        var session = _session;
        _session = null;
        session?.Stop();
        session?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Surface.Resized -= OnResized;
        Surface.ScaleChanged -= OnResized;
        _power.DisplaySlept -= OnSleep;
        _power.DisplayWoke -= OnWake;
        End();
    }
}
