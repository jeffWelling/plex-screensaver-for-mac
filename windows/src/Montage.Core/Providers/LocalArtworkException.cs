namespace Montage.Core.Providers;

public enum LocalArtworkError { InvalidFolder, ChooseFolderAgain, MissingArtwork, TooManyFiles }

public sealed class LocalArtworkException(LocalArtworkError error, Exception? innerException = null)
    : Exception(Describe(error), innerException)
{
    public LocalArtworkError Error { get; } = error;

    private static string Describe(LocalArtworkError error) => error switch
    {
        LocalArtworkError.InvalidFolder => "Choose a folder containing artwork.",
        LocalArtworkError.ChooseFolderAgain => "The artwork folder is unavailable. Choose it again in Montage Options.",
        LocalArtworkError.MissingArtwork => "This artwork is no longer available in the selected folder.",
        _ => "This folder contains too many files. Choose a smaller artwork folder.",
    };
}
