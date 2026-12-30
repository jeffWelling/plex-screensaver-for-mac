using System.Windows.Interop;
using System.Windows.Threading;
using Montage.Windows.Interop;
using Montage.Windows.Platform;

namespace Montage.Windows.Hosting;

/// <summary>The thumbnail in Screen Saver Settings: a child of a window in another process.</summary>
internal sealed class PreviewHost
{
    private readonly PlaybackPane _pane;
    private readonly nint _parent;
    private readonly Action _exit;
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private HwndSource? _source;
    private (int Width, int Height) _size;
    private bool _ended;

    public PreviewHost(nint parent, PlaybackSessionFactory factory, IAccessibilityState accessibility,
        PowerMonitor power, Action exit)
    {
        _parent = parent;
        _exit = exit;
        _pane = new PlaybackPane(factory, accessibility, power, isPreview: true);
        _follow.Tick += (_, _) => Follow();
    }

    public void Start()
    {
        if (!NativeMethods.IsWindow(_parent)) { End(); return; }
        // The child must share its parent's DPI awareness, and coordinates must be read in it.
        NativeMethods.SetThreadDpiHostingBehavior(1); // mixed
        var awareness = NativeMethods.GetWindowDpiAwarenessContext(_parent);
        if (awareness != 0) NativeMethods.SetThreadDpiAwarenessContext(awareness);
        if (!NativeMethods.GetClientRect(_parent, out var bounds)) { End(); return; }
        _size = (bounds.Width, bounds.Height);
        _source = new HwndSource(new HwndSourceParameters("Montage preview")
        {
            ParentWindow = _parent,
            WindowStyle = 0x40000000 | 0x10000000 | 0x02000000, // WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN
            PositionX = 0,
            PositionY = 0,
            Width = bounds.Width,
            Height = bounds.Height,
        })
        { RootVisual = _pane.Surface };
        _source.Disposed += (_, _) => End(); // destroyed along with the parent
        _follow.Start();
        _pane.Start();
    }

    private void Follow()
    {
        if (_source is null || _source.IsDisposed || !NativeMethods.IsWindow(_parent)) { End(); return; }
        if (!NativeMethods.GetClientRect(_parent, out var bounds) || (bounds.Width, bounds.Height) == _size) return;
        if (!NativeMethods.SetWindowPos(_source.Handle, 0, 0, 0, bounds.Width, bounds.Height,
                NativeMethods.SwpNoActivate | NativeMethods.SwpNoZOrder))
            return; // tried again on the next tick
        _size = (bounds.Width, bounds.Height);
    }

    private void End()
    {
        if (_ended) return;
        _ended = true;
        _follow.Stop();
        Dispatcher.CurrentDispatcher.BeginInvoke(() =>
        {
            _pane.Dispose();
            _source?.Dispose();
            _exit();
        });
    }
}
