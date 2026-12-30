using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Montage.Windows.Options;

/// <summary>
/// The claim to be the only Options window of an environment in this Windows session. The kernel
/// drops it if its process dies. The window carries a property that a later launch looks for.
/// </summary>
internal sealed partial class OptionsInstance : IDisposable
{
    private const int Restore = 9;
    private readonly Mutex _mutex;
    private readonly string _name;

    private OptionsInstance(Mutex mutex, string name) => (_mutex, _name) = (mutex, name);

    /// <summary>
    /// Returns the claim, or null after bringing the window that holds it forward. A holder that
    /// has no window yet is waited for; if none appears, the answer is still null.
    /// </summary>
    public static OptionsInstance? TryClaim(string module, TimeSpan? wait = null)
    {
        var name = $@"Local\{module}.Options";
        var waited = Stopwatch.StartNew();
        while (true)
        {
            // Never owned: it only has to exist, and ownership would be tied to a thread.
            var mutex = new Mutex(false, name, out var created);
            if (created) return new OptionsInstance(mutex, name);
            mutex.Dispose();
            if (Find(name) is var window and not 0)
            {
                BringForward(window);
                return null;
            }
            if (waited.Elapsed > (wait ?? TimeSpan.FromSeconds(10))) return null;
            Thread.Sleep(50);
        }
    }

    /// <summary>Marks the window as the one to bring forward, and gives up the claim when it closes.</summary>
    public void Publish(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        SetProp(handle, _name, 1);
        window.Closed += (_, _) =>
        {
            RemoveProp(handle, _name);
            Dispose();
        };
    }

    public void Dispose() => _mutex.Dispose();

    private static nint Find(string name)
    {
        nint window = 0;
        while ((window = FindWindowEx(0, window, null, null)) != 0)
            if (GetProp(window, name) != 0) return window;
        return 0;
    }

    // This process was just started by the user, so it may set the foreground window.
    private static void BringForward(nint window)
    {
        if (IsIconic(window)) ShowWindowAsync(window, Restore);
        // A dialog of the window's, such as the folder picker, takes the focus in its place.
        SetForegroundWindow(GetLastActivePopup(window));
    }

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [LibraryImport("user32.dll", EntryPoint = "SetPropW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProp(nint window, string name, nint value);

    [LibraryImport("user32.dll", EntryPoint = "GetPropW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetProp(nint window, string name);

    [LibraryImport("user32.dll", EntryPoint = "RemovePropW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint RemoveProp(nint window, string name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint window, int command);

    [LibraryImport("user32.dll")]
    private static partial nint GetLastActivePopup(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
