using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Xunit;

namespace Montage.Core.Tests;

[Collection(PlaybackCollection.Name)]
public sealed class GridControllerTests
{
    private static readonly PlaybackRuntimePolicy Low = PlaybackRuntimePolicy.Resolve(true, ThermalState.Nominal);
    private static readonly PlaybackRuntimePolicy Critical = PlaybackRuntimePolicy.Resolve(false, ThermalState.Critical);

    private readonly ReservationRegistry _registry = new();
    private readonly FakeTimeProvider _time = new();

    private async Task<ImagePool> Pool(PipelineProvider provider, int size, int? prefill = null)
    {
        var pool = Pipeline.Pool(provider, size, registry: _registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync(prefill);
        return pool;
    }

    private static (GridController Grid, IReadOnlyList<FakeCell> Cells) Grid(int count, TimeProvider? time = null,
        double interval = 30, bool reveal = true)
    {
        var cells = Enumerable.Range(0, count).Select(_ => new FakeCell()).ToList();
        return (new GridController(cells, interval, reveal, time: time), cells);
    }

    /// <summary>A grid with its one cell filled and a pool holding replacements.</summary>
    private async Task<(GridController Grid, FakeCell Cell, ImagePool Pool)> Filled(bool reveal = true)
    {
        var pool = await Pool(new PipelineProvider(Pipeline.Items(6)), 3);
        var (grid, cells) = Grid(1, _time, reveal: reveal);
        grid.StartRotation(pool);
        Assert.True(await SingleThreadContext.WaitUntil(() => grid.OccupiedCellCount == 1));
        return (grid, cells[0], pool);
    }

    [Fact]
    public void ProgressiveInitialFillCompletesBeforeAnyRotationTick() => SingleThreadContext.Run(async () =>
    {
        var pool = await Pool(new PipelineProvider(Pipeline.Items(6)), 2, prefill: 1);
        var (grid, _) = Grid(3);
        var firstArtwork = 0;
        grid.FirstArtwork = () => firstArtwork++;
        grid.StartRotation(pool);
        grid.StartRotation(pool); // repeated starts keep one fill and one timer
        Assert.True(await SingleThreadContext.WaitUntil(() => grid.OccupiedCellCount == 3),
            "one prefetched image must lead to a full grid without waiting 30 seconds");
        Assert.Equal(1, firstArtwork);
        Assert.Equal(3, grid.ReservationCount);
        Assert.Equal(3, _registry.Count);
        grid.StopRotation();
        Assert.Equal(0, _registry.Count);
        pool.Stop();
    });

    [Fact]
    public void StopDuringProgressiveFillRejectsLateArtwork() => SingleThreadContext.Run(async () =>
    {
        var provider = new PipelineProvider(Pipeline.Items(6));
        var pool = await Pool(provider, 2, prefill: 1);
        provider.Suspend = (_, _) => true;
        var (grid, cells) = Grid(3);
        grid.StartRotation(pool);
        Assert.True(await SingleThreadContext.WaitUntil(() => grid.OccupiedCellCount == 1 && provider.IsSuspended));
        grid.StopRotation();
        pool.Stop();
        provider.Finish();
        await Task.Delay(100);
        Assert.Equal(0, grid.OccupiedCellCount);
        Assert.Equal(0, grid.ReservationCount);
        Assert.All(cells, c => Assert.Null(c.Image));
        Assert.Equal(0, _registry.Count);
    });

    [Fact]
    public void TitleRevealKeepsCurrentAndStagedLeasesUntilStop() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled();
        grid.RotateWeightedRandomCell();
        Assert.StartsWith("Movie ", cell.Title);
        Assert.EndsWith(")", cell.Title);
        Assert.Equal(2, grid.ReservationCount);
        Assert.Equal(1, grid.OccupiedCellCount);
        Assert.Equal(2, _registry.Count);
        grid.StopRotation();
        Assert.Equal(0, _registry.Count);
        _time.Advance(10);
        await Task.Delay(30);
        Assert.Null(cell.Image);
        Assert.Equal(0, _registry.Count);
        pool.Stop();
    });

    [Fact]
    public void CrossfadeCompletionReleasesOutgoingLease() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled();
        var first = cell.Image;
        grid.RotateWeightedRandomCell();
        _time.Advance(1.9);
        Assert.Same(first, cell.Image);
        _time.Advance(0.1);
        Assert.True(await SingleThreadContext.WaitUntil(() => cell.Displays == 2));
        Assert.Equal(2, _registry.Count); // the outgoing lease survives until the transition ends
        grid.RotateWeightedRandomCell(); // the cell is still transitioning
        Assert.Equal(2, grid.ReservationCount);
        cell.Complete();
        Assert.Equal(1, grid.ReservationCount);
        Assert.Equal(1, _registry.Count);
        grid.RotateWeightedRandomCell();
        Assert.Equal(2, grid.ReservationCount);
        grid.StopRotation();
        pool.Stop();
    });

    [Fact]
    public void StopDuringCrossfadeReleasesBothLeases() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled(reveal: false);
        grid.RotateWeightedRandomCell();
        Assert.True(cell.Transitioning);
        Assert.Equal(2, _registry.Count);
        grid.StopRotation();
        Assert.Equal(0, _registry.Count);
        Assert.Equal(0, grid.ReservationCount);
        await Task.Delay(20); // the interrupted completion arrives
        Assert.Equal(0, _registry.Count);
        pool.Stop();
    });

    [Fact]
    public void FailedDisplayReleasesTheIncomingLeaseAndKeepsTheCurrentOne() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled(reveal: false);
        var first = cell.Image;
        cell.Refuse = true;
        grid.RotateWeightedRandomCell();
        Assert.Same(first, cell.Image);
        Assert.Equal(1, grid.OccupiedCellCount);
        Assert.Equal(1, grid.ReservationCount);
        Assert.Equal(1, _registry.Count);
        cell.Refuse = false;
        grid.RotateWeightedRandomCell();
        Assert.NotSame(first, cell.Image);
        grid.StopRotation();
        pool.Stop();
    });

    [Fact]
    public void ReplacingThePoolReleasesEveryLeaseOfTheEarlierOne() => SingleThreadContext.Run(async () =>
    {
        var (grid, _, pool) = await Filled();
        grid.RotateWeightedRandomCell();
        var next = await Pool(new PipelineProvider(Pipeline.Items(6)), 3);
        grid.StartRotation(next);
        Assert.True(await SingleThreadContext.WaitUntil(() => grid.OccupiedCellCount == 1));
        Assert.Equal(0, pool.Stats().ReservedByThisPool);
        Assert.Equal(1, _registry.Count);
        grid.StopRotation();
        pool.Stop();
        next.Stop();
    });

    [Fact]
    public void RotationTimerReplacesACellAtEachInterval() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled(reveal: false);
        _time.Advance(29);
        Assert.Equal(1, cell.Displays);
        _time.Advance(1);
        Assert.True(await SingleThreadContext.WaitUntil(() => cell.Displays == 2));
        cell.Complete();
        _time.Advance(30);
        Assert.True(await SingleThreadContext.WaitUntil(() => cell.Displays == 3));
        grid.StopRotation();
        _time.Advance(90);
        await Task.Delay(30);
        Assert.Equal(3, cell.Displays);
        pool.Stop();
    });

    [Fact]
    public void LowPowerLimitsPrefillAndGridTimerThenRestoresUserTiming() => SingleThreadContext.Run(async () =>
    {
        var provider = new PipelineProvider(Pipeline.Items(10));
        var pool = Pipeline.Pool(provider, 8, registry: _registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        pool.UpdateRuntimePolicy(Low);
        Assert.Equal(1, await pool.PrefillAsync());
        Assert.Single(provider.Requests);
        var (grid, cells) = Grid(1, _time, interval: 5);
        grid.UpdateRuntimePolicy(Low);
        grid.StartRotation(pool);
        Assert.Equal(TimeSpan.FromSeconds(15), grid.ScheduledRotationInterval);
        Assert.Equal(Low, cells[0].Policy);
        grid.UpdateRuntimePolicy(PlaybackRuntimePolicy.Normal);
        Assert.Equal(TimeSpan.FromSeconds(5), grid.ScheduledRotationInterval);
        grid.StopRotation();
        pool.Stop();
    });

    [Fact]
    public void CriticalGridKeepsArtworkAndReservationsWithoutRotation() => SingleThreadContext.Run(async () =>
    {
        var (grid, cell, pool) = await Filled();
        grid.RotateWeightedRandomCell();
        Assert.Equal(2, grid.ReservationCount);
        grid.UpdateRuntimePolicy(Critical);
        Assert.Equal(1, _registry.Count);
        Assert.Equal(1, grid.OccupiedCellCount);
        Assert.Null(grid.ScheduledRotationInterval);
        Assert.NotNull(cell.Image);
        Assert.Null(cell.Title);
        grid.RotateWeightedRandomCell();
        _time.Advance(120);
        Assert.Equal(1, grid.ReservationCount);
        Assert.Equal(1, cell.Displays);
        grid.UpdateRuntimePolicy(PlaybackRuntimePolicy.Normal);
        Assert.Equal(TimeSpan.FromSeconds(30), grid.ScheduledRotationInterval);
        grid.RotateWeightedRandomCell(); // the cell is free again after the cancelled reveal
        Assert.Equal(2, grid.ReservationCount);
        grid.StopRotation();
        pool.Stop();
    });

    [Fact]
    public void FiveKArtworkFirstCandidateCanBeDisplayed() => SingleThreadContext.Run(async () =>
    {
        var provider = new PipelineProvider(Pipeline.Items(2))
        {
            Image = (_, _, _) =>
            {
                var target = ArtworkDecodePlan.Target(1_000_000, 5120, 2880, 5120, 2880);
                return new FakeArtworkImage(target.Width, target.Height);
            },
        };
        var pool = Pipeline.Pool(provider, 4, 5120, 2880, registry: _registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(1, await pool.PrefillAsync(1));
        Assert.True(pool.Stats().QueuedBytes <= ImagePool.QueueByteLimit);
        var (grid, cells) = Grid(1);
        grid.StartRotation(pool);
        Assert.True(await SingleThreadContext.WaitUntil(() => cells[0].Image is not null));
        grid.StopRotation();
        pool.Stop();
    });
}
