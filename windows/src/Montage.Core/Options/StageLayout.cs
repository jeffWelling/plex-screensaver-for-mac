namespace Montage.Core.Options;

/// <summary>Where the primary display's picture goes on the Options window's stage.</summary>
public static class StageLayout
{
    /// <summary>The largest rectangle of the display's shape that fits the area, centred in it.</summary>
    public static (double X, double Y, double Width, double Height) Fit(double displayWidth, double displayHeight,
        double areaWidth, double areaHeight)
    {
        if (displayWidth <= 0 || displayHeight <= 0 || areaWidth <= 0 || areaHeight <= 0) return default;
        var scale = Math.Min(areaWidth / displayWidth, areaHeight / displayHeight);
        var (width, height) = (displayWidth * scale, displayHeight * scale);
        return ((areaWidth - width) / 2, (areaHeight - height) / 2, width, height);
    }
}
