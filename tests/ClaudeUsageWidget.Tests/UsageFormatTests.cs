using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class UsageFormatTests
{
    [Theory]
    [InlineData("unified-5h")]
    [InlineData("unified-7d")]
    [InlineData("session-5h")]
    [InlineData("session-7d")]
    public void IsPrimaryWindow_AcceptsOnlySupportedMainWindows(string label)
    {
        Assert.True(UsageFormat.IsPrimaryWindow(label));
    }

    [Theory]
    [InlineData("review-7d")]
    [InlineData("session-30d")]
    [InlineData("unified-review")]
    [InlineData("gpt-5.3-codex-7d")]
    public void IsPrimaryWindow_RejectsOtherWindows(string label)
    {
        Assert.False(UsageFormat.IsPrimaryWindow(label));
    }

    [Theory]
    [InlineData("unified-5h", "5小时")]
    [InlineData("session-7d", "每周")]
    [InlineData("session-12h", "12小时")]
    public void WindowLabelZh_FormatsKnownDurations(string label, string expected)
    {
        Assert.Equal(expected, UsageFormat.WindowLabelZh(label));
    }

    [Theory]
    [InlineData("grok-monthly", true)]
    [InlineData("grok-weekly", false)]
    [InlineData("kimi-weekly", false)]
    [InlineData("session-7d", false)]
    public void IsMonthly_DetectsOnlyMonthlyLabels(string label, bool expected)
    {
        Assert.Equal(expected, UsageFormat.IsMonthly(label));
    }

    [Theory]
    [InlineData("grok-monthly", "月")]
    [InlineData("grok-weekly", "周")]
    [InlineData("kimi-weekly", "周")]
    public void ShortWindowLabelZh_MapsWindowToSingleGlyph(string label, string expected)
    {
        Assert.Equal(expected, UsageFormat.ShortWindowLabelZh(label));
    }

    [Fact]
    public void FormatCountdownZh_ReportsExpiredReset()
    {
        Assert.Equal("已重置", UsageFormat.FormatCountdownZh(DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    [Fact]
    public void FormatAbsoluteZh_UsesLocalClockTime()
    {
        var reset = new DateTimeOffset(2026, 7, 15, 12, 34, 0, TimeSpan.Zero);

        var formatted = UsageFormat.FormatAbsoluteZh(reset, weekly: true);

        Assert.EndsWith(reset.ToLocalTime().ToString("HH:mm"), formatted);
    }

    [Theory]
    [InlineData(30.0, false, "已用30%")]
    [InlineData(29.6, false, "已用30%")]
    [InlineData(-5.0, false, "已用0%")]
    [InlineData(120.0, true, "已用 100%")]
    public void FormatUsedPercentZh_ClampsRoundsAndFormats(
        double utilization,
        bool includeSpace,
        string expected)
    {
        Assert.Equal(expected, UsageFormat.FormatUsedPercentZh(utilization, includeSpace));
    }

    [Theory]
    [InlineData(15.2, "15%")]
    [InlineData(79.6, "80%")]
    [InlineData(-3, "0%")]
    [InlineData(140, "100%")]
    public void FormatCompactPercent_RemovesRedundantPrefix(double usage, string expected)
        => Assert.Equal(expected, UsageFormat.FormatCompactPercent(usage));

    [Fact]
    public void FormatQuotaTooltip_ShowsPeriodUsageAndResetDetails()
    {
        var now = new DateTimeOffset(2026, 8, 29, 10, 0, 0, TimeSpan.Zero);
        var limit = new RateLimitEntry
        {
            Label = "session-5h",
            Utilization = 42,
            ResetsAt = now.AddHours(3).AddMinutes(30)
        };

        var tooltip = UsageFormat.FormatQuotaTooltip("5小时", limit, now);

        Assert.Contains("5小时额度", tooltip);
        Assert.Contains("已用 42%", tooltip);
        Assert.Contains("距离重置 3时30分", tooltip);
        Assert.Contains("重置时间 ", tooltip);
    }
}
