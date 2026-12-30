using System.IO;
using System.Runtime.InteropServices;
using Montage.Core.Settings;

namespace Montage.Windows.Platform;

public static class WindowsEnvironment
{
    public const string ProductionModule = "Montage";
    public const string DevelopmentModule = "Montage.Development";

    public static MontageEnvironment Create(bool development)
    {
        var module = development ? DevelopmentModule : ProductionModule;
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), module);
        var version = typeof(WindowsEnvironment).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
        var os = Environment.OSVersion.Version;
        var description = $"Windows {(os.Build >= 22000 ? 11 : 10)} ({os.ToString(3)}, {RuntimeInformation.OSArchitecture})";
        return new MontageEnvironment(module, data, data, version.ToString(3), version.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), description);
    }
}
