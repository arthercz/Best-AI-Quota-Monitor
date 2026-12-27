using System.Windows;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class FloatingWindowPlacementTests
{
    [Theory]
    [InlineData(327)]
    [InlineData(535)]
    public void AvoidStartButton_RemovesActualOverlapWithoutResizing(double width)
    {
        var start = new Rect(1831, 1032, 45, 48);
        var size = new Size(width, 48);
        var point = FloatingWindowPlacement.AvoidStartButton(
            new Point(1837 - width, 1031), size, new Rect(0, 1032, 3840, 48), start);

        Assert.Equal(start.Left - 8 - width, point.X);
        Assert.Equal(1031, point.Y);
        Assert.False(new Rect(point, size).IntersectsWith(start));
    }

    [Theory]
    [InlineData(1400, 1031)]
    [InlineData(1900, 1031)]
    [InlineData(1510, 900)]
    public void AvoidStartButton_PreservesNonOverlappingUserPositions(double x, double y)
    {
        var requested = new Point(x, y);
        Assert.Equal(requested, FloatingWindowPlacement.AvoidStartButton(
            requested, new Size(327, 48), new Rect(0, 1032, 3840, 48),
            new Rect(1831, 1032, 45, 48)));
    }

    [Fact]
    public void AvoidStartButton_LeavesSmallGapBeforeButton()
    {
        var point = FloatingWindowPlacement.AvoidStartButton(
            new Point(1503, 1032), new Size(327, 48), new Rect(0, 1032, 3840, 48),
            new Rect(1831, 1032, 45, 48));
        Assert.Equal(1496, point.X);
    }

    [Fact]
    public void AvoidStartButton_LeftAlignedStartMovesWidgetAboveTaskbar()
    {
        var point = FloatingWindowPlacement.AvoidStartButton(
            new Point(0, 1032), new Size(327, 48), new Rect(0, 1032, 1920, 48),
            new Rect(0, 1032, 45, 48));
        Assert.Equal(new Point(0, 976), point);
    }

    [Fact]
    public void AvoidStartButton_MissingButtonLeavesPositionUnchanged()
    {
        var point = new Point(1510, 1031);
        Assert.Equal(point, FloatingWindowPlacement.AvoidStartButton(
            point, new Size(327, 48), new Rect(0, 1032, 3840, 48), new Rect()));
    }

    [Fact]
    public void PlaceOnTaskbar_FitsCompactStripBeforeTray()
    {
        var method = typeof(FloatingWindowPlacement).GetMethod(
            "PlaceOnTaskbar",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public);

        Assert.NotNull(method);
        var placement = (Rect)method.Invoke(null,
            [new Rect(0, 1040, 1920, 48), new Rect(1720, 1040, 200, 48), new Size(192, 54), 100])!;

        Assert.Equal(1549.333333, placement.Left, precision: 5);
        Assert.Equal(1040, placement.Top, precision: 5);
        Assert.Equal(170.666667, placement.Width, precision: 5);
        Assert.Equal(48, placement.Height, precision: 5);
    }

    [Fact]
    public void PlaceOnTaskbar_AlwaysFitsTaskbarInsteadOfUsingFloatingScale()
    {
        var method = typeof(FloatingWindowPlacement).GetMethod(
            "PlaceOnTaskbar",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public);

        Assert.NotNull(method);
        var placement = (Rect)method.Invoke(null,
            [new Rect(0, 1040, 1920, 48), new Rect(1720, 1040, 200, 48), new Size(192, 54), 80])!;

        Assert.Equal(1549.333333, placement.Left, precision: 5);
        Assert.Equal(1040, placement.Top, precision: 5);
        Assert.Equal(170.666667, placement.Width, precision: 5);
        Assert.Equal(48, placement.Height, precision: 5);
    }

    [Fact]
    public void DefaultPosition_UsesBottomRightSafeMargin()
    {
        var point = FloatingWindowPlacement.DefaultPosition(
            new Rect(0, 0, 1920, 1040), new Size(400, 48), 16);

        Assert.Equal(new Point(1504, 976), point);
    }

    [Fact]
    public void ClampToWorkAreas_PreservesValidNegativeMonitorPosition()
    {
        var areas = new[]
        {
            new Rect(-1920, 0, 1920, 1040),
            new Rect(0, 0, 1920, 1040)
        };

        var point = FloatingWindowPlacement.ClampToWorkAreas(
            new Point(-900, 200), new Size(400, 48), areas);

        Assert.Equal(new Point(-900, 200), point);
    }

    [Fact]
    public void ClampToWorkAreas_ReturnsWindowToNearestVisibleArea()
    {
        var point = FloatingWindowPlacement.ClampToWorkAreas(
            new Point(5000, 5000), new Size(400, 48),
            [new Rect(0, 0, 1920, 1040)]);

        Assert.Equal(new Point(1520, 992), point);
    }

    [Fact]
    public void ClampToWorkAreas_KeepsOversizedWindowTopLeftReachable()
    {
        var point = FloatingWindowPlacement.ClampToWorkAreas(
            new Point(100, 100), new Size(2200, 1200),
            [new Rect(0, 0, 1920, 1040)]);

        Assert.Equal(new Point(0, 0), point);
    }

    [Fact]
    public void PlaceAdjacent_UsesBelowWhenThereIsNoRoomAbove()
    {
        var point = FloatingWindowPlacement.PlaceAdjacent(
            new Rect(20, 10, 100, 48), new Size(300, 200),
            new Rect(0, 0, 1920, 1040));

        Assert.Equal(new Point(20, 62), point);
    }

    [Fact]
    public void PlaceAdjacent_ClampsRightAndBottomEdges()
    {
        var point = FloatingWindowPlacement.PlaceAdjacent(
            new Rect(1850, 1030, 50, 20), new Size(300, 200),
            new Rect(0, 0, 1920, 1040));

        Assert.Equal(new Point(1620, 826), point);
    }

    [Fact]
    public void NearestWorkArea_SelectsTheDisplayClosestToTheAnchor()
    {
        var left = new Rect(-1920, 0, 1920, 1040);
        var right = new Rect(0, 0, 1920, 1040);

        var area = FloatingWindowPlacement.NearestWorkArea(
            new Point(-600, 200), [right, left]);

        Assert.Equal(left, area);
    }
}
