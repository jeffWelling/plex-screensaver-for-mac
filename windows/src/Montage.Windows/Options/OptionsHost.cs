using System.Windows;
using Montage.Core.Imaging;
using Montage.Core.Options;
using Montage.Core.Providers;
using Montage.Core.Settings;
using Montage.Windows.Hosting;
using Montage.Windows.Imaging;
using Montage.Windows.IO;
using Montage.Windows.Platform;
using Montage.Windows.Security;

namespace Montage.Windows.Options;

/// <summary>Builds the Options window and what it needs, and releases them when it closes.</summary>
internal static class OptionsHost
{
    private static OptionsWindow? _open;

    public static void Show(MontageEnvironment environment, nint owner, Action closed)
    {
        // Asked again while open, as the development window can: keep the one with the draft.
        if (_open is not null)
        {
            _open.Activate();
            return;
        }
        // Another process's window: its draft is the one to keep.
        if (OptionsInstance.TryClaim(environment.Module) is not { } instance)
        {
            closed();
            return;
        }
        var resources = new Stack<IDisposable>();
        T Keep<T>(T resource) where T : IDisposable
        {
            resources.Push(resource);
            return resource;
        }

        var accessibility = Keep(new AccessibilitySettings());
        var power = Keep(new PowerMonitor());
        var thermal = Keep(new ThermalMonitor());
        var platform = Keep(new WindowsOptionsPlatform(power, thermal));
        var services = Keep(new PlaybackServices(environment, power, thermal));
        // Its own sender, so playback in this process hears about Apply too.
        var changes = Keep(new ConfigurationChangeSignal(environment.DataDirectory));

        var settings = new SettingsStore(environment);
        var model = new OptionsViewModel(settings, environment,
            new DefaultOptionsServices(services.Transport, services.Providers, () => settings.PlexClientIdentifier,
                () => settings.JellyfinDeviceId, environment.Version, platform.OpenUrl),
            new RepositoryOptionsCredentials(services.Credentials),
            OfflineArtworkPreparation.ForConnectedDisplays(services.Providers, services.DiskCaches, () => platform.Displays),
            services.DiskCaches, platform, changes.Notify);
        var window = new OptionsWindow(model, platform, accessibility, environment, services.CreateArtworkPreview, owner);
        platform.Attach(window);
        instance.Publish(window);
        window.Closed += (_, _) =>
        {
            _open = null;
            while (resources.TryPop(out var resource)) resource.Dispose();
            closed();
        };
        _open = window;
        window.Show();
        window.Activate();
    }
}
