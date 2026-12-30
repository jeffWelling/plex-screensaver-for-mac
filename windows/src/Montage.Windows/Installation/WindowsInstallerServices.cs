using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;
using Montage.Windows.Interop;

namespace Montage.Windows.Installation;

internal sealed unsafe class WindowsInstallerFiles : IInstallerFiles
{
    public bool Exists(string path) => File.Exists(path);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public void Copy(string source, string destination) => File.Copy(source, destination, overwrite: true);
    public void Move(string source, string destination) => File.Move(source, destination, overwrite: true);
    public void Delete(string path) => File.Delete(path);

    public void DeleteEmptyDirectory(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    public IReadOnlyList<string> Find(string directory, string pattern) =>
        Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];

    public string LongPath(string path)
    {
        var buffer = new char[32768];
        fixed (char* pointer = buffer)
        {
            var length = NativeMethods.GetLongPathName(path, pointer, (uint)buffer.Length);
            // Fails for a file that does not exist, which then keeps the name given.
            return length > 0 && length < buffer.Length ? new string(pointer, 0, (int)length) : path;
        }
    }
}

internal sealed class WindowsInstallerRegistry : IInstallerRegistry
{
    public string? Read(string key, string name)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key);
        return opened?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
    }

    public void Write(string key, string name, object value)
    {
        using var opened = Registry.CurrentUser.CreateSubKey(key);
        opened.SetValue(name, value);
    }

    public void DeleteValue(string key, string name)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key, writable: true);
        opened?.DeleteValue(name, throwOnMissingValue: false);
    }

    public void DeleteKey(string key) => Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);

    public void DeleteKeyIfEmpty(string key)
    {
        using (var opened = Registry.CurrentUser.OpenSubKey(key))
            if (opened is not { ValueCount: 0, SubKeyCount: 0 }) return;
        Registry.CurrentUser.DeleteSubKey(key, throwOnMissingSubKey: false);
    }
}

internal sealed unsafe class WindowsInstallerShell : IInstallerShell
{
    public void CreateShortcut(string linkPath, string target, string arguments, string description)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(target);
            link.SetArguments(arguments);
            link.SetDescription(description);
            link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
            link.SetIconLocation(target, 0);
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            ((IPersistFile)link).Save(linkPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    public void SetScreenSaverActive(bool active)
    {
        // Persisted and broadcast so that Windows notices without signing out.
        if (!NativeMethods.SystemParametersInfo(NativeMethods.SpiSetScreenSaveActive, active ? 1u : 0, null,
                NativeMethods.SpifUpdateIniFile | NativeMethods.SpifSendChange))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void DeleteAfterExit(string file, string directory)
    {
        var system = Environment.SystemDirectory;
        // The paths travel in variables read with delayed expansion, so cmd never parses them.
        // Deleting fails while the program runs, so it is retried about once a second for 30
        // seconds. The parentheses keep rmdir out of the loop; without /s it removes only an
        // empty folder.
        const string script = "(for /l %i in (1,1,30) do @if exist \"!MONTAGE_FILE!\" "
            + "(del /f /q /a \"!MONTAGE_FILE!\" >nul 2>&1 & if exist \"!MONTAGE_FILE!\" ping -n 2 127.0.0.1 >nul))"
            + " & rmdir \"!MONTAGE_DIRECTORY!\"";
        var start = new ProcessStartInfo(Path.Combine(system, "cmd.exe"), $"/d /v:on /s /c \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = system,
        };
        start.Environment["MONTAGE_FILE"] = file;
        start.Environment["MONTAGE_DIRECTORY"] = directory;
        Process.Start(start)?.Dispose();
    }

    public IReadOnlyList<string> OtherProcessImages()
    {
        var images = new List<string>();
        var buffer = new char[32768];
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                // Every process is asked: a .scr may be listed with or without its extension.
                // Those of other users and the system refuse, and cannot be running our file.
                using var handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, (uint)process.Id);
                if (handle.IsInvalid) continue;
                var length = (uint)buffer.Length;
                fixed (char* pointer = buffer)
                    if (NativeMethods.QueryFullProcessImageName(handle, 0, pointer, ref length))
                        images.Add(new string(pointer, 0, (int)length));
            }
        }
        return images;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    // Methods are in vtable order; the unused ones only hold their slots.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath();
        void GetIDList();
        void SetIDList();
        void GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments();
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey();
        void SetHotkey();
        void GetShowCmd();
        void SetShowCmd();
        void GetIconLocation();
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath();
        void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
