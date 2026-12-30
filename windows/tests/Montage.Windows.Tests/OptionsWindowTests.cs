using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Montage.Core.Imaging;
using Montage.Core.Jellyfin;
using Montage.Core.Models;
using Montage.Core.Options;
using Montage.Core.Playback;
using Montage.Core.Plex;
using Montage.Core.Settings;
using Montage.Windows.Hosting;
using Montage.Windows.Imaging;
using Montage.Windows.Options;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;
using Xunit;

namespace Montage.Windows.Tests;

public sealed class RenderTheoryAttribute : TheoryAttribute
{
    public RenderTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MONTAGE_RENDER_DIR")))
            Skip = "Set MONTAGE_RENDER_DIR to write pictures of the Options window.";
    }
}

/// <summary>Tests that show Fluent-themed windows run one at a time: the theme is shared by the process.</summary>
internal static class ThemedWindows
{
    public const string Name = "Themed windows";
}

[Collection(ThemedWindows.Name)]
public class OptionsWindowTests
{
    private sealed class Fake : IOptionsServices, IOptionsCredentials, IOfflineArtworkPreparing, IOptionsPlatform,
        IAccessibilityState, IDisposable
    {
        private readonly TempDirectory _directory = new();
        private readonly MontageEnvironment _environment;
        public SettingsStore Settings { get; }
        public List<Session> Sessions { get; } = [];
        public OptionsViewModel? Model { get; private set; }

        public Fake()
        {
            Settings = new SettingsStore(_directory.Path);
            _environment = new("Montage.Tests", _directory.Path, _directory.Path, "1.2.3", "45", "Windows 11 (test)");
        }

        public bool Saved => File.Exists(_directory.File("settings.json"));

        public Exception? PreviewCreationFailure { get; set; }
        public Exception? PreviewStartFailure { get; set; }

        public OptionsWindow Window(nint owner = 0)
        {
            Model = new OptionsViewModel(Settings, _environment, this, this, this,
                new DiskCacheCoordinator(new WicArtworkCodec(), _directory.Path), this, () => { },
                restoreCredentials: false);
            var window = new OptionsWindow(Model, this, this, _environment,
                (surface, _, _) =>
                {
                    if (PreviewCreationFailure is not null) throw PreviewCreationFailure;
                    Sessions.Add(new Session(surface) { StartFailure = PreviewStartFailure });
                    return Sessions[^1];
                }, owner);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            return window;
        }

        public static PlexServer Server { get; } = new("Living Room", "https://media.example:32400", "token", false, "id",
            [new("https://media.example:32400", false, "https"), new("http://192.168.1.20:32400", true, "http")]);

        public void Dispose() => _directory.Dispose();

        public Task<string> PlexSignInAsync(Func<string, Task> status, CancellationToken ct) => Task.FromResult("account");
        public Task<string> PlexAccountIdAsync(string token, CancellationToken ct) => Task.FromResult("42");
        public Task<IReadOnlyList<PlexServer>> PlexServersAsync(string token, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PlexServer>>([Server]);
        public Task<IReadOnlyList<MediaLibrary>> LibrariesAsync(ConnectionSnapshot connection, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MediaLibrary>>(
                [new("1", "Films", "movie"), new("2", "Television_Shows", "show"), new("3", "Documentaries", "movie")]);
        public Task<JellyfinAuthResult> JellyfinSignInAsync(string serverUrl, string username, string password,
            CancellationToken ct) => Task.FromResult(new JellyfinAuthResult("token", "user"));
        public Task<MediaFilterOptions> FilterOptionsAsync(ConnectionSnapshot connection,
            IReadOnlyCollection<string> libraryIds, CancellationToken ct) =>
            Task.FromResult(new MediaFilterOptions(["Comedy", "Drama"], ["Classics"]));

        public Task<string> ReadAsync(string key, CancellationToken ct) => Task.FromResult("");
        public Task SaveAsync(string key, string value) => Task.CompletedTask;
        public Task ClearAsync(string key) => Task.CompletedTask;

        public Task<OfflineArtworkReadiness> ReadinessAsync(ConnectionSnapshot connection, SaverSettings settings,
            int width, int height, CancellationToken ct) =>
            Task.FromResult(new OfflineArtworkReadiness(120, DateTimeOffset.UtcNow.AddHours(-3)));
        public Task<OfflineArtworkPreparationResult> PrepareAsync(ConnectionSnapshot connection, SaverSettings settings,
            int width, int height, bool refreshExisting, Func<OfflineArtworkProgress, Task> progress,
            CancellationToken ct) => Task.FromResult(new OfflineArtworkPreparationResult(1, 1, 0, false));

        public void OpenUrl(Uri url) { }
        public void CopyText(string text) { }
        public Task<string?> PickFolderAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public IReadOnlyList<ConnectedDisplay> Displays { get; set; } = [new(2560, 1440, 1.5)];
        public ThermalState ThermalState => ThermalState.Nominal;
        public event Action? DisplaySlept;
        public event Action? ThermalStateChanged { add { } remove { } }
        public void Sleep() => DisplaySlept?.Invoke();

        public bool ReduceMotion => false;
        public bool ReduceTransparency => false;
        public bool HighContrast => false;
        public event Action? Changed { add { } remove { } }
    }

    private sealed class Session(MontageSurfaceView surface) : IPlaybackSession
    {
        public MontageSurfaceView Surface => surface;
        public int Resizes { get; private set; }
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? StartFailure { get; init; }
        public void Start()
        {
            if (StartFailure is not null) throw StartFailure;
            Started = true;
        }
        public void Stop() => Stopped = true;
        public void SurfaceResized() => Resizes++;
        public void DisplaysDidSleep() { }
        public void DisplaysDidWake() { }
        public void Dispose() => Disposed = true;
    }

    private static void Run(Func<Fake, Task> body) => Sta.Run(async () =>
    {
        using var fake = new Fake();
        await body(fake);
    });

    private static async Task Settle(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            await Sta.Drain();
            window.UpdateLayout();
        }
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static async Task ExpandAll(Window window)
    {
        foreach (var expander in Descendants<Expander>(window).ToList()) expander.IsExpanded = true;
        await Settle(window);
    }

    // A part of a control's template is announced with the control's name.
    private static string NameOf(Control control)
    {
        var name = UIElementAutomationPeer.CreatePeerForElement(control)?.GetName();
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return control.TemplatedParent is Control parent ? NameOf(parent) : "";
    }

    private static void AssertEveryFocusableControlIsNamed(Window window)
    {
        var focusable = Descendants<Control>(window)
            .Where(c => c.Focusable && c.IsTabStop && c.IsVisible).ToList();
        Assert.NotEmpty(focusable);
        var unnamed = focusable.Where(c => NameOf(c).Length == 0)
            .Select(c => $"{c.GetType().Name} in {c.TemplatedParent?.GetType().Name ?? "window"}");
        Assert.Empty(unnamed);
    }

    private static T Named<T>(Window window, string name) where T : Control =>
        Assert.Single(Descendants<T>(window), c => c.TemplatedParent is null && NameOf(c) == name);

    private static TProvider Pattern<TProvider>(UIElement element, PatternInterface pattern) =>
        Assert.IsAssignableFrom<TProvider>(UIElementAutomationPeer.CreatePeerForElement(element).GetPattern(pattern));

    [Fact]
    public void EveryFocusableControlHasAnAccessibleName() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        var model = fake.Model!;
        async Task Check()
        {
            await Settle(window);
            await ExpandAll(window);
            AssertEveryFocusableControlIsNamed(window);
        }

        await Check(); // signed out of Plex
        model.SignInWithPlex(); // one server with two addresses to choose from
        await Check();
        model.SelectServer(Fake.Server);
        await Check();
        model.ProviderType = ProviderType.Jellyfin;
        await Check();
        model.ProviderType = ProviderType.Local;
        await Check();
        window.Close();
    });

