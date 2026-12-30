using System.Windows;
using System.Windows.Media;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Montage.Windows.Imaging;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;
using Xunit;

namespace Montage.Windows.Tests;

public class RenderingTests
{
    private sealed class Accessibility : IAccessibilityState
    {
        public bool ReduceMotion { get; set; }
        public bool ReduceTransparency { get; set; }
        public bool HighContrast { get; set; }
        public event Action? Changed { add { } remove { } }
    }

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(3);
    private static IArtworkImage Art() => new WicArtworkCodec().CreateFromBgra(2, 2, new byte[16]);
    private static GridCellView Cell(Accessibility? accessibility = null) => new(ArtworkFraming.Fill, accessibility ?? new());

    [Fact]
    public void FirstImageAppearsAtOnceAndCompletesSynchronously() => Sta.Run(() =>
    {
        var cell = Cell();
        var completed = 0;
        Assert.True(cell.DisplayImage(Art(), Long, () => completed++));
        Assert.Equal(1, completed);
        Assert.Equal(1, cell.Active.Opacity);
        Assert.NotNull(cell.Active.Background);
        Assert.Null(cell.Inactive.Background);
    });

    [Fact]
    public void ZeroDurationCompletesSynchronouslyAndReleasesTheOutgoingBitmap() => Sta.Run(() =>
    {
        var cell = Cell();
        cell.DisplayImage(Art(), TimeSpan.Zero, null);
        var completed = 0;
        cell.DisplayImage(Art(), TimeSpan.Zero, () => completed++);
        Assert.Equal(1, completed);
        Assert.Null(cell.Inactive.Background);
    });

    [Fact]
    public void FinishTransitionPostsTheCompletionExactlyOnce() => Sta.Run(async () =>
    {
        var cell = Cell();
        cell.DisplayImage(Art(), Long, null);
        var completed = 0;
        cell.DisplayImage(Art(), Long, () => completed++);
        Assert.NotNull(cell.Inactive.Background); // the outgoing bitmap lasts for the fade

        cell.FinishTransition();
        Assert.Equal(0, completed); // never inside the interrupting call
        Assert.Null(cell.Inactive.Background);
        Assert.Equal(1, cell.Active.Opacity);
        cell.FinishTransition();
        await Sta.Drain();
        Assert.Equal(1, completed);
    });

    [Fact]
    public void ClearReleasesBothBitmapsAndStillDeliversTheCompletion() => Sta.Run(async () =>
    {
        var cell = Cell();
        cell.DisplayImage(Art(), Long, null);
        var completed = 0;
        cell.DisplayImage(Art(), Long, () => completed++);
        cell.Measure(new Size(320, 180));
        cell.Arrange(new Rect(0, 0, 320, 180));
        cell.UpdateLayout();
        cell.ShowTitle("Title", TimeSpan.Zero);
        Assert.Equal(1, cell.TitlePill.Opacity);
        cell.Clear();
        await Sta.Drain();
        Assert.Equal(1, completed);
        Assert.Null(cell.First.Background);
        Assert.Null(cell.Second.Background);
        Assert.Equal(0, cell.TitlePill.Opacity);
        Assert.Equal("", cell.TitleText.Text);
    });

    [Fact]
    public void ANewerImageKeepsTheOlderTransitionFromReleasingIt() => Sta.Run(async () =>
    {
        var cell = Cell();
        cell.DisplayImage(Art(), Long, null);
        int first = 0, second = 0;
        cell.DisplayImage(Art(), Long, () => first++);
        cell.DisplayImage(Art(), Long, () => second++);
        await Sta.Drain();
        Assert.Equal((1, 0), (first, second));
        Assert.NotNull(cell.Active.Background);
        Assert.NotNull(cell.Inactive.Background);
    });

    [Fact]
    public void AnAnimatedTransitionCompletesAndReleases() => Sta.Run(async () =>
    {
        var cell = Cell();
        var window = new Window
        {
            Width = 160, Height = 90, Left = -2000, ShowInTaskbar = false, ShowActivated = false,
            WindowStyle = WindowStyle.None, Content = cell,
        };
        window.Show();
        try
        {
            cell.DisplayImage(Art(), TimeSpan.Zero, null);
            var done = new TaskCompletionSource();
            cell.DisplayImage(Art(), TimeSpan.FromMilliseconds(50), done.SetResult);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(cell.Inactive.Background);
            Assert.Equal(1, cell.Active.Opacity);
        }
        finally { window.Close(); }
    });

    private sealed class ForeignImage : IArtworkImage
    {
        public int PixelWidth => 1;
        public int PixelHeight => 1;
        public long ByteCost => 4;
    }

    [Fact]
    public void AnImageThatCannotBeShownIsRefusedWithoutCompletion() => Sta.Run(() =>
    {
        var completed = 0;
        Assert.False(Cell().DisplayImage(new ForeignImage(), TimeSpan.Zero, () => completed++));
        Assert.Equal(0, completed);
    });

