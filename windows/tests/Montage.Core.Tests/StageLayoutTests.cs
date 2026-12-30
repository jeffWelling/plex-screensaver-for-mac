using Montage.Core.Options;
using Montage.Core.Playback;
using Xunit;

namespace Montage.Core.Tests;

public class StageLayoutTests
{
    [Theory]
    [InlineData(2560, 1440, 984, 328)]
    [InlineData(1600, 1200, 684, 312)]
    [InlineData(1080, 1920, 984, 328)]
    [InlineData(3440, 1440, 400, 328)]
    public void TheDisplaysShapeIsFittedAndCentred(double displayWidth, double displayHeight, double width,
        double height)
    {
        var (x, y, fitWidth, fitHeight) = StageLayout.Fit(displayWidth, displayHeight, width, height);
        Assert.Equal(displayWidth / displayHeight, fitWidth / fitHeight, 9);
        Assert.True(Math.Abs(fitWidth - width) < 1e-9 || Math.Abs(fitHeight - height) < 1e-9);
        Assert.True(x > -1e-9 && y > -1e-9);
        Assert.Equal(width, 2 * x + fitWidth, 9);
        Assert.Equal(height, 2 * y + fitHeight, 9);
    }

    [Fact]
    public void AnEmptyAreaHasNoRectangle() => Assert.Equal(default, StageLayout.Fit(16, 9, 0, 100));

    // A 4:3 display's raw column count can be exactly x.5, where scaling must not change the rounding.
    [Theory]
    [InlineData(1600, 1200)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    public void AScaledDownDisplayFitsTheSameColumns(double width, double height)
    {
        foreach (var aspect in new[] { 2.0 / 3.0, 16.0 / 9.0 })
            for (var rows = 1; rows <= 10; rows++)
                for (var stage = 200; stage < 700; stage++)
                {
                    var fit = StageLayout.Fit(width, height, 2000, stage);
                    Assert.Equal(GridLayout.AutoColumns(width, height, rows, aspect),
                        GridLayout.AutoColumns(fit.Width, fit.Height, rows, aspect));
                }
    }
}
