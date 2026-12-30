namespace Montage.Core.Models;

/// <summary>Validated once at startup, then passed through the entire run unchanged.</summary>
public sealed record SaverSettings
{
    public SaverSettings(int rows, int columns, bool autoColumns, double rotationInterval,
        ImageSourceType imageSource, bool showTitleReveal, double titleDisplayDuration,
        LibrarySelection librarySelection, ArtworkFraming artworkFraming = ArtworkFraming.Fill,
        double transitionDuration = 1, MediaFilter? mediaFilter = null)
    {
        Rows = Math.Clamp(rows, 1, 10);
        Columns = Math.Clamp(columns, 1, 10);
        AutoColumns = autoColumns;
        RotationInterval = double.IsFinite(rotationInterval) ? Math.Clamp(rotationInterval, 2, 120) : 5;
        ImageSource = imageSource;
        ShowTitleReveal = showTitleReveal;
        TransitionDuration = Math.Min(RotationInterval - 0.5,
            double.IsFinite(transitionDuration) ? Math.Clamp(transitionDuration, 0.2, 3) : 1);
        TitleDisplayDuration = Math.Min(Math.Max(0.5, RotationInterval - TransitionDuration),
            Math.Max(0.5, double.IsFinite(titleDisplayDuration) ? titleDisplayDuration : 2));
        LibrarySelection = librarySelection;
        ArtworkFraming = artworkFraming;
        MediaFilter = mediaFilter ?? new MediaFilter();
    }

    public int Rows { get; }
    public int Columns { get; }
    public bool AutoColumns { get; }
    public double RotationInterval { get; }
    public ImageSourceType ImageSource { get; }
    public bool ShowTitleReveal { get; }
    public double TitleDisplayDuration { get; }
    public LibrarySelection LibrarySelection { get; }
    public ArtworkFraming ArtworkFraming { get; }
    public double TransitionDuration { get; }
    public MediaFilter MediaFilter { get; }

    /// <summary>Presets change presentation only, keeping the user's content choices.</summary>
    public SaverSettings Applying(PresentationPreset preset) => preset switch
    {
        PresentationPreset.Mosaic => new(3, 4, false, 5, ImageSourceType.Fanart, true, 2,
            LibrarySelection, ArtworkFraming.Fill, 1, MediaFilter),
        PresentationPreset.PosterWall => new(2, 6, true, 10, ImageSourceType.Posters, true, 2,
            LibrarySelection, ArtworkFraming.Fit, 1, MediaFilter),
        _ => new(1, 1, false, 60, ImageSourceType.Fanart, false, 2,
            LibrarySelection, ArtworkFraming.Fit, 2, MediaFilter),
    };
}
