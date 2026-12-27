using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class FloatingSettingsTests
{
    [Fact]
    public void LoadsFloatingCoordinatesAndCollapsedState()
    {
        var values = new Dictionary<string, object?>
        {
            ["FloatingLeft"] = "-812.5",
            ["FloatingTop"] = "216.25",
            ["FloatingCollapsed"] = 1
        };
        var settings = new SettingsStore((name, fallback) =>
            values.TryGetValue(name, out var value) ? value : fallback);

        Assert.Equal(-812.5, settings.FloatingLeft);
        Assert.Equal(216.25, settings.FloatingTop);
        Assert.True(settings.FloatingCollapsed);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("not-a-number")]
    public void InvalidCoordinatesFallBackToNull(string raw)
    {
        var settings = new SettingsStore((name, fallback) =>
            name == "FloatingLeft" ? raw : fallback);

        Assert.Null(settings.FloatingLeft);
    }

    [Theory]
    [InlineData(80, 80)]
    [InlineData(100, 100)]
    [InlineData(120, 120)]
    [InlineData("120", 120)]
    [InlineData(95, 100)]
    [InlineData("invalid", 100)]
    public void LoadsOnlySupportedFloatingScalePercent(object raw, int expected)
    {
        var settings = new SettingsStore((name, fallback) =>
            name == "FloatingScalePercent" ? raw : fallback);
        var property = typeof(SettingsStore).GetProperty("FloatingScalePercent");

        Assert.NotNull(property);
        Assert.Equal(expected, property.GetValue(settings));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void LoadsTaskbarMode(int raw, bool expected)
    {
        var settings = new SettingsStore((name, fallback) =>
            name == "TaskbarMode" ? raw : fallback);
        var property = typeof(SettingsStore).GetProperty("TaskbarMode");

        Assert.NotNull(property);
        Assert.Equal(expected, property.GetValue(settings));
    }

    [Fact]
    public void LoadsTaskbarDragOffsets()
    {
        var values = new Dictionary<string, object?>
        {
            ["TaskbarOffsetX"] = "-24.5",
            ["TaskbarOffsetY"] = "8.25"
        };
        var settings = new SettingsStore((name, fallback) =>
            values.TryGetValue(name, out var value) ? value : fallback);
        var xProperty = typeof(SettingsStore).GetProperty("TaskbarOffsetX");
        var yProperty = typeof(SettingsStore).GetProperty("TaskbarOffsetY");

        Assert.NotNull(xProperty);
        Assert.NotNull(yProperty);
        Assert.Equal(-24.5, xProperty.GetValue(settings));
        Assert.Equal(8.25, yProperty.GetValue(settings));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void LoadsTaskbarPositionLock(int raw, bool expected)
    {
        var settings = new SettingsStore((name, fallback) =>
            name == "TaskbarPositionLocked" ? raw : fallback);
        var property = typeof(SettingsStore).GetProperty("TaskbarPositionLocked");

        Assert.NotNull(property);
        Assert.Equal(expected, property.GetValue(settings));
    }

}
