using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class KimiUsageParserTests
{
    [Fact]
    public void Parse_DerivesFiveHourUsageFromRemaining_WhenUsedIsMissing()
    {
        const string json = """
        {
          "usage": { "used": "40", "limit": "1000", "remaining": "960", "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "limit": "100", "remaining": "25", "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        Assert.Collection(usage.Limits,
            fiveHour =>
            {
                Assert.Equal("kimi-5h", fiveHour.Label);
                Assert.Equal(75, fiveHour.Utilization);
            },
            weekly =>
            {
                Assert.Equal("kimi-weekly", weekly.Label);
                Assert.Equal(4, weekly.Utilization);
            });
    }

    [Fact]
    public void Parse_PrefersValidUsed_WhenRemainingIsAlsoPresent()
    {
        const string json = """
        {
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": "20", "limit": "100", "remaining": "1", "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(20, limit.Utilization);
    }

    [Theory]
    [InlineData("\"bad\"")]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("\"1e9999\"")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Parse_SkipsRemainingFallback_WhenRemainingIsInvalidOrOutOfRange(string remaining)
    {
        var json = $$"""
        {
          "usage": { "used": 10, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "limit": 100, "remaining": {{remaining}}, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-weekly", limit.Label);
    }

    [Theory]
    [InlineData("0", 100)]
    [InlineData("100", 0)]
    public void Parse_AcceptsRemainingAtInclusiveBounds(string remaining, double expectedUtilization)
    {
        var json = $$"""
        {
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "limit": 100, "remaining": {{remaining}}, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal(expectedUtilization, limit.Utilization);
    }

    [Fact]
    public void Parse_DoesNotUseRemaining_WhenUsedIsPresentButInvalid()
    {
        const string json = """
        {
          "usage": { "used": 10, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": "bad", "limit": 100, "remaining": 25, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-weekly", limit.Label);
    }

    [Fact]
    public void Parse_SkipsRemainingFallback_WhenLimitIsNotPositive()
    {
        const string json = """
        {
          "usage": { "used": 10, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "limit": 0, "remaining": 0, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-weekly", limit.Label);
    }

    [Fact]
    public void Parse_ReturnsFiveHourThenWeeklyUsage()
    {
        const string json = """
        {
          "usage": { "used": "40", "limit": "1000", "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": "25", "limit": "100", "resetTime": "2026-08-19T20:00:00Z" }
          }],
          "boosterWallet": { "balance": { "amount": "999999" } }
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        Assert.Collection(usage.Limits,
            fiveHour =>
            {
                Assert.Equal("kimi-5h", fiveHour.Label);
                Assert.Equal(25, fiveHour.Utilization);
            },
            weekly =>
            {
                Assert.Equal("kimi-weekly", weekly.Label);
                Assert.Equal(4, weekly.Utilization);
            });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"usage\":{\"used\":1,\"limit\":0,\"resetTime\":\"2026-08-24T12:00:00Z\"}}")]
    public void Parse_ThrowsFormatException_WhenNoUsableRowsExist(string json)
    {
        Assert.Throws<FormatException>(() => KimiUsageParser.Parse(json));
    }

    [Fact]
    public void Parse_SkipsBrokenWeeklyRow_WhenFiveHourRowIsValid()
    {
        const string json = """
        {
          "usage": { "used": "bad", "limit": "1000", "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": 30, "limit": 120, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-5h", limit.Label);
        Assert.Equal(25, limit.Utilization);
    }

    [Fact]
    public void Parse_AcceptsJsonNumbersAndDecimalStrings()
    {
        const string json = """
        {
          "usage": { "used": 12.5, "limit": 50, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": "12.5", "limit": "50", "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        Assert.Collection(usage.Limits,
            fiveHour => Assert.Equal(25, fiveHour.Utilization),
            weekly => Assert.Equal(25, weekly.Utilization));
    }

    [Fact]
    public void Parse_ContinuesAfterBrokenMatchingFiveHourRow()
    {
        const string json = """
        {
          "limits": [
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": "bad", "limit": "100", "resetTime": "2026-08-19T20:00:00Z" }
            },
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": "40", "limit": "100", "resetTime": "2026-08-19T21:00:00Z" }
            }
          ]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-5h", limit.Label);
        Assert.Equal(40, limit.Utilization);
    }

    [Theory]
    [InlineData("\"300\"")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Parse_SkipsFiveHourCandidatesWithNonNumericDuration(string duration)
    {
        var json = $$"""
        {
          "limits": [
            {
              "window": { "duration": {{duration}}, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": "10", "limit": "100", "resetTime": "2026-08-19T20:00:00Z" }
            },
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": "40", "limit": "100", "resetTime": "2026-08-19T21:00:00Z" }
            }
          ]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-5h", limit.Label);
        Assert.Equal(40, limit.Utilization);
    }

    [Theory]
    [InlineData("2026-08-24T12:00:00")]
    [InlineData("08/24/2026 12:00")]
    [InlineData("2026-08-24")]
    public void Parse_RejectsResetTimesWithoutRfc3339Offset(string resetTime)
    {
        var json = $$"""
        { "usage": { "used": 1, "limit": 100, "resetTime": "{{resetTime}}" } }
        """;

        Assert.Throws<FormatException>(() => KimiUsageParser.Parse(json));
    }

    [Fact]
    public void Parse_NormalizesRfc3339ResetTimesToUtc()
    {
        const string json = """
        {
          "usage": { "used": 1, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": 1, "limit": 100, "resetTime": "2026-08-24T14:00:00+02:00" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);
        var expected = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);

        Assert.All(usage.Limits, limit => Assert.Equal(expected, limit.ResetsAt));
    }

    [Fact]
    public void Parse_ClampsUtilizationAndIgnoresOtherWindows()
    {
        const string json = """
        {
          "usage": { "used": 200, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [
            {
              "window": { "duration": 60, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": 25, "limit": 100, "resetTime": "2026-08-19T20:00:00Z" }
            },
            {
              "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
              "detail": { "used": -1, "limit": 100, "resetTime": "2026-08-19T20:00:00Z" }
            }
          ]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        Assert.Collection(usage.Limits,
            fiveHour => Assert.Equal(0, fiveHour.Utilization),
            weekly => Assert.Equal(100, weekly.Utilization));
    }

    [Fact]
    public void Parse_SkipsNonFiniteNumbersWithoutThrowingUnexpectedException()
    {
        const string json = """
        {
          "usage": { "used": 10, "limit": 100, "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": "1e9999", "limit": 100, "resetTime": "2026-08-19T20:00:00Z" }
          }]
        }
        """;

        var usage = KimiUsageParser.Parse(json);

        var limit = Assert.Single(usage.Limits);
        Assert.Equal("kimi-weekly", limit.Label);
    }
}
