using System.Drawing;
using WyvernCenter.Core.Features;

namespace WyvernCenter.Tests;

public class WindowPlacementTests
{
    private static readonly Size Frame = new(16, 39);
    private const int Bar = 17;

    [Fact]
    public void ContentThatFitsKeepsItsSizeAndPlace()
    {
        var fit = WindowPlacement.Fit(new Rectangle(0, 0, 1920, 1032), new Point(100, 50), new Size(560, 790), Frame, Bar);
        Assert.Equal(new WindowFit(new Rectangle(100, 50, 576, 829), false, false), fit);
    }

    [Fact]
    public void TooTallStopsAtTheScreenAndMakesRoomForTheScrollbar()
    {
        // Placed by its bottom edge like the main window: the title bar was above the screen.
        var area = new Rectangle(0, 0, 1536, 816);
        var fit = WindowPlacement.Fit(area, new Point(948, -155), new Size(560, 920), Frame, Bar);
        Assert.True(fit.ScrollsDown);
        Assert.False(fit.ScrollsAcross);
        Assert.Equal(576 + Bar, fit.Bounds.Width); // the content keeps its full width beside the bar
        Assert.Equal(816, fit.Bounds.Height);
        Assert.True(area.Contains(fit.Bounds));
    }

    [Fact]
    public void ScrollbarAlongTheBottomCanMakeItTooTall()
    {
        // 700 + 39 fits in 745, but not with the bar that the width needs.
        var fit = WindowPlacement.Fit(new Rectangle(0, 0, 1366, 745), Point.Empty, new Size(1500, 700), Frame, Bar);
        Assert.Equal(new WindowFit(new Rectangle(0, 0, 1366, 745), true, true), fit);
        // The bar beside it can make it too wide the same way.
        Assert.True(WindowPlacement.Fit(new Rectangle(0, 0, 580, 500), Point.Empty, new Size(560, 900), Frame, Bar).ScrollsAcross);
    }

    [Fact]
    public void SecondScreenLeftOfTheMainOneWithATaskbarOnTop()
    {
        var area = new Rectangle(-1366, 48, 1366, 720);
        var fit = WindowPlacement.Fit(area, new Point(500, 0), new Size(400, 1005), Frame, Bar);
        Assert.Equal(new Rectangle(-416 - Bar, 48, 416 + Bar, 720), fit.Bounds);
    }

    [Theory]
    [InlineData(200, 100, 200, 100)]     // left alone
    [InlineData(200, -300, 200, 0)]      // title bar above the screen
    [InlineData(200, 1031, 200, 1002)]   // under the taskbar
    [InlineData(-900, 100, -456, 100)]   // only a corner of it left
    [InlineData(1910, 100, 1800, 100)]
    public void DroppedWindowKeepsAGrabbableTitleBar(int x, int y, int wantX, int wantY) =>
        Assert.Equal(new Point(wantX, wantY),
            WindowPlacement.KeepTitleOnScreen(new Rectangle(0, 0, 1920, 1032), new Rectangle(x, y, 576, 829), 30, 120));
}
