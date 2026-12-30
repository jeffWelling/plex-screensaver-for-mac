namespace Montage.Windows.Hosting;

/// <summary>Ignores jitter and the synthetic moves Windows sends as windows appear.</summary>
internal sealed class PointerMovementGate(double threshold = 10)
{
    private (int X, int Y)? _origin;

    /// <summary>True once the pointer is more than the threshold, in physical pixels, from where first seen.</summary>
    public bool Moved(int x, int y)
    {
        if (_origin is not { } origin)
        {
            _origin = (x, y);
            return false;
        }
        double dx = x - origin.X, dy = y - origin.Y;
        return dx * dx + dy * dy > threshold * threshold;
    }

    public void Reset() => _origin = null;
}
