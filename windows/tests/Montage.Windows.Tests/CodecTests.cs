using System.Windows.Media;
using System.Windows.Media.Imaging;
using Montage.Core.Imaging;
using Montage.Core.Networking;
using Montage.Windows.Imaging;
using Xunit;

namespace Montage.Windows.Tests;

public sealed class CodecTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WicArtworkCodec _codec = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>Left half one color, right half another.</summary>
    private static BitmapSource Halves(int width, int height, Color left, Color right, double dpi = 96)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var color = x < width / 2 ? left : right;
                new[] { color.B, color.G, color.R, color.A }.CopyTo(pixels, (y * width + x) * 4);
            }
        return BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, pixels, width * 4);
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapSource source, BitmapMetadata? metadata = null)
    {
        encoder.Frames.Add(BitmapFrame.Create(source, null, metadata, null));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static byte[] Png(int width, int height, byte alpha = 255) =>
        Encode(new PngBitmapEncoder(), Halves(width, height, Color.FromArgb(alpha, 255, 0, 0), Color.FromArgb(alpha, 0, 0, 255)));

    private static Color Pixel(IArtworkImage image, int x, int y)
    {
        var pixel = new byte[4];
        ((WpfArtworkImage)image).Source.CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    [Fact]
    public void DecodesScaledToFillTheCellAsAFrozenOpaqueBitmap()
    {
        var image = Assert.IsType<WpfArtworkImage>(_codec.Decode(Png(400, 200), 100, 100, default));
        Assert.InRange(image.PixelWidth, 199, 201);
        Assert.InRange(image.PixelHeight, 99, 101);
        Assert.True(image.Source.IsFrozen);
        Assert.Equal(PixelFormats.Pbgra32, image.Source.Format); // the PNG carries an alpha channel
        Assert.Equal(image.PixelWidth * 4L * image.PixelHeight, image.ByteCost);
    }

    [Fact]
    public void OpaqueJpegBecomesBgr32AndIsNeverUpscaled()
    {
        var jpeg = Encode(new JpegBitmapEncoder(), Halves(40, 20, Colors.Red, Colors.Blue));
        var image = (WpfArtworkImage)_codec.Decode(jpeg, 800, 800, default);
        Assert.Equal((40, 20), (image.PixelWidth, image.PixelHeight));
        Assert.Equal(PixelFormats.Bgr32, image.Source.Format);
    }

    [Fact]
    public async Task DecodingWorksOnAThreadPoolThreadAndTheResultCrossesThreads()
    {
        var data = Png(16, 16);
        var image = await Task.Run(() => _codec.Decode(data, 16, 16, default));
        Assert.Equal(16, ((WpfArtworkImage)image).Source.PixelWidth);
    }

    [Fact]
    public void HighBitDepthBitmapCostAndDecoderNormalization()
    {
        const int side = 16;
        var samples = Enumerable.Repeat(ushort.MaxValue, side * side * 4).ToArray();
        var source = BitmapSource.Create(side, side, 96, 96, PixelFormats.Rgba64, null, samples, side * 8);
        Assert.True(new WpfArtworkImage(source).ByteCost >= side * side * 8);

        var decoded = (WpfArtworkImage)_codec.Decode(Encode(new PngBitmapEncoder(), source), side, side, default);
        Assert.Equal(32, decoded.Source.Format.BitsPerPixel);
        Assert.Equal(side * side * 4, decoded.ByteCost);
    }

    [Fact]
    public void BitmapCostUsesActualPixelsRatherThanScreenScaledSnapshotMetadata()
    {
        var png = Encode(new PngBitmapEncoder(), Halves(64, 32, Colors.Red, Colors.Blue, dpi: 192));
        var image = (WpfArtworkImage)_codec.Decode(png, 64, 32, default);
        Assert.Equal((64, 32), (image.PixelWidth, image.PixelHeight));
        Assert.Equal(64 * 4 * 32, image.ByteCost);
        Assert.Equal(64, image.Source.Width, 3); // 96 DPI, so layout sees pixels
    }

    [Fact]
    public void FiveKArtworkDecodesWithinBudget()
    {
        var jpeg = Encode(new JpegBitmapEncoder(), Halves(5120, 2880, Colors.Red, Colors.Blue));
        var image = _codec.Decode(jpeg, 8192, 8192, default);
        Assert.True(image.ByteCost <= 32 * 1024 * 1024);
        Assert.True((long)image.PixelWidth * image.PixelHeight >= 7_900_000);
    }

    [Theory]
    [InlineData("jpg", "/app1/ifd/{ushort=274}")]
    [InlineData("tiff", "/ifd/{ushort=274}")]
    public void ExifOrientationSixIsAppliedForJpegAndTiff(string format, string query)
    {
        var metadata = new BitmapMetadata(format);
        metadata.SetQuery(query, (ushort)6);
        BitmapEncoder encoder = format == "jpg" ? new JpegBitmapEncoder { QualityLevel = 100 } : new TiffBitmapEncoder();
        var data = Encode(encoder, Halves(64, 32, Colors.Red, Colors.Blue), metadata);

        var image = _codec.Decode(data, 32, 64, default);

        // Turned a quarter clockwise, the left half is on top.
        Assert.Equal((32, 64), (image.PixelWidth, image.PixelHeight));
        Assert.True(Pixel(image, 16, 8) is { R: > 200, B: < 60 });
        Assert.True(Pixel(image, 16, 56) is { B: > 200, R: < 60 });
    }

    [Fact]
    public void EncodingFlattensAlphaOntoBlack()
    {
        var transparentWhite = Enumerable.Range(0, 8 * 8).SelectMany(_ => new byte[] { 255, 255, 255, 0 }).ToArray();
        var jpeg = _codec.EncodeJpeg(_codec.CreateFromBgra(8, 8, transparentWhite));
        Assert.NotNull(jpeg);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, jpeg[..2]);
        Assert.True(Pixel(_codec.Decode(jpeg, 8, 8, default), 4, 4) is { R: < 10, G: < 10, B: < 10 });
    }

    [Fact]
    public void CreateFromBgraKeepsColorsAndRejectsAWrongLength()
    {
        var image = _codec.CreateFromBgra(1, 1, [10, 20, 30, 255]);
        Assert.Equal(Color.FromRgb(30, 20, 10), Pixel(image, 0, 0));
        Assert.Throws<ArgumentException>(() => _codec.CreateFromBgra(2, 2, new byte[4]));
    }

    [Fact]
    public void BadDataIsInvalidImageData()
    {
        foreach (var data in new[] { Array.Empty<byte>(), [1, 2, 3, 4], new byte[ArtworkDecodePlan.MaximumEncodedBytes + 1] })
        {
            var error = Assert.Throws<MediaNetworkException>(() => _codec.Decode(data, 10, 10, default));
            Assert.Equal(MediaNetworkError.InvalidImageData, error.Error);
        }
        Assert.Throws<MediaNetworkException>(() => _codec.Decode(Png(4, 4), 0, 10, default));
    }

    [Fact]
    public void CancellationIsNotReportedAsBadData()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _codec.Decode(Png(4, 4), 4, 4, cancellation.Token));
    }

    [Fact]
    public void DimensionsComeFromTheHeaderAndTheFileIsNotKeptOpen()
    {
        var path = _temp.File("art.png");
        File.WriteAllBytes(path, Png(30, 10));
        Assert.Equal(new ImageDimensions(30, 10), _codec.ReadDimensions(path));
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void DimensionsRejectMissingEmptyCorruptAndOversizedFiles()
    {
        Assert.Null(_codec.ReadDimensions(_temp.File("missing.jpg")));
        File.WriteAllBytes(_temp.File("empty.jpg"), []);
        Assert.Null(_codec.ReadDimensions(_temp.File("empty.jpg")));
        File.WriteAllBytes(_temp.File("corrupt.jpg"), [1, 2, 3, 4, 5]);
        Assert.Null(_codec.ReadDimensions(_temp.File("corrupt.jpg")));
        var big = new byte[ArtworkDecodePlan.MaximumEncodedBytes + 1];
        Png(4, 4).CopyTo(big, 0);
        File.WriteAllBytes(_temp.File("big.png"), big);
        Assert.Null(_codec.ReadDimensions(_temp.File("big.png")));
    }

    [Fact]
    public void SupportedExtensionsComeFromTheInstalledDecoders()
    {
        var extensions = _codec.SupportedFileExtensions;
        Assert.Contains(".JPG", extensions);
        Assert.Contains(".png", extensions);
        // JPEG XR is built into Windows but absent from the fallback list.
        Assert.Contains(".jxr", extensions);
    }

    [Fact]
    public void ExtensionsAreLimitedToImageCodecsWithAFallback()
    {
        var found = WicDecoders.Extensions([("image/heic,image/heif", ".heic,.heif"), ("video/mp4", ".mp4")]);
        Assert.Equal([".heic", ".heif"], found.Order());
        Assert.Contains(".jpg", WicDecoders.Extensions([]));
    }
}
