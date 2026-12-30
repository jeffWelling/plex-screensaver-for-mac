using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Xunit;

namespace Montage.Core.Tests;

/// <summary>
/// Never display the same media on two cells or monitors at once, and never leak a reservation.
/// Pools hold unreserved candidates, so the invariant is over what is on screen.
/// </summary>
public sealed class ReservationTests
{
    [Fact]
    public async Task NoDuplicateOnScreenAndRegistryDrainsToZero()
    {
        var items = Pipeline.Items(30);
        var registry = new ReservationRegistry();
        ImagePool[] pools =
        [
            Pipeline.Pool(new PipelineProvider(items), 6, 4, registry: registry, cacheNamespace: "shared"),
            Pipeline.Pool(new PipelineProvider(items), 6, 4, registry: registry, cacheNamespace: "shared"),
        ];
        foreach (var pool in pools)
        {
            await pool.LoadMediaItemsAsync(LibrarySelection.Selected(["lib"]));
            await pool.PrefillAsync();
        }
        var onScreen = new[] { new List<ImageWithMetadata>(), new List<ImageWithMetadata>() };
        var random = new Random(0x5EED);
        var takes = 0;
        for (var step = 0; step < 400; step++)
        {
            var side = random.Next(2);
            if (random.Next(2) == 0)
            {
                if (pools[side].TakeImage() is { } item)
                {
                    onScreen[side].Add(item);
                    takes++;
                }
            }
            else if (onScreen[side].Count > 0)
            {
                var index = random.Next(onScreen[side].Count);
                pools[side].Release(onScreen[side][index]);
                onScreen[side].RemoveAt(index);
            }
            var all = onScreen.SelectMany(s => s).ToList();
            Assert.Equal(all.Count, all.Select(i => i.ArtPath).Distinct().Count());
            Assert.Equal(all.Count, all.Select(i => i.TitleKey).Distinct().Count());
            Assert.Equal(all.Count, registry.Count);
            // Let background refills run between bursts of takes.
            if (step % 20 == 0) await Task.Delay(1);
        }
        Assert.True(takes > 20, "rotation must actually make progress");
        foreach (var pool in pools) pool.Stop();
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task ReleaseReturnsRegistryToZero()
    {
        var registry = new ReservationRegistry();
        var pool = Pipeline.Pool(new PipelineProvider(Pipeline.Items(10)), 5, 4, registry: registry);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        await pool.PrefillAsync();
        var held = Enumerable.Range(0, 5).Select(_ => pool.TakeImage()).OfType<ImageWithMetadata>().ToList();
        Assert.NotEmpty(held);
        Assert.Equal(held.Count, registry.Count);
        foreach (var item in held) pool.Release(item);
        Assert.Equal(0, registry.Count);
        pool.Stop();
    }

    [Fact]
    public async Task EmptyPoolRecoversWhenProviderReturns()
    {
        var failing = true;
        var provider = new PipelineProvider(Pipeline.Items(5));
        provider.Image = (_, w, h) => Volatile.Read(ref failing)
            ? throw new MediaNetworkException(MediaNetworkError.Unavailable)
            : new FakeArtworkImage(w, h);
        var pool = new ImagePool(provider, ImageSourceType.Fanart, 4, 4, 4, Guid.NewGuid().ToString(),
            registry: new ReservationRegistry(), retryInterval: TimeSpan.Zero);
        await pool.LoadMediaItemsAsync(LibrarySelection.All);
        Assert.Equal(0, await pool.PrefillAsync());
        Volatile.Write(ref failing, false);
        await Pipeline.TakeAsync(pool);
        pool.Stop();
    }
}
