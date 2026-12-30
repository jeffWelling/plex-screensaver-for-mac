using System.Windows.Interop;

namespace Montage.Windows.Platform;

/// <summary>
/// An invisible top-level window. A message-only window would not receive the broadcasts
/// (suspend, resume, settings changes) that this is for.
/// </summary>
internal sealed class HiddenWindow : IDisposable
{
    private readonly HwndSource _source;

    public HiddenWindow(Action<int, nint, nint> handler)
    {
        _source = new HwndSource(new HwndSourceParameters("Montage notifications")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = 0x80,               // WS_EX_TOOLWINDOW
            Width = 0,
            Height = 0,
        });
        _source.AddHook((nint window, int message, nint wParam, nint lParam, ref bool handled) =>
        {
            handler(message, wParam, lParam);
            return 0;
        });
    }

    public nint Handle => _source.Handle;

    public void Dispose() => _source.Dispose();
}
