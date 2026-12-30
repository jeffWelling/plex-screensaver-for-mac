using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Montage.Windows.Installation;
using Xunit;

namespace Montage.Windows.Tests;

[Collection(ThemedWindows.Name)]
public class SetupWindowTests
{
    private const string Source = "Montage-Setup.exe";

    private sealed class Fake
    {
        public InstallPaths Paths { get; } = new(Path.Combine("local", "Montage"), Path.Combine("menu", "Montage Options.lnk"));
        public InstallerTests.Files Files { get; } = new();
        public InstallerTests.Registry Registry { get; } = new();
        public InstallerTests.Shell Shell { get; } = new();
        public Installer Installer => new(Paths, Files, Registry, Shell);
        public bool CloseAnswer { get; set; }
        public int Asked { get; private set; }
        public int Opened { get; private set; }
        public Exception? OpenFailure { get; set; }
        public List<string> Failures { get; } = [];

        public Fake() => Files.Contents[Source] = "new";

        public void AlreadyInstalled(string? version = "1.0.0", bool selected = true)
        {
            Files.Contents[Source] = "old";
            Assert.True(Installer.Install(Source, version ?? "1.0.0", selected, () => false));
            if (version is null) Registry.DeleteKey(Installer.UninstallKey);
            Files.Contents[Source] = "new";
        }

        public SetupWindow Window(bool emulatedOnArm = false)
        {
            var window = new SetupWindow(Installer, Source, "2.0.0", emulatedOnArm,
                _ =>
                {
                    Asked++;
                    return CloseAnswer;
                },
                () =>
                {
                    if (OpenFailure is not null) throw OpenFailure;
                    Opened++;
                },
                (name, _) => Failures.Add(name));
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            return window;
        }
    }

    private static void Run(Func<Fake, Task> body) => Sta.Run(() => body(new Fake()), TimeSpan.FromMinutes(3));

