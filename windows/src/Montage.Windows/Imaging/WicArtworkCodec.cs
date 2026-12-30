using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Montage.Core.Imaging;
using Montage.Core.Networking;

namespace Montage.Windows.Imaging;

/// <summary>Decoding through WPF's imaging layer (WIC). Safe on any thread.</summary>
public sealed class WicArtworkCodec : IArtworkCodec
{
    private const BitmapCreateOptions HeaderOptions =
        BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile;

    private static readonly string[] OrientationQueries =
        ["System.Photo.Orientation", "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}", "/heifProps/Orientation"];

    private readonly Lazy<IReadOnlySet<string>> _extensions = new(WicDecoders.SupportedExtensions);

    public IReadOnlySet<string> SupportedFileExtensions => _extensions.Value;

    public IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (data.Length is 0 or > ArtworkDecodePlan.MaximumEncodedBytes) throw Invalid();
        try
        {
            int sourceWidth, sourceHeight, orientation;
            using (var header = new MemoryStream(data, writable: false))
            {
                var frame = BitmapDecoder.Create(header, HeaderOptions, BitmapCacheOption.None).Frames[0];
                (sourceWidth, sourceHeight) = (frame.PixelWidth, frame.PixelHeight);
                orientation = Orientation(frame);
            }
            // The plan works on the stored image, so a sideways one swaps the requested cell.
            var sideways = orientation >= 5;
            var target = ArtworkDecodePlan.Target(data.Length, sourceWidth, sourceHeight,
                sideways ? height : width, sideways ? width : height);
            ct.ThrowIfCancellationRequested();

            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(data, writable: false))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = target.Width;
                bitmap.DecodePixelHeight = target.Height;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }
            ct.ThrowIfCancellationRequested();
            var result = Realize(Orient(Normalize(bitmap), orientation));
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is not (OperationCanceledException or MediaNetworkException))
        {
            throw new MediaNetworkException(MediaNetworkError.InvalidImageData, innerException: error);
        }
    }

    public byte[]? EncodeJpeg(IArtworkImage image)
    {
        if (image is not WpfArtworkImage { Source: var source }) return null;
        try
        {
            // Premultiplied colors read without their alpha are the image composited onto black.
            if (source.Format == PixelFormats.Pbgra32) source = Reinterpret(source, PixelFormats.Bgr32);
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    public ImageDimensions? ReadDimensions(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > ArtworkDecodePlan.MaximumEncodedBytes) return null;
            var frame = BitmapDecoder.Create(stream, HeaderOptions, BitmapCacheOption.None).Frames[0];
            return frame.PixelWidth > 0 && frame.PixelHeight > 0 ? new(frame.PixelWidth, frame.PixelHeight) : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    /// <summary>Pixels are BGRA with straight alpha, row after row without padding.</summary>
    public IArtworkImage CreateFromBgra(int width, int height, byte[] pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (pixels.LongLength != (long)width * height * 4)
            throw new ArgumentException("The pixel buffer does not match the dimensions.", nameof(pixels));
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        return Realize(new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0));
    }

    private static MediaNetworkException Invalid() => new(MediaNetworkError.InvalidImageData);

    private static int Orientation(BitmapFrame frame)
    {
        BitmapMetadata? metadata;
        try { metadata = frame.Metadata as BitmapMetadata; }
        catch (Exception error) when (error is not OutOfMemoryException) { return 1; }
        if (metadata is null) return 1;
        foreach (var query in OrientationQueries)
        {
            try
            {
                if (metadata.GetQuery(query) is ushort value and >= 1 and <= 8) return value;
            }
            // Each container understands only its own query paths.
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }
        return 1;
    }

    /// <summary>Eight bits a channel: Bgr32 when opaque, otherwise Pbgra32.</summary>
    private static BitmapSource Normalize(BitmapSource source)
    {
        var target = IsOpaque(source) ? PixelFormats.Bgr32 : PixelFormats.Pbgra32;
        return source.Format == target ? source : new FormatConvertedBitmap(source, target, null, 0);
    }

    private static bool IsOpaque(BitmapSource source)
    {
        var format = source.Format;
        if (format == PixelFormats.Indexed1 || format == PixelFormats.Indexed2
            || format == PixelFormats.Indexed4 || format == PixelFormats.Indexed8)
            return source.Palette is { } palette && palette.Colors.All(c => c.A == 255);
        return format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24 || format == PixelFormats.Bgr32
            || format == PixelFormats.Bgr101010 || format == PixelFormats.Bgr555 || format == PixelFormats.Bgr565
            || format == PixelFormats.BlackWhite || format == PixelFormats.Gray2 || format == PixelFormats.Gray4
            || format == PixelFormats.Gray8 || format == PixelFormats.Gray16 || format == PixelFormats.Gray32Float
            || format == PixelFormats.Rgb48 || format == PixelFormats.Rgb128Float || format == PixelFormats.Cmyk32;
    }

    private static BitmapSource Orient(BitmapSource source, int orientation)
    {
        var (turn, mirror) = orientation switch
        {
            2 => (0, new ScaleTransform(-1, 1)),
            3 => (180, null),
            4 => (0, new ScaleTransform(1, -1)),
            5 => (90, new ScaleTransform(-1, 1)),
            6 => (90, null),
            7 => (270, new ScaleTransform(-1, 1)),
            8 => (270, null),
            _ => (0, (ScaleTransform?)null),
        };
        if (turn != 0) source = new TransformedBitmap(source, new RotateTransform(turn));
        return mirror is null ? source : new TransformedBitmap(source, mirror);
    }

    /// <summary>Runs any pending conversion now, and drops the file's DPI so layout sees pixels.</summary>
    private static WpfArtworkImage Realize(BitmapSource source) => new(Reinterpret(source, source.Format));

    private static BitmapSource Reinterpret(BitmapSource source, PixelFormat format)
    {
        var stride = source.PixelWidth * 4;
        var pixels = new byte[(long)stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, format, null, pixels, stride);
        result.Freeze();
        return result;
    }
}
