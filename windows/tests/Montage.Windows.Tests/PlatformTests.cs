using Montage.Core.Playback;
using Montage.Windows.Hosting;
using Montage.Windows.Platform;
using Xunit;

namespace Montage.Windows.Tests;

public class CommandLineTests
{
    private static CommandLine Parse(params string[] args) => CommandLine.Parse(args);

    [Theory]
    [InlineData("/s", LaunchMode.ScreenSaver)]
    [InlineData("-S", LaunchMode.ScreenSaver)]
    [InlineData("/c", LaunchMode.Options)]
    [InlineData("/install", LaunchMode.Install)]
    [InlineData("-UNINSTALL", LaunchMode.Uninstall)]
    [InlineData("/w", LaunchMode.Development)]
    [InlineData("/x", LaunchMode.Options)]
    [InlineData("s", LaunchMode.Options)]
    [InlineData("", LaunchMode.Options)]
    public void RecognizesEachMode(string argument, LaunchMode mode) => Assert.Equal(mode, Parse(argument).Mode);

    [Fact]
    public void NoArgumentsOpensOptions() => Assert.Equal(new CommandLine(LaunchMode.Options), Parse());

    [Fact]
    public void ReadsTheWindowHandleInBothForms()
    {
        Assert.Equal(new CommandLine(LaunchMode.Preview, 1234), Parse("/p", "1234"));
        Assert.Equal(new CommandLine(LaunchMode.Preview, 1234), Parse("/P:1234"));
        Assert.Equal(new CommandLine(LaunchMode.Options, 99), Parse("/c:99"));
        Assert.Equal(new CommandLine(LaunchMode.Options, 99), Parse("-c", "99"));
    }

    [Theory]
    [InlineData("/p")]
    [InlineData("/p:0")]
    [InlineData("/p:abc")]
    public void APreviewWithoutAWindowOpensOptions(string argument) => Assert.Equal(LaunchMode.Options, Parse(argument).Mode);

    [Theory]
    [InlineData(0, @"C:\Downloads\Montage-Setup-0.0.1-x64.exe", false, true)]
    [InlineData(0, @"C:\Downloads\renamed (1).EXE", false, true)]
    [InlineData(0, @"C:\Programs\Montage\Montage.scr", false, false)]
    [InlineData(0, @"C:\repo\bin\Montage.exe", true, false)]
    [InlineData(1, @"C:\Downloads\Montage-Setup-0.0.1-x64.exe", false, false)]
    public void OnlyADownloadedExeWithoutArgumentsOpensSetup(int arguments, string path, bool development, bool setup) =>
        Assert.Equal(setup, CommandLine.OpensSetup(arguments, path, development));

    [Fact]
    public void ReadsDevelopmentSwitches()
    {
        Assert.Equal(new CommandLine(LaunchMode.Development, UseInstalledSettings: true, SimulateOffline: true,
                SimulatedLatency: 0.5),
            Parse("/w", "--use-installed-settings", "--Simulate-Offline", "--simulated-latency", "0.5"));
        Assert.Equal(3, Parse("/w", "--simulated-latency", "60").SimulatedLatency);
        Assert.Equal(0, Parse("/w", "--simulated-latency", "soon").SimulatedLatency);
        Assert.Equal(LaunchMode.Options, Parse("/w", "--bogus").Mode);
    }

    [Fact]
    public void RecognizesItsOwnStartMenuShortcut()
    {
        Assert.True(LaunchSource.IsOptionsShortcut(@"C:\Users\a\Programs\Montage Options.lnk"));
        Assert.False(LaunchSource.IsOptionsShortcut(@"C:\Users\a\Programs\Other.lnk"));
        Assert.False(LaunchSource.IsOptionsShortcut((string?)null));
    }
}

public class PlatformTests
{
    [Theory]
    [InlineData(100, ThermalState.Nominal)]
    [InlineData(99, ThermalState.Fair)]
    [InlineData(75, ThermalState.Fair)]
    [InlineData(74, ThermalState.Serious)]
    [InlineData(40, ThermalState.Serious)]
    [InlineData(39, ThermalState.Critical)]
    [InlineData(1, ThermalState.Critical)]
    [InlineData(0, ThermalState.Nominal)]
    [InlineData(-5, ThermalState.Nominal)]
    [InlineData(250, ThermalState.Nominal)]
    [InlineData(double.NaN, ThermalState.Nominal)]
    public void MapsThePassiveLimit(double percentage, ThermalState state) =>
        Assert.Equal(state, ThermalMonitor.FromPassiveLimits([percentage]));

    [Fact]
    public void TheWorstZoneWinsAndNoZonesAreNominal()
    {
        Assert.Equal(ThermalState.Serious, ThermalMonitor.FromPassiveLimits([100, 50, 0, 80]));
        Assert.Equal(ThermalState.Nominal, ThermalMonitor.FromPassiveLimits([]));
    }