    private static async Task Settle(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            await Sta.Drain();
            window.UpdateLayout();
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 60_000;
        while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    private static async Task<SetupWindow> Open(Fake fake, bool emulatedOnArm = false)
    {
        var window = fake.Window(emulatedOnArm);
        window.Show();
        await Settle(window);
        return window;
    }

    // Through UI Automation, as a screen reader presses it; the click arrives on the dispatcher.
    private static async Task Press(SetupWindow window, Button button)
    {
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
        await Settle(window);
    }

    private static async Task GoToChoices(SetupWindow window)
    {
        await Press(window, window.NextButton);
        await Press(window, window.NextButton);
        Assert.Equal(SetupPage.Choices, window.Current);
    }

    private static async Task Install(SetupWindow window, SetupPage result = SetupPage.Finished)
    {
        await Press(window, window.NextButton);
        await Until(() => window.Current == result);
        await Settle(window);
    }

    private static IEnumerable<T> Shown<T>(SetupWindow window) where T : DependencyObject =>
        OptionsWindowTests.Descendants<T>(window.Root);

    private static string Words(SetupWindow window) =>
        string.Join('\n', Shown<TextBlock>(window).Where(t => t.IsVisible).Select(t => t.Text));

    private static CheckBox Box(SetupWindow window) => Assert.Single(Shown<CheckBox>(window));

    private static void Toggle(CheckBox box) =>
        ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)).Toggle();

    private static string Label(Button button) => ((AccessText)button.Content).Text;

    // What each control on the page answers to, which must differ.
    private static void AssertAccessKeysDiffer(SetupWindow window)
    {
        var keys = new[] { window.BackButton, window.NextButton, window.CancelButton }
            .Where(b => b.IsVisible).Select(Label)
            .Concat(Shown<CheckBox>(window).Select(box => (string)box.Content))
            .Select(label => char.ToUpperInvariant(label[label.IndexOf('_', StringComparison.Ordinal) + 1]))
            .ToList();
        Assert.Equal(keys.Distinct(), keys);
    }

    [Fact]
    public void PagesGoForwardAndBackWithTheirOwnButtons() => Run(async fake =>
    {
        var window = await Open(fake);
        void Expect(SetupPage page, string heading, string next, bool back)
        {
            Assert.Equal(page, window.Current);
            Assert.Equal(heading, window.Heading);
            Assert.Equal(next, Label(window.NextButton));
            Assert.Equal(back, window.BackButton.IsEnabled);
            AssertAccessKeysDiffer(window);
        }

        Expect(SetupPage.Welcome, "Welcome to Montage Setup", "_Next", false);
        await Press(window, window.NextButton);
        Expect(SetupPage.Licence, "Licence", "_Next", true);
        var licence = Assert.Single(Shown<TextBox>(window));
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", licence.Text);
        Assert.True(licence.IsReadOnly && licence.Focusable);
        await Press(window, window.NextButton);
        Expect(SetupPage.Choices, "Choose how Montage is set up", "_Install", true);
        Assert.Contains("Installs to " + fake.Paths.InstallDirectory, Words(window));
        await Press(window, window.BackButton);
        Expect(SetupPage.Licence, "Licence", "_Next", true);
        await Press(window, window.BackButton);
        Expect(SetupPage.Welcome, "Welcome to Montage Setup", "_Next", false);
        await GoToChoices(window);
        await Install(window);
        Expect(SetupPage.Finished, "Montage is installed", "_Finish", false);
        Assert.False(window.BackButton.IsVisible);
        Assert.False(window.CancelButton.IsVisible);
        window.Close();
    });

    [Theory]
    [InlineData(false, null, "This installs Montage 2.0.0 for your Windows account.")]
    [InlineData(true, "1.0.0", "This replaces Montage 1.0.0 with 2.0.0.")]
    [InlineData(true, "2.0.0", "Montage 2.0.0 is already installed.")]
    [InlineData(true, null, "This replaces the copy of Montage already installed with 2.0.0.")]
    public void WelcomeSaysWhatWillChange(bool installed, string? version, string text) => Run(async fake =>
    {
        if (installed) fake.AlreadyInstalled(version);
        var window = await Open(fake);
        Assert.Contains(text, Words(window));
        Assert.DoesNotContain("Arm processor", Words(window));
        window.Close();
    });

    [Fact]
    public void WelcomeSuggestsTheArmFileOnAnArmPc() => Run(async fake =>
    {
        var window = await Open(fake, emulatedOnArm: true);
        Assert.Contains("the arm64 setup file suits it better", Words(window));
        window.Close();
    });

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void TheBoxesStartFromWhatIsInstalled(bool installed, bool selected, bool ticked) => Run(async fake =>
    {
        if (installed) fake.AlreadyInstalled(selected: selected);
        var window = await Open(fake);
        await GoToChoices(window);
        Assert.Equal(ticked, Box(window).IsChecked);
        await Install(window);
        Assert.Equal(!installed, Box(window).IsChecked);
        window.Close();
    });

    [Fact]
    public void ABoxClearedThroughUiAutomationIsHonoured() => Run(async fake =>
    {
        var window = await Open(fake);
        await GoToChoices(window);
        Toggle(Box(window));
        await Press(window, window.BackButton);
        await Press(window, window.NextButton);
        Assert.False(Box(window).IsChecked);
        await Install(window);
        Assert.True(window.Installed);
        Assert.Equal("new", fake.Files.Contents[fake.Paths.Target]);
        Assert.False(fake.Installer.IsSelected);
        Assert.Contains("Montage is not your current screensaver.", Words(window));

        Toggle(Box(window));
        await Press(window, window.NextButton);
        Assert.False(window.IsVisible);
        Assert.Equal(0, fake.Opened);
    });

    [Fact]
    public void FinishOpensOptionsWhenTicked() => Run(async fake =>
    {
        var window = await Open(fake);
        await GoToChoices(window);
        await Install(window);
        Assert.True(fake.Installer.IsSelected);
        Assert.Contains("Montage starts when your PC has been idle", Words(window));
        await Press(window, window.NextButton);
        Assert.False(window.IsVisible);
        Assert.Equal(1, fake.Opened);
    });

    [Fact]
    public void AFailureToOpenOptionsIsShown() => Run(async fake =>
    {
        fake.OpenFailure = new InvalidOperationException("No such program.");
        var window = await Open(fake);
        await GoToChoices(window);
        await Install(window);
        await Press(window, window.NextButton);
        Assert.True(window.IsVisible);
        Assert.Contains("Montage Options could not be opened. No such program.", Words(window));
        Assert.Equal(["setup.options.failed"], fake.Failures);
        await Press(window, window.NextButton);
        Assert.False(window.IsVisible);
        Assert.True(window.Installed);
    });

    [Fact]
    public void AFailedInstallShowsWhyAndCanBeRetried() => Run(async fake =>
    {
        fake.AlreadyInstalled();
        fake.Files.InUse.Add(fake.Paths.Target);
        var window = await Open(fake);
        await GoToChoices(window);
        await Install(window, SetupPage.Failed);
        Assert.Equal("Montage was not installed", window.Heading);
        Assert.Contains("could not be replaced", Words(window));
        Assert.Empty(Shown<ProgressBar>(window));
        Assert.False(window.NextButton.IsVisible);
        Assert.Equal("_Close", Label(window.CancelButton));
        Assert.Equal(["install.failed"], fake.Failures);
        Assert.False(window.Installed);
        AssertAccessKeysDiffer(window);

        fake.Files.InUse.Clear();
        await Press(window, window.BackButton);
        Assert.Equal(SetupPage.Choices, window.Current);
        Assert.Equal("_Cancel", Label(window.CancelButton));
        await Install(window);
        Assert.True(window.Installed);
        window.Close();
    });

    [Fact]
    public void DecliningToCloseMontageReturnsToChoices() => Run(async fake =>
    {
        fake.Shell.Running.Add(fake.Paths.Target);
        var window = await Open(fake);
        await GoToChoices(window);
        await Press(window, window.NextButton);
        await Until(() => fake.Asked == 1 && window.Current == SetupPage.Choices);
        Assert.False(fake.Files.Exists(fake.Paths.Target));
        Assert.Empty(fake.Registry.Values);
        Assert.False(window.Installed);
        window.Close();
    });

    [Fact]
    public void TheWindowCannotBeClosedDuringInstallation() => Run(async fake =>
    {
        using var release = new ManualResetEventSlim();
        fake.Shell.Shortcutting = () => release.Wait(TimeSpan.FromMinutes(1));
        var window = await Open(fake);
        await GoToChoices(window);
        await Press(window, window.NextButton);
        Assert.Equal(SetupPage.Installing, window.Current);
        Assert.False(window.BackButton.IsEnabled || window.NextButton.IsEnabled || window.CancelButton.IsEnabled);
        window.Close();
        await Settle(window);
        Assert.True(window.IsVisible);
        release.Set();
        await Until(() => window.Current == SetupPage.Finished);
        window.Close();
        Assert.False(window.IsVisible);
    });

    [RenderTheory]
    [InlineData("light", 1)]
    [InlineData("light", 2)]
    [InlineData("dark", 1)]
    [InlineData("dark", 2)]
    public void RendersAPictureOfEachPage(string theme, int scale) => Run(async fake =>
    {
        var directory = Environment.GetEnvironmentVariable("MONTAGE_RENDER_DIR")!;
        Directory.CreateDirectory(directory);
        var window = fake.Window();
#pragma warning disable WPF0001
        window.ThemeMode = theme == "light" ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
        window.Show();
        async Task Picture()
        {
            await Settle(window);
            var page = window.Current.ToString().ToLowerInvariant();
            OptionsWindowTests.Save(window.Root, Path.Combine(directory, $"setup-{page}-{theme}-{scale * 100}.png"), scale);
        }

        await Picture();
        await Press(window, window.NextButton);
        await Picture();
        await Press(window, window.NextButton);
        await Picture();

        using var release = new ManualResetEventSlim();
        fake.Shell.Shortcutting = () => release.Wait(TimeSpan.FromMinutes(1));
        await Press(window, window.NextButton);
        await Picture();
        release.Set();
        await Until(() => window.Current == SetupPage.Finished);
        await Picture();

        fake.Shell.Shortcutting = () => throw new IOException(
            $"{fake.Paths.Target} could not be replaced, so it was left as it was. Close anything that is using it, then try again.");
        var failing = fake.Window();
#pragma warning disable WPF0001
        failing.ThemeMode = window.ThemeMode;
#pragma warning restore WPF0001
        window.Close();
        window = failing;
        window.Show();
        await GoToChoices(window);
        await Install(window, SetupPage.Failed);
        await Picture();
        window.Close();
    });
}
