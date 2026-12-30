using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Montage.Core.Options;
using Montage.Core.Playback;
using Montage.Windows.Hosting;
using Montage.Windows.Interop;
using Montage.Windows.Platform;

namespace Montage.Windows.Options;

/// <summary>Create and dispose on the UI thread.</summary>
public sealed partial class WindowsOptionsPlatform : IOptionsPlatform, IDisposable
{
    private const uint WmClose = 0x10, EnabledPopup = 6, NearestMonitor = 2;

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly PowerMonitor _power;
    private readonly ThermalMonitor _thermal;
    private Window? _owner;
    private bool _picking;

    public WindowsOptionsPlatform(PowerMonitor power, ThermalMonitor thermal)
    {
        _power = power;
        _thermal = thermal;
        _power.DisplaySlept += OnDisplaySlept;
        _thermal.Changed += OnThermalChanged;
    }

    /// <summary>The window that dialogs belong to.</summary>
    public void Attach(Window owner) => _owner = owner;

    public event Action? DisplaySlept;
    public event Action? ThermalStateChanged;
    public ThermalState ThermalState => _thermal.State;

    public void OpenUrl(Uri url)
    {
        // The shell would run anything else, including programs.
        if (!IsWebAddress(url)) throw new ArgumentException("Only web pages can be opened.", nameof(url));
        using var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
    }

    internal static bool IsWebAddress(Uri url) =>
        url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);

    public void CopyText(string text)
    {
        // Another program can hold the clipboard open for a moment.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return;
            }
            catch (ExternalException) when (attempt < 5) { Thread.Sleep(20); }
        }
    }

    public Task<string?> PickFolderAsync(CancellationToken ct)
    {
        if (_picking)
        {
            if (Dialog() is var open and not 0) SetForegroundWindow(open);
            return Task.FromResult<string?>(null);
        }
        _picking = true;
        var result = new TaskCompletionSource<string?>();
        // The dialog blocks until it is dismissed, so it opens after this call returns.
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    result.SetResult(null);
                    return;
                }
                var dialog = new OpenFolderDialog
                {
                    Title = "Choose a folder containing JPEG, PNG, HEIC, or other supported images.",
                    Multiselect = false,
                };
                using var registration = ct.Register(() => _dispatcher.BeginInvoke(() =>
                {
                    if (_picking && Dialog() is var shown and not 0) PostMessage(shown, WmClose, 0, 0);
                }));
                var chosen = _owner is null ? dialog.ShowDialog() : dialog.ShowDialog(_owner);
                result.SetResult(chosen == true && !ct.IsCancellationRequested ? dialog.FolderName : null);
            }
            catch (Exception error) { result.SetException(error); }
            finally { _picking = false; }
        });
        return result.Task;
    }

    // The modal dialog is the owner's enabled popup.
    private nint Dialog()
    {
        if (_owner is null) return 0;
        var owner = new WindowInteropHelper(_owner).Handle;
        var popup = GetWindow(owner, EnabledPopup);
        return popup == owner ? 0 : popup;
    }

    /// <summary>Physical pixels and scale, the primary display first. Callable from any thread.</summary>
    public IReadOnlyList<ConnectedDisplay> Displays =>
        _dispatcher.CheckAccess() ? ReadDisplays() : _dispatcher.Invoke(ReadDisplays);

    private static List<ConnectedDisplay> ReadDisplays() => Monitors.All().Select(bounds =>
    {
        var rect = bounds;
        var scale = GetDpiForMonitor(MonitorFromRect(ref rect, NearestMonitor), 0, out var dpi, out _) == 0
            ? dpi / 96.0 : 1;
        return new ConnectedDisplay(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, scale);
    }).ToList();

    private void OnDisplaySlept() => DisplaySlept?.Invoke();
    private void OnThermalChanged() => ThermalStateChanged?.Invoke();

    public void Dispose()
    {
        _power.DisplaySlept -= OnDisplaySlept;
        _thermal.Changed -= OnThermalChanged;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromRect(ref Rect32 rect, uint flags);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}
