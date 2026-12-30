using Montage.Core.Models;

namespace Montage.Core.Options;

/// <summary>One run of draft playback in the Options window.</summary>
public interface IArtworkPreviewSession : IDisposable
{
    void Start();
    void Stop();
}

/// <summary>
/// Owns the preview's playback and coalesces edits, without saving settings or touching
/// credentials. A session that cannot be made or started ends the preview and reports why. Use on
/// the UI thread only.
/// </summary>
public sealed class ArtworkPreviewController(
    Func<SaverSettings, ConnectionSnapshot, IArtworkPreviewSession> create, Action<Exception> failed,
    TimeSpan? delay = null)
{
    private readonly TimeSpan _delay = delay ?? TimeSpan.FromMilliseconds(200);
    private CancellationTokenSource? _update;
    private SaverSettings? _settings;
    private ConnectionSnapshot? _connection;

    public IArtworkPreviewSession? Session { get; private set; }

    public void Mount(SaverSettings settings, ConnectionSnapshot connection)
    {
        Stop();
        (_settings, _connection) = (settings, connection);
        Start();
    }

    public void Update(SaverSettings settings, ConnectionSnapshot connection)
    {
        if (_settings is null || (_settings == settings && _connection == connection)) return;
        (_settings, _connection) = (settings, connection);
        _update?.Cancel();
        _update = new CancellationTokenSource();
        Restart(_update.Token);
    }

    public void Stop()
    {
        _update?.Cancel();
        _update = null;
        End();
        (_settings, _connection) = (null, null);
    }

    private async void Restart(CancellationToken ct)
    {
        try { await Task.Delay(_delay, ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        End();
        Start();
    }

    private void Start()
    {
        try
        {
            Session = create(_settings!, _connection!);
            Session.Start();
        }
        catch (Exception error)
        {
            Stop();
            failed(error);
        }
    }

    private void End()
    {
        var session = Session;
        Session = null;
        session?.Stop();
        session?.Dispose();
    }
}