    [Fact]
    public void TitleBarCloseBehavesAsCancel() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        await Settle(window);
        fake.Model!.SelectServer(Fake.Server);
        fake.Model.GridRows = 9;
        fake.Model.ShowArtworkPreview();
        await Settle(window);
        window.Close();
        await Settle(window);
        Assert.False(fake.Saved);
        Assert.False(fake.Model.IsPreviewing);
        Assert.False(fake.Model.IsApplying);
        var session = Assert.Single(fake.Sessions);
        Assert.True(session.Stopped && session.Disposed);

        var reopened = fake.Window();
        Assert.Equal(3, fake.Model!.GridRows);
        reopened.Close();
    });

    [Fact]
    public void PreviewRunsOnlyWhileShownAndStopsWhenDisplaysSleep() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        fake.Model!.SelectServer(Fake.Server);
        await Settle(window);
        Assert.Empty(fake.Sessions);
        fake.Model.ShowArtworkPreview();
        await Settle(window);
        Assert.True(Assert.Single(fake.Sessions).Started);
        fake.Sleep();
        await Settle(window);
        Assert.True(fake.Sessions[0].Stopped && fake.Sessions[0].Disposed);
        window.Close();
    });

    [Fact]
    public void ColumnsCollapseInANarrowWindowAndTheStageKeepsItsMinimum() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        window.Width = 1000;
        await Settle(window);
        Assert.False(window.SingleColumn);
        window.Width = 700;
        window.Height = 560;
        await Settle(window);
        Assert.True(window.SingleColumn);
        Assert.Equal(Math.Max(200, Math.Round(window.Root.ActualHeight * 0.4)), window.StageHeight);
        window.Close();
    });

    private static Rect SurfaceOnStage(OptionsWindow window, FrameworkElement surface) =>
        surface.TransformToAncestor(window.Stage).TransformBounds(new Rect(surface.RenderSize));

    private static void AssertFitted(OptionsWindow window, FrameworkElement surface, ConnectedDisplay display)
    {
        var rect = SurfaceOnStage(window, surface);
        var stage = window.Stage.RenderSize;
        var scale = Math.Min(stage.Width / display.PixelWidth, stage.Height / display.PixelHeight);
        Assert.Equal(display.PixelWidth * scale, rect.Width, 6);
        Assert.Equal(display.PixelHeight * scale, rect.Height, 6);
        // Centred to within the pixel its corner is rounded to.
        Assert.InRange(rect.X - (stage.Width - rect.Width) / 2, -1, 1);
        Assert.InRange(rect.Y - (stage.Height - rect.Height) / 2, -1, 1);
    }

    [Theory]
    [InlineData(1000, 2560, 1440)]
    [InlineData(700, 2560, 1440)]
    [InlineData(1000, 1600, 1200)]
    [InlineData(700, 1600, 1200)]
    [InlineData(1000, 1080, 1920)]
    [InlineData(700, 1080, 1920)]
    public void ThePreviewHasTheDisplaysShapeAndColumns(int width, int displayWidth, int displayHeight) =>
        Run(async fake =>
        {
            var display = new ConnectedDisplay(displayWidth, displayHeight, 1);
            fake.Displays = [display];
            var window = fake.Window();
            window.Width = width;
            window.Height = 820;
            window.Show();
            var model = fake.Model!;
            model.SelectServer(Fake.Server);
            model.ApplyPreset(PresentationPreset.PosterWall);
            model.GridAutoColumns = true;
            model.ShowArtworkPreview();
            await Settle(window);
            AssertFitted(window, fake.Sessions[^1].Surface, display);

            foreach (var source in new[] { ImageSourceType.Posters, ImageSourceType.Fanart })
                for (var rows = 1; rows <= 10; rows++)
                {
                    model.ImageSource = source;
                    model.GridRows = rows;
                    await Settle(window);
                    var surface = fake.Sessions[^1].Surface;
                    // What playback computes for a surface of this size.
                    Assert.Equal(window.Diagram.Columns, GridLayout.AutoColumns(surface.ActualWidth,
                        surface.ActualHeight, rows, source == ImageSourceType.Posters ? 2.0 / 3.0 : 16.0 / 9.0));
                }
            window.Close();
        });

    [Fact]
    public void ThePreviewFollowsTheWindowAndTheDisplayAndReportsEachChangeOnce() => Run(async fake =>
    {
        var window = fake.Window();
        window.Height = 820;
        window.Show();
        fake.Model!.SelectServer(Fake.Server);
        fake.Model.ShowArtworkPreview();
        await Settle(window);
        var session = Assert.Single(fake.Sessions);

        var before = session.Resizes;
        window.Height = 640;
        await Settle(window);
        AssertFitted(window, session.Surface, fake.Displays[0]);
        Assert.Equal(before + 1, session.Resizes);

        fake.Displays = [new(1080, 1920, 1)];
        SendMessageW(new WindowInteropHelper(window).Handle, 0x007E, 0, 0); // WM_DISPLAYCHANGE
        await Settle(window);
        AssertFitted(window, session.Surface, fake.Displays[0]);
        Assert.Equal(before + 2, session.Resizes);
        window.Close();
    });

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    [Fact]
    public void AnExpanderIsFocusedOnlyThroughItsHeader() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        fake.Model!.SelectServer(Fake.Server);
        await Settle(window);
        var expanders = Descendants<Expander>(window).Where(e => e.IsVisible).ToList();
        Assert.NotEmpty(expanders);
        Assert.All(expanders, e => Assert.False(UIElementAutomationPeer.CreatePeerForElement(e).IsKeyboardFocusable()));
        window.Close();
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APreviewThatFailsIsTurnedOffAndSaidSoWithoutLosingTheDraft(bool creating) => Run(async fake =>
    {
        var failure = new InvalidOperationException("preview");
        if (creating) fake.PreviewCreationFailure = failure;
        else fake.PreviewStartFailure = failure;
        var window = fake.Window();
        window.Show();
        var model = fake.Model!;
        model.SelectServer(Fake.Server);
        model.GridRows = 7;
        model.ShowArtworkPreview();
        await Settle(window);
        Assert.False(model.IsPreviewing);
        Assert.True(window.IsVisible);
        Assert.Equal(7, model.GridRows);
        Assert.Contains(Descendants<TextBlock>(window),
            t => t.IsVisible && t.Text == "The live preview could not be shown.");
        window.Close();
    });

    private static string NewModule() => $"Montage.Tests.{Guid.NewGuid():N}";

    private static async Task Until(Func<bool> condition)
    {
        for (var waited = 0; waited < 200 && !condition(); waited++) await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public void ASecondOptionsHostRestoresTheFirstWindowAndMakesNone() => Run(async fake =>
    {
        var module = NewModule();
        var instance = OptionsInstance.TryClaim(module);
        Assert.NotNull(instance);
        var window = fake.Window();
        window.Show();
        instance.Publish(window);
        window.WindowState = WindowState.Minimized;
        await Settle(window);

        var closed = false;
        var environment = new MontageEnvironment(module, "unused", "unused", "1.0.0", "1", "test");
        OptionsHost.Show(environment, 0, () => closed = true);
        Assert.True(closed); // nothing was opened, so the caller is told at once
        await Until(() => window.WindowState == WindowState.Normal);

        window.Close();
        using var next = OptionsInstance.TryClaim(module);
        Assert.NotNull(next);
    });

    [Fact]
    public void ALaterLaunchWaitsForTheFirstWindowToAppear() => Run(async fake =>
    {
        var module = NewModule();
        var instance = OptionsInstance.TryClaim(module)!;
        var later = Task.Run(() => OptionsInstance.TryClaim(module, TimeSpan.FromSeconds(20)));
        await Task.Delay(200);
        Assert.False(later.IsCompleted);
        var window = fake.Window();
        window.Show();
        instance.Publish(window);
        await Until(() => later.IsCompleted);
        Assert.Null(await later);
        window.Close();
    });

    [Fact]
    public void AnotherEnvironmentAndAnAbandonedClaimDoNotBlock()
    {
        var module = NewModule();
        var first = OptionsInstance.TryClaim(module);
        using var other = OptionsInstance.TryClaim(module + ".Development");
        Assert.NotNull(other);
        // Held but never showing a window: no second window is opened.
        Assert.Null(OptionsInstance.TryClaim(module, TimeSpan.FromMilliseconds(100)));
        first!.Dispose(); // what the kernel does for a process that died
        using var next = OptionsInstance.TryClaim(module);
        Assert.NotNull(next);
    }

    [Fact]
    public void AnInvalidOwnerWindowIsTolerated() => Run(async fake =>
    {
        var window = fake.Window(owner: 0x7FFF0001);
        window.Show();
        await Settle(window);
        window.Close();
    });

    [Theory]
    [InlineData("https://app.plex.tv/auth", true)]
    [InlineData("http://192.168.1.2/", true)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("ms-settings:display", false)]
    public void OnlyWebAddressesAreOpened(string address, bool allowed) =>
        Assert.Equal(allowed, WindowsOptionsPlatform.IsWebAddress(new Uri(address)));

    [Fact]
    public void InvokingAPresetThroughUiAutomationAppliesIt() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        await Settle(window);
        var presets = new[]
        {
            (PresentationPreset.PosterWall, "Poster Wall"), (PresentationPreset.Calm, "Calm"),
            (PresentationPreset.Mosaic, "Mosaic"),
        };
        foreach (var (preset, name) in presets)
        {
            Pattern<IInvokeProvider>(Named<Button>(window, name), PatternInterface.Invoke).Invoke();
            await Settle(window);
            Assert.Equal(preset, fake.Model!.ActivePreset);
            foreach (var (other, otherName) in presets)
                Assert.Equal(other == preset ? "Selected" : "",
                    AutomationProperties.GetItemStatus(Named<Button>(window, otherName)));
        }
        window.Close();
    });

    [Fact]
    public void TogglingACheckBoxThroughUiAutomationEditsTheModel() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        var model = fake.Model!;
        model.SelectServer(Fake.Server);
        await Settle(window);
        async Task Toggle(string name)
        {
            Pattern<IToggleProvider>(Named<CheckBox>(window, name), PatternInterface.Toggle).Toggle();
            await Settle(window);
        }

        Assert.True(model.AllLibraries);
        await Toggle("All libraries");
        Assert.False(model.AllLibraries);
        var selected = model.IsLibrarySelected("1");
        await Toggle("Films");
        Assert.NotEqual(selected, model.IsLibrarySelected("1"));
        await Toggle("Films");
        Assert.Equal(selected, model.IsLibrarySelected("1"));
        window.Close();
    });

    // A box ticked by the window itself must not count as the user's: with all libraries on,
    // ticking a library's box would turn "All libraries" off.
    [Fact]
    public void OpeningAndUpdatingTheWindowMakesNoEdits() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        var model = fake.Model!;
        model.SelectServer(Fake.Server);
        await Settle(window);
        await ExpandAll(window);
        Assert.NotNull(Named<CheckBox>(window, "Films"));
        Assert.True(model.AllLibraries);
        Assert.Empty(model.SelectedLibraryIds);

        model.AllLibraries = false;
        model.SelectedLibraryIds = ["2"];
        model.MediaFilter = model.MediaFilter with { FavoritesOnly = true, Genres = ["Drama"] };
        model.RotationInterval = 90;
        await Settle(window);
        Assert.Equal(["2"], model.SelectedLibraryIds);
        Assert.True(model.MediaFilter.FavoritesOnly);
        Assert.Equal(["Drama"], model.MediaFilter.Genres);
        Assert.Equal(90, model.RotationInterval);

        model.AllLibraries = true;
        await Settle(window);
        Assert.True(model.AllLibraries);
        Assert.Equal(["2"], model.SelectedLibraryIds);
        window.Close();
    });

    [Fact]
    public void ButtonsHavePlainNamesAndShowTheirAccessKeys() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        await Settle(window);
        await ExpandAll(window);

        // Buttons inside a control's template are the theme's, not the window's.
        var names = Descendants<Button>(window).Where(b => b.TemplatedParent is null)
            .Select(NameOf).ToList();
        Assert.Contains("Apply and Close", names);
        Assert.All(names, name => Assert.False(name.Length == 0 || name.StartsWith('_'), $"'{name}'"));

        var apply = Named<Button>(window, "Apply and Close");
        Assert.True(apply.IsDefault);
        Assert.Equal("_Apply and Close", Assert.IsType<AccessText>(apply.Content).Text);
        Assert.True(Named<Button>(window, "Cancel").IsCancel);
        window.Close();
    });

    // A shared access key only moves the focus between its owners instead of pressing one.
    [Fact]
    public void NoTwoVisibleControlsShareAnAccessKey() => Run(async fake =>
    {
        var window = fake.Window();
        window.Show();
        var model = fake.Model!;
        async Task Check()
        {
            await Settle(window);
            await ExpandAll(window);
            var shared = Descendants<AccessText>(window).Where(t => t.IsVisible && t.AccessKey != default)
                .GroupBy(t => char.ToUpperInvariant(t.AccessKey))
                .Where(g => g.Count() > 1)
                .Select(g => string.Join(" / ", g.Select(t => t.Text)));
            Assert.Empty(shared);
        }

        await Check(); // signed out of Plex
        model.SelectServer(Fake.Server);
        model.ShowArtworkPreview();
        await Check();
        model.ProviderType = ProviderType.Jellyfin;
        await Check();
        model.ProviderType = ProviderType.Local;
        await Check();
        window.Close();
    });

    [RenderTheory]
    [InlineData("light", 1000)]
    [InlineData("light", 700)]
    [InlineData("dark", 1000)]
    [InlineData("dark", 700)]
    public void RendersAPictureOfTheWindow(string theme, int width) => Run(async fake =>
    {
        var directory = Environment.GetEnvironmentVariable("MONTAGE_RENDER_DIR")!;
        Directory.CreateDirectory(directory);
        var window = fake.Window();
#pragma warning disable WPF0001
        window.ThemeMode = theme == "light" ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
        window.Width = width;
        window.Height = 820;
        window.Show();
        fake.Model!.SelectServer(Fake.Server);
        await Settle(window);
        Save(window.Root, Path.Combine(directory, $"options-{width}x820-{theme}.png"));
        window.Close();
    });

    internal static void Save(FrameworkElement element, string path, int scale = 1)
    {
        var bounds = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
        var picture = new DrawingVisual();
        using (var context = picture.RenderOpen()) context.DrawRectangle(new VisualBrush(element), null, bounds);
        var bitmap = new RenderTargetBitmap((int)bounds.Width * scale, (int)bounds.Height * scale, 96 * scale, 96 * scale,
            PixelFormats.Pbgra32);
        bitmap.Render(picture);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
        Assert.True(file.Length > 0);
    }
}
