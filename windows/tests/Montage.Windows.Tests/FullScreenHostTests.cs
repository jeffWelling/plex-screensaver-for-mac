using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Montage.Windows.Hosting;
using Montage.Windows.Interop;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;
using Xunit;

namespace Montage.Windows.Tests;

// Real topmost windows that react to activation must not share the desktop with other tests.
[CollectionDefinition(nameof(FullScreenHostTests), DisableParallelization = true)]
public sealed class FullScreenHostCollection;

/// <summary>Several "monitors" are small regions of the one display.</summary>
[Collection(nameof(FullScreenHostTests))]
public class FullScreenHostTests
{
    private const int KeyDown = 0x0100, MouseMove = 0x0200, LeftButtonDown = 0x0201, MouseWheel = 0x020A,
        ActivateApp = 0x001C, CloseWindow = 0x0010,
        DisplayChange = 0x007E;

    private static readonly Rect32 LeftOfPrimary = Region(-240, 40), Primary = Region(0, 40), Right = Region(240, 40);

    private static Rect32 Region(int left, int top) => new() { Left = left, Top = top, Right = left + 240, Bottom = top + 160 };

    private sealed class Accessibility : IAccessibilityState
    {
        public bool ReduceMotion => false;
        public bool ReduceTransparency => false;
        public bool HighContrast => false;
        public event Action? Changed { add { } remove { } }
    }

    private sealed class Session(MontageSurfaceView surface) : IPlaybackSession
    {
        public Window Window { get; } = System.Windows.Window.GetWindow(surface);
        public int Starts { get; private set; }
        public int Disposals { get; private set; }
        public void Start() => Starts++;
        public void Stop() { }
        public void SurfaceResized() { }
        public void DisplaysDidSleep() { }
        public void DisplaysDidWake() { }
        public void Dispose() => Disposals++;
    }

    private sealed class Fixture
    {
        public List<Rect32> Monitors { get; set; } = [LeftOfPrimary, Primary, Right];
        public Point32 Cursor { get; set; } = new() { X = 100, Y = 100 };
        public List<Session> Sessions { get; } = [];
        public int Enumerations { get; private set; }
        public int Exits { get; private set; }
        public IEnumerable<Session> Live => Sessions.Where(s => s.Disposals == 0);

        public FullScreenHost Host(PowerMonitor power) => new(
            (surface, isPreview) =>
            {
                Assert.False(isPreview);
                Sessions.Add(new Session(surface));
                return Sessions[^1];
            },
            new Accessibility(), power, () => Exits++,
            () =>
            {
                Enumerations++;
                return [.. Monitors];
            },
            () => Cursor);
    }

    /// <summary>Starts a host on three regions and hands over its windows' handles, left to right.</summary>
    private static void Run(Func<Fixture, nint[], Task> body) => Sta.Run(async () =>
    {
        // Physical pixels, as the application manifest gives the real program.
        SetThreadDpiAwarenessContext(-4); // per monitor, version 2
        using var power = new PowerMonitor();
        var fixture = new Fixture();
        fixture.Host(power).Start();
        try
        {
            await Until(() => fixture.Sessions.Count == 3, "three sessions");
            await body(fixture, fixture.Sessions.Select(Handle).ToArray());
        }
        finally
        {
            foreach (var session in fixture.Live.ToList()) session.Window.Close();
            await Sta.Drain();
        }
    }, TimeSpan.FromSeconds(90));

