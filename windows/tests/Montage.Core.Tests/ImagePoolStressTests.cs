using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Xunit;

namespace Montage.Core.Tests;

public sealed class ImagePoolStressTests
{
    [Fact]
    public async Task ConcurrentPoolsNeverShowATitleTwiceAndReturnEveryLease()
    {
        using var directory = new TempDirectory();
        var cache = Pipeline.Cache(directory);
        var registry = new ReservationRegistry();
        var coalescer = new ImageRequestCoalescer();
        var items = Pipeline.Items(12);
        var onScreen = new Dictionary<string, int>();
        var duplicates = 0;
        var takes = 0;

        async Task Display(int display)
        {
            var random = new Random(display);
            for (var run = 0; run < 3; run++)
            {
                var provider = new PipelineProvider(items);
                var pool = new ImagePool(provider, ImageSourceType.Fanart, 8, 8, 4, "stress", diskCache: cache,
                    registry: registry, coalescer: coalescer);
                await pool.LoadMediaItemsAsync(LibrarySelection.All);
                await pool.PrefillAsync(1);
                var held = new List<ImageWithMetadata>();

                // The tally changes before a release and after a take, so it never overstates what is held.
                void Release(ImageWithMetadata item)
                {
                    lock (onScreen) onScreen[item.TitleKey]--;
                    pool.Release(item);
                }

                for (var step = 0; step < 150; step++)
                {
                    switch (random.Next(10))
                    {
                        case 0: pool.UpdateRequestSize(random.Next(2) == 0 ? 8 : 16, 8); break;
                        case 1: pool.UpdateRuntimePolicy(PlaybackRuntimePolicy.Resolve(random.Next(2) == 0, ThermalState.Nominal)); break;
                        case 2: await pool.PrefillAsync(); break;
                        case 3 or 4 or 5 or 6:
                            if (pool.TakeImage() is { } taken)
                            {
                                held.Add(taken);
                                Interlocked.Increment(ref takes);
                                lock (onScreen)
                                {
                                    var count = onScreen.GetValueOrDefault(taken.TitleKey) + 1;
                                    onScreen[taken.TitleKey] = count;
                                    if (count > 1) duplicates++;
                                }
                            }
                            else await Task.Yield();
                            break;
                        default:
                            if (held.Count > 0)
                            {
                                var index = random.Next(held.Count);
                                Release(held[index]);
                                held.RemoveAt(index);
                            }
                            break;
                    }
                    while (held.Count > 2)
                    {
                        Release(held[0]);
                        held.RemoveAt(0);
                    }
                }
                // Stop with leases still held, while refills and downloads may be running.
                lock (onScreen)
                    foreach (var item in held) onScreen[item.TitleKey]--;
                pool.Stop();
                Assert.Equal(0, pool.Stats().ReservedByThisPool);
                Assert.Equal(0, pool.Stats().PoolDepth);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Display(i)))).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, duplicates);
        Assert.True(takes > 100, $"only {takes} takes");
        Assert.Equal(0, registry.Count);
    }
}
