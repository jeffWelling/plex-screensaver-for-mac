using System.IO;

namespace Montage.Windows.Installation;

internal enum UninstallResult { Cancelled, Removed, RemoveSelfNext }

/// <summary>Per-user installation. It never touches settings, the artwork cache or credentials.</summary>
internal sealed class Installer(InstallPaths paths, IInstallerFiles files, IInstallerRegistry registry, IInstallerShell shell)
{
    public const string ShortcutName = "Montage Options";
    internal const string DesktopKey = @"Control Panel\Desktop";
    internal const string ProductKey = @"Software\Montage";
    internal const string StateKey = ProductKey + @"\Installer";
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Montage";
    private const string Saver = "SCRNSAVE.EXE";
    private const string Active = "ScreenSaveActive";

    public string InstallDirectory => paths.InstallDirectory;

    public bool IsInstalled => files.Exists(paths.Target);

    /// <summary>Null if Montage is not installed, or nothing records its version.</summary>
    public string? InstalledVersion => IsInstalled ? registry.Read(UninstallKey, "DisplayVersion") : null;

    public bool IsSelected => IsMontage(registry.Read(DesktopKey, Saver));

    /// <summary>
    /// Installs, and makes Montage the screensaver if <paramref name="select"/>; otherwise it stops
    /// being the screensaver if it was. False, with nothing changed, if another copy was running and
    /// <paramref name="retry"/> gave up.
    /// </summary>
    public bool Install(string runningFile, string version, bool select, Func<bool> retry)
    {
        if (!WaitForOtherCopies(retry)) return false;
        files.CreateDirectory(paths.InstallDirectory);
        RemoveLeftovers();
        if (!Same(runningFile, paths.Target))
        {
            // Both copies are complete before either replaces anything.
            var incoming = paths.Target + ".tmp";
            files.Copy(runningFile, incoming);
            // Run from Previous to roll back, that copy is in use and stays as it is.
            if (files.Exists(paths.Target) && !Same(runningFile, paths.Previous))
            {
                files.CreateDirectory(paths.PreviousDirectory);
                files.Copy(paths.Target, paths.Previous + ".tmp");
                Replace(paths.Previous + ".tmp", paths.Previous);
            }
            Replace(incoming, paths.Target);
        }

        if (select) Select();
        else if (IsSelected) RestorePrevious();

        shell.CreateShortcut(paths.Shortcut, paths.Target, "/c", "Configure the Montage screensaver");
        registry.Write(UninstallKey, "DisplayName", "Montage");
        registry.Write(UninstallKey, "DisplayVersion", version);
        registry.Write(UninstallKey, "Publisher", "Montage");
        registry.Write(UninstallKey, "DisplayIcon", paths.Target + ",0");
        registry.Write(UninstallKey, "InstallLocation", paths.InstallDirectory);
        registry.Write(UninstallKey, "UninstallString", $"\"{paths.Target}\" /uninstall");
        registry.Write(UninstallKey, "NoModify", 1);
        registry.Write(UninstallKey, "NoRepair", 1);
        return true;
    }

    /// <summary>
    /// After <see cref="UninstallResult.RemoveSelfNext"/>, call <see cref="RemoveSelf"/> as the
    /// last thing before exiting.
    /// </summary>
    public UninstallResult Uninstall(string runningFile, Func<bool> retry)
    {
        if (!WaitForOtherCopies(retry)) return UninstallResult.Cancelled;
        if (IsSelected) RestorePrevious();
        Try(() => files.Delete(paths.Shortcut));
        registry.DeleteKey(UninstallKey);
        registry.DeleteKey(StateKey);
        registry.DeleteKeyIfEmpty(ProductKey);
        RemoveLeftovers();
        Try(() => files.Delete(paths.Previous));
        Try(() => files.DeleteEmptyDirectory(paths.PreviousDirectory));
        if (Same(runningFile, paths.Target)) return UninstallResult.RemoveSelfNext;
        Try(() => files.Delete(paths.Target));
        Try(() => files.DeleteEmptyDirectory(paths.InstallDirectory));
        return UninstallResult.Removed;
    }

    /// <summary>
    /// The running file is never renamed or replaced: a single-file program loads its assemblies
    /// later by opening its own path. A helper deletes it once this process has ended.
    /// </summary>
    public void RemoveSelf() => shell.DeleteAfterExit(paths.Target, paths.InstallDirectory);

    // The same applies to every other process running the installed file.
    private bool WaitForOtherCopies(Func<bool> retry)
    {
        while (shell.OtherProcessImages().Any(image => Same(image, paths.Target)))
            if (!retry()) return false;
        return true;
    }

    private bool IsMontage(string? saver) => !string.IsNullOrEmpty(saver) && Same(saver, paths.Target);

    private bool Same(string left, string right) =>
        string.Equals(files.LongPath(left), files.LongPath(right), StringComparison.OrdinalIgnoreCase);

    private void Record(string name, string? value)
    {
        if (value is null) registry.DeleteValue(StateKey, name);
        else registry.Write(StateKey, name, value);
    }

    private void Select()
    {
        var current = registry.Read(DesktopKey, Saver);
        // An upgrade must keep what was selected before Montage.
        if (!IsMontage(current))
        {
            Record("PreviousScreenSaver", current);
            Record("PreviousScreenSaveActive", registry.Read(DesktopKey, Active));
        }
        registry.Write(DesktopKey, Saver, paths.Target);
        shell.SetScreenSaverActive(true);
        registry.Write(DesktopKey, Active, "1");
    }

    private void RestorePrevious()
    {
        var saver = registry.Read(StateKey, "PreviousScreenSaver");
        var active = registry.Read(StateKey, "PreviousScreenSaveActive");
        Set(Saver, saver);
        shell.SetScreenSaverActive(active == "1" && !string.IsNullOrEmpty(saver));
        Set(Active, active);

        void Set(string name, string? value)
        {
            if (value is null) registry.DeleteValue(DesktopKey, name);
            else registry.Write(DesktopKey, name, value);
        }
    }

    private void Replace(string source, string destination)
    {
        try { files.Move(source, destination); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{destination} could not be replaced, so it was left as it was. "
                + "Close anything that is using it, then try again.", error);
        }
    }

    private void RemoveLeftovers()
    {
        foreach (var directory in new[] { paths.InstallDirectory, paths.PreviousDirectory })
            foreach (var pattern in new[] { "*.old", "*.tmp" })
                foreach (var file in files.Find(directory, pattern))
                    Try(() => files.Delete(file));
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