    private static nint Handle(Session session) => new WindowInteropHelper(session.Window).Handle;

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    /// <summary>Completes after any rebuild timer already running, because dispatcher timers fire in due order.</summary>
    private static Task PastTheRebuildTimer()
    {
        var done = new TaskCompletionSource();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            done.SetResult();
        };
        timer.Start();
        return done.Task;
    }

    private static void AssertPlaced(Rect32 expected, nint window)
    {
        Assert.True(GetWindowRect(window, out var actual));
        Assert.Equal((expected.Left, expected.Top, expected.Right, expected.Bottom),
            (actual.Left, actual.Top, actual.Right, actual.Bottom));
    }

    private static async Task AssertEnded(Fixture fixture)
    {
        await Until(() => fixture.Exits > 0, "the exit action");
        await Sta.Drain();
        Assert.Equal(1, fixture.Exits);
        Assert.All(fixture.Sessions, s => Assert.Equal(1, s.Disposals));
        Assert.All(fixture.Sessions, s => Assert.False(s.Window.IsVisible));
    }

    [Fact]
    public void OneTopmostWindowPerMonitorExactlyInPlaceWithOneSessionEach() => Run(async (fixture, windows) =>
    {
        await Sta.Drain();
        Assert.Equal(3, windows.Distinct().Count());
        Assert.Equal(3, fixture.Sessions.Count);
        Assert.All(fixture.Sessions, s => Assert.Equal(1, s.Starts));
        AssertPlaced(LeftOfPrimary, windows[0]);
        AssertPlaced(Primary, windows[1]);
        AssertPlaced(Right, windows[2]);
        foreach (var window in windows)
        {
            var style = (long)GetWindowLongPtrW(window, -20); // GWL_EXSTYLE
            Assert.NotEqual(0, style & 0x8);                  // WS_EX_TOPMOST
            Assert.Equal(0, style & 0x40000);                 // not WS_EX_APPWINDOW
            Assert.NotEqual(0, GetWindow(window, 4));         // owned, so no taskbar button
        }
        Assert.Equal(0, fixture.Exits);
    });

    [Fact]
    public void ActivatingASiblingDoesNotEndButAnotherApplicationDoes() => Run(async (fixture, windows) =>
    {
        foreach (var window in new[] { windows[1], windows[2], windows[0] })
        {
            SetActiveWindow(window);
            Assert.Equal(window, GetActiveWindow());
            await Sta.Drain();
        }
        Assert.Equal(0, fixture.Exits);

        PostMessageW(windows[1], ActivateApp, 0, 0); // what Windows sends when another application takes over
        await AssertEnded(fixture);
    });

    [Theory]
    [InlineData(KeyDown, 0)]
    [InlineData(KeyDown, 1)]
    [InlineData(KeyDown, 2)]
    [InlineData(LeftButtonDown, 0)]
    [InlineData(LeftButtonDown, 1)]
    [InlineData(LeftButtonDown, 2)]
    [InlineData(MouseWheel, 0)]
    [InlineData(MouseWheel, 1)]
    [InlineData(MouseWheel, 2)]
    [InlineData(CloseWindow, 1)] // closed by something else, such as Task Manager
    public void InputOnAnyWindowEndsThemAllOnce(int message, int window) => Run(async (fixture, windows) =>
    {
        nint wParam = message switch { KeyDown => 'A', MouseWheel => 120 << 16, _ => 1 };
        // Twice, so that a second input arrives while the session is ending.
        Assert.True(PostMessageW(windows[window], message, wParam, 0));
        Assert.True(PostMessageW(windows[window], message, wParam, 0));
        await AssertEnded(fixture);
    });

    [Fact]
    public void OnlyPointerMovementOverTenPixelsFromTheStartEnds() => Run(async (fixture, windows) =>
    {
        fixture.Cursor = new() { X = 106, Y = 108 }; // exactly ten pixels away
        foreach (var window in windows) SendMessageW(window, MouseMove, 0, 0);
        await Sta.Drain();
        Assert.Equal(0, fixture.Exits);

        fixture.Cursor = new() { X = 111, Y = 100 };
        PostMessageW(windows[2], MouseMove, 0, 0);
        await AssertEnded(fixture);
    });

    [Fact]
    public void ADisplayChangeRebuildsWithNewWindowsBeforeTheOldOnesClose() => Run(async (fixture, windows) =>
    {
        await Change(fixture, [Primary, Right, Region(480, 40), Region(0, 200)]); // one removed, two added
        await Change(fixture, [Primary, Right]);                                  // removed only

        // With every display gone the windows stay until one returns.
        fixture.Monitors = [];
        var enumerations = fixture.Enumerations;
        var before = fixture.Sessions.Count;
        Broadcast(fixture);
        await Until(() => fixture.Enumerations > enumerations, "the monitors to be read");
        await Sta.Drain();
        Assert.Equal(before, fixture.Sessions.Count);
        Assert.Equal(2, fixture.Live.Count());

        await Change(fixture, [LeftOfPrimary]);
        Assert.Equal(0, fixture.Exits);
    });

    [Fact]
    public void ABurstOfDisplayChangesRebuildsOnce() => Run(async (fixture, windows) =>
    {
        var enumerations = fixture.Enumerations;
        for (var i = 0; i < 5; i++) Broadcast(fixture);
        await PastTheRebuildTimer();
        await Sta.Drain();
        Assert.Equal(enumerations + 1, fixture.Enumerations);
        Assert.Equal(6, fixture.Sessions.Count);
        Assert.Equal(0, fixture.Exits);
    });

    // Windows broadcasts the change to every top-level window.
    private static void Broadcast(Fixture fixture)
    {
        foreach (var session in fixture.Live.ToList()) SendMessageW(Handle(session), DisplayChange, 0, 0);
    }

    private static async Task Change(Fixture fixture, List<Rect32> monitors)
    {
        var old = fixture.Live.ToList();
        var oldWindows = old.Select(s => s.Window).ToHashSet();
        var newWindowsAtClose = new List<int>();
        foreach (var window in oldWindows)
            window.Closing += (_, _) => newWindowsAtClose.Add(PresentationSource.CurrentSources.OfType<HwndSource>()
                .Count(s => s.CheckAccess() && s.RootVisual is Window { Title: "Montage", IsVisible: true } other
                    && !oldWindows.Contains(other)));
        var total = fixture.Sessions.Count + monitors.Count;
        fixture.Monitors = monitors;

        Broadcast(fixture);
        await Until(() => fixture.Sessions.Count == total && old.All(s => s.Disposals > 0), "the rebuild");
        await Sta.Drain();

        Assert.Equal(Enumerable.Repeat(monitors.Count, old.Count), newWindowsAtClose);
        Assert.All(old, s => Assert.Equal(1, s.Disposals));
        var live = fixture.Live.ToList();
        Assert.Equal(monitors.Count, live.Count);
        for (var i = 0; i < live.Count; i++) AssertPlaced(monitors[i], Handle(live[i]));
        Assert.Equal(0, fixture.Exits);
    }

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect32 rect);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint relation);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);
}
