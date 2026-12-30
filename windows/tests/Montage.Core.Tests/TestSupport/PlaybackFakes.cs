using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Xunit;

namespace Montage.Core.Tests;

/// <summary>
/// Playback tests wait on thread-pool work from a blocked test thread, so they run on their own
/// rather than competing with each other and the rest of the suite for pool threads.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PlaybackCollection
{
    public const string Name = "Playback";
}

/// <summary>Timers and timestamps that move only when the test says so.</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<Timer> _timers = [];
    private long _ticks = 1;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public bool HasTimerDueIn(TimeSpan delay)
    {
        lock (_lock) return _timers.Exists(t => t.Due == GetTimestamp() + delay.Ticks);
    }

    public void Advance(TimeSpan interval)
    {
        var target = GetTimestamp() + interval.Ticks;
        while (true)
        {
            Timer? next;
            lock (_lock)
            {
                next = _timers.Where(t => t.Due <= target).MinBy(t => t.Due);
                Interlocked.Exchange(ref _ticks, next?.Due ?? target);
                if (next is not null) _timers.Remove(next);
            }
            if (next is null) return;
            next.Fire();
        }
    }

    public void Advance(double seconds) => Advance(TimeSpan.FromSeconds(seconds));

    // One-shot only: nothing here asks for a period.
    private sealed class Timer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock)
            {
                owner._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = owner.GetTimestamp() + dueTime.Ticks;
                owner._timers.Add(this);
                return true;
            }
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}

/// <summary>Behaves like a real cell: a replacement's completion waits for the crossfade.</summary>
public sealed class FakeCell : IGridCellView
{
    private Action? _pending;

    public IArtworkImage? Image { get; private set; }
    public string? Title { get; private set; }
    public int Displays { get; private set; }
    public bool Refuse { get; set; }
    public PlaybackRuntimePolicy? Policy { get; private set; }
    public bool Transitioning => _pending is not null;

    public void ShowTitle(string title, TimeSpan fade) => Title = title;

    public bool DisplayImage(IArtworkImage image, TimeSpan transition, Action? completion)
    {
        if (Refuse) return false;
        Interrupt();
        var animate = Image is not null && transition > TimeSpan.Zero;
        Image = image;
        Title = null;
        Displays++;
        if (animate) _pending = completion;
        else completion?.Invoke();
        return true;
    }

    public void Complete()
    {
        var pending = _pending;
        _pending = null;
        pending?.Invoke();
    }

    public void FinishTransition()
    {
        Interrupt();
        Title = null;
    }

    public void Clear()
    {
        Interrupt();
        Image = null;
        Title = null;
    }

    public void UpdateRuntimePolicy(PlaybackRuntimePolicy policy) => Policy = policy;

    private void Interrupt()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        SynchronizationContext.Current!.Post(_ => pending(), null);
    }
}

public sealed class FakeSurface : IMontageSurface
{
    private List<FakeCell> _cells = [];

    public double Width { get; set; } = 640;
    public double Height { get; set; } = 360;
    public double Scale { get; set; } = 1;
    public bool ReduceMotion { get; set; }

    public IReadOnlyList<FakeCell> Cells => _cells;
    public (int Rows, int Columns) Grid { get; private set; }
    public int GridBuilds { get; private set; }
    public bool Cover { get; private set; }
    public TimeSpan? Revealed { get; private set; }
    public string? Status { get; private set; }
    public bool StatusCompact { get; private set; }
    public string? Hud { get; private set; }
    public int Occupied => _cells.Count(c => c.Image is not null);
    public bool Empty => _cells.Count == 0 && !Cover && Status is null && Hud is null;

    public IReadOnlyList<IGridCellView> BuildGrid(int rows, int columns, ArtworkFraming framing)
    {
        RemoveGrid();
        Grid = (rows, columns);
        GridBuilds++;
        _cells = Enumerable.Range(0, rows * columns).Select(_ => new FakeCell()).ToList();
        return _cells;
    }

    public void RemoveGrid()
    {
        foreach (var cell in _cells) cell.FinishTransition();
        _cells = [];
    }

    public void ShowCover() => Cover = true;

    public void RevealCover(TimeSpan duration)
    {
        Revealed = duration;
        Cover = false;
    }

    public void RemoveCover() => Cover = false;

    public void ShowStatus(string text, bool compact) => (Status, StatusCompact) = (text, compact);
    public void RemoveStatus() => Status = null;
    public void ShowHud(string text) => Hud = text;
    public void RemoveHud() => Hud = null;
}
