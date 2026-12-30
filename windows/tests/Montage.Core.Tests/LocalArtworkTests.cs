using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Providers;
using Xunit;

namespace Montage.Core.Tests;

public sealed class LocalArtworkTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly TempDirectory _outside = new();

    public void Dispose()
    {
        _root.Dispose();
        _outside.Dispose();
    }

    private static void Image(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, FakeArtworkCodec.Bytes(60, 40));
    }

    private LocalFolderReference Folder => new(_root.Path);

    private LocalArtworkProvider Provider(int maximumFiles = LocalArtworkProvider.MaximumFiles) =>
        new(Folder, new FakeArtworkCodec(), new ContainedFileReader(), maximumFiles);

    private static Task<IReadOnlyList<MediaItem>> Items(IMediaProvider provider) =>
        provider.FetchItemsAsync(LocalArtworkProvider.LibraryId, default);

    private static Task<IArtworkImage> Fetch(IMediaProvider provider, string path) =>
        provider.FetchImageAsync(path, 12, 8, default);

    private static async Task Fails(LocalArtworkError expected, Func<Task> action) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<LocalArtworkException>(action)).Error);

    // Creating links needs a privilege Windows users may not have.
    private static bool TryLink(string link, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void FolderRoundTripAndOpaqueFolderIdentity()
    {
        var folder = LocalArtworkFolder.Create(_root.Path + Path.DirectorySeparatorChar);
        Assert.Equal(_root.Path, folder.Path);
        Assert.Equal(Path.GetFileName(_root.Path), folder.DisplayName);
        Assert.Equal(64, folder.Identity.Length);
        Assert.DoesNotContain(folder.DisplayName, folder.Identity);
        Assert.Equal(folder.Identity, new LocalFolderReference(Path.Combine(_root.Path, ".")).Identity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/folder")]
    [InlineData("https://example.invalid/art")]
    public void FolderRejectsNetworkUrlAndInvalidPaths(string path) =>
        Assert.Equal(LocalArtworkError.InvalidFolder,
            Assert.Throws<LocalArtworkException>(() => LocalArtworkFolder.Create(path)).Error);

    [Fact]
    public void FileIsNotAFolder()
    {
        Image(_root.File("photo.png"));
        var error = Assert.Throws<LocalArtworkException>(() => LocalArtworkFolder.Create(_root.File("photo.png")));
        Assert.Equal(LocalArtworkError.InvalidFolder, error.Error);
        Assert.Equal("Choose a folder containing artwork.", error.Message);
    }

    [Fact]
    public async Task RecursiveCatalogueSkipsHiddenNonImagesAndSymlinks()
    {
        Image(_root.File("first.png"));
        Image(_root.File(Path.Combine("Nested", "second.HEIC")));
        Image(_root.File(".hidden.png"));
        Image(_root.File(Path.Combine(".thumbnails", "cached.png")));
        File.WriteAllText(_root.File("notes.txt"), "not artwork");
        File.WriteAllBytes(_root.File("empty.png"), []);
        using (var large = File.Create(_root.File("large.png"))) large.SetLength(HttpTransport.MaximumImageBytes + 1);
        Image(_outside.File("secret.png"));
        TryLink(_root.File("outside"), _outside.Path, directory: true);
        TryLink(_root.File("linked.png"), _outside.File("secret.png"), directory: false);
        var provider = Provider();
        Assert.False(provider.RequiresNetwork);
        Assert.False(provider.FilterCapabilities.HasFilters);
        var libraries = await provider.FetchLibrariesAsync(default);
        Assert.Equal([new MediaLibrary(LocalArtworkProvider.LibraryId, Path.GetFileName(_root.Path), "photos")], libraries);
        var items = await Items(provider);
        Assert.Equal(["first", "second"], items.Select(i => i.Title).Order(StringComparer.Ordinal));
        Assert.Equal(items.Select(i => i.Id).Order(StringComparer.Ordinal), items.Select(i => i.Id));
        foreach (var item in items)
        {
            Assert.Equal(64, item.Id.Length);
            Assert.Equal(64, item.ArtPaths[ImageSourceType.Fanart].Length);
            Assert.Equal(item.ArtPaths[ImageSourceType.Fanart], item.ArtPaths[ImageSourceType.Posters]);
            Assert.Equal((LocalArtworkProvider.LibraryId, "photo"), (item.LibraryId, item.MediaType));
        }
        // SHA-256 of "Nested/second.HEIC": the separator is '/' on every system.
        var nested = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("Nested/second.HEIC"u8));
        Assert.Contains(items, i => i.Id == nested);
        Assert.Empty(await provider.FetchItemsAsync("unknown", default));
        IMediaProvider plain = provider;
        Assert.Equal(new MediaFilterOptions(), await plain.FetchFilterOptionsAsync([LocalArtworkProvider.LibraryId], default));
    }

    [Fact]
    public async Task HiddenAttributeIsSkippedOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Image(_root.File("shown.png"));
        foreach (var (name, attribute) in new[] { ("hidden.png", FileAttributes.Hidden), ("system.png", FileAttributes.System) })
        {
            Image(_root.File(name));
            File.SetAttributes(_root.File(name), attribute);
        }
        Assert.Equal(["shown"], (await Items(Provider())).Select(i => i.Title));
    }

    [Fact]
    public async Task ImageReadIsBoundedAndCachedCatalogueKeyWorksBeforeInitialScan()
    {
        Image(_root.File("photo.png"));
        var path = (await Items(Provider()))[0].ArtPaths[ImageSourceType.Fanart];
        var reopened = Provider();
        var artwork = await Fetch(reopened, path);
        Assert.Equal((12, 8), (artwork.PixelWidth, artwork.PixelHeight));
        await Fails(LocalArtworkError.MissingArtwork, () => Fetch(reopened, "../../outside.png"));
    }

    private sealed class OversizedReader : IContainedFileReader
    {
        public byte[] Read(string root, string relativePath, long maximumBytes, CancellationToken ct) => new byte[maximumBytes + 1];
    }

    [Fact]
    public async Task FileThatGrowsWhileReadingIsOversized()
    {
        Image(_root.File("photo.png"));
        var provider = new LocalArtworkProvider(Folder, new FakeArtworkCodec(), new OversizedReader());
        var path = (await Items(provider))[0].ArtPaths[ImageSourceType.Fanart];
        var error = await Assert.ThrowsAsync<MediaNetworkException>(() => Fetch(provider, path));
        Assert.Equal(MediaNetworkError.OversizedPayload, error.Error);
    }

    [Fact]
    public async Task SymlinkReplacementAfterCatalogueDiscoveryCannotEscapeFolder()
    {
        Image(_root.File("photo.png"));
        Image(_outside.File("outside.png"));
        var provider = Provider();
        var path = (await Items(provider))[0].ArtPaths[ImageSourceType.Fanart];
        File.Delete(_root.File("photo.png"));
        if (!TryLink(_root.File("photo.png"), _outside.File("outside.png"), directory: false)) return;
        await Fails(LocalArtworkError.MissingArtwork, () => Fetch(provider, path));
    }

    [Fact]
    public async Task ParentDirectorySymlinkReplacementCannotEscapeFolder()
    {
        Image(_root.File(Path.Combine("nested", "photo.png")));
        var provider = Provider();
        var path = (await Items(provider))[0].ArtPaths[ImageSourceType.Fanart];
        Directory.Move(_root.File("nested"), _outside.File("nested"));
        if (!TryLink(_root.File("nested"), _outside.File("nested"), directory: true)) return;
        await Fails(LocalArtworkError.MissingArtwork, () => Fetch(provider, path));
    }

    [Fact]
    public async Task ChosenFolderMayItselfBeALink()
    {
        Image(_outside.File("photo.png"));
        if (!TryLink(_root.File("chosen"), _outside.Path, directory: true)) return;
        var provider = new LocalArtworkProvider(new LocalFolderReference(_root.File("chosen")),
            new FakeArtworkCodec(), new ContainedFileReader());
        Assert.Equal("chosen", provider.ServerName);
        var item = Assert.Single(await Items(provider));
        Assert.Equal(12, (await Fetch(provider, item.ArtPaths[ImageSourceType.Fanart])).PixelWidth);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../photo.png")]
    [InlineData("nested/../photo.png")]
    [InlineData("nested//photo.png")]
    [InlineData("/photo.png")]
    [InlineData("\\photo.png")]
    [InlineData("nested\\..\\photo.png")]
    [InlineData("C:/photo.png")]
    [InlineData("C:photo.png")]
    [InlineData("photo.png:stream")]
    [InlineData("nested")]
    [InlineData("absent.png")]
    public void ReaderRejectsUnsafeOrMissingPaths(string relative)
    {
        Image(_root.File("photo.png"));
        Image(_root.File(Path.Combine("nested", "photo.png")));
        var error = Assert.Throws<LocalArtworkException>(() => new ContainedFileReader().Read(_root.Path, relative, 1024, default));
        Assert.Equal(LocalArtworkError.MissingArtwork, error.Error);
    }

    [Fact]
    public void ReaderHonorsTheByteLimit()
    {
        Image(_root.File(Path.Combine("nested", "photo.png")));
        var reader = new ContainedFileReader();
        Assert.Equal(FakeArtworkCodec.Bytes(60, 40), reader.Read(_root.Path, "nested/photo.png", 12, default));
        Assert.Throws<LocalArtworkException>(() => reader.Read(_root.Path, "nested/photo.png", 11, default));
        var gone = Assert.Throws<LocalArtworkException>(() => reader.Read(_root.File("absent"), "photo.png", 12, default));
        Assert.Equal(LocalArtworkError.ChooseFolderAgain, gone.Error);
    }

    [Fact]
    public async Task ArtworkKeyChangesWhenFileRevisionChanges()
    {
        Image(_root.File("photo.png"));
        var provider = Provider();
        var first = (await Items(provider))[0];
        File.SetLastWriteTimeUtc(_root.File("photo.png"), DateTime.UnixEpoch.AddSeconds(100));
        var updated = (await Items(provider))[0];
        Assert.Equal(first.Id, updated.Id);
        Assert.NotEqual(first.ArtPaths[ImageSourceType.Fanart], updated.ArtPaths[ImageSourceType.Fanart]);
    }

    [Fact]
    public async Task SameFilenameInDifferentFoldersHasDistinctDisplayIdentity()
    {
        foreach (var name in new[] { "a", "b" }) Image(_root.File(Path.Combine(name, "IMG_0001.png")));
        var items = await Items(Provider());
        Assert.Equal(2, items.Count);
        Assert.NotEqual(items[0].TitleKey, items[1].TitleKey);
    }

    [Fact]
    public async Task EntryLimitStopsTheScan()
    {
        Image(_root.File("a.png"));
        Image(_root.File(Path.Combine("folder", "b.png")));
        Image(_root.File(".hidden.png")); // not counted
        Assert.Equal(2, (await Items(Provider(maximumFiles: 3))).Count);
        await Fails(LocalArtworkError.TooManyFiles, () => Items(Provider(maximumFiles: 2)));
        Assert.Equal(50_000, LocalArtworkProvider.MaximumFiles);
    }

    [Fact]
    public async Task UnreadableSubfolderMakesTheFolderUnavailable()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        Image(_root.File(Path.Combine("locked", "photo.png")));
        var provider = Provider();
        File.SetUnixFileMode(_root.File("locked"), UnixFileMode.None);
        try { await Fails(LocalArtworkError.ChooseFolderAgain, () => Items(provider)); }
        finally { File.SetUnixFileMode(_root.File("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    private RecoveringLocalArtworkProvider Recovering(Action? attempt = null, IMediaProvider? initial = null) =>
        new(Folder, _ =>
        {
            attempt?.Invoke();
            return Provider();
        }, initial);

    [Fact]
    public async Task RecoveringFallbackWithInvalidFolderReportsStableErrors()
    {
        var provider = new RecoveringLocalArtworkProvider(new LocalFolderReference(""),
            folder => new LocalArtworkProvider(folder, new FakeArtworkCodec(), new ContainedFileReader()));
        Assert.False(provider.RequiresNetwork);
        Assert.False(provider.FilterCapabilities.HasFilters);
        await Fails(LocalArtworkError.ChooseFolderAgain, () => provider.FetchLibrariesAsync(default));
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Items(provider));
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Fetch(provider, "cached"));
    }

    [Fact]
    public async Task RecoveringProviderReopensUnavailableFolderInSameSession()
    {
        Directory.Delete(_root.Path);
        var provider = Recovering();
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Items(provider));
        Image(_root.File("photo.png"));
        Assert.Single(await provider.FetchLibrariesAsync(default));
        var path = (await Items(provider))[0].ArtPaths[ImageSourceType.Fanart];
        Assert.Equal(12, (await Fetch(provider, path)).PixelWidth);
    }

    [Fact]
    public async Task RecoveryReopensAfterPreviouslyAvailableFolderFails()
    {
        Image(_root.File("photo.png"));
        var attempts = 0;
        var provider = Recovering(() => attempts++, Provider());
        Assert.Single(await Items(provider));
        Assert.Equal(0, attempts);
        Directory.Delete(_root.Path, recursive: true);
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Items(provider));
        Image(_root.File("photo.png"));
        Assert.Single(await Items(provider));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task UnavailableFolderDuringImageReadDropsTheProvider()
    {
        Image(_root.File("photo.png"));
        var provider = Recovering(initial: Provider());
        var path = (await Items(provider))[0].ArtPaths[ImageSourceType.Fanart];
        await Fails(LocalArtworkError.MissingArtwork, () => Fetch(provider, "unknown"));
        Assert.Equal(12, (await Fetch(provider, path)).PixelWidth);
        Directory.Delete(_root.Path, recursive: true);
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Fetch(provider, path));
        Image(_root.File("photo.png"));
        // No reopening for images, even though the folder is back.
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Fetch(provider, path));
    }

    [Fact]
    public async Task RecoveryDoesNotRetryOpeningForEveryUnavailableImage()
    {
        var attempts = 0;
        var provider = new RecoveringLocalArtworkProvider(Folder, _ =>
        {
            attempts++;
            throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);
        });
        for (var i = 0; i < 3; i++) await Fails(LocalArtworkError.ChooseFolderAgain, () => Fetch(provider, "saved"));
        Assert.Equal(0, attempts);
        await Fails(LocalArtworkError.ChooseFolderAgain, () => provider.FetchLibrariesAsync(default));
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Items(provider));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CancellationDuringRecoveryReleasesProvisionalProvider()
    {
        using var cancel = new CancellationTokenSource();
        var provider = Recovering(cancel.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.FetchLibrariesAsync(cancel.Token));
        await Fails(LocalArtworkError.ChooseFolderAgain, () => Fetch(provider, "saved"));
    }

    [Fact]
    public void MissingFolderReportsActionableSelectionError()
    {
        Directory.Delete(_root.Path);
        var error = Assert.Throws<LocalArtworkException>(() => Provider());
        Assert.Equal(LocalArtworkError.ChooseFolderAgain, error.Error);
        Assert.Equal("The artwork folder is unavailable. Choose it again in Montage Options.", error.Message);
    }
}
