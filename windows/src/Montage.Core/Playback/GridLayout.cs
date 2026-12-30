namespace Montage.Core.Playback;

public static class GridLayout
{
    public static int AutoColumns(double width, double height, int rows, double targetAspect)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || !double.IsFinite(targetAspect)
            || width <= 0 || height <= 0 || targetAspect <= 0) return 1;
        var raw = width / (height / Math.Clamp(rows, 1, 10) * targetAspect);
        // A 4:3 display's count can be exactly x.5, and a scaled copy of it must round the same way.
        return (int)Math.Clamp(Math.Round(Math.Round(raw, 9), MidpointRounding.AwayFromZero), 1, 20);
    }

    /// <summary>
    /// Leaves a free candidate when possible so strict uniqueness still permits rotation, and
    /// divides scarce artwork fairly among active displays.
    /// </summary>
    public static (int Rows, int Columns) AdaptiveDimensions(int rows, int columns, int availableItems, int displayCount)
    {
        rows = Math.Clamp(rows, 1, 10);
        columns = Math.Clamp(columns, 1, 20);
        var share = Math.Max(1, availableItems / Math.Max(1, displayCount));
        var capacity = Math.Max(1, share - (share > 1 ? 1 : 0));
        if (capacity >= rows * columns) return (rows, columns);
        var targetRatio = (double)columns / rows;
        var best = (Rows: 1, Columns: 1);
        var bestScore = double.MaxValue;
        for (var r = 1; r <= rows; r++)
        {
            for (var c = 1; c <= columns && r * c <= capacity; c++)
            {
                var mismatch = Math.Abs(Math.Log((double)c / r / targetRatio));
                var unused = (double)(capacity - r * c) / capacity;
                var score = mismatch + unused * 0.5;
                if (score < bestScore) { best = (r, c); bestScore = score; }
            }
        }
        return best;
    }

    /// <summary>Clamps the title reveal to the headroom between crossfades. All values are seconds.</summary>
    public static (bool Show, double Duration) ResolveReveal(double rotationInterval, double crossfadeDuration,
        bool showTitleReveal, double titleDisplayDuration)
    {
        if (!double.IsFinite(rotationInterval) || !double.IsFinite(crossfadeDuration) || !double.IsFinite(titleDisplayDuration))
            return (false, 0);
        var available = rotationInterval - crossfadeDuration;
        if (!showTitleReveal || available <= 0.3 || titleDisplayDuration <= 0) return (false, 0);
        return (true, Math.Min(titleDisplayDuration, available));
    }
}
