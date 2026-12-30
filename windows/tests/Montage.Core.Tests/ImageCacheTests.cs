using Montage.Core.Imaging;
using Xunit;

namespace Montage.Core.Tests;

// The budget is process-wide, so these run without other tests filling it.
[CollectionDefinition(nameof(ImageCacheTests), DisableParallelization = true)]
public sealed class ImageCacheCollection;

[Collection(nameof(ImageCacheTests))]
public sealed class ImageCacheTests
{
    private static string Key() => Guid.NewGuid().ToString("N");

    private static FakeArtworkImage Megabytes(int count) => new(512, 512 * count);

    [Fact]
    public void CountLimitEvictsTheLeastRecentlyUsed()
    {
        var cache = new ImageCache(countLimit: 2);
        var (a, b, c) = (Key(), Key(), Key());
        cache.Set(a, Megabytes(1));
        cache.Set(b, Megabytes(1));
        Assert.NotNull(cache.Get(a));
        cache.Set(c, Megabytes(1));
        Assert.NotNull(cache.Get(a));
        Assert.Null(cache.Get(b));
        Assert.NotNull(cache.Get(c));
        cache.Clear();
    }

    [Fact]
    public void CostLimitRejectsOversizedImagesAndEvictsOlderOnes()
    {
        var cache = new ImageCache(totalCostLimit: 3 * 1_048_576);
        var (a, b, huge) = (Key(), Key(), Key());
        cache.Set(huge, Megabytes(4));
        Assert.Null(cache.Get(huge));
        cache.Set(a, Megabytes(2));
        cache.Set(b, Megabytes(2));
        Assert.Null(cache.Get(a));
        Assert.NotNull(cache.Get(b));
        cache.Clear();
    }

    [Fact]
    public void ProcessBudgetIsStrictAcrossInstancesAndClearReleasesOnlyOwnEntries()
    {
        var before = ImageCache.RetainedBytes;
        var caches = Enumerable.Range(0, 5).Select(_ => new ImageCache()).ToList();
        var keys = caches.Select(_ => Key()).ToList();
        for (var i = 0; i < caches.Count; i++)
        {
            caches[i].Set(keys[i], Megabytes(30));
            Assert.True(ImageCache.RetainedBytes <= ImageCache.ProcessLimitBytes);
        }
        Assert.Null(caches[0].Get(keys[0]));
        var shared = caches[4].Get(keys[3]);
        Assert.NotNull(shared);
        caches[3].Clear();
        Assert.Same(shared, caches[4].Get(keys[3]));
        foreach (var cache in caches) cache.Clear();
        Assert.True(ImageCache.RetainedBytes <= before);
    }
}
