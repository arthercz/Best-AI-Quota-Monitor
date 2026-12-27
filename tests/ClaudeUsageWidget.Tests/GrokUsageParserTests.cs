using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GrokUsageParserTests
{
    [Fact]
    public void Parse_ReturnsWeeklyWindowFromCreditUsagePercent()
    {
        const string json = """
        {
          "config": {
            "creditUsagePercent": 42.5,
            "currentPeriod": {
              "type": "USAGE_PERIOD_TYPE_WEEKLY",
              "start": "2026-04-01T00:00:00Z",
              "end": "2026-04-08T00:00:00Z"
            },
            "monthlyLimit": { "val": 2000 },
            "used": { "val": 850 }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("grok-weekly", limit.Label);
        Assert.Equal(42.5, limit.Utilization);
        Assert.Equal(
            new DateTimeOffset(2026, 4, 8, 0, 0, 0, TimeSpan.Zero),
            limit.ResetsAt);
    }

    [Fact]
    public void Parse_ReturnsMonthlyLabelForNonWeeklyPeriod()
    {
        const string json = """
        {
          "config": {
            "creditUsagePercent": 10,
            "currentPeriod": {
              "type": "USAGE_PERIOD_TYPE_MONTHLY",
              "start": "2026-04-01T00:00:00Z",
              "end": "2026-05-01T00:00:00Z"
            }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("grok-monthly", limit.Label);
        Assert.Equal(10, limit.Utilization);
    }

    [Fact]
    public void Parse_PrefersCreditUsagePercentOverUsedRatio()
    {
        const string json = """
        {
          "config": {
            "creditUsagePercent": 10,
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T00:00:00Z" },
            "monthlyLimit": { "val": 100 },
            "used": { "val": 50 }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(10, limit.Utilization);
    }

    [Fact]
    public void Parse_FallsBackToUsedOverMonthlyLimitRatio()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T00:00:00Z" },
            "monthlyLimit": { "val": 2000 },
            "used": { "val": 850 }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(42.5, limit.Utilization);
    }

    [Fact]
    public void Parse_TreatsProto3OmittedZeroFieldsAsZeroUsage()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T00:00:00Z" },
            "monthlyLimit": { "val": 2000 },
            "isUnifiedBillingUser": true
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(0, limit.Utilization);
    }

    [Fact]
    public void Parse_UsesBillingPeriodEndWhenCurrentPeriodEndIsMissing()
    {
        const string json = """
        {
          "config": {
            "creditUsagePercent": 5,
            "billingPeriodStart": "2026-04-01T00:00:00Z",
            "billingPeriodEnd": "2026-05-01T00:00:00Z"
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("grok-monthly", limit.Label);
        Assert.Equal(
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            limit.ResetsAt);
    }

    [Theory]
    [InlineData("150", 100)]
    [InlineData("-5", 0)]
    public void Parse_ClampsCreditUsagePercent(string percent, double expected)
    {
        var json = $$"""
        {
          "config": {
            "creditUsagePercent": {{percent}},
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T00:00:00Z" }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(expected, limit.Utilization);
    }

    [Fact]
    public void Parse_ClampsRatioUtilization()
    {
        const string json = """
        {
          "config": {
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T00:00:00Z" },
            "monthlyLimit": { "val": 100 },
            "used": { "val": 250 }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(100, limit.Utilization);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Parse_ThrowsFormatException_WhenConfigMissing(string json)
    {
        Assert.Throws<FormatException>(() => GrokUsageParser.Parse(json));
    }

    [Fact]
    public void Parse_TreatsFreshPeriodWithoutUsageCountersAsZeroUsage()
    {
        // Skutečná odpověď backendu hned po týdenním resetu (2026-09-23):
        // proto3 vynechá všechna nulová využití — zbývá jen období.
        const string json = """
        {
          "config": {
            "currentPeriod": {
              "type": "USAGE_PERIOD_TYPE_WEEKLY",
              "start": "2026-09-23T09:34:35.267402+00:00",
              "end": "2026-09-30T09:34:35.267402+00:00"
            },
            "onDemandCap": { "val": 0 },
            "onDemandUsed": { "val": 0 },
            "isUnifiedBillingUser": true,
            "prepaidBalance": { "val": 0 },
            "billingPeriodStart": "2026-09-23T09:34:35.267402+00:00",
            "billingPeriodEnd": "2026-09-30T09:34:35.267402+00:00"
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("grok-weekly", limit.Label);
        Assert.Equal(0, limit.Utilization);
        Assert.Equal(
            new DateTime(2026, 9, 30, 9, 34, 35, 267, DateTimeKind.Utc).AddTicks(4020),
            limit.ResetsAt.UtcDateTime);
    }

    [Theory]
    [InlineData("{\"config\": {}}")]
    [InlineData("{\"config\": {\"creditUsagePercent\": 5}}")]
    [InlineData("{\"config\": {\"creditUsagePercent\": 5, \"currentPeriod\": {\"type\": \"USAGE_PERIOD_TYPE_WEEKLY\"}}}")]
    [InlineData("{\"config\": {\"creditUsagePercent\": 5, \"billingPeriodEnd\": \"2026-05-01\"}}")]
    public void Parse_ThrowsFormatException_WhenNoResetTimeExists(string json)
    {
        Assert.Throws<FormatException>(() => GrokUsageParser.Parse(json));
    }

    [Fact]
    public void Parse_NormalizesRfc3339ResetTimeToUtc()
    {
        const string json = """
        {
          "config": {
            "creditUsagePercent": 5,
            "currentPeriod": { "type": "USAGE_PERIOD_TYPE_WEEKLY", "end": "2026-04-08T02:00:00+02:00" }
          }
        }
        """;

        var usage = GrokUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(
            new DateTimeOffset(2026, 4, 8, 0, 0, 0, TimeSpan.Zero),
            limit.ResetsAt);
    }
}