    [Fact]
    public void AsleepWhileEitherTheDisplayIsOffOrThePcIsSuspended()
    {
        var state = new SleepState { DisplayOff = true, Suspended = true };
        state.Suspended = false;
        Assert.True(state.Asleep);
        state.DisplayOff = false;
        Assert.False(state.Asleep);
    }

    [Fact]
    public void NeitherSaverIsNotSavingAndReportsNoChange()
    {
        var state = new EnergyState();
        Assert.False(state.ReportBatterySaver(false));
        Assert.False(state.ReportEnergySaver(4, 0));
        Assert.False(state.Saving);
    }

    [Fact]
    public void TheBatterySaverFlagAloneSaves()
    {
        var state = new EnergyState();
        Assert.True(state.ReportBatterySaver(true));
        Assert.True(state.Saving);
    }

    [Theory]
    [InlineData(1)] // standard, which can be on while plugged in
    [InlineData(2)] // high savings
    public void EnergySaverSavesWithoutTheBatterySaverFlag(int status)
    {
        var state = new EnergyState();
        Assert.True(state.ReportEnergySaver(4, status));
        Assert.True(state.Saving);
        Assert.True(state.ReportEnergySaver(4, 0));
        Assert.False(state.ReportEnergySaver(4, 0));
        Assert.False(state.Saving);
    }

    [Fact]
    public void BothSaversChangeTheCombinationOnceEachWay()
    {
        var state = new EnergyState();
        Assert.True(state.ReportBatterySaver(true));
        Assert.False(state.ReportEnergySaver(4, 1));
        Assert.False(state.ReportBatterySaver(false));
        Assert.True(state.Saving);
        Assert.True(state.ReportEnergySaver(4, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void AnEnergySaverReportThatIsTooShortIsIgnored(int length)
    {
        var state = new EnergyState();
        Assert.False(state.ReportEnergySaver(length, 2));
        Assert.False(state.Saving);
        state.ReportEnergySaver(4, 1);
        Assert.False(state.ReportEnergySaver(length, 0));
        Assert.True(state.Saving);
    }

    [Fact]
    public void PointerMustMoveMoreThanTenPixelsFromWhereItWasFirstSeen()
    {
        var gate = new PointerMovementGate();
        Assert.False(gate.Moved(100, 100));
        Assert.False(gate.Moved(110, 100));
        Assert.False(gate.Moved(106, 108));
        Assert.True(gate.Moved(108, 108));
        gate.Reset();
        Assert.False(gate.Moved(500, 500));
    }

    [Fact]
    public void FindsMonitorsWithThePrimaryAtTheOrigin()
    {
        var monitors = Monitors.All();
        Assert.NotEmpty(monitors);
        Assert.Equal((0, 0), (monitors[0].Left, monitors[0].Top));
    }

    [Fact]
    public void SystemMonitorsStartAndStop() => Sta.Run(() =>
    {
        using var power = new PowerMonitor();
        using var accessibility = new AccessibilitySettings();
        using var thermal = new ThermalMonitor();
        Assert.False(power.DisplaysAsleep);
    });

    [Fact]
    public void EnvironmentSeparatesDevelopmentData()
    {
        var production = WindowsEnvironment.Create(development: false);
        var development = WindowsEnvironment.Create(development: true);
        Assert.Equal("Montage", production.Module);
        Assert.Equal("Montage.Development", development.Module);
        Assert.EndsWith(@"\Montage", production.DataDirectory);
        Assert.EndsWith(@"\Montage.Development", development.CacheDirectory);
        Assert.Matches(@"^\d+\.\d+\.\d+$", production.Version);
        Assert.StartsWith("Windows 1", production.OsDescription);
    }

    [Fact]
    public void LogHoldsOnlyNamesAndNumbersAndRollsWithOneBackup()
    {
        using var temp = new TempDirectory();
        var log = new MontageLog(temp.Path, maximumBytes: 100);
        log.Write("run.started http://server/?t=x\n", 5);
        var path = Path.Combine(temp.Path, "logs", "montage.log");
        Assert.EndsWith(" run.startedhttpservertx 5\n", File.ReadAllText(path));
        for (var i = 0; i < 20; i++) log.Write("tick", i);
        Assert.True(new FileInfo(path).Length < 200);
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
    }

    [Fact]
    public async Task LogKeepsEveryLineFromConcurrentWriters()
    {
        using var temp = new TempDirectory();
        // Separate instances share no lock, as separate processes do not.
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            var log = new MontageLog(temp.Path);
            for (var i = 0; i < 100; i++) log.Write("tick", i);
        })));
        var lines = File.ReadAllLines(Path.Combine(temp.Path, "logs", "montage.log"));
        Assert.Equal(200, lines.Length);
        Assert.All(lines, line => Assert.Contains(" tick ", line));
    }

    [Fact]
    public void LogNeverThrows()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.File("logs"), "a file where the folder should be");
        new MontageLog(temp.Path).Write("event");
    }
}
