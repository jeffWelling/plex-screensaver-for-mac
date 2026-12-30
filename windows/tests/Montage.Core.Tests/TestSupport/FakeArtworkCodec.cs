using System.Buffers.Binary;
using Montage.Core.Imaging;
using Montage.Core.Networking;

namespace Montage.Core.Tests;

public sealed record FakeArtworkImage(int PixelWidth, int PixelHeight) : IArtworkImage
{
    public long ByteCost => (long)PixelWidth * PixelHeight * 4;
}

/// <summary>"FAKE" then little-endian width and height. Anything else is rejected.</summary>
public sealed class FakeArtworkCodec : IArtworkCodec
{
    public static byte[] Bytes(int width, int height)
    {
        var data = new byte[12];
        "FAKE"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), height);
        return data;
    }

    public IReadOnlySet<string> SupportedFileExtensions { get; } =
        new HashSet<string>([".jpg", ".jpeg", ".png", ".heic"], StringComparer.OrdinalIgnoreCase);

    public IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = Parse(data) ?? throw new MediaNetworkException(MediaNetworkError.InvalidImageData);
        var target = ArtworkDecodePlan.Target(data.Length, source.Width, source.Height, width, height);
        return new FakeArtworkImage(target.Width, target.Height);
    }

    public byte[]? EncodeJpeg(IArtworkImage image) => Bytes(image.PixelWidth, image.PixelHeight);

    public ImageDimensions? ReadDimensions(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > ArtworkDecodePlan.MaximumEncodedBytes) return null;
            return Parse(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public IArtworkImage CreateFromBgra(int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != (long)width * height * 4)
            throw new ArgumentException("Pixel buffer does not match the dimensions.", nameof(pixels));
        return new FakeArtworkImage(width, height);
    }

    private static ImageDimensions? Parse(byte[] data)
    {
        if (data.Length != 12 || !data.AsSpan(0, 4).SequenceEqual("FAKE"u8)) return null;
        var width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        return width > 0 && height > 0 ? new ImageDimensions(width, height) : null;
    }
}
