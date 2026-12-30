using Montage.Core.Models;
using Montage.Core.Options;
using Montage.Core.Playback;

namespace Montage.Core.Imaging;

/// <summary>
/// The artwork size preparation must request, from each display's layout and pixel size. A small
/// collection may reduce the grid and so need larger cells.
/// </summary>
public static class DisplayDimensions
{
    public static ImageDimensions Request(SaverSettings settings, IReadOnlyList<ConnectedDisplay> displays,
        int? availableItems = null, ImageDimensions? fallback = null)
    {
        if (displays.Count == 0) return fallback ?? new ImageDimensions(960, 540);
        var sizes = displays.Select(display =>
        {
            var scale = display.Scale > 0 ? display.Scale : 1;
            var columns = settings.AutoColumns
                ? GridLayout.AutoColumns(display.PixelWidth / scale, display.PixelHeight / scale, settings.Rows,
                    settings.ImageSource == ImageSourceType.Posters ? 2.0 / 3.0 : 16.0 / 9.0)
                : settings.Columns;
            var layout = availableItems is { } available
                ? GridLayout.AdaptiveDimensions(settings.Rows, columns, available, displays.Count)
                : (Rows: settings.Rows, Columns: columns);
            return new ImageDimensions(Math.Clamp(display.PixelWidth / layout.Columns, 1, 8192),
                Math.Clamp(display.PixelHeight / layout.Rows, 1, 8192));
        }).ToList();
        return new ImageDimensions(sizes.Max(s => s.Width), sizes.Max(s => s.Height));
    }
}
