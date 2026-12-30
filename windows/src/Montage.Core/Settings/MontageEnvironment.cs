namespace Montage.Core.Settings;

/// <summary>Host facts. Module isolates settings, credentials and signals (production or development).</summary>
public sealed record MontageEnvironment(
    string Module, string DataDirectory, string CacheDirectory, string Version, string Build, string OsDescription);
