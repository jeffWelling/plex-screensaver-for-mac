using System.Windows;
using System.Windows.Media;

namespace Montage.Windows.Installation;

/// <summary>
/// The wizard's side strip: posters in the icon's colours on black, more of them lit on each page.
/// Decoration only, so it has no automation peer.
/// </summary>
internal sealed class SetupStrip : FrameworkElement
{
    private const int Columns = 3, Rows = 5;
    public const int Tiles = Columns * Rows;

    private static readonly uint[] Colors =
    [
        0xE85D4A, 0xF4A93E, 0xF2D150, 0x4EA87A, 0x3A98A8, 0x4A78C8, 0x8060B8, 0xC45894, 0xD6D6CE,
    ];
    // Scattered, so that a few lit tiles read as a mosaic rather than a filling bar.
    private static readonly int[] Order = [4, 11, 0, 8, 13, 2, 6, 10, 14, 1, 9, 5, 12, 3, 7];

    public static readonly DependencyProperty LitProperty = DependencyProperty.Register(nameof(Lit), typeof(int),
        typeof(SetupStrip), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public int Lit
    {
        get => (int)GetValue(LitProperty);
        set => SetValue(LitProperty, value);
    }

    protected override void OnRender(DrawingContext context)
    {
        const double margin = 16, gap = 8;
        context.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
        // Posters are 2:3, as large as the strip's width and height both allow.
        var width = Math.Min((ActualWidth - 2 * margin - (Columns - 1) * gap) / Columns,
            (ActualHeight - 2 * margin - (Rows - 1) * gap) / Rows * 2 / 3);
        if (width <= 0) return;
        var height = width * 3 / 2;
        var left = (ActualWidth - Columns * width - (Columns - 1) * gap) / 2;
        var top = (ActualHeight - Rows * height - (Rows - 1) * gap) / 2;
        for (var tile = 0; tile < Tiles; tile++)
        {
            var (row, column) = Math.DivRem(tile, Columns);
            var rgb = Colors[(row * 4 + column) % Colors.Length];
            var color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            var brush = new SolidColorBrush(color) { Opacity = Array.IndexOf(Order, tile) < Lit ? 1 : 0.16 };
            context.DrawRectangle(brush, null,
                new Rect(left + column * (width + gap), top + row * (height + gap), width, height));
        }
    }
}
