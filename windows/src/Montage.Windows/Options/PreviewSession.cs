using System.Windows.Controls;
using System.Windows.Threading;
using Montage.Core.Options;
using Montage.Windows.Hosting;
using Montage.Windows.Rendering;

namespace Montage.Windows.Options;

/// <summary>A playback session on a surface that lives in the stage for as long as it does.</summary>
internal sealed class PreviewSession : IArtworkPreviewSession
{
    private readonly Panel _stage;
    private readonly NamedRegion _region;
    private readonly MontageSurfaceView _surface;
    private readonly IPlaybackSession _session;
    private readonly Action<Exception> _failed;
    private bool _stopped;

    public PreviewSession(Panel stage, MontageSurfaceView surface, Func<MontageSurfaceView, IPlaybackSession> create,
        Action<Exception> failed)
    {
        _failed = failed;
        _stage = stage;
        _surface = surface;
        // Rounding the surface to whole pixels would bend its shape, and with it the fitted columns.
        // The grid inside rounds its own cell edges.
        _region = new NamedRegion { Child = surface, UseLayoutRounding = false };
        System.Windows.Automation.AutomationProperties.SetName(_region,
            "Live artwork preview using unsaved display settings");
        _session = create(surface);
        stage.Children.Add(_region);
        surface.Resized += OnResized;
        surface.ScaleChanged += OnResized;
    }

    /// <summary>Starts once the surface has its size.</summary>
    public void Start() => _surface.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (_stopped) return;
        try { _session.Start(); }
        catch (Exception error) { _failed(error); }
    });

    public void Stop()
    {
        _stopped = true;
        _session.Stop();
    }

    private void OnResized()
    {
        if (!_stopped) _session.SurfaceResized();
    }

    public void Dispose()
    {
        _surface.Resized -= OnResized;
        _surface.ScaleChanged -= OnResized;
        _session.Dispose();
        _stage.Children.Remove(_region);
    }
}
