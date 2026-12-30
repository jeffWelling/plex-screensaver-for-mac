using Montage.Core.Playback;

namespace Montage.Core.Options;

public readonly record struct ConnectedDisplay(int PixelWidth, int PixelHeight, double Scale);

/// <summary>What the Options view model needs from the operating system.</summary>
public interface IOptionsPlatform
{
    /// <summary>Opens a web page in the default browser.</summary>
    void OpenUrl(Uri url);

    void CopyText(string text);

    /// <summary>
    /// Returns the chosen folder's path, or null if dismissed. Canceling the token closes the
    /// picker. A second call while one is open brings it forward and returns null.
    /// </summary>
    Task<string?> PickFolderAsync(CancellationToken ct);

    IReadOnlyList<ConnectedDisplay> Displays { get; }

    /// <summary>May be raised on any thread.</summary>
    event Action? DisplaySlept;

    ThermalState ThermalState { get; }

    /// <summary>May be raised on any thread.</summary>
    event Action? ThermalStateChanged;
}
