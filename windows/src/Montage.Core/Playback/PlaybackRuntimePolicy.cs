namespace Montage.Core.Playback;

public enum ThermalState { Nominal, Fair, Serious, Critical }

/// <summary>Optional work scales back before the system has to throttle the host.</summary>
public sealed record PlaybackRuntimePolicy(
    bool PausesPlayback, bool AllowsNetwork, int? PrefetchLimit, TimeSpan MinimumRotationInterval,
    TimeSpan? MaximumTransitionDuration, TimeSpan RefreshInterval)
{
    public static PlaybackRuntimePolicy Normal { get; } =
        new(false, true, null, TimeSpan.Zero, null, TimeSpan.FromSeconds(300));

    private static PlaybackRuntimePolicy Reduced { get; } =
        new(false, true, 1, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(900));

    public static PlaybackRuntimePolicy Resolve(bool lowPower, ThermalState state) => state switch
    {
        ThermalState.Critical => new(true, false, 0, TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.FromSeconds(900)),
        ThermalState.Serious => new(false, false, 1, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(900)),
        ThermalState.Nominal => lowPower ? Reduced : Normal,
        _ => Reduced,
    };
}