    [Fact]
    public void ReduceMotionAndPolicyCapAnimations() => Sta.Run(() =>
    {
        var accessibility = new Accessibility();
        var cell = Cell(accessibility);
        Assert.Equal(Long, cell.Effective(Long));
        accessibility.ReduceMotion = true;
        Assert.Equal(TimeSpan.FromSeconds(0.2), cell.Effective(Long));
        cell.UpdateRuntimePolicy(PlaybackRuntimePolicy.Resolve(false, ThermalState.Critical));
        Assert.Equal(TimeSpan.Zero, cell.Effective(Long));
    });

    [Theory]
    [InlineData(false, false, 184)]
    [InlineData(true, false, 255)]
    [InlineData(false, true, 255)]
    public void TitlePillIsOpaqueUnderReducedTransparencyOrHighContrast(bool transparency, bool contrast, int alpha) =>
        Sta.Run(() =>
        {
            var cell = Cell(new Accessibility { ReduceTransparency = transparency, HighContrast = contrast });
            Assert.Equal(alpha, Assert.IsType<SolidColorBrush>(cell.TitlePill.Background).Color.A);
        });

    [Theory]
    [InlineData(60, 11)]
    [InlineData(180, 15)]
    [InlineData(900, 18)]
    public void TitleFontScalesWithTheCell(double height, double size) =>
        Assert.Equal(size, GridCellView.TitleFontSize(height));

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void CellsTileWithoutSeamsOnDevicePixels(double scale)
    {
        var size = new Size(1707 / 1.25, 960 / 1.25);
        var dpi = new DpiScale(scale, scale);
        Rect Cell(int row, int column) => GridPanel.CellBounds(row * 7 + column, 3, 7, size, dpi);
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 7; column++)
            {
                var cell = Cell(row, column);
                Assert.Equal(Math.Round(cell.X * scale), cell.X * scale, 6);
                Assert.Equal(Math.Round(cell.Y * scale), cell.Y * scale, 6);
                if (column < 6) Assert.Equal(cell.Right, Cell(row, column + 1).Left, 6);
                if (row < 2) Assert.Equal(cell.Bottom, Cell(row + 1, column).Top, 6);
            }
        Assert.Equal(Math.Round(size.Width * scale), Cell(2, 6).Right * scale, 6);
        Assert.Equal(Math.Round(size.Height * scale), Cell(2, 6).Bottom * scale, 6);
    }

    [Theory]
    [InlineData(38, 0)]
    [InlineData(95, 0)]
    [InlineData(96, 1)]
    [InlineData(320, 1)]
    public void ATitleShowsOnlyWhereThereIsRoomForIt(double width, double opacity) => Sta.Run(() =>
    {
        var cell = Cell();
        cell.Measure(new Size(width, 90));
        cell.Arrange(new Rect(0, 0, width, 90));
        cell.UpdateLayout();
        cell.ShowTitle("Title", TimeSpan.Zero);
        Assert.Equal(opacity, cell.TitlePill.Opacity);
    });

    private static void Layout(MontageSurfaceView surface)
    {
        surface.Measure(new Size(640, 360));
        surface.Arrange(new Rect(0, 0, 640, 360));
        surface.UpdateLayout();
    }

    [Fact]
    public void SurfaceBuildsCellsRowByRowAndReplacesTheGrid() => Sta.Run(() =>
    {
        var surface = new MontageSurfaceView(new Accessibility());
        surface.BuildGrid(3, 4, ArtworkFraming.Fill);
        var cells = surface.BuildGrid(2, 2, ArtworkFraming.Fit);
        Layout(surface);
        Assert.Equal(4, cells.Count);
        var origins = cells.Cast<GridCellView>().Select(c => c.TranslatePoint(new Point(), surface)).ToArray();
        Assert.True(origins[1].X > origins[0].X && origins[1].Y == origins[0].Y);
        Assert.True(origins[2].Y > origins[0].Y && origins[2].X == origins[0].X);
        Assert.Equal(640, ((IMontageSurface)surface).Width);
        surface.RemoveGrid();
        Assert.Empty(surface.Cells);
    });

    [Fact]
    public void SurfaceOverlaysAreReplacedAndRemoved() => Sta.Run(() =>
    {
        var surface = new MontageSurfaceView(new Accessibility());
        Layout(surface);
        var empty = surface.Children.Count;
        surface.ShowCover();
        surface.ShowCover();
        surface.ShowStatus("one", compact: false);
        surface.ShowStatus("two", compact: true);
        surface.ShowHud("a");
        surface.ShowHud("b");
        Assert.Equal(empty + 3, surface.Children.Count);
        Assert.Equal(36, surface.Status!.Height);
        Assert.Equal(520, surface.Status.Width);
        surface.RevealCover(TimeSpan.Zero);
        surface.RemoveStatus();
        surface.RemoveHud();
        Assert.Equal(empty, surface.Children.Count);
    });
}
