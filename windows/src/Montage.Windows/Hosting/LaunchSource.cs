using System.IO;
using System.Runtime.InteropServices;
using Montage.Windows.Installation;
using Montage.Windows.Interop;

namespace Montage.Windows.Hosting;

/// <summary>
/// Opening a .scr through the shell runs its "open" verb, <c>"%1" /S</c>, which can drop a
/// shortcut's own arguments. Windows still says which shortcut started the process.
/// </summary>
internal static unsafe class LaunchSource
{
    public static bool IsOptionsShortcut()
    {
        var info = new StartupInfo { Size = (uint)sizeof(StartupInfo) };
        NativeMethods.GetStartupInfo(ref info);
        const uint titleIsLinkName = 0x800; // STARTF_TITLEISLINKNAME
        return (info.Flags & titleIsLinkName) != 0 && IsOptionsShortcut(Marshal.PtrToStringUni(info.Title));
    }

    internal static bool IsOptionsShortcut(string? linkPath) => string.Equals(
        Path.GetFileName(linkPath), Installer.ShortcutName + ".lnk", StringComparison.OrdinalIgnoreCase);
}
