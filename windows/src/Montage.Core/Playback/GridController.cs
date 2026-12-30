using System.Globalization;
using Montage.Core.Imaging;

namespace Montage.Core.Playback;

/// <summary>
/// One display's coordinator for cached and network artwork. Confined to the UI synchronization
/// context; the pool owns downloads and reservation leases.
/// </summary>
public sealed class GridController
{
    private static readonly TimeSpan TitleFade = TimeSpan.FromSeconds(0.25);

    private readonly IReadOnlyList<IGridCellView> _cells;
    private readonly TimeSpan _rotationInterval;
    private readonly TimeSpan _crossfade;
    private readonly bool _showTitleReveal;
    private readonly TimeSpan _titleDuration;
    private readonly TimeProvider _time;

    // Every lease taken and not yet returned: visible, outgoing and staged. Releasing only
    // through here returns each exactly once.
    private readonly HashSet<ImageWithMetadata> _held = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, ImageWithMetadata> _current = [];
    private readonly HashSet<int> _transitioning = [];
    private readonly Dictionary<int, long> _lastUpdate = [];

    private ImagePool? _pool;
    private PlaybackRuntimePolicy _policy = PlaybackRuntimePolicy.Normal;
    // Cancelling it both stops the fill and replacements and marks their results stale.
    private CancellationTokenSource _work = new();
    private CancellationTokenSource? _timer;
    private bool _filling;
    private bool _reportedFirstArtwork;

