using Montage.Core.Imaging;
using Montage.Core.Models;

namespace Montage.Core.Playback;

/// <summary>One grid cell. Called only on the UI synchronization context.</summary>
public interface IGridCellView
{
    void ShowTitle(string title, TimeSpan fade);

    /// <summary>
    /// Hides any title and crossfades to the image; the first image appears at once. Returns
    /// false, without calling completion, if the image cannot be shown. Completion runs on the
    /// UI context, synchronously when there is no animation.
    /// </summary>
    bool DisplayImage(IArtworkImage image, TimeSpan transition, Action? completion);

    /// <summary>Settles on the newest image and hides the title.</summary>
    void FinishTransition();

    void Clear();

    void UpdateRuntimePolicy(PlaybackRuntimePolicy policy);
}

/// <summary>What the playback lifecycle draws on. Called only on the UI synchronization context.</summary>
public interface IMontageSurface
{
    double Width { get; }
    double Height { get; }
    /// <summary>Device pixels per unit of Width and Height.</summary>
    double Scale { get; }
    bool ReduceMotion { get; }

    /// <summary>Replaces any earlier grid. Cells are returned row by row, top left first.</summary>
    IReadOnlyList<IGridCellView> BuildGrid(int rows, int columns, ArtworkFraming framing);
    void RemoveGrid();

    void ShowCover();
    void RevealCover(TimeSpan duration);
    void RemoveCover();

    void ShowStatus(string text, bool compact);
    void RemoveStatus();

    void ShowHud(string text);
    void RemoveHud();
}
