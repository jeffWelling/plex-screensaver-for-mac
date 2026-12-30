using System.Globalization;

namespace Montage.Windows.Hosting;

public enum LaunchMode { ScreenSaver, Preview, Options, Development, Install, Uninstall }

/// <summary>Window is the preview parent (/p) or the Options owner (/c), zero if none.</summary>
public sealed record CommandLine(LaunchMode Mode, nint Window = 0, bool UseInstalledSettings = false,
    bool SimulateOffline = false, double SimulatedLatency = 0)
{
    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var options = new CommandLine(LaunchMode.Options);
        if (args.Count == 0) return options;
        if (Switch(args[0]) is not var (name, value)) return options;
        value ??= args.Count > 1 ? args[1] : null;
        switch (name)
        {
            case "s": return new(LaunchMode.ScreenSaver);
            case "p": return Handle(value) is var parent and not 0 ? new(LaunchMode.Preview, parent) : options;
            case "c": return options with { Window = Handle(value) };
            case "w": return Development(args);
            case "install": return new(LaunchMode.Install);
            case "uninstall": return new(LaunchMode.Uninstall);
            default: return options;
        }
    }

    /// <summary>
    /// The setup file is this program under an .exe name; installed, it is a .scr. Opening it gives
    /// no arguments. A development build is also an .exe, and opens Options instead.
    /// </summary>
    internal static bool OpensSetup(int argumentCount, string runningFile, bool developmentBuild) =>
        argumentCount == 0 && !developmentBuild && runningFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static CommandLine Development(IReadOnlyList<string> args)
    {
        var result = new CommandLine(LaunchMode.Development);
        for (var i = 1; i < args.Count; i++)
        {
            switch (Switch(args[i])?.Name)
            {
                case "use-installed-settings": result = result with { UseInstalledSettings = true }; break;
                case "simulate-offline": result = result with { SimulateOffline = true }; break;
                case "simulated-latency" when i + 1 < args.Count:
                    var parsed = double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        && double.IsFinite(seconds);
                    result = result with { SimulatedLatency = parsed ? Math.Clamp(seconds, 0, 3) : 0 };
                    break;
                default: return new(LaunchMode.Options);
            }
        }
        return result;
    }

    private static (string Name, string? Value)? Switch(string argument)
    {
        var body = argument.StartsWith("--", StringComparison.Ordinal) ? argument[2..]
            : argument.StartsWith('-') || argument.StartsWith('/') ? argument[1..]
            : null;
        if (body is null) return null;
        var colon = body.IndexOf(':');
        return colon < 0 ? (body.ToLowerInvariant(), null) : (body[..colon].ToLowerInvariant(), body[(colon + 1)..]);
    }

    private static nint Handle(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? (nint)value : 0;
}
