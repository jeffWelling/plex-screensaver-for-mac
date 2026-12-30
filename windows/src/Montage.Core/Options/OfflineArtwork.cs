using Montage.Core.Models;

namespace Montage.Core.Options;

/// <summary>
/// Counts titles rather than image variants, and only artwork that satisfies the selected
/// libraries, source, filters and display dimensions.
/// </summary>
public sealed record OfflineArtworkReadiness(int ReadyTitles, DateTimeOffset? LastPreparedDate)
{
    public static OfflineArtworkReadiness Empty { get; } = new(0, null);
}

public sealed record OfflineArtworkProgress(int Completed, int Total, int Downloaded);

public sealed record OfflineArtworkPreparationResult(
    int Checked, int Downloaded, int Failed, bool Limited, int? MatchingTitles = null, bool AlreadyPrepared = false)
{
    public string Message
    {
        get
        {
            if (MatchingTitles == 0) return "No artwork matches the selected libraries and filters.";
            if (AlreadyPrepared && MatchingTitles is { } matching)
                return $"All {matching} selected titles are already prepared for offline playback.";
            var suffix = Limited ? " Preparation is limited to 200 titles per run; run it again to continue." : "";
            return Failed > 0
                ? $"Checked {Checked} titles · {Downloaded} images downloaded · {Failed} unavailable. Existing artwork was kept.{suffix}"
                : $"Checked {Checked} titles · {Downloaded} images downloaded.{suffix}";
        }
    }
}

public interface IOfflineArtworkPreparing
{
    Task<OfflineArtworkReadiness> ReadinessAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, CancellationToken ct);

    Task<OfflineArtworkPreparationResult> PrepareAsync(ConnectionSnapshot connection, SaverSettings settings,
        int width, int height, bool refreshExisting, Func<OfflineArtworkProgress, Task> progress, CancellationToken ct);
}
