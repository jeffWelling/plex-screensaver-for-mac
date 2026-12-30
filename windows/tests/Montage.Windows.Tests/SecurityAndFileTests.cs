using System.Diagnostics;
using Montage.Core.Providers;
using Montage.Core.Settings;
using Montage.Windows.IO;
using Montage.Windows.Security;
using Xunit;

namespace Montage.Windows.Tests;

public sealed class CredentialManagerSecretStoreTests : IDisposable
{
    private readonly CredentialManagerSecretStore _store = new($"Montage.Tests.{Guid.NewGuid():N}");

    public void Dispose()
    {
        _store.Remove("token");
        _store.Remove("large");
    }

    [Fact]
    public void RoundTripsReplacesAndRemoves()
    {
        Assert.Null(_store.Read("token"));
        _store.Write("token", "first");
        _store.Write("token", "sécond-✓");
        Assert.Equal("sécond-✓", _store.Read("token"));
        _store.Remove("token");
        Assert.Null(_store.Read("token"));
        _store.Remove("token");
    }

    [Fact]
    public void AnEmptyValueRemoves()
    {
        _store.Write("token", "value");
        _store.Write("token", "");
        Assert.Null(_store.Read("token"));
    }

    [Fact]
    public void TheBlobLimitIsEnforcedWithoutTouchingTheStoredValue()
    {
        var largest = new string('a', 2560);
        _store.Write("large", largest);
        Assert.Equal(largest, _store.Read("large"));
        var error = Assert.Throws<CredentialStorageException>(() => _store.Write("large", largest + "a"));
        Assert.Equal(CredentialOperation.Save, error.Operation);
        Assert.Equal(largest, _store.Read("large"));
    }
}

public sealed class WindowsContainedFileReaderTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WindowsContainedFileReader _reader = new();
    private readonly string _root;
    private readonly string _outside;

    public WindowsContainedFileReaderTests()
    {
        _root = Directory.CreateDirectory(_temp.File("root")).FullName;
        _outside = Directory.CreateDirectory(_temp.File("root-sibling")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        File.WriteAllBytes(Path.Combine(_root, "nested", "art.jpg"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_outside, "secret.jpg"), [9]);
    }

    public void Dispose()
    {
        // Remove the link itself first, so cleanup never follows it.
        var junction = Path.Combine(_root, "junction");
        if (Directory.Exists(junction)) Directory.Delete(junction);
        _temp.Dispose();
    }

    private byte[] Read(string relative, long maximum = 100) => _reader.Read(_root, relative, maximum, default);

    [Fact]
    public void ReadsAContainedFileRegardlessOfSeparatorAndCase()
    {
        Assert.Equal(new byte[] { 1, 2, 3 }, Read("nested/art.jpg"));
        Assert.Equal(new byte[] { 1, 2, 3 }, _reader.Read(_root.ToUpperInvariant(), @"NESTED\ART.JPG", 3, default));
    }

    private void AssertMissing(string relative, long maximum = 100) => Assert.Equal(LocalArtworkError.MissingArtwork,
        Assert.Throws<LocalArtworkException>(() => Read(relative, maximum)).Error);

    [Fact]
    public void RejectsOversizedMissingEmptyAndDirectories()
    {
        AssertMissing("nested/art.jpg", 2);
        AssertMissing("nested/none.jpg");
        AssertMissing("nested");
        File.WriteAllBytes(Path.Combine(_root, "empty.jpg"), []);
        AssertMissing("empty.jpg");
    }

    [Fact]
    public void AnUnavailableRootAsksForTheFolderAgain()
    {
        var error = Assert.Throws<LocalArtworkException>(() => _reader.Read(_temp.File("gone"), "a.jpg", 10, default));
        Assert.Equal(LocalArtworkError.ChooseFolderAgain, error.Error);
    }

    [Theory]
    [InlineData("../root-sibling/secret.jpg")]
    [InlineData("nested/../../root-sibling/secret.jpg")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("nested/art.jpg:stream")]
    [InlineData("/nested/art.jpg")]
    public void RejectsPathsThatAreNotPlainRelativeNames(string relative) => AssertMissing(relative);

    [Fact]
    public void AJunctionCannotLeadOutsideTheRoot()
    {
        var junction = Path.Combine(_root, "junction");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{_outside}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.WaitForExit();
        Assert.True(File.Exists(Path.Combine(junction, "secret.jpg")));
        AssertMissing("junction/secret.jpg");
    }

    [Fact]
    public void ASymbolicLinkCannotLeadOutsideTheRoot()
    {
        try { File.CreateSymbolicLink(Path.Combine(_root, "link.jpg"), Path.Combine(_outside, "secret.jpg")); }
        catch (IOException) { return; }                 // needs Developer Mode or elevation
        catch (UnauthorizedAccessException) { return; }
        AssertMissing("link.jpg");
    }

    [Fact]
    public void ReadsBeyondTheLegacyPathLimit()
    {
        var relative = string.Join('/', Enumerable.Repeat(new string('d', 60), 5));
        var directory = Directory.CreateDirectory(Path.Combine(_root, relative)).FullName;
        File.WriteAllBytes(Path.Combine(directory, "deep.jpg"), [7]);
        Assert.True(directory.Length > 260);
        Assert.Equal(new byte[] { 7 }, Read(relative + "/deep.jpg"));
    }

    [Theory]
    [InlineData(@"\\?\C:\art", "a.jpg", @"\\?\C:\art\a.jpg", true)]
    [InlineData(@"\\?\C:\art", @"sub\a.jpg", @"\\?\c:\ART\Sub\a.jpg", true)]
    [InlineData(@"\\?\C:\", "a.jpg", @"\\?\C:\a.jpg", true)]
    [InlineData(@"\\?\UNC\nas\share", "a.jpg", @"\\?\UNC\nas\share\a.jpg", true)]
    [InlineData(@"\\?\C:\art", "a.jpg", @"\\?\C:\art-other\a.jpg", false)]
    [InlineData(@"\\?\C:\art", "link.jpg", @"\\?\C:\art\real.jpg", false)]
    [InlineData(@"\\?\C:\art", "a.jpg", @"\\?\C:\art", false)]
    public void TheOpenedFileMustBeExactlyWhereItWasNamed(string root, string relative, string final, bool accepted) =>
        Assert.Equal(accepted, WindowsContainedFileReader.IsInPlace(root, relative, final));

    [Theory]
    [InlineData(@"C:\art", @"\\?\C:\art")]
    [InlineData(@"\\nas\share\art", @"\\?\UNC\nas\share\art")]
    [InlineData(@"\\?\C:\art", @"\\?\C:\art")]
    public void ExtendedPathsCoverDrivesAndShares(string path, string expected) =>
        Assert.Equal(expected, WindowsContainedFileReader.Extended(path));
}
