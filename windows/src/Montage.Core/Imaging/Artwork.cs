namespace Montage.Core.Imaging;

/// <summary>A fully decoded bitmap, safe to share between threads.</summary>
public interface IArtworkImage
{
    int PixelWidth { get; }
    int PixelHeight { get; }
    long ByteCost { get; }
}

public readonly record struct ImageDimensions(int Width, int Height);

public interface IArtworkCodec
{
    /// <summary>Throws <c>MediaNetworkException(InvalidImageData)</c>. Size the result with <see cref="ArtworkDecodePlan"/>.</summary>
    IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct);

    /// <summary>JPEG at quality 85, or null if the image cannot be encoded.</summary>
    byte[]? EncodeJpeg(IArtworkImage image);

    /// <summary>Header only; null if missing, corrupt or over 16 MiB.</summary>
    ImageDimensions? ReadDimensions(string path);

    IArtworkImage CreateFromBgra(int width, int height, byte[] pixels);

    /// <summary>Extensions with the leading dot; compared without regard to case.</summary>
    IReadOnlySet<string> SupportedFileExtensions { get; }
}
