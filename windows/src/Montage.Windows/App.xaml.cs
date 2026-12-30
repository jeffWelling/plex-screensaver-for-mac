using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Montage.Core.Settings;
using Montage.Windows.Hosting;
using Montage.Windows.Installation;
using Montage.Windows.Options;
using Montage.Windows.Platform;

namespace Montage.Windows;

public partial class App : Application
{
    private readonly List<IDisposable> _resources = [];
    private MontageLog? _log;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            Fail(args.Exception);
        };
        // Another thread's failure ends the process, and the windows with it.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) _log?.Failure("unhandled", error);
        };
        try
        {
            Launch(CommandLine.OpensSetup(e.Args.Length, Environment.ProcessPath!, IsDevelopmentBuild)
                ? new CommandLine(LaunchMode.Install)
                : CommandLine.Parse(e.Args));
        }
        catch (Exception error) { Fail(error); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var resource in _resources) resource.Dispose();
        base.OnExit(e);
    }

    private void Launch(CommandLine command)
    {
        if (command.Mode == LaunchMode.ScreenSaver && LaunchSource.IsOptionsShortcut())
            command = new CommandLine(LaunchMode.Options);
        var environment = WindowsEnvironment.Create(command.Mode == LaunchMode.Development && !command.UseInstalledSettings);
        _log = new MontageLog(environment.DataDirectory);
        _log.Write("launch", (long)command.Mode);
        switch (command.Mode)
        {
            case LaunchMode.Install: Install(environment); return;
            case LaunchMode.Uninstall: Uninstall(); return;
            case LaunchMode.Options: ShowOptions(environment, command.Window, Shutdown); return;
        }

        var accessibility = Keep(new AccessibilitySettings());
        var power = Keep(new PowerMonitor());
        var thermal = Keep(new ThermalMonitor());
        var development = new DevelopmentOptions
        {
            UseInstalledSettings = command.UseInstalledSettings,
            SimulateOffline = command.SimulateOffline,
            SimulatedLatency = command.SimulatedLatency,
        };
        var factory = CreateSessionFactory(environment, power, thermal,
            command.Mode == LaunchMode.Development ? development : null);
        switch (command.Mode)
        {
            case LaunchMode.ScreenSaver:
                new FullScreenHost(factory, accessibility, power, Shutdown).Start();
                break;
            case LaunchMode.Preview:
                new PreviewHost(command.Window, factory, accessibility, power, Shutdown).Start();
                break;
            case LaunchMode.Development:
                new DevelopmentHost(development, factory, accessibility, power,
                    owner => ShowOptions(environment, owner, () => { }), Shutdown).Start();
                break;
        }
    }

    // ===== COMPOSITION ROOT: plug the real implementations in here =====

    /// <summary>
    /// Returns the factory for playback sessions. A session takes its policy from
    /// <c>PlaybackRuntimePolicy.Resolve(power.BatterySaver, thermal.State)</c> and follows
    /// <c>power.BatterySaverChanged</c> and <c>thermal.Changed</c> (raised off the UI thread).
    /// <paramref name="development"/> is null outside /w.
    /// </summary>
    private PlaybackSessionFactory CreateSessionFactory(MontageEnvironment environment, PowerMonitor power,
        ThermalMonitor thermal, DevelopmentOptions? development) =>
        Keep(new PlaybackServices(environment, power, thermal, development)).CreateSession;

    /// <summary>
    /// Shows Options, owned by <paramref name="owner"/> if not zero, and calls
    /// <paramref name="closed"/> when it closes.
    /// </summary>
    private static void ShowOptions(MontageEnvironment environment, nint owner, Action closed) =>
        OptionsHost.Show(environment, owner, closed);

    // ===== end of composition root =====

    private T Keep<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    private static Installer CreateInstaller() => new(InstallPaths.ForCurrentUser(), new WindowsInstallerFiles(),
        new WindowsInstallerRegistry(), new WindowsInstallerShell());

    // An executable beside its libraries; copying it alone would not run.
    private static bool IsDevelopmentBuild => File.Exists(Path.Combine(AppContext.BaseDirectory, "Montage.dll"));

    private void Install(MontageEnvironment environment)
    {
        try
        {
            if (IsDevelopmentBuild)
                throw new InvalidOperationException("Install with the published setup file, not a development build.");
            var installed = InstallPaths.ForCurrentUser().Target;
            var window = new SetupWindow(CreateInstaller(), Environment.ProcessPath!, environment.Version,
                emulatedOnArm: RuntimeInformation.ProcessArchitecture == Architecture.X64
                    && RuntimeInformation.OSArchitecture == Architecture.Arm64,
                askToClose: AskToCloseMontage,
                openOptions: () => Process.Start(new ProcessStartInfo(installed, "/c") { UseShellExecute = false })?.Dispose(),
                failed: _log!.Failure);
            window.Closed += (_, _) => Shutdown(window.Installed ? 0 : 1);
            window.Show();
        }
        catch (Exception error)
        {
            _log?.Failure("install.failed", error);
            MessageBox.Show("Montage could not be installed.\n\n" + error.Message, "Montage",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static bool AskToCloseMontage(Window? owner)
    {
        const string question =
            "Montage is running. Close Montage Options and the Screen Saver Settings window, then choose OK to try again.";
        var answer = owner is null
            ? MessageBox.Show(question, "Montage", MessageBoxButton.OKCancel, MessageBoxImage.Warning)
            : MessageBox.Show(owner, question, "Montage", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        return answer == MessageBoxResult.OK;
    }

    private void Uninstall()
    {
        try
        {
            var installer = CreateInstaller();
            var result = installer.Uninstall(Environment.ProcessPath!, () => AskToCloseMontage(null));
            if (result == UninstallResult.Cancelled)
            {
                Shutdown(1);
                return;
            }
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                WindowsEnvironment.ProductionModule);
            MessageBox.Show("Montage has been uninstalled.\n\n"
                + $"Your settings and saved artwork remain in {data}.\n"
                + $"Your sign-in tokens remain in Windows Credential Manager, under names beginning "
                + $"\"{WindowsEnvironment.ProductionModule}/\".", "Montage");
            // Last, so that the helper's wait starts as this process ends.
            if (result == UninstallResult.RemoveSelfNext) installer.RemoveSelf();
            Shutdown();
        }
        catch (Exception error)
        {
            _log?.Failure("uninstall.failed", error);
            MessageBox.Show("Montage could not be uninstalled.\n\n" + error.Message, "Montage",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Never leave a black window over the desktop: log, hide everything and exit.</summary>
    private void Fail(Exception error)
    {
        _log?.Failure("unhandled", error);
        try
        {
            foreach (Window window in Windows) window.Hide();
        }
        finally
        {
            // Ends the preview's child window too, without running more of a broken program.
            Environment.Exit(1);
        }
    }
}
