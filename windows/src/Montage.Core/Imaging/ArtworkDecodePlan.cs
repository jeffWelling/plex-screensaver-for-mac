using Montage.Core.Networking;

namespace Montage.Core.Imaging;

/// <summary>Size limits and the size of the bitmap to decode for a requested cell.</summary>
public static class ArtworkDecodePlan
{
    public const int MaximumEncodedBytes = 16 * 1024 * 1024;
    public const int MaximumSourceSide = 32768;
    public const long MaximumSourcePixels = 100_000_000;
    public const int MaximumDecodedPixels = 8_000_000;
    public const int MaximumDecodedSide = 8192;

    /// <summary>
    /// Enough pixels for aspect-fill cropping, never upscaled, capped even for extreme source
    /// aspect ratios. Source dimensions are those stored in the header, before EXIF rotation,
    /// and the result is in the same orientation.
    /// </summary>
    public static ImageDimensions Target(long encodedBytes, int sourceWidth, int sourceHeight, int width, int height)
    {
        if (encodedBytes > MaximumEncodedBytes
            || width <= 0 || height <= 0 || width > MaximumDecodedSide || height > MaximumDecodedSide
            || sourceWidth <= 0 || sourceHeight <= 0 || sourceWidth > MaximumSourceSide || sourceHeight > MaximumSourceSide
            || (long)sourceWidth * sourceHeight > MaximumSourcePixels)
            throw new MediaNetworkException(MediaNetworkError.InvalidImageData);

        double sourceW = sourceWidth, sourceH = sourceHeight;
        var longest = Math.Max(sourceW, sourceH);
        var fillScale = Math.Max(width / sourceW, height / sourceH);
        var pixelScale = Math.Sqrt(MaximumDecodedPixels / (sourceW * sourceH));
        var scale = Math.Min(Math.Min(1, fillScale), Math.Min(pixelScale, MaximumDecodedSide / longest));
        var side = Math.Max(1, (int)Math.Ceiling(longest * scale));
        var other = Math.Max(1, (int)Math.Round(Math.Min(sourceW, sourceH) * side / longest, MidpointRounding.AwayFromZero));
        return sourceWidth >= sourceHeight ? new(side, other) : new(other, side);
    }
}
