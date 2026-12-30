using Montage.Windows.Rendering;

namespace Montage.Windows.Hosting;

/// <summary>Playback on one surface. Hosts call it on the UI thread only.</summary>
public interface IPlaybackSession : IDisposable
{
    void Start();
    void Stop();
    void SurfaceResized();
    void DisplaysDidSleep();
    void DisplaysDidWake();
}

public delegate IPlaybackSession PlaybackSessionFactory(MontageSurfaceView surface, bool isPreview);
