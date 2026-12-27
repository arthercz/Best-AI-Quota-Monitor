using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class FloatingUsageSummaryTests
{
    [Fact]
    public void Account_KeepsFiveHourAndWeeklyUsageSeparate()
    {
        var summary = FloatingUsageSummary.CalculateAccount(
        [
            new RateLimitEntry { Label = "session-5h", Utilization = 21.4 },
            new RateLimitEntry { Label = "session-7d", Utilization = 76.2 }
        ], false, false);

        Assert.Equal(FloatingUsageState.Ready, summary.FiveHour.State);
        Assert.Equal(21, summary.FiveHour.Percent);
        Assert.Equal("#57D38A", summary.FiveHour.Color);
        Assert.Equal(FloatingUsageState.Ready, summary.Weekly.State);
        Assert.Equal(76, summary.Weekly.Percent);
        Assert.Equal("#FFC65C", summary.Weekly.Color);
    }

    [Theory]
    [InlineData(74.9, "#57D38A")]
    [InlineData(75, "#FFC65C")]
    [InlineData(90, "#FF5C5C")]
    public void Ready_UsesThresholdColors(double usage, string color)
        => Assert.Equal(color,
            FloatingUsageSummary.Calculate(usage, false, false).Color);

    [Fact]
    public void Account_IgnoresNonPrimaryWindows()
    {
        var summary = FloatingUsageSummary.CalculateAccount(
        [
            new RateLimitEntry { Label = "review-7d", Utilization = 99 },
            new RateLimitEntry { Label = "kimi-5h", Utilization = 34 }
        ], false, false);

        Assert.Equal(34, summary.FiveHour.Percent);
        Assert.Equal(FloatingUsageState.Empty, summary.Weekly.State);
    }

    [Fact]
    public void Ready_ClampsAndRoundsPercentage()
    {
        Assert.Equal(100, FloatingUsageSummary.Calculate(120.4, false, false).Percent);
        Assert.Equal(0, FloatingUsageSummary.Calculate(-2.4, false, false).Percent);
        Assert.Equal(43, FloatingUsageSummary.Calculate(42.5, false, false).Percent);
    }

    [Fact]
    public void Loading_WinsBeforeAnyResultCompletes()
        => Assert.Equal(FloatingUsageState.Loading,
            FloatingUsageSummary.Calculate((double?)null, true, false).State);

    [Fact]
    public void Error_AppearsAfterAllVisibleQuotaRequestsFail()
        => Assert.Equal(FloatingUsageState.Error,
            FloatingUsageSummary.Calculate((double?)null, false, true).State);

    [Fact]
    public void Account_MissingPeriodStaysEmptyAfterSuccessfulResponse()
    {
        var summary = FloatingUsageSummary.CalculateAccount(
            [new RateLimitEntry { Label = "unified-7d", Utilization = 58 }],
            false,
            false);

        Assert.Equal(FloatingUsageState.Empty, summary.FiveHour.State);
        Assert.Equal(58, summary.Weekly.Percent);
    }
}
