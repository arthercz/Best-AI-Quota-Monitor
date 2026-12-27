using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class CodexSessionUsageReaderTests
{
    private static string Event(string limitId, double used, long windowMinutes, long resetsAt) =>
        "{\"timestamp\":\"" + DateTimeOffset.UtcNow.ToString("O") + "\",\"type\":\"event_msg\",\"payload\":{\"rate_limits\":{\"limit_id\":\"" + limitId +
        "\",\"limit_name\":null,\"primary\":{\"used_percent\":" + used.ToString("0.0",
            System.Globalization.CultureInfo.InvariantCulture) +
        ",\"window_minutes\":" + windowMinutes +
        ",\"resets_at\":" + resetsAt + "},\"secondary\":null}}}";

    [Fact]
    public void Parse_LatestCodexEventWins()
    {
        var text = Event("codex", 34, 10080, 1791064016) + "\n" + Event("codex", 42, 10080, 1791064016);

        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(text);

        var limit = Assert.Single(limits!);
        Assert.Equal(42, limit.Utilization);
    }

    [Fact]
    public void Parse_SkipsNonCodexBucketsAndFallsBackToEarlierCodexEvent()
    {
        var text = Event("codex", 42, 10080, 1791064016) + "\n" +
                   Event("codex_bengalfox", 0, 300, 1788886243);

        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(text);

        var limit = Assert.Single(limits!);
        Assert.Equal(42, limit.Utilization);
        Assert.Equal("session-7d", limit.Label);
    }

    [Theory]
    [InlineData(300, "session-5h")]
    [InlineData(10080, "session-7d")]
    [InlineData(1440, "session-1d")]
    [InlineData(90, "session-90m")]
    public void Parse_LabelsWindowsByMinutes(long minutes, string expectedLabel)
    {
        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(
            Event("codex", 10, minutes, 1791064016));

        Assert.Equal(expectedLabel, Assert.Single(limits!).Label);
    }

    [Fact]
    public void Parse_MapsResetTimestampAndClampsUtilization()
    {
        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(
            Event("codex", 250, 10080, 1791064016));

        var limit = Assert.Single(limits!);
        Assert.Equal(100, limit.Utilization);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1791064016), limit.ResetsAt);
    }

    [Fact]
    public void Parse_ReadsBothWindowsWhenSecondaryPresent()
    {
        const string text = """
        {"payload":{"rate_limits":{"limit_id":"codex","limit_name":null,
          "primary":{"used_percent":5,"window_minutes":300,"resets_at":1790000000},
          "secondary":{"used_percent":42,"window_minutes":10080,"resets_at":1791064016}}}}
        """;

        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(text);

        Assert.Equal(2, limits!.Count);
        Assert.Equal("session-5h", limits[0].Label);
        Assert.Equal("session-7d", limits[1].Label);
    }

    [Fact]
    public void Parse_TruncatedLastEventFallsBackToEarlierValidOne()
    {
        var text = Event("codex", 42, 10080, 1791064016) + "\n" +
                   "{\"payload\":{\"rate_limits\":{\"limit_id\":\"codex\",\"primary\":{\"used_percent\":99";

        var limits = CodexSessionUsageReader.ParseLatestCodexRateLimits(text);

        var limit = Assert.Single(limits!);
        Assert.Equal(42, limit.Utilization);
    }

    [Fact]
    public void Parse_NoRateLimitsReturnsNull()
    {
        Assert.Null(CodexSessionUsageReader.ParseLatestCodexRateLimits("{\"type\":\"ping\"}"));
    }

    [Fact]
    public void TryReadLatestUsage_ReadsNewestSessionFile()
    {
        var home = CreateTempHome();
        try
        {
            var dayDir = DayDirectory(home, DateTime.Now);
            Directory.CreateDirectory(dayDir);
            var older = Path.Combine(dayDir, "rollout-old.jsonl");
            var newer = Path.Combine(dayDir, "rollout-new.jsonl");
            File.WriteAllText(older, Event("codex", 99, 10080, DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds()));
            File.WriteAllText(newer, Event("codex", 42, 10080, DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds()));
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);

            var limits = CodexSessionUsageReader.TryReadLatestUsage(home);

            Assert.Equal(42, Assert.Single(limits!).Utilization);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void TryReadLatestUsage_MissingSessionsDirectoryReturnsNull()
    {
        var home = CreateTempHome();
        try
        {
            Assert.Null(CodexSessionUsageReader.TryReadLatestUsage(home));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void TryReadLatestUsage_ResumedOldSessionOverridesStaleHundredPercent()
    {
        var home = CreateTempHome();
        try
        {
            var reset = DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds();
            var recentDir = DayDirectory(home, DateTime.Now.AddDays(-1));
            var resumedDir = DayDirectory(home, DateTime.Now.AddMonths(-2));
            Directory.CreateDirectory(recentDir);
            Directory.CreateDirectory(resumedDir);
            var stale = Path.Combine(recentDir, "rollout-stale.jsonl");
            var resumed = Path.Combine(resumedDir, "rollout-resumed.jsonl");
            File.WriteAllText(stale, Event("codex", 100, 10080, 1793905516));
            File.WriteAllText(resumed, Event("codex", 6, 10080, reset));
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-1));
            File.SetLastWriteTimeUtc(resumed, DateTime.UtcNow);

            var limit = Assert.Single(CodexSessionUsageReader.TryReadLatestUsage(home)!);
            Assert.Equal(6, limit.Utilization);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), limit.ResetsAt);

            File.AppendAllText(resumed, "\n" + Event("codex", 7, 10080, reset));
            Assert.Equal(7, Assert.Single(CodexSessionUsageReader.TryReadLatestUsage(home)!).Utilization);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    private static string CreateTempHome()
    {
        var path = Path.Combine(Path.GetTempPath(), "codex-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string DayDirectory(string home, DateTime day) =>
        Path.Combine(home, "sessions", day.ToString("yyyy"), day.ToString("MM"), day.ToString("dd"));
}
