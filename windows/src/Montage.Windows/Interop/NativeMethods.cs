using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Montage.Windows.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct Point32
{
    public int X, Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rect32
{
    public int Left, Top, Right, Bottom;
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MonitorInfo
{
    public uint Size;
    public Rect32 Monitor;
    public Rect32 Work;
    public uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemPowerStatus
{
    public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
    public uint BatteryLifeTime, BatteryFullLifeTime;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PdhCounterValueItem
{
    public nint Name;
    public uint Status;
    public double Value; // the union is 8-byte aligned, which leaves 4 bytes after Status
}

[StructLayout(LayoutKind.Sequential)]
internal struct HighContrastInfo
{
    public uint Size;
    public uint Flags;
    public nint DefaultScheme;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeCredential
{
    public uint Flags;
    public uint Type;
    public char* TargetName;
    public char* Comment;
    public uint LastWrittenLow, LastWrittenHigh;
    public uint CredentialBlobSize;
    public byte* CredentialBlob;
    public uint Persist;
    public uint AttributeCount;
    public nint Attributes;
    public char* TargetAlias;
    public char* UserName;
}

[StructLayout(LayoutKind.Sequential)]
internal struct StartupInfo
{
    public uint Size;
    public nint Reserved, Desktop, Title;
    public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
    public ushort ShowWindow, Reserved2Size;
    public nint Reserved2, StdInput, StdOutput, StdError;
}

internal static unsafe partial class NativeMethods
{
    // Windows messages
    public const int WmSettingChange = 0x001A, WmActivateApp = 0x001C, WmDisplayChange = 0x007E;
    public const int WmKeyDown = 0x0100, WmSysKeyDown = 0x0104, WmSysCommand = 0x0112;
    public const int WmMouseMove = 0x0200, WmLeftButtonDown = 0x0201, WmRightButtonDown = 0x0204,
        WmMiddleButtonDown = 0x0207, WmMouseWheel = 0x020A, WmXButtonDown = 0x020B, WmMouseHorizontalWheel = 0x020E;
    public const int WmPowerBroadcast = 0x0218, WmTouch = 0x0240, WmPointerDown = 0x0246;
    public const int WmDpiChanged = 0x02E0, WmThemeChanged = 0x031A;
    public const int ScScreenSave = 0xF140;

    // advapi32
    public const uint CredentialTypeGeneric = 1, CredentialPersistLocalMachine = 2;

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredRead(string target, uint type, uint flags, out NativeCredential* credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredWrite(NativeCredential* credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredDelete(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    public static partial void CredFree(void* buffer);

    // kernel32
    public const uint GenericRead = 0x80000000, FileReadAttributes = 0x80;
    public const uint ShareAll = 0x7, OpenExisting = 3;
    public const uint FlagBackupSemantics = 0x02000000, FlagSequentialScan = 0x08000000;
    public const uint FileTypeDisk = 1, FileAttributeDirectory = 0x10;
    public const uint FileNameNormalized = 0x0, FileNameOpened = 0x8;

    public const uint ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* name, ref uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    public static partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint length, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint GetFileType(SafeFileHandle file);

    /// <summary>BY_HANDLE_FILE_INFORMATION is 13 DWORDs; the attributes come first.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(SafeFileHandle file, uint* information);

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial uint GetLongPathName(string path, char* longPath, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    [LibraryImport("kernel32.dll", EntryPoint = "GetStartupInfoW")]
    public static partial void GetStartupInfo(ref StartupInfo info);

    // user32
    public const uint SpiSetScreenSaveActive = 0x0011, SpiGetHighContrast = 0x0042, SpiGetClientAreaAnimation = 0x1042;
    public const uint SpifUpdateIniFile = 0x1, SpifSendChange = 0x2;
    public const uint SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpNoOwnerZOrder = 0x200;
    public static readonly nint HwndTopmost = -1;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SystemParametersInfo(uint action, uint parameter, void* value, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterPowerSettingNotification(nint handle);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out Point32 point);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumDisplayMonitors(nint deviceContext, nint clip,
        delegate* unmanaged[Stdcall]<nint, nint, Rect32*, nint, int> callback, nint data);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(nint window, out Rect32 rect);

    [LibraryImport("user32.dll")]
    public static partial nint GetWindowDpiAwarenessContext(nint window);

    [LibraryImport("user32.dll")]
    public static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    public static partial int SetThreadDpiHostingBehavior(int behavior);

    // pdh
    public const uint PdhMoreData = 0x800007D2, PdhFormatDouble = 0x200;

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW")]
    public static partial uint PdhOpenQuery(nint dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PdhAddEnglishCounter(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    public static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    public static partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize,
        ref uint itemCount, void* items);

    [LibraryImport("pdh.dll")]
    public static partial uint PdhCloseQuery(nint query);

    // ole32
    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
