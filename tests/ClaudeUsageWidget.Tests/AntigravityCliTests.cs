using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class AntigravityCliTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-27T12:00:00Z");
    private const string Sample = """
        {"status":"SUCCESS","num_turns":0,"response":"ignore display text",
        "command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.33,"reset_time":"2026-12-28T12:00:00Z"},
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.95,"reset_time":"2026-12-27T12:00:20Z"}]},
          {"name":"Claude and GPT models","buckets":[
            {"id":"3p-weekly","window":"weekly","remaining_fraction":1.0,"reset_time":"1970-01-01T00:00:00Z"},
            {"id":"3p-5h","window":"5h","remaining_fraction":0.35,"reset_time":"2026-12-27T15:30:00Z"}]}
        ]}}}
        """;

    [Fact]
    public void OfficialUsageKeepsZeroWithoutInventingAResetTime()
    {
        var data = AntigravityUsageParser.ParseCli(Sample, Now);
        Assert.Equal(Now, data.ObservedAt);
        var slots = QuotaCardLayout.Create(data.Limits, ServiceType.Antigravity).DisplaySlots;
        Assert.Equal([5, 67, 65, 0], slots.Select(s => (int)Math.Round(s.Limit!.Utilization)));
        var weekly = slots[^1].Limit!;
        Assert.True(weekly.ResetUnknown);
        Assert.Contains("未提供", UsageFormat.FormatQuotaTooltip("C周", weekly, Now));
        Assert.DoesNotContain("已重置", UsageFormat.FormatQuotaTooltip("C周", weekly, Now));
        Assert.Equal(4, QuotaDisplay.WithoutExpired(data, Now.AddSeconds(5)).Limits.Count);
        Assert.Equal(3, QuotaDisplay.WithoutExpired(data, Now.AddSeconds(20)).Limits.Count);
        Assert.DoesNotContain(QuotaDisplay.WithoutExpired(data, Now.AddMinutes(5)).Limits, l => l.ResetUnknown);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"reset_time\":null")]
    public void FullyUnusedPoolMayHaveNoResetField(string reset)
    {
        var data = AntigravityUsageParser.ParseCli(Sample.Replace(",\"reset_time\":\"1970-01-01T00:00:00Z\"", reset), Now);
        Assert.Equal(4, data.Limits.Count);
        var unused = Assert.Single(data.Limits, l => l.ResetUnknown);
        Assert.Equal("antigravity-claude-gpt-weekly", unused.Label);
        Assert.Equal(0, unused.Utilization);
    }

    [Fact]
    public void MissingResetIsNotAcceptedForUsedWindows()
    {
        var noReset = Sample.Replace("reset_time", "missing").Replace("1.0", "0.6");
        Assert.Throws<FormatException>(() => AntigravityUsageParser.ParseCli(noReset, Now));
    }

    [Theory]
    [InlineData("SUCCESS", "ERROR")]
    [InlineData("\"usage\"", "\"other\"")]
    [InlineData("remaining_fraction", "missing")]
    [InlineData("reset_time\":\"", "reset_time\":\"malformed-")]
    [InlineData("\"num_turns\":0", "\"num_turns\":1")]
    public void UnrelatedOrIncompleteOutputIsNotFreshQuota(string field, string replacement) =>
        Assert.Throws<FormatException>(() => AntigravityUsageParser.ParseCli(Sample.Replace(field, replacement), Now));

    [Fact]
    public async Task CliCoalescesAndRechecksAtWindowBoundary()
    {
        var now = Now;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var client = new AntigravityCliClient(_ => { calls++; return gate.Task; }, () => now);
        var first = client.GetUsageAsync();
        Assert.Same(first, client.GetUsageAsync(true));
        gate.SetResult(Sample);
        var data = await first;
        Assert.NotNull(data);
        Assert.Null(client.LastError);
        now = Now.AddSeconds(5);
        Assert.Same(data, await client.GetUsageAsync());
        Assert.Equal(1, calls);
        now = Now.AddSeconds(20);
        Assert.Equal(3, (await client.GetUsageAsync())!.Limits.Count);
        Assert.Equal(2, calls);
        await client.GetUsageAsync(true);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task FailedQueryNeverExposesCommandOutputAndNextPollCanRecover()
    {
        int calls = 0;
        using var client = new AntigravityCliClient(_ => Task.FromResult(++calls == 1 ? "private output" : Sample), () => Now);
        Assert.Null(await client.GetUsageAsync());
        Assert.NotNull(client.LastError);
        Assert.DoesNotContain("private output", client.LastError);
        Assert.NotNull(await client.GetUsageAsync());
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task DisposalCancelsOutstandingQuery()
    {
        using var client = new AntigravityCliClient(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Sample;
        }, () => Now);
        var query = client.GetUsageAsync();
        client.Dispose();
        Assert.Null(await query.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
