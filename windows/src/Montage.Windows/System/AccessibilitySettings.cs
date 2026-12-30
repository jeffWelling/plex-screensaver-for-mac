using Microsoft.Win32;
using Montage.Windows.Interop;

namespace Montage.Windows.Platform;

public interface IAccessibilityState
{
    bool ReduceMotion { get; }
    bool ReduceTransparency { get; }
    bool HighContrast { get; }
    event Action? Changed;
}

/// <summary>Create and dispose on the UI thread; <see cref="Changed"/> is raised there.</summary>
public sealed unsafe class AccessibilitySettings : IAccessibilityState, IDisposable
{
    private readonly HiddenWindow _window;

    public AccessibilitySettings()
    {
        Read();
        _window = new HiddenWindow((message, _, _) =>
        {
            if (message is not (NativeMethods.WmSettingChange or NativeMethods.WmThemeChanged)) return;
            var previous = (ReduceMotion, ReduceTransparency, HighContrast);
            Read();
            if (previous != (ReduceMotion, ReduceTransparency, HighContrast)) Changed?.Invoke();
        });
    }

    public bool ReduceMotion { get; private set; }
    public bool ReduceTransparency { get; private set; }
    public bool HighContrast { get; private set; }

    public event Action? Changed;

    // Asked of Windows directly: WPF's SystemParameters cache may not be invalidated yet.
    private void Read()
    {
        var animation = 1;
        ReduceMotion = NativeMethods.SystemParametersInfo(NativeMethods.SpiGetClientAreaAnimation, 0, &animation, 0)
            && animation == 0;
        var contrast = new HighContrastInfo { Size = (uint)sizeof(HighContrastInfo) };
        HighContrast = NativeMethods.SystemParametersInfo(NativeMethods.SpiGetHighContrast, contrast.Size, &contrast, 0)
            && (contrast.Flags & 1) != 0;
        ReduceTransparency = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "EnableTransparency", 1) is 0;
    }

    public void Dispose() => _window.Dispose();
}
