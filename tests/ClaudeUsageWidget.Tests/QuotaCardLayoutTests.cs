using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class QuotaCardLayoutTests
{
    [Theory]
    [InlineData((int)ServiceType.Codex, true, false)]
    [InlineData((int)ServiceType.Codex, false, true)]
    [InlineData((int)ServiceType.Grok, true, false)]
    [InlineData((int)ServiceType.Grok, false, true)]
    [InlineData((int)ServiceType.Claude, true, false)]
    [InlineData((int)ServiceType.Claude, false, true)]
    [InlineData((int)ServiceType.Kimi, true, true)]
    public void MissingFiveHour_IsHiddenForOptionalWindowsOnlyAfterSuccessfulUsage(
        int service, bool hasUsage, bool expected)
    {
        var layout = QuotaCardLayout.Create(
            [new RateLimitEntry { Label = "session-7d", Utilization = 64 }],
            (ServiceType)service, hasUsage);

        Assert.Equal(expected, layout.ShowFiveHour);
        Assert.Equal(64, layout.Weekly.Limit?.Utilization);
    }

    [Fact]
    public void Codex_ZeroUsageStillHasFiveHourLimit()
    {
        var layout = QuotaCardLayout.Create(
            [new RateLimitEntry { Label = "session-5h", Utilization = 0 }],
            ServiceType.Codex);

        Assert.True(layout.ShowFiveHour);
    }

    [Fact]
    public void Claude_RechecksFiveHourWindowAfterEverySuccessfulResponse()
    {
        var weekly = new RateLimitEntry { Label = "unified-7d", Utilization = 17 };
        var fiveHour = new RateLimitEntry { Label = "unified-5h", Utilization = 0 };

        var weeklyOnly = QuotaCardLayout.Create([weekly], ServiceType.Claude);
        Assert.False(weeklyOnly.ShowFiveHour);
        Assert.Same(weekly, weeklyOnly.Weekly.Limit);
        Assert.True(QuotaCardLayout.Create([weekly, fiveHour], ServiceType.Claude).ShowFiveHour);
        Assert.False(QuotaCardLayout.Create([weekly], ServiceType.Claude).ShowFiveHour);
    }

    [Fact]
    public void Create_KeepsFiveHourAndWeeklyInFixedSlots()
    {
        var layout = QuotaCardLayout.Create(
        [
            new RateLimitEntry { Label = "session-7d", Utilization = 79 },
            new RateLimitEntry { Label = "session-5h", Utilization = 13 }
        ]);

        Assert.Equal("5小时", layout.FiveHour.Title);
        Assert.Equal(13, layout.FiveHour.Limit?.Utilization);
        Assert.Equal("每周", layout.Weekly.Title);
        Assert.Equal(79, layout.Weekly.Limit?.Utilization);
    }

    [Fact]
    public void Create_LeavesMissingPeriodEmpty()
    {
        var layout = QuotaCardLayout.Create(
            [new RateLimitEntry { Label = "kimi-weekly", Utilization = 42 }]);

        Assert.Null(layout.FiveHour.Limit);
        Assert.Equal(42, layout.Weekly.Limit?.Utilization);
    }

    [Fact]
    public void Create_TitlesMonthlySlotByLabel()
    {
        var layout = QuotaCardLayout.Create(
            [new RateLimitEntry { Label = "grok-monthly", Utilization = 7 }],
            ServiceType.Grok);

        Assert.False(layout.ShowFiveHour);
        Assert.Equal("每月", layout.Weekly.Title);
        Assert.True(layout.Weekly.IsWeekly);
    }

    [Fact]
    public void HiddenWindowsFilterCardsWithoutDeletingMeasurements()
    {
        RateLimitEntry[] limits = [
            new() { Label = "session-5h", Utilization = 8 },
            new() { Label = "session-7d", Utilization = 35 }
        ];
        var layout = QuotaCardLayout.Create(limits, ServiceType.Codex);
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SESSION-7D" };
        Assert.Same(limits[0], Assert.Single(layout.ForDisplay(hidden).DisplaySlots).Limit);
        hidden.Add("session-5h");
        Assert.Empty(layout.ForDisplay(hidden).DisplaySlots);
        Assert.Equal(2, layout.DisplaySlots.Count);
        hidden.Clear();
        Assert.Same(layout, layout.ForDisplay(hidden));
    }

    [Fact]
    public void HiddenAntigravityPoolDoesNotHideTheOtherModelGroup()
    {
        var limits = new[] { "gemini-5h", "gemini-weekly", "claude-gpt-5h", "claude-gpt-weekly" }
            .Select(s => new RateLimitEntry { Label = "antigravity-" + s }).ToList();
        var layout = QuotaCardLayout.Create(limits, ServiceType.Antigravity);
        var visible = layout.ForDisplay(new HashSet<string> { "antigravity-gemini-weekly" });
        Assert.Equal([limits[0], limits[2], limits[3]], visible.DisplaySlots.Select(s => s.Limit));
        Assert.Equal(4, limits.Count);
    }

    [Fact]
    public void Create_IgnoresNonPrimaryLimits()
    {
        var layout = QuotaCardLayout.Create(
        [
            new RateLimitEntry { Label = "review-7d", Utilization = 99 },
            new RateLimitEntry { Label = "gpt-model-5h", Utilization = 88 }
        ]);

        Assert.Null(layout.FiveHour.Limit);
        Assert.Null(layout.Weekly.Limit);
    }
}
