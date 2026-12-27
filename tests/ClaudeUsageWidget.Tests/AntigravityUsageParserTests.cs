using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class AntigravityUsageParserTests
{
    [Fact]
    public void Parse_ReturnsBothSharedPoolsAndConvertsRemainingToUsed()
    {
        var usage = AntigravityUsageParser.Parse(
            """
            {
              "response": {
                "groups": [
                  {
                    "displayName": "Gemini Models",
                    "buckets": [
                      {
                        "bucketId": "gemini-weekly",
                        "window": "weekly",
                        "remainingFraction": 0.25,
                        "resetTime": "2026-12-11T12:00:00Z"
                      },
                      {
                        "bucketId": "gemini-5h",
                        "window": "5h",
                        "remainingFraction": 0.8,
                        "resetTime": "2026-12-08T17:00:00Z"
                      }
                    ]
                  },
                  {
                    "displayName": "Claude and GPT models",
                    "buckets": [
                      {
                        "bucketId": "3p-weekly",
                        "window": "weekly",
                        "remainingFraction": 0.5,
                        "resetTime": "2026-12-10T08:00:00Z"
                      },
                      {
                        "bucketId": "3p-5h",
                        "window": "5h",
                        "remainingFraction": 0.4,
                        "resetTime": "2026-12-08T16:00:00Z"
                      }
                    ]
                  }
                ]
              }
            }
            """);

        Assert.Equal(4, usage.Limits.Count);
        AssertLimit(usage, "antigravity-gemini-weekly", 75, "2026-12-11T12:00:00Z");
        AssertLimit(usage, "antigravity-gemini-5h", 20, "2026-12-08T17:00:00Z");
        AssertLimit(usage, "antigravity-claude-gpt-weekly", 50, "2026-12-10T08:00:00Z");
        AssertLimit(usage, "antigravity-claude-gpt-5h", 60, "2026-12-08T16:00:00Z");
    }

    [Fact]
    public void Parse_AcceptsRootGroupsAndZeroRemaining()
    {
        var usage = AntigravityUsageParser.Parse(
            """
            {
              "groups": [
                {
                  "displayName": "Gemini Models",
                  "buckets": [
                    {
                      "bucketId": "gemini-5h",
                      "window": "5h",
                      "remainingFraction": 0,
                      "resetTime": "2026-12-08T17:00:00Z"
                    }
                  ]
                }
              ]
            }
            """);

        AssertLimit(usage, "antigravity-gemini-5h", 100, "2026-12-08T17:00:00Z");
    }

    [Fact]
    public void ParseModels_ReadsFiveHourFallbackForBothPools()
    {
        var usage = AntigravityUsageParser.ParseModels(
            """
            {
              "models": {
                "gemini-3-pro": {
                  "displayName": "Gemini 3 Pro",
                  "quotaInfo": {"remainingFraction": 0.5, "resetTime": "2026-12-08T17:00:00Z"}
                },
                "claude-opus": {
                  "displayName": "Claude Opus",
                  "quotaInfo": {"remainingFraction": 1, "resetTime": "2026-12-08T19:00:00Z"}
                },
                "gpt-oss": {
                  "displayName": "GPT-OSS 120B",
                  "quotaInfo": {"remainingFraction": 0.8, "resetTime": "2026-12-08T18:00:00Z"}
                },
                "internal": {
                  "displayName": "",
                  "isInternal": true,
                  "quotaInfo": {"remainingFraction": 0, "resetTime": "2026-12-08T18:00:00Z"}
                }
              }
            }
            """);

        Assert.Equal(2, usage.Limits.Count);
        AssertLimit(usage, "antigravity-gemini-5h", 50, "2026-12-08T17:00:00Z");
        AssertLimit(usage, "antigravity-claude-gpt-5h", 20, "2026-12-08T18:00:00Z");
    }

    [Theory]
    [InlineData("""{"groups":[]}""")]
    [InlineData("""{"groups":[{"displayName":"Gemini Models","buckets":[{"bucketId":"gemini-5h","window":"5h","resetTime":"2026-12-08T17:00:00Z"}]}]}""")]
    [InlineData("""{"groups":[{"displayName":"Other","buckets":[{"bucketId":"other-5h","window":"5h","remainingFraction":0.5,"resetTime":"2026-12-08T17:00:00Z"}]}]}""")]
    public void Parse_RejectsMissingOrUnknownMeasurements(string json)
    {
        Assert.Throws<FormatException>(() => AntigravityUsageParser.Parse(json));
    }

    private static void AssertLimit(
        UsageData usage,
        string label,
        double utilization,
        string resetTime)
    {
        var limit = Assert.Single(usage.Limits, item => item.Label == label);
        Assert.Equal(utilization, limit.Utilization, precision: 6);
        Assert.Equal(DateTimeOffset.Parse(resetTime), limit.ResetsAt);
    }
}
