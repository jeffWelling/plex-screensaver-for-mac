using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using Montage.Core.Options;
using Montage.Core.Playback;
using Montage.Core.Models;

namespace Montage.Windows.Options;

/// <summary>Gives a drawing or a playback surface one accessible name.</summary>
internal class NamedRegion : Decorator
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NamedRegion owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(NamedRegion);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>Gives its child the display's shape, as large as fits and centred.</summary>
internal sealed class DisplayFrame : Panel
{
    private Size _display = GridDiagram.StageDisplay(null);

    public Size Display
    {
        set
        {
            if (_display == value) return;
            _display = value;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0,
            double.IsFinite(availableSize.Height) ? availableSize.Height : 0);
        var fit = StageLayout.Fit(_display.Width, _display.Height, size.Width, size.Height);
        foreach (UIElement child in InternalChildren) child.Measure(new Size(fit.Width, fit.Height));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var fit = StageLayout.Fit(_display.Width, _display.Height, finalSize.Width, finalSize.Height);
        // The corner sits on a device pixel; the size stays exact, so the shape is the display's.
        var dpi = VisualTreeHelper.GetDpi(this);
        var corner = new Point(Math.Round(fit.X * dpi.DpiScaleX) / dpi.DpiScaleX,
            Math.Round(fit.Y * dpi.DpiScaleY) / dpi.DpiScaleY);
        foreach (UIElement child in InternalChildren) child.Arrange(new Rect(corner, new Size(fit.Width, fit.Height)));
        return finalSize;
    }
}

/// <summary>The grid's rows and columns as cells on the black stage, in the primary display's shape.</summary>
internal sealed class GridDiagram : NamedRegion
{
    private static readonly Brush Cell = Frozen(Color.FromRgb(0x55, 0x55, 0x55));
    private int _rows = 1, _columns = 1;
    private bool _auto;
    private double _targetAspect = 16.0 / 9.0;
    private Size _display = StageDisplay(null);

    public void Show(SaverSettings settings, Size display)
    {
        _rows = settings.Rows;
        _columns = settings.Columns;
        _auto = settings.AutoColumns;
        _targetAspect = settings.ImageSource == ImageSourceType.Posters ? 2.0 / 3.0 : 16.0 / 9.0;
        _display = display;
        System.Windows.Automation.AutomationProperties.SetName(this, _auto
            ? string.Create(CultureInfo.InvariantCulture, $"Grid layout preview: {_rows} rows with columns fitted to each display")
            : string.Create(CultureInfo.InvariantCulture, $"Grid layout preview: {_rows} rows and {_columns} columns"));
        InvalidateVisual();
    }

    /// <summary>The size whose shape the stage shows: the display's, or 16:9 without one.</summary>
    internal static Size StageDisplay(ConnectedDisplay? display) =>
        display is { PixelWidth: > 0, PixelHeight: > 0 } shown
            ? new Size(shown.PixelWidth, shown.PixelHeight) : new Size(16, 9);

    internal int Columns => _auto
        ? GridLayout.AutoColumns(_display.Width, _display.Height, _rows, _targetAspect) : _columns;

    protected override void OnRender(DrawingContext context)
    {
        const double margin = 16, gap = 3;
        var screen = StageLayout.Fit(_display.Width, _display.Height,
            ActualWidth - 2 * margin, ActualHeight - 2 * margin);
        var (left, top) = (screen.X + margin, screen.Y + margin);
        var columns = Columns;
        var cellWidth = (screen.Width - gap * (columns - 1)) / columns;
        var cellHeight = (screen.Height - gap * (_rows - 1)) / _rows;
        if (cellWidth <= 0 || cellHeight <= 0) return;
        for (var row = 0; row < _rows; row++)
            for (var column = 0; column < columns; column++)
                context.DrawRectangle(Cell, null, new Rect(left + column * (cellWidth + gap),
                    top + row * (cellHeight + gap), cellWidth, cellHeight));
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
