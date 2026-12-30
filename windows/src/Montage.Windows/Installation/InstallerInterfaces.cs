namespace Montage.Windows.Installation;

internal interface IInstallerFiles
{
    bool Exists(string path);
    void CreateDirectory(string path);
    void Copy(string source, string destination);
    /// <summary>Renames, replacing any existing destination.</summary>
    void Move(string source, string destination);
    void Delete(string path);
    void DeleteEmptyDirectory(string path);
    IReadOnlyList<string> Find(string directory, string pattern);
    /// <summary>Screen Saver Settings can record a short 8.3 path.</summary>
    string LongPath(string path);
}

/// <summary>Keys are relative to HKEY_CURRENT_USER. Values are strings or 32-bit numbers.</summary>
internal interface IInstallerRegistry
{
    string? Read(string key, string name);
    void Write(string key, string name, object value);
    void DeleteValue(string key, string name);
    void DeleteKey(string key);
    /// <summary>Removes a key that has neither values nor subkeys.</summary>
    void DeleteKeyIfEmpty(string key);
}

internal interface IInstallerShell
{
    void CreateShortcut(string linkPath, string target, string arguments, string description);
    void SetScreenSaverActive(bool active);
    /// <summary>Deletes the file once nothing holds it, then the directory if it is empty.</summary>
    void DeleteAfterExit(string file, string directory);
    /// <summary>The program files of other processes, as far as this user may see them.</summary>
    IReadOnlyList<string> OtherProcessImages();
}

internal sealed record InstallPaths(string InstallDirectory, string Shortcut)
{
    public string Target => System.IO.Path.Combine(InstallDirectory, "Montage.scr");
    public string PreviousDirectory => System.IO.Path.Combine(InstallDirectory, "Previous");
    public string Previous => System.IO.Path.Combine(PreviousDirectory, "Montage.scr");

    public static InstallPaths ForCurrentUser() => new(
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Montage"),
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Installer.ShortcutName + ".lnk"));
}
