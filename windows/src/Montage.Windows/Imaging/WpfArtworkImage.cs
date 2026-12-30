using System.Windows.Media.Imaging;
using Montage.Core.Imaging;

namespace Montage.Windows.Imaging;

/// <summary>A frozen, fully realized bitmap, so any thread may use it.</summary>
public sealed class WpfArtworkImage : IArtworkImage
{
    internal WpfArtworkImage(BitmapSource source)
    {
        Source = source;
        ByteCost = (long)((source.PixelWidth * source.Format.BitsPerPixel + 7) / 8) * source.PixelHeight;
    }

    public BitmapSource Source { get; }
    public int PixelWidth => Source.PixelWidth;
    public int PixelHeight => Source.PixelHeight;
    public long ByteCost { get; }
}
