using Montage.Windows.Installation;
using Xunit;

namespace Montage.Windows.Tests;

public class InstallerTests
{
    internal sealed class Files : IInstallerFiles
    {
        public Dictionary<string, string> Contents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> InUse { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ShortNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Exists(string path) => Contents.ContainsKey(path);
        public void CreateDirectory(string path) { }
        public void Copy(string source, string destination) => Contents[destination] = Contents[source];
        public void DeleteEmptyDirectory(string path) { }
        public string LongPath(string path) => ShortNames.GetValueOrDefault(path, path);

        public List<string> Moved { get; } = [];

        public void Move(string source, string destination)
        {
            // A file in use can be neither replaced nor deleted.
            if (InUse.Contains(destination)) throw new UnauthorizedAccessException();
            Moved.Add(source);
            Contents[destination] = Contents[source];
            Contents.Remove(source);
        }

        public void Delete(string path)
        {
            if (InUse.Contains(path)) throw new UnauthorizedAccessException();
            Contents.Remove(path);
        }

        public IReadOnlyList<string> Find(string directory, string pattern) =>
            Contents.Keys.Where(p => Path.GetDirectoryName(p) == directory && p.EndsWith(pattern[1..], StringComparison.Ordinal))
                .ToList();
    }

    internal sealed class Registry : IInstallerRegistry
    {
        public Dictionary<(string Key, string Name), object> Values { get; } = [];
        public string? Read(string key, string name) => Values.GetValueOrDefault((key, name))?.ToString();
        public void Write(string key, string name, object value) => Values[(key, name)] = value;
        public void DeleteValue(string key, string name) => Values.Remove((key, name));
        public List<string> RemovedIfEmpty { get; } = [];
        public void DeleteKeyIfEmpty(string key)
        {
            if (!Values.Keys.Any(k => k.Key == key || k.Key.StartsWith(key + @"\", StringComparison.Ordinal)))
                RemovedIfEmpty.Add(key);
        }
        public void DeleteKey(string key)
        {
            foreach (var entry in Values.Keys.Where(k => k.Key == key).ToList()) Values.Remove(entry);
        }
    }

    internal sealed class Shell : IInstallerShell
    {
        public (string Link, string Target, string Arguments)? Shortcut { get; private set; }
        public bool? Active { get; private set; }
        public (string File, string Directory)? Deferred { get; private set; }
        public Action? Shortcutting { get; set; }
        public void CreateShortcut(string linkPath, string target, string arguments, string description)
        {
            Shortcutting?.Invoke();
            Shortcut = (linkPath, target, arguments);
        }
        public void SetScreenSaverActive(bool active) => Active = active;
        public void DeleteAfterExit(string file, string directory) => Deferred = (file, directory);
        public List<string> Running { get; } = [];
        public IReadOnlyList<string> OtherProcessImages() => Running.ToList();
    }

    private readonly InstallPaths _paths = new(Path.Combine("local", "Montage"), Path.Combine("menu", "Montage Options.lnk"));
    private readonly Files _files = new();
    private readonly Registry _registry = new();
    private readonly Shell _shell = new();
    private const string Source = "download.scr";

    private Installer Installer => new(_paths, _files, _registry, _shell);
    private string? Saver => _registry.Read(Montage.Windows.Installation.Installer.DesktopKey, "SCRNSAVE.EXE");
    private string? Active => _registry.Read(Montage.Windows.Installation.Installer.DesktopKey, "ScreenSaveActive");

    private void Select(string saver, string active)
    {
        _registry.Write(Montage.Windows.Installation.Installer.DesktopKey, "SCRNSAVE.EXE", saver);
        _registry.Write(Montage.Windows.Installation.Installer.DesktopKey, "ScreenSaveActive", active);
    }

    private void Install(string content = "v1")
    {
        _files.Contents[Source] = content;
        Assert.True(Installer.Install(Source, "1.2.3", select: true, NeverAsked));
    }

    private static bool NeverAsked() => throw new InvalidOperationException("Nothing else was running.");

    [Fact]
    public void InstallCopiesSelectsAndRegisters()
    {
        Install();
        Assert.Equal("v1", _files.Contents[_paths.Target]);
        Assert.False(_files.Exists(_paths.Previous));
        Assert.Equal(_paths.Target, Saver);
        Assert.Equal("1", Active);
        Assert.True(_shell.Active);
        Assert.Equal((_paths.Shortcut, _paths.Target, "/c"), _shell.Shortcut);
        var uninstall = Montage.Windows.Installation.Installer.UninstallKey;
        Assert.Equal($"\"{_paths.Target}\" /uninstall", _registry.Read(uninstall, "UninstallString"));
        Assert.Equal("1.2.3", _registry.Read(uninstall, "DisplayVersion"));
    }

    [Fact]
    public void UpgradeKeepsThePreviousVersionAndTheOriginalSelection()
    {
        Select("bubbles.scr", "0");
        Install("v1");
        Install("v2");
        Assert.Equal("v2", _files.Contents[_paths.Target]);
        Assert.Equal("v1", _files.Contents[_paths.Previous]);

        Installer.Uninstall(Source, NeverAsked);
        Assert.Equal("bubbles.scr", Saver);
        Assert.Equal("0", Active);
        Assert.False(_shell.Active);
    }

    [Fact]
    public void AnotherRunningCopyBlocksAndChangesNothing()
    {
        Select("bubbles.scr", "1");
        Install("v1");
        _shell.Running.Add("SHORT~1.SCR");
        _files.ShortNames["SHORT~1.SCR"] = _paths.Target;
        _files.Contents[Source] = "v2";
        var files = _files.Contents.ToDictionary();
        var values = _registry.Values.ToDictionary();
        var asked = 0;

        Assert.False(Installer.Install(Source, "2.0.0", select: true, () => ++asked < 3));
        Assert.Equal(UninstallResult.Cancelled, Installer.Uninstall(Source, () => false));

        Assert.Equal(3, asked);
        Assert.Equal(files, _files.Contents);
        Assert.Equal(values, _registry.Values);
    }

    [Fact]
    public void InstallContinuesOnceTheOtherCopyIsClosed()
    {
        Install("v1");
        _shell.Running.Add(_paths.Target);
        _files.Contents[Source] = "v2";
        Assert.True(Installer.Install(Source, "2.0.0", select: true, () =>
        {
            _shell.Running.Clear();
            return true;
        }));
        Assert.Equal("v2", _files.Contents[_paths.Target]);
    }

    [Fact]
    public void AFailedReplaceLeavesTheOldProgram()
    {
        Install("v1");
        _files.InUse.Add(_paths.Target);
        _files.Contents[Source] = "v2";
        Assert.Throws<IOException>(() => Installer.Install(Source, "2.0.0", select: true, NeverAsked));
        Assert.Equal("v1", _files.Contents[_paths.Target]);
        Assert.DoesNotContain(_paths.Target, _files.Moved); // never moved aside

        _files.InUse.Clear();
        Install("v3");
        Assert.DoesNotContain(_files.Contents.Keys, p => p.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void RunningThePreviousVersionRollsBackWithoutReplacingIt()
    {
        Install("v1");
        Install("v2");
        _files.InUse.Add(_paths.Previous);
        Assert.True(Installer.Install(_paths.Previous, "1.0.0", select: true, NeverAsked));
        Assert.Equal("v1", _files.Contents[_paths.Target]);
        Assert.Equal("v1", _files.Contents[_paths.Previous]);
    }

    [Fact]
    public void ReinstallingFromTheInstalledCopyCopiesNothing()
    {
        Install("v1");
        Installer.Install(_paths.Target, "1.2.3", select: true, NeverAsked);
        Assert.Equal("v1", _files.Contents[_paths.Target]);
        Assert.False(_files.Exists(_paths.Previous));
    }

    private void InstallUnselected()
    {
        _files.Contents[Source] = "v1";
        Assert.True(Installer.Install(Source, "1.2.3", select: false, NeverAsked));
    }

    [Fact]
    public void InstallingWithoutSelectingLeavesACleanDesktopAlone()
    {
        InstallUnselected();
        Assert.Equal("v1", _files.Contents[_paths.Target]);
        Assert.NotNull(_shell.Shortcut);
        Assert.Null(Saver);
        Assert.Null(Active);
        Assert.Null(_shell.Active);
    }

    [Fact]
    public void InstallingWithoutSelectingLeavesAnotherScreensaverAlone()
    {
        Select("bubbles.scr", "0");
        InstallUnselected();
        Assert.Equal("bubbles.scr", Saver);
        Assert.Equal("0", Active);
        Assert.Null(_shell.Active);
    }

    [Fact]
    public void DeselectingOnReinstallRestoresTheEarlierScreensaver()
    {
        Select("bubbles.scr", "1");
        Install();
        InstallUnselected();
        Assert.Equal("bubbles.scr", Saver);
        Assert.Equal("1", Active);
        Assert.True(_shell.Active);
        Assert.False(Installer.IsSelected);

        Select("ribbons.scr", "1");
        Installer.Uninstall(Source, NeverAsked);
        Assert.Equal("ribbons.scr", Saver);
    }

    [Fact]
    public void ReportsWhatIsInstalledAndSelected()
    {
        Assert.False(Installer.IsInstalled);
        Assert.Null(Installer.InstalledVersion);
        Assert.False(Installer.IsSelected);
        Install();
        Assert.True(Installer.IsInstalled);
        Assert.Equal("1.2.3", Installer.InstalledVersion);
        Assert.True(Installer.IsSelected);

        _registry.DeleteKey(Montage.Windows.Installation.Installer.UninstallKey);
        Assert.True(Installer.IsInstalled);
        Assert.Null(Installer.InstalledVersion);
        // A version left in the registry means nothing without the program.
        Install();
        _files.Contents.Remove(_paths.Target);
        Assert.Null(Installer.InstalledVersion);
    }

    [Fact]
    public void UninstallLeavesAScreensaverChosenSince()
    {
        Select("bubbles.scr", "1");
        Install();
        Select("ribbons.scr", "1");
        Assert.Equal(UninstallResult.Removed, Installer.Uninstall(Source, NeverAsked));
        Assert.Equal("ribbons.scr", Saver);
        Assert.False(_files.Exists(_paths.Target));
        Assert.DoesNotContain(_registry.Values.Keys, k => k.Key != Montage.Windows.Installation.Installer.DesktopKey);
        Assert.Equal([Montage.Windows.Installation.Installer.ProductKey], _registry.RemovedIfEmpty);
    }

    [Fact]
    public void UninstallRemovesTheSelectionWhenThereWasNoneBefore()
    {
        Install();
        Installer.Uninstall(Source, NeverAsked);
        Assert.Null(Saver);
        Assert.Null(Active);
        Assert.False(_shell.Active);
    }

    [Fact]
    public void AShortPathStillCountsAsSelected()
    {
        Select("bubbles.scr", "1");
        Install();
        _files.ShortNames["SHORT~1.SCR"] = _paths.Target;
        Select("SHORT~1.SCR", "1");
        Installer.Uninstall(Source, NeverAsked);
        Assert.Equal("bubbles.scr", Saver);
    }

    [Fact]
    public void UninstallingItselfDefersDeletionWithoutRenaming()
    {
        Install();
        _files.InUse.Add(_paths.Target);
        _files.Moved.Clear();
        Assert.Equal(UninstallResult.RemoveSelfNext, Installer.Uninstall(_paths.Target, NeverAsked));
        Installer.RemoveSelf();

        Assert.True(_files.Exists(_paths.Target));
        Assert.Empty(_files.Moved);
        Assert.Equal((_paths.Target, _paths.InstallDirectory), _shell.Deferred);
    }

    [Fact]
    public async Task TheHelperDeletesAHeldFileAndItsFolderWhateverTheirNames()
    {
        using var temp = new TempDirectory();
        var folder = Directory.CreateDirectory(temp.File("a b & 100%! %OS% !OS! ^ (new) 'q'")).FullName;
        var file = Path.Combine(folder, "Montage.scr");
        File.WriteAllBytes(file, [1]);

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            new WindowsInstallerShell().DeleteAfterExit(file, folder);
            for (var i = 0; i < 10; i++) await Task.Delay(200);
            Assert.True(File.Exists(file));
        }
        for (var i = 0; i < 50 && Directory.Exists(folder); i++) await Task.Delay(200);

        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void OtherProcessesAreListedWithoutThisOne()
    {
        var images = new WindowsInstallerShell().OtherProcessImages();
        Assert.NotEmpty(images);
        Assert.All(images, image => Assert.True(Path.IsPathFullyQualified(image)));
    }

    [Fact]
    public void TheShortcutAndLongPathsWorkOnWindows() => Sta.Run(() =>
    {
        using var temp = new TempDirectory();
        var target = temp.File("Montage.scr");
        File.WriteAllBytes(target, [1]);
        var link = temp.File("Montage Options.lnk");
        new WindowsInstallerShell().CreateShortcut(link, target, "/c", "Configure");

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic shortcut = shell.CreateShortcut(link);
        Assert.Equal("/c", (string)shortcut.Arguments);
        Assert.Equal("Configure", (string)shortcut.Description);
        Assert.EndsWith("Montage.scr", (string)shortcut.TargetPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("Montage.scr", new WindowsInstallerFiles().LongPath(target), StringComparison.OrdinalIgnoreCase);
    });
}
