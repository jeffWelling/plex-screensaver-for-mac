using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Montage.Windows.Interop;
using Montage.Windows.Platform;

namespace Montage.Windows.Hosting;

/// <summary>One borderless topmost window per monitor. Any input ends them all.</summary>
internal sealed class FullScreenHost
{
    private readonly PlaybackSessionFactory _factory;
    private readonly IAccessibilityState _accessibility;
    private readonly PowerMonitor _power;
    private readonly Action _exit;
    private readonly Func<List<Rect32>> _monitors;
    private readonly Func<Point32?> _cursor;
    private readonly PointerMovementGate _pointer = new();
    private readonly DispatcherTimer _rebuild = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private List<(Window Window, PlaybackPane Pane)> _screens = [];
    private bool _ended;

    /// <summary>The monitors and the pointer position are replaced only by tests.</summary>
    public FullScreenHost(PlaybackSessionFactory factory, IAccessibilityState accessibility, PowerMonitor power, Action exit,
        Func<List<Rect32>>? monitors = null, Func<Point32?>? cursor = null)
    {
        _monitors = monitors ?? Monitors.All;
        _cursor = cursor ?? (() => NativeMethods.GetCursorPos(out var position) ? position : null);
        _factory = factory;
        _accessibility = accessibility;
        _power = power;
        _exit = exit;
        _rebuild.Tick += (_, _) =>
        {
            _rebuild.Stop();
            Build();
            _pointer.Reset(); // a new arrangement can move the pointer
        };
    }

    public void Start()
    {
        if (_cursor() is { } position) _pointer.Moved(position.X, position.Y);
        Build();
        if (_screens.Count == 0) { End(); return; }
        var first = _screens[0].Window;
        first.Activate();
        // Refused when Windows did not give this process the foreground; input then ends nothing
        // until a window is clicked.
        NativeMethods.SetForegroundWindow(new WindowInteropHelper(first).Handle);
    }

    private void Build()
    {
        if (_ended) return;
        var monitors = _monitors();
        if (monitors.Count == 0) return; // every display unplugged; the next change rebuilds
        var previous = _screens;
        // The new windows exist before the old ones close, so activation never leaves Montage.
        _screens = monitors.Select(Open).ToList();
        Close(previous);
    }

    private (Window, PlaybackPane) Open(Rect32 bounds)
    {
        var pane = new PlaybackPane(_factory, _accessibility, _power, isPreview: false);
        var window = new Window
        {
            Title = "Montage",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            Topmost = true,
            Background = Brushes.Black,
            Cursor = Cursors.None,
            ForceCursor = true,
            Content = pane.Surface,
        };
        var handle = new WindowInteropHelper(window).EnsureHandle();
        void Place()
        {
            if (!NativeMethods.SetWindowPos(handle, NativeMethods.HwndTopmost, bounds.Left, bounds.Top, bounds.Width,
                    bounds.Height, NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        HwndSource.FromHwnd(handle)!.AddHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            // WPF rescales a window that lands on a monitor with another DPI; put it back.
            if (message == NativeMethods.WmDpiChanged) window.Dispatcher.BeginInvoke(() => { if (!_ended) Place(); });
            else OnMessage(message, wParam, ref handled);
            return 0;
        });
        // WPF can consume a key before the window procedure sees it.
        window.PreviewKeyDown += (_, _) => End();
        window.PreviewTouchDown += (_, _) => End();
        window.PreviewStylusDown += (_, _) => End();
        window.Closed += (_, _) => { if (_screens.Any(s => s.Window == window)) End(); };
        Place();
        window.Show();
        Place();
        pane.Start();
        return (window, pane);
    }

    private void OnMessage(int message, nint wParam, ref bool handled)
    {
        switch (message)
        {
            case NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown or NativeMethods.WmLeftButtonDown
                or NativeMethods.WmRightButtonDown or NativeMethods.WmMiddleButtonDown or NativeMethods.WmXButtonDown
                or NativeMethods.WmMouseWheel or NativeMethods.WmMouseHorizontalWheel or NativeMethods.WmTouch
                or NativeMethods.WmPointerDown:
                End();
                break;
            case NativeMethods.WmMouseMove:
                if (_cursor() is { } position && _pointer.Moved(position.X, position.Y)) End();
                break;
            case NativeMethods.WmActivateApp when wParam == 0: // another application, not a sibling window
                End();
                break;
            case NativeMethods.WmSysCommand when (wParam & 0xFFF0) == NativeMethods.ScScreenSave:
                handled = true;
                break;
            case NativeMethods.WmDisplayChange:
                _pointer.Reset();
                _rebuild.Stop();
                _rebuild.Start();
                break;
        }
    }

    private static void Close(List<(Window Window, PlaybackPane Pane)> screens)
    {
        foreach (var (window, pane) in screens)
        {
            pane.Dispose();
            window.Close();
        }
    }

    private void End()
    {
        if (_ended) return;
        _ended = true;
        _rebuild.Stop();
        // Leave the message being handled before tearing its window down.
        Dispatcher.CurrentDispatcher.BeginInvoke(() =>
        {
            foreach (var screen in _screens) screen.Window.Hide();
            var screens = _screens;
            _screens = [];
            Close(screens);
            _exit();
        });
    }
}