    /// <param name="cells">The surface's cells. Times are in seconds.</param>
    public GridController(IReadOnlyList<IGridCellView> cells, double rotationInterval, bool showTitleReveal = true,
        double titleDisplayDuration = 2, double transitionDuration = 1, TimeProvider? time = null)
    {
        _cells = cells;
        var rotation = double.IsFinite(rotationInterval) ? Math.Clamp(rotationInterval, 2, 120) : 5;
        var crossfade = double.IsFinite(transitionDuration) ? Math.Clamp(transitionDuration, 0.2, 3) : 1;
        var reveal = GridLayout.ResolveReveal(rotation, crossfade, showTitleReveal, titleDisplayDuration);
        _rotationInterval = TimeSpan.FromSeconds(rotation);
        _crossfade = TimeSpan.FromSeconds(crossfade);
        _showTitleReveal = reveal.Show;
        _titleDuration = TimeSpan.FromSeconds(reveal.Duration);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised once per run, after the first image is on screen.</summary>
    public Action? FirstArtwork { get; set; }

    public int CellCount => _cells.Count;
    public int OccupiedCellCount => _current.Count;
    public int ReservationCount => _held.Count;
    /// <summary>What each occupied cell shows.</summary>
    internal IEnumerable<ImageWithMetadata> Visible => _current.Values;
    internal TimeSpan? ScheduledRotationInterval { get; private set; }

    public void StartRotation(ImagePool pool)
    {
        if (_pool != pool)
        {
            StopRotation();
            _pool = pool;
        }
        if (_policy.PausesPlayback) return;
        FillEmptyCells();
        if (_timer is not null) return;
        var interval = _rotationInterval > _policy.MinimumRotationInterval ? _rotationInterval : _policy.MinimumRotationInterval;
        _timer = new CancellationTokenSource();
        ScheduledRotationInterval = interval;
        _ = TickAsync(interval, _timer.Token);
    }

    /// <summary>
    /// One progressive fill consumes candidates as the bounded queue replenishes. A cold start may
    /// contain only one image; a take for every cell would leave the rest empty until their ticks.
    /// </summary>
    public void FillEmptyCells()
    {
        if (_policy.PausesPlayback || _filling || _pool is not { } pool || FirstEmptyCell() < 0) return;
        _filling = true;
        _ = FillAsync(pool, _work.Token);
    }

    public void RotateWeightedRandomCell()
    {
        if (_policy.PausesPlayback || _pool is null || _filling) return;
        var available = Enumerable.Range(0, _cells.Count).Where(i => !_transitioning.Contains(i)).ToList();
        if (available.Count == 0) return;
        if (available.Exists(i => !_current.ContainsKey(i)))
        {
            FillEmptyCells();
            return;
        }
        var now = _time.GetTimestamp();
        var weights = available
            .Select(i => Math.Max(1, _lastUpdate.TryGetValue(i, out var at) ? _time.GetElapsedTime(at, now).TotalSeconds : 0))
            .ToList();
        var roll = Random.Shared.NextDouble() * weights.Sum();
        var chosen = available[0];
        for (var position = 0; position < available.Count; position++)
        {
            roll -= weights[position];
            if (roll > 0) continue;
            chosen = available[position];
            break;
        }
        _transitioning.Add(chosen);
        _ = ReplaceAsync(chosen, _pool, _work.Token);
    }

    public void UpdateRuntimePolicy(PlaybackRuntimePolicy policy)
    {
        if (_policy == policy) return;
        _policy = policy;
        StopTimer();
        foreach (var cell in _cells) cell.UpdateRuntimePolicy(policy);
        if (policy.PausesPlayback)
        {
            CancelWork();
            foreach (var cell in _cells) cell.FinishTransition();
            var visible = new HashSet<ImageWithMetadata>(_current.Values, ReferenceEqualityComparer.Instance);
            foreach (var item in _held.Where(i => !visible.Contains(i)).ToList()) Release(_pool, item);
            _transitioning.Clear();
        }
        else if (_pool is { } pool) StartRotation(pool);
    }

    public void StopRotation()
    {
        CancelWork();
        StopTimer();
        foreach (var cell in _cells) cell.Clear();
        foreach (var item in _held.ToList()) Release(_pool, item);
        _current.Clear();
        _transitioning.Clear();
        _lastUpdate.Clear();
        _pool = null;
        _reportedFirstArtwork = false;
    }

    private void CancelWork()
    {
        var previous = _work;
        _work = new CancellationTokenSource();
        _filling = false;
        previous.Cancel();
    }

    private void StopTimer()
    {
        var timer = _timer;
        _timer = null;
        ScheduledRotationInterval = null;
        timer?.Cancel();
    }

    private void Release(ImagePool? pool, ImageWithMetadata item)
    {
        if (_held.Remove(item)) pool?.Release(item);
    }

    private int FirstEmptyCell()
    {
        for (var i = 0; i < _cells.Count; i++)
            if (!_current.ContainsKey(i) && !_transitioning.Contains(i)) return i;
        return -1;
    }

    private async Task TickAsync(TimeSpan interval, CancellationToken ct)
    {
        while (await DelayAsync(interval, ct)) RotateWeightedRandomCell();
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, _time, ct); }
        catch (OperationCanceledException) { return false; }
        return !ct.IsCancellationRequested;
    }

    private async Task FillAsync(ImagePool pool, CancellationToken ct)
    {
        // Start after the caller finishes, so it sees the grid as it left it.
        await Task.Yield();
        var misses = 0;
        var retryDelay = TimeSpan.FromMilliseconds(50);
        while (!ct.IsCancellationRequested && FirstEmptyCell() is var index and >= 0)
        {
            _transitioning.Add(index);
            if (pool.TakeImage() is { } incoming)
            {
                _held.Add(incoming);
                if (await PresentAsync(incoming, index, reveal: false, pool, ct))
                {
                    misses = 0;
                    retryDelay = TimeSpan.FromMilliseconds(50);
                    continue;
                }
            }
            else _transitioning.Remove(index);
            // Background refill owns networking and its backoff. This wait only gives it time to
            // publish a candidate. Each idle pass is bounded; the rotation timer retries.
            if (++misses >= 12 || !await DelayAsync(retryDelay, ct)) break;
            retryDelay = TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerSecond, retryDelay.Ticks * 2));
        }
        if (!ct.IsCancellationRequested) _filling = false;
    }

    private async Task ReplaceAsync(int index, ImagePool pool, CancellationToken ct)
    {
        if (pool.TakeImage() is not { } incoming)
        {
            _transitioning.Remove(index);
            return;
        }
        _held.Add(incoming);
        await PresentAsync(incoming, index, _showTitleReveal, pool, ct);
    }

    /// <summary>Initial fill and periodic rotation share the same display and lease rules.</summary>
    private async Task<bool> PresentAsync(ImageWithMetadata incoming, int index, bool reveal, ImagePool pool,
        CancellationToken ct)
    {
        var cell = _cells[index];
        var outgoing = _current.GetValueOrDefault(index);
        if (reveal && outgoing is not null)
        {
            var suffix = outgoing.Year is { } year ? string.Create(CultureInfo.InvariantCulture, $" ({year})") : "";
            cell.ShowTitle(outgoing.Title + suffix, TitleFade);
            await DelayAsync(_titleDuration, ct);
        }
        if (ct.IsCancellationRequested)
        {
            Release(pool, incoming);
            return false;
        }
        _current[index] = incoming;
        _lastUpdate[index] = _time.GetTimestamp();
        var displayed = cell.DisplayImage(incoming.Image, outgoing is null ? TimeSpan.Zero : _crossfade, () =>
        {
            if (!ct.IsCancellationRequested) _transitioning.Remove(index);
            if (outgoing is not null) Release(pool, outgoing);
        });
        if (!displayed)
        {
            if (outgoing is null) _current.Remove(index);
            else _current[index] = outgoing;
            _transitioning.Remove(index);
            Release(pool, incoming);
            return false;
        }
        // Reported before the history write, which could otherwise finish after a refresh has
        // posted a notice that the report would then remove.
        if (!_reportedFirstArtwork)
        {
            _reportedFirstArtwork = true;
            FirstArtwork?.Invoke();
        }
        await pool.DidDisplayAsync(incoming);
        return true;
    }
}
