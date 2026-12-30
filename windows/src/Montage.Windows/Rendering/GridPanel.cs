using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Montage.Windows.Rendering;

/// <summary>Tiles cells row by row with edges on whole device pixels, so no seams show at fractional scales.</summary>
internal sealed class GridPanel : Panel
{
    public GridPanel() => UseLayoutRounding = false; // the edges are already rounded here

    public int Rows { get; set; } = 1;
    public int Columns { get; set; } = 1;

    public static Rect CellBounds(int index, int rows, int columns, Size size, DpiScale dpi)
    {
        static double Edge(int i, int count, double length, double scale) => Math.Round(length * scale * i / count) / scale;
        var (row, column) = Math.DivRem(index, columns);
        var x = Edge(column, columns, size.Width, dpi.DpiScaleX);
        var y = Edge(row, rows, size.Height, dpi.DpiScaleY);
        return new Rect(x, y, Edge(column + 1, columns, size.Width, dpi.DpiScaleX) - x,
            Edge(row + 1, rows, size.Height, dpi.DpiScaleY) - y);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0,
            double.IsFinite(availableSize.Height) ? availableSize.Height : 0);
        foreach (UIElement child in InternalChildren) child.Measure(new Size(size.Width / Columns, size.Height / Rows));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        for (var i = 0; i < InternalChildren.Count; i++)
            InternalChildren[i].Arrange(CellBounds(i, Rows, Columns, finalSize, dpi));
        return finalSize;
    }
}
