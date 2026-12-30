using Montage.Core.Imaging;
using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Plex;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

public class SampleAndFactoryTests
{
    private sealed class CapturingCodec : IArtworkCodec
    {
        private readonly FakeArtworkCodec _inner = new();
        public byte[] Pixels { get; private set; } = [];
        public IReadOnlySet<string> SupportedFileExtensions => _inner.SupportedFileExtensions;
        public IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct) => _inner.Decode(data, width, height, ct);
        public byte[]? EncodeJpeg(IArtworkImage image) => _inner.EncodeJpeg(image);
        public ImageDimensions? ReadDimensions(string path) => _inner.ReadDimensions(path);
        public IArtworkImage CreateFromBgra(int width, int height, byte[] pixels)
        {
            Pixels = pixels;
            return _inner.CreateFromBgra(width, height, pixels);
        }
    }

    [Fact]
    public async Task SampleCatalogueAndDrawing()
    {
        var codec = new CapturingCodec();
        var provider = new SampleMediaProvider(codec);
        Assert.Equal("Sample artwork", provider.ServerName);
        Assert.Equal([new MediaLibrary("samples", "Sample artwork", "movies")], await provider.FetchLibrariesAsync(default));
        var items = await provider.FetchItemsAsync("samples", default);
        Assert.Equal(48, items.Count);
        Assert.Equal(("sample-26", "Sample Movie 26", 2001, "samples"),
            (items[25].Id, items[25].Title, items[25].Year, items[25].LibraryId));
        Assert.Equal("/sample/26/poster", items[25].ArtPaths[ImageSourceType.Posters]);

        var image = await provider.FetchImageAsync("/sample/1/background", 100, 100, default);
        Assert.Equal((100, 100), (image.PixelWidth, image.PixelHeight));
        // Blue, green, red, alpha. The gradient starts bottom left and darkens towards the top right.
        byte[] Pixel(int x, int y) => codec.Pixels.AsSpan((y * 100 + x) * 4, 4).ToArray();
        var bottomLeft = Pixel(0, 99);
        var topRight = Pixel(99, 0);
        Assert.Equal(255, bottomLeft[3]);
        Assert.InRange(bottomLeft[0], 115, 119); // 113/255 * 0.7 + 0.15
        Assert.InRange(topRight[0], 22, 26);     // 113/255 * 0.2
        Assert.True(bottomLeft[0] > bottomLeft[2]);
        Assert.True(Pixel(50, 50)[0] > Pixel(14, 14)[0] + 10); // equal gradient position, only one inside the circle
        Assert.True(Pixel(8, 50)[1] > Pixel(5, 50)[1]);        // frame at 8% from the left

        var small = await provider.FetchImageAsync("/sample/2/poster", 1, 5000, default);
        Assert.Equal((8, 2048), (small.PixelWidth, small.PixelHeight));
    }

    [Fact]
    public async Task SampleProviderSimulatesOfflineAndLatency()
    {
        var offline = new SampleMediaProvider(new FakeArtworkCodec(), offline: true);
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => offline.FetchLibrariesAsync(default));
        Assert.Equal(MediaNetworkError.Unavailable, error.Error);
        var slow = new SampleMediaProvider(new FakeArtworkCodec(), latency: TimeSpan.FromHours(1));
        using var cancel = new CancellationTokenSource();
        var pending = slow.FetchItemsAsync("samples", cancel.Token);
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private static MediaProviderFactory Factory(ScriptedTransport? transport = null) =>
        new(transport ?? new ScriptedTransport("{}"), new FakeArtworkCodec(), new ContainedFileReader(), "device", "1.2.3");

    private static ConnectionSnapshot Snapshot(ProviderType provider, string url = "", LocalFolderReference? folder = null) =>
        new(provider, url, "token", "user", "account", localFolder: folder);

    [Fact]
    public async Task FactoryBuildsTheConfiguredProvider()
    {
        var transport = new ScriptedTransport("""{"Items":[],"TotalRecordCount":0}""");
        Assert.IsType<PlexProvider>(Factory().Create(Snapshot(ProviderType.Plex, "https://fixture.invalid")));
        var jellyfin = Factory(transport).Create(Snapshot(ProviderType.Jellyfin, "https://fixture.invalid"));
        Assert.IsType<JellyfinProvider>(jellyfin);
        await jellyfin.FetchLibrariesAsync(default);
        var request = Assert.Single(transport.Requests);
        Assert.Contains("DeviceId=\"device\", Version=\"1.2.3\", Token=\"token\"", request.Header("Authorization"));
        Assert.Equal("/Users/user/Views", request.Url.AbsolutePath);
    }

    [Theory]
    [InlineData(ProviderType.Plex)]
    [InlineData(ProviderType.Jellyfin)]
    public void FactoryRejectsAnInvalidServerAddress(ProviderType provider) =>
        Assert.Equal(MediaNetworkError.InvalidUrl,
            Assert.Throws<MediaNetworkException>(() => Factory().Create(Snapshot(provider, "nonsense"))).Error);

    [Fact]
    public async Task FactoryLocalProviderRecoversAndKeepsCachedReadsWorking()
    {
        using var root = new TempDirectory();
        File.WriteAllBytes(root.File("photo.png"), FakeArtworkCodec.Bytes(60, 40));
        var folder = new LocalFolderReference(root.Path);
        var opened = Factory().Create(Snapshot(ProviderType.Local, folder: folder));
        Assert.False(opened.RequiresNetwork);
        var path = (await opened.FetchItemsAsync(LocalArtworkProvider.LibraryId, default))[0].ArtPaths[ImageSourceType.Fanart];
        // A new provider reads a cached key before any refresh.
        var fresh = Factory().Create(Snapshot(ProviderType.Local, folder: folder));
        Assert.Equal(12, (await fresh.FetchImageAsync(path, 12, 8, default)).PixelWidth);

        var missing = Factory().Create(Snapshot(ProviderType.Local, folder: new LocalFolderReference(root.File("later"))));
        await Assert.ThrowsAsync<LocalArtworkException>(() => missing.FetchLibrariesAsync(default));
        Directory.CreateDirectory(root.File("later"));
        Assert.Single(await missing.FetchLibrariesAsync(default));
    }

    [Fact]
    public void NetworkProvidersRequireNetworkByDefault()
    {
        Assert.True(Factory().Create(Snapshot(ProviderType.Plex, "https://fixture.invalid")).RequiresNetwork);
        Assert.True(Factory().Create(Snapshot(ProviderType.Jellyfin, "https://fixture.invalid")).RequiresNetwork);
    }

    [Fact]
    public void FactoryNeedsAChosenFolder() =>
        Assert.Equal(LocalArtworkError.ChooseFolderAgain,
            Assert.Throws<LocalArtworkException>(() => Factory().Create(Snapshot(ProviderType.Local))).Error);
}
