namespace Montage.Core.Providers;

public interface IContainedFileReader
{
    /// <summary>
    /// Reads a file below <paramref name="root"/>, returning at most <paramref name="maximumBytes"/> + 1
    /// bytes so the caller can detect a file that grew. Throws <see cref="LocalArtworkException"/>:
    /// ChooseFolderAgain if the root is unavailable, otherwise MissingArtwork for anything that is
    /// not a readable, non-empty regular file within the limit, reached without following a link.
    /// </summary>
    byte[] Read(string root, string relativePath, long maximumBytes, CancellationToken ct);
}

/// <summary>Portable checks by path. It cannot verify the opened handle's final location.</summary>
public sealed class ContainedFileReader : IContainedFileReader
{
    public byte[] Read(string root, string relativePath, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var components = relativePath.Split('/', '\\');
        // Windows drops trailing dots and spaces, which would turn ".. " into "..".
        if (Path.IsPathRooted(relativePath) || components.Any(c => c is "" or "." or ".." || c.Contains(':')
                || (OperatingSystem.IsWindows() && (c.EndsWith('.') || c.EndsWith(' ')))))
            throw Missing();
        try
        {
            var folder = new DirectoryInfo(root);
            if (!folder.Exists || folder.LinkTarget is not null)
                throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain);
            var current = root;
            foreach (var component in components.AsSpan(0, components.Length - 1))
            {
                current = Path.Join(current, component);
                var parent = new DirectoryInfo(current);
                if (!parent.Exists || parent.LinkTarget is not null) throw Missing();
            }
            var file = new FileInfo(Path.Join(current, components[^1]));
            if (file.LinkTarget is not null || !file.Exists || file.Length == 0 || file.Length > maximumBytes) throw Missing();

            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var body = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (body.Length <= maximumBytes)
            {
                ct.ThrowIfCancellationRequested();
                var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, maximumBytes + 1 - body.Length));
                if (count == 0) break;
                body.Write(buffer, 0, count);
            }
            return body.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LocalArtworkException(LocalArtworkError.MissingArtwork, error);
        }
    }

    private static LocalArtworkException Missing() => new(LocalArtworkError.MissingArtwork);
}
