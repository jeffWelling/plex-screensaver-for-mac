using Montage.Core.Models;

namespace Montage.Core.Providers;

public static class LocalArtworkFolder
{
    /// <summary>Checks a picked folder. Throws <see cref="LocalArtworkException"/>.</summary>
    public static LocalFolderReference Create(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new LocalArtworkException(LocalArtworkError.InvalidFolder);
        Validate(path);
        return new LocalFolderReference(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
    }

    internal static void Validate(string path)
    {
        if (!Directory.Exists(path))
            throw new LocalArtworkException(File.Exists(path)
                ? LocalArtworkError.InvalidFolder : LocalArtworkError.ChooseFolderAgain);
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new LocalArtworkException(LocalArtworkError.ChooseFolderAgain, error);
        }
    }
}
