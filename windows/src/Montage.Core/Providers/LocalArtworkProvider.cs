using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;

namespace Montage.Core.Providers;

/// <summary>
/// One account-free local library. File names are used only for captions; IDs and artwork keys
/// are opaque hashes. Hidden and system entries and links are skipped.
/// </summary>
public sealed class LocalArtworkProvider : IMediaProvider
{
    public const string LibraryId = "local-artwork";
    public const int MaximumFiles = 50_000;

    private readonly object _gate = new();
    private readonly string _root;
    private readonly IArtworkCodec _codec;
    private readonly IContainedFileReader _reader;
    private readonly int _maximumFiles;
    private Dictionary<string, string> _artworkFiles = new(StringComparer.Ordinal);

    public LocalArtworkProvider(LocalFolderReference folder, IArtworkCodec codec, IContainedFileReader reader)
        : this(folder, codec, reader, MaximumFiles) { }

    internal LocalArtworkProvider(LocalFolderReference folder, IArtworkCodec codec, IContainedFileReader reader,
        int maximumFiles)
    {
        if (!Path.IsPathFullyQualified(folder.Path)) throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);
        LocalArtworkFolder.Validate(folder.Path);
        try
        {
            var chosen = new DirectoryInfo(Path.GetFullPath(folder.Path));
            // The user may pick a link; everything below its target is then link-free.
            _root = Path.TrimEndingDirectorySeparator(chosen.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? chosen.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain, error);
        }
        ServerName = folder.DisplayName;
        _codec = codec;
        _reader = reader;
        _maximumFiles = maximumFiles;
    }

    public string ServerName { get; }
    public bool RequiresNetwork => false;
    public MediaFilterCapabilities FilterCapabilities => new();

    public Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MediaLibrary>>([new MediaLibrary(LibraryId, ServerName, "photos")]);
    }

    public Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct) =>
        libraryId != LibraryId ? Task.FromResult<IReadOnlyList<MediaItem>>([])
            : Task.Run<IReadOnlyList<MediaItem>>(() => { lock (_gate) return Scan(ct); }, ct);

    public Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string? relative;
            lock (_gate)
            {
                // Cached catalogue metadata can be used before the first refresh.
                if (!_artworkFiles.ContainsKey(path)) Scan(ct);
                _artworkFiles.TryGetValue(path, out relative);
            }
            if (relative is null) throw new LocalArtworkException(LocalArtworkError.MissingArtwork);
            var data = _reader.Read(_root, relative, HttpTransport.MaximumImageBytes, ct);
            ct.ThrowIfCancellationRequested();
            if (data.Length > HttpTransport.MaximumImageBytes)
                throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
            return _codec.Decode(data, width, height, ct);
        }, ct);

    // Caller holds _gate.
    private List<MediaItem> Scan(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = new List<MediaItem>();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var folders = new Stack<(DirectoryInfo Folder, string Prefix)>();
        folders.Push((new DirectoryInfo(_root), ""));
        var visited = 0;
        try
        {
            while (folders.TryPop(out var current))
            {
                foreach (var entry in current.Folder.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    // Dot files are hidden by convention even where the attribute is not set.
                    if (entry.Name.StartsWith('.') || (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    if (++visited > _maximumFiles) throw new LocalArtworkException(LocalArtworkError.TooManyFiles);
                    long size;
                    DateTime modified;
                    try
                    {
                        // Cloud placeholders are reparse points but not links. Only reparse points are
                        // asked for a target, because asking opens the entry.
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null) continue;
                        if (entry is DirectoryInfo folder)
                        {
                            folders.Push((folder, $"{current.Prefix}{folder.Name}/"));
                            continue;
                        }
                        if (entry is not FileInfo file || !_codec.SupportedFileExtensions.Contains(file.Extension)) continue;
                        size = file.Length;
                        modified = file.LastWriteTimeUtc;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    if (size <= 0 || size > HttpTransport.MaximumImageBytes) continue;
                    var relative = current.Prefix + entry.Name;
                    var seconds = (modified - DateTime.UnixEpoch).TotalSeconds;
                    var revision = Hash(string.Create(CultureInfo.InvariantCulture, $"{relative}|{size}|{seconds}"));
                    files[revision] = relative;
                    result.Add(new MediaItem
                    {
                        Id = Hash(relative),
                        Title = Path.GetFileNameWithoutExtension(entry.Name),
                        ArtPaths = new Dictionary<ImageSourceType, string>
                        {
                            [ImageSourceType.Fanart] = revision,
                            [ImageSourceType.Posters] = revision,
                        },
                        LibraryId = LibraryId,
                        MediaType = "photo",
                    });
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain, error);
        }
        ct.ThrowIfCancellationRequested();
        _artworkFiles = files;
        result.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return result;
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
