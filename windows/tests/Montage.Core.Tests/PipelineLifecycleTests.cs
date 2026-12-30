using Montage.Core.Imaging;
using Montage.Core.Models;
using Xunit;

namespace Montage.Core.Tests;

public sealed class PipelineLifecycleTests
{
    private static Task<bool> Until(Func<bool> condition) => SingleThreadContext.WaitUntil(condition);

    [Fact]
    public async Task StopDuringPrefillRejectsLateImageAndReservations()
    {
        var provider = new PipelineProvider(Pipeline.Items(4)) { Suspend = (_, _) => true };
        var registry = new ReservationRegistry();
        var pool = Pipeline.Pool(provider, width: 4, registry: registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        var fill = pool.PrefillAsync(1);
        Assert.True(await Until(() => provider.IsSuspended));
        pool.Stop();
        Assert.True(provider.SuspendedToken.IsCancellationRequested);
        provider.Finish();
        Assert.Equal(0, await fill);
        Assert.Null(pool.TakeImage());
        Assert.Equal(0, pool.Stats().PoolDepth);
        Assert.Equal("stopped", pool.Stats().LastRefillResult);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task CancelledStartupRejectsLateImage()
    {
        var provider = new PipelineProvider(Pipeline.Items(4)) { Suspend = (_, _) => true };
        var pool = Pipeline.Pool(provider, width: 4);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        using var cancel = new CancellationTokenSource();
        var fill = pool.PrefillAsync(1, cancel.Token);
        Assert.True(await Until(() => provider.IsSuspended));
        cancel.Cancel();
        Assert.True(provider.SuspendedToken.IsCancellationRequested);
        provider.Finish();
        await fill;
        Assert.Equal(0, pool.Stats().PoolDepth);
        pool.Stop();
    }

    [Fact]
    public void LateLeaseReleaseCannotUnreserveNewOwner()
    {
        var registry = new ReservationRegistry();
        var old = registry.Reserve("/art", "movie|2020")!;
        registry.Release(old);
        var current = registry.Reserve("/art", "movie|2020")!;
        registry.Release(old);
        Assert.Null(registry.Reserve("/art", "movie|2020"));
        Assert.Equal(1, registry.Count);
        registry.Release(current);
        registry.Release(current);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task ConcurrentReservationHasExactlyOneWinner()
    {
        var registry = new ReservationRegistry();
        using var start = new ManualResetEventSlim();
        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return registry.Reserve("/art", "title");
        })).ToList();
        start.Set();
        Assert.Single((await Task.WhenAll(attempts)).OfType<ReservationLease>());
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public async Task CancellingOneCoalescedOwnerKeepsOtherMonitorDownloadAlive()
    {
        var coalescer = new ImageRequestCoalescer();
        var provider = new PipelineProvider { Suspend = (_, _) => true };
        var ownerA = Guid.NewGuid();
        var first = coalescer.ImageAsync("same-size-key", ownerA, ct => provider.FetchImageAsync("/art", 4, 4, ct), default);
        Assert.True(await Until(() => provider.IsSuspended));
        var second = coalescer.ImageAsync("same-size-key", Guid.NewGuid(),
            _ => throw new InvalidOperationException("a coalesced request must not fetch a second time"), default);
        Assert.Equal(2, coalescer.ActiveWaiterCount("same-size-key"));
        coalescer.Cancel(ownerA);
        Assert.False(provider.SuspendedToken.IsCancellationRequested);
        provider.Finish();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(4, (await second).PixelWidth);
        Assert.Equal(0, coalescer.ActiveWaiterCount("same-size-key"));
    }

    [Fact]
    public async Task CancellingEveryWaiterCancelsTheDownloadAndAllowsANewOne()
    {
        var coalescer = new ImageRequestCoalescer();
        var provider = new PipelineProvider { Suspend = (_, _) => true };
        using var cancel = new CancellationTokenSource();
        var first = coalescer.ImageAsync("key", Guid.NewGuid(), ct => provider.FetchImageAsync("/art", 4, 4, ct), cancel.Token);
        Assert.True(await Until(() => provider.IsSuspended));
        cancel.Cancel();
        Assert.True(provider.SuspendedToken.IsCancellationRequested);
        var second = await coalescer.ImageAsync("key", Guid.NewGuid(), ct => provider.FetchImageAsync("/art", 8, 8, ct), default);
        Assert.Equal(8, second.PixelWidth);
        provider.Finish();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task CoalescedFailureReachesEveryWaiter()
    {
        var coalescer = new ImageRequestCoalescer();
        var gate = new TaskCompletionSource<IArtworkImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coalescer.ImageAsync("key", Guid.NewGuid(), _ => gate.Task, default);
        var second = coalescer.ImageAsync("key", Guid.NewGuid(), _ => gate.Task, default);
        gate.SetException(new InvalidDataException());
        await Assert.ThrowsAsync<InvalidDataException>(() => first);
        await Assert.ThrowsAsync<InvalidDataException>(() => second);
    }

    [Fact]
    public void DifferentAccountsDoNotCollideOnRelativePath()
    {
        var registry = new ReservationRegistry();
        Assert.NotNull(registry.Reserve("/art", "title", "account-a"));
        Assert.NotNull(registry.Reserve("/art", "title", "account-b"));
    }

    [Fact]
    public async Task ProgressivePrefillFetchesOneImageAndSmallLibraryRotates()
    {
        var provider = new PipelineProvider(Pipeline.Items(2));
        var pool = Pipeline.Pool(provider, 20, 4);
        Assert.Equal(2, await pool.LoadMediaItemsAsync(LibrarySelection.All));
        Assert.Equal(1, await pool.PrefillAsync(1));
        Assert.Single(provider.Requests);
        for (var i = 0; i < 10; i++)
        {
            await pool.PrefillAsync(1);
            pool.Release(await Pipeline.TakeAsync(pool));
        }
        Assert.True(pool.Stats().PoolDepth <= 2);
        pool.Stop();
    }

    [Fact]
    public async Task EmptyExplicitLibrarySelectionDoesNotLoadEverything()
    {
        var pool = Pipeline.Pool(new PipelineProvider(Pipeline.Items(4)));
        Assert.Equal(0, await pool.LoadMediaItemsAsync(LibrarySelection.Selected([])));
        Assert.Equal(0, await pool.PrefillAsync());
        pool.Stop();
    }
}
