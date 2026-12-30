using Montage.Core.Imaging;
using Montage.Core.Networking;
using Montage.Core.Options;
using Xunit;

namespace Montage.Core.Tests;

public class ImagingTests
{
    [Theory]
    [InlineData(100, 80, 20, 16, 20, 16)]          // the Mac decoder test
    [InlineData(80, 100, 16, 20, 16, 20)]
    [InlineData(100, 80, 1000, 1000, 100, 80)]     // never upscaled
    [InlineData(1000, 500, 100, 100, 200, 100)]    // enough pixels to aspect-fill
    [InlineData(10000, 10000, 8192, 8192, 2829, 2829)] // 8 MP cap
    [InlineData(32768, 1, 8192, 8192, 8192, 1)]    // 8192 side cap
    public void DecodePlanSizes(int sourceWidth, int sourceHeight, int width, int height, int expectedWidth, int expectedHeight) =>
        Assert.Equal(new ImageDimensions(expectedWidth, expectedHeight),
            ArtworkDecodePlan.Target(100, sourceWidth, sourceHeight, width, height));

    [Theory]
    [InlineData(100, 100, 80, 100_000, 16)]
    [InlineData(100, 100, 80, 0, 16)]
    [InlineData(100, 0, 80, 20, 16)]
    [InlineData(100, 32769, 1, 20, 16)]
    [InlineData(100, 10001, 10000, 20, 16)]
    [InlineData(16 * 1024 * 1024 + 1, 100, 80, 20, 16)]
    public void DecodePlanRejectsOutOfBoundsInput(long bytes, int sourceWidth, int sourceHeight, int width, int height)
    {
        var error = Assert.Throws<MediaNetworkException>(() => ArtworkDecodePlan.Target(bytes, sourceWidth, sourceHeight, width, height));
        Assert.Equal(MediaNetworkError.InvalidImageData, error.Error);
    }

    [Fact]
    public void FakeCodecRoundTripsAndRejectsOtherData()
    {
        using var directory = new TempDirectory();
        var codec = new FakeArtworkCodec();
        var image = codec.Decode(FakeArtworkCodec.Bytes(100, 80), 20, 16, default);
        Assert.Equal((20, 16, 1280L), (image.PixelWidth, image.PixelHeight, image.ByteCost));
        File.WriteAllBytes(directory.File("a.jpg"), codec.EncodeJpeg(image)!);
        Assert.Equal(new ImageDimensions(20, 16), codec.ReadDimensions(directory.File("a.jpg")));
        Assert.Null(codec.ReadDimensions(directory.File("missing.jpg")));
        Assert.Throws<MediaNetworkException>(() => codec.Decode("garbage"u8.ToArray(), 20, 16, default));
    }

    [Fact]
    public void PreparationMessagesMatchTheMac()
    {
        Assert.Equal("No artwork matches the selected libraries and filters.", new OfflineArtworkPreparationResult(0, 0, 0, false, 0).Message);
        Assert.Equal("All 3 selected titles are already prepared for offline playback.", new OfflineArtworkPreparationResult(0, 0, 0, false, 3, true).Message);
        Assert.Equal("Checked 2 titles · 2 images downloaded.", new OfflineArtworkPreparationResult(2, 2, 0, false).Message);
        Assert.Equal("Checked 200 titles · 1 images downloaded · 4 unavailable. Existing artwork was kept. Preparation is limited to 200 titles per run; run it again to continue.",
            new OfflineArtworkPreparationResult(200, 1, 4, true).Message);
    }
}
