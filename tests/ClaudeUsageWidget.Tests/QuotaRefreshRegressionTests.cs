using System.Net;
using System.Text;
using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class QuotaRefreshRegressionTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "quota-regression-" + Guid.NewGuid().ToString("N"));

    public QuotaRefreshRegressionTests() => Directory.CreateDirectory(Path.Combine(_home, "sessions"));
    public void Dispose() => Directory.Delete(_home, recursive: true);

    private void WriteSession(string name, double used, DateTimeOffset observed, DateTimeOffset modified,
        DateTimeOffset? reset = null)
    {
        var path = Path.Combine(_home, "sessions", name + ".jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            timestamp = observed,
            type = "event_msg",
            payload = new
            {
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new
                    {
                        used_percent = used,
                        window_minutes = 10080,
                        resets_at = (reset ?? DateTimeOffset.UtcNow.AddDays(5)).ToUnixTimeSeconds()
                    }
                }
            }
        }));
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
    }

    [Fact]
    public void NewerQuotaWinsEvenWhenOldQuotaFileWasModifiedLater()
    {
        var now = DateTimeOffset.UtcNow;
        WriteSession("fresh", 6, now.AddSeconds(-30), now.AddSeconds(-10));
        for (var i = 0; i < 5; i++)
            WriteSession("resumed-old-" + i, 100, now.AddDays(-1), now);
        Assert.Equal(6, Assert.Single(CodexSessionUsageReader.TryReadLatestUsage(_home)!).Utilization);
    }

    [Fact]
    public void RecentlyTouchedFileDoesNotMakeOldQuotaFresh()
    {
        var now = DateTimeOffset.UtcNow;
        WriteSession("stale", 100, now.AddHours(-1), now);
        Assert.Null(CodexSessionUsageReader.TryReadLatestUsage(_home));
    }

    [Fact]
    public void QuotaPastItsResetIsNotReturnedAsCurrentUsage()
    {
        var now = DateTimeOffset.UtcNow;
        WriteSession("reset", 100, now.AddSeconds(-30), now, now.AddSeconds(-1));
        Assert.Null(CodexSessionUsageReader.TryReadLatestUsage(_home));
    }

    [Fact]
    public async Task CodexReloadsRenewedAuthWithoutRestart()
    {
        var path = Path.Combine(_home, "auth.json");
        var token = Jwt("same-account", DateTimeOffset.UtcNow.AddDays(1));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            tokens = new
            { access_token = token, refresh_token = "dummy-refresh" }
        }));
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"rate_limit":{"primary_window":{"used_percent":6,"limit_window_seconds":604800,"reset_at":1990000000}}}""")
        });
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex, new OAuthCredential
        {
            AccessToken = Jwt("same-account", DateTimeOffset.UtcNow.AddHours(-1)),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds(),
            SourcePath = path
        }, "codex"), http);
        var result = await client.GetUsageAsync();
        Assert.NotNull(result);
        Assert.Equal(6, Assert.Single(result.Limits).Utilization);
        Assert.Null(client.LastError);
        Assert.Equal(token, Assert.Single(handler.Tokens));
    }

    [Fact]
    public async Task EmptyResponseAfterSuccessSetsAnErrorInsteadOfSilentCacheSuccess()
    {
        var calls = 0;
        using var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (++calls == 1) response.Headers.Add("anthropic-ratelimit-unified-7d-utilization", "0.17");
            return response;
        });
        using var http = new HttpClient(handler);
        using var client = Claude(http);
        Assert.NotNull(await client.GetUsageAsync());
        await client.GetUsageAsync(forceRefresh: true);
        Assert.NotNull(client.LastError);
    }

    [Fact]
    public void FailedRefreshIsVisibleEvenWithCachedPercentage()
    {
        Assert.Equal(FloatingUsageState.Error, FloatingUsageSummary.Calculate(100, false, true).State);
        Assert.Null(FloatingUsageSummary.Calculate(100, false, true).Percent);
    }

    [Fact]
    public void SnapshotCacheDetectsNewerFilesRewritesRemovalAndReset()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new Dictionary<string, CodexSessionUsageReader.CachedFile>();
        UsageData? Read(int seconds) => CodexSessionUsageReader.TryReadLatestSnapshot(_home, now.AddSeconds(seconds), cache);
        WriteSession("one", 7, now, now);
        var first = Read(0);
        Assert.NotNull(first);
        Assert.Same(first, Read(1));
        WriteSession("two", 8, now.AddSeconds(2), now.AddSeconds(2));
        Assert.Equal(8, Assert.Single(Read(3)!.Limits).Utilization);
        File.Delete(Path.Combine(_home, "sessions", "two.jsonl"));
        Assert.Same(first, Read(4));
        WriteSession("one", 63, now.AddSeconds(5), now.AddSeconds(5), now.AddSeconds(25));
        Assert.Equal(63, Assert.Single(Read(6)!.Limits).Utilization);
        Assert.Null(Read(30));
        Assert.Null(Read(310));
    }

    [Fact]
    public void CacheReusesNonQuotaScansButDetectsAppendedMeasurementsAndLockedFiles()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new Dictionary<string, CodexSessionUsageReader.CachedFile>();
        var path = Path.Combine(_home, "sessions", "secondary.jsonl");
        File.WriteAllText(path, "{\"payload\":{\"rate_limits\":null}}\n");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now, cache));
        Assert.Empty(cache);
        Assert.Null(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now, cache));
        var negative = Assert.Single(cache).Value;
        Assert.Null(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now.AddSeconds(1), cache));
        Assert.Same(negative, Assert.Single(cache).Value);
        WriteSession("primary", 24, now, now);
        var row = Path.Combine(_home, "sessions", "primary.jsonl");
        File.AppendAllText(path, File.ReadAllText(row));
        File.Delete(row);
        var data = CodexSessionUsageReader.TryReadLatestSnapshot(_home, now.AddSeconds(2), cache);
        Assert.Equal(24, Assert.Single(data!.Limits).Utilization);
    }

    [Fact]
    public void FutureQuotaBecomesEligibleWithoutAnotherFileWrite()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new Dictionary<string, CodexSessionUsageReader.CachedFile>();
        WriteSession("active", 20, now, now);
        WriteSession("future", 45, now.AddSeconds(90), now);
        var future = Path.Combine(_home, "sessions", "future.jsonl");
        File.AppendAllText(Path.Combine(_home, "sessions", "active.jsonl"), "\n" + File.ReadAllText(future));
        File.Delete(future);
        var first = CodexSessionUsageReader.TryReadLatestSnapshot(_home, now, cache);
        Assert.Equal(20, first!.Limits.Single().Utilization);
        var second = CodexSessionUsageReader.TryReadLatestSnapshot(_home, now.AddMinutes(1), cache);
        Assert.Equal(45, second!.Limits.Single().Utilization);
    }

    [Fact]
    public async Task CodexClientCacheCannotExtendTheFiveMinuteSnapshotLifetime()
    {
        var clock = new TestClock();
        var path = Path.Combine(_home, "auth.json");
        var token = Jwt("account", clock.Now.AddDays(1));
        File.WriteAllText(path, JsonSerializer.Serialize(new { tokens = new { access_token = token } }));
        File.SetLastWriteTimeUtc(path, clock.Now.AddHours(-1).UtcDateTime);
        WriteSession("near-cutoff", 9, clock.Now.AddSeconds(-295), clock.Now);
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"rate_limit":{"primary_window":{"used_percent":23,"reset_at":1990000000,"limit_window_seconds":604800}}}""")
        });
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex, new OAuthCredential
        {
            AccessToken = token,
            ExpiresAt = long.MaxValue,
            SourcePath = path
        }, "codex"), http, clock);
        Assert.Equal(9, Assert.Single((await client.GetUsageAsync())!.Limits).Utilization);
        Assert.Empty(handler.Tokens);
        clock.Now = clock.Now.AddSeconds(6);
        Assert.Equal(23, Assert.Single((await client.GetUsageAsync())!.Limits).Utilization);
        Assert.Single(handler.Tokens);
    }

    [Fact]
    public void CodexTailHandlesBomOutOfOrderEventsEqualTimestampsAndPartialLines()
    {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_home, "sessions", "active.jsonl");
        string Row(int value, int age)
        {
            WriteSession("active", value, now.AddSeconds(-age), now);
            return File.ReadAllText(path);
        }
        var rows = Row(10, 1) + "\r\n" + Row(45, 1) + "\n" + Row(85, 60) + "\n{\"rate_limits\":";
        File.WriteAllText(path, rows, Encoding.UTF8);
        Assert.Equal(45, Assert.Single(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now)!.Limits).Utilization);
        File.WriteAllText(path, new string('中', 180000) + "\n" + rows);
        Assert.Equal(45, Assert.Single(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now)!.Limits).Utilization);
        File.WriteAllText(path, Row(10, 1), Encoding.UTF8);
        Assert.Equal(10, Assert.Single(CodexSessionUsageReader.TryReadLatestSnapshot(_home, now)!.Limits).Utilization);
    }

    [Fact]
    public async Task CodexOverlappingRefreshesShareOneRequest()
    {
        var handler = new PausedHandler();
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex,
            new OAuthCredential { AccessToken = "test", ExpiresAt = long.MaxValue }, "codex"), http);
        var first = client.GetUsageAsync();
        for (int i = 0; i < 1000; i++) Assert.Same(first, client.GetUsageAsync(true));
        handler.Complete.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"rate_limit":{"primary_window":{"used_percent":4,"reset_at":1990000000,"limit_window_seconds":18000}}}""")
        });
        Assert.NotNull(await first);
        Assert.Equal(1, handler.Count);
    }

    private sealed class PausedHandler : HttpMessageHandler
    {
        public int Count { get; private set; }
        public TaskCompletionSource<HttpResponseMessage> Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Complete.Task;
        }
    }

    [Fact]
    public async Task CodexThrottlingIsNotRetriedUntilRetryAfter()
    {
        var clock = new TestClock();
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) }
        });
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex,
            new OAuthCredential { AccessToken = "test", ExpiresAt = long.MaxValue }, "codex"), http, clock);
        Assert.Null(await client.GetUsageAsync());
        Assert.Null(await client.GetUsageAsync(true));
        Assert.Single(handler.Tokens);
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Null(await client.GetUsageAsync());
        Assert.Equal(2, handler.Tokens.Count);
    }

    [Fact]
    public void HiddenCodexDoesNotPollAndRefreshesOnReturn()
    {
        Assert.False(MainWindow.ShouldFetchUsage(ServiceType.Codex, false));
        Assert.True(MainWindow.ShouldFetchWhenShown(true, ServiceType.Codex, false, true, true));
        Assert.False(MainWindow.ShouldFetchWhenShown(false, ServiceType.Codex, false, true, true));
    }

    [Fact]
    public void CodexMissingMeasurementsCannotBePresentedAsZero()
    {
        Assert.Null(CodexSessionUsageReader.ParseLatestCodexRateLimits(
            """{"rate_limits":{"limit_id":"codex","primary":{"window_minutes":300,"resets_at":1990000000}}}"""));
    }

    [Fact]
    public async Task CodexRejectsMissingAndExpiredOnlineMeasurements()
    {
        var responses = new Queue<string>([
            """{"rate_limit":{"primary_window":{"reset_at":1990000000,"limit_window_seconds":18000}}}""",
            """{"rate_limit":{"primary_window":{"used_percent":100,"reset_at":1,"limit_window_seconds":18000}}}""",
            """{"rate_limit":{"primary_window":{"used_percent":0,"reset_at":1990000000,"limit_window_seconds":18000}}}"""
        ]);
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responses.Dequeue())
        }));
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex,
            new OAuthCredential { AccessToken = "test", ExpiresAt = long.MaxValue }, "codex"), http);
        Assert.Null(await client.GetUsageAsync(true));
        Assert.Null(await client.GetUsageAsync(true));
        Assert.Equal(0, Assert.Single((await client.GetUsageAsync(true))!.Limits).Utilization);
    }

    [Fact]
    public void HiddenClaudeDoesNotPollAndFetchesWhenShown()
    {
        Assert.False(MainWindow.ShouldFetchUsage(ServiceType.Claude, false));
        Assert.True(MainWindow.ShouldFetchUsage(ServiceType.Claude, true));
        Assert.True(MainWindow.ShouldFetchWhenShown(true, ServiceType.Claude, false, true, true));
    }

    [Fact]
    public async Task ClaudePollsEveryFiveMinutesAndManualRefreshBypassesCache()
    {
        var clock = new TestClock();
        using var handler = new Handler(_ => UsageResponse(clock.GetUtcNow().AddDays(1)));
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Claude,
            new OAuthCredential { AccessToken = "dummy", ExpiresAt = long.MaxValue }, "claude"), http, clock);
        var first = await client.GetUsageAsync();
        clock.Now += TimeSpan.FromMinutes(4);
        Assert.Same(first, await client.GetUsageAsync());
        Assert.Single(handler.Tokens);
        Assert.Equal(clock.Now.AddMinutes(-4), first!.ObservedAt);
        clock.Now += TimeSpan.FromMinutes(1);
        var second = await client.GetUsageAsync();
        Assert.NotSame(first, second);
        Assert.Equal(2, handler.Tokens.Count);
        await client.GetUsageAsync(forceRefresh: true);
        Assert.Equal(3, handler.Tokens.Count);
    }

    [Fact]
    public async Task FailedRefreshPreservesSampleTimeAndNextAttemptRecovers()
    {
        var clock = new TestClock();
        var calls = 0;
        using var handler = new Handler(_ => ++calls == 2
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : UsageResponse(clock.Now.AddDays(1)));
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Claude,
            new OAuthCredential { AccessToken = "dummy", ExpiresAt = long.MaxValue }, "claude"), http, clock);
        var original = await client.GetUsageAsync();
        var observed = original!.ObservedAt;
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Same(original, await client.GetUsageAsync(forceRefresh: true));
        Assert.NotNull(client.LastError);
        Assert.Equal(observed, original.ObservedAt);
        var recovered = await client.GetUsageAsync();
        Assert.Null(client.LastError);
        Assert.Equal(clock.Now, recovered!.ObservedAt);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ResetInvalidatesCacheBeforeNormalPollingInterval()
    {
        var clock = new TestClock();
        using var handler = new Handler(_ => UsageResponse(clock.Now.AddSeconds(30)));
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Claude,
            new OAuthCredential { AccessToken = "dummy", ExpiresAt = long.MaxValue }, "claude"), http, clock);
        var first = await client.GetUsageAsync();
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.NotSame(first, await client.GetUsageAsync());
        Assert.Equal(2, handler.Tokens.Count);
    }

    [Fact]
    public void StartupRetainsExpiredCodexSourceForLaterRenewal()
    {
        var account = new AccountInfo(ServiceType.Codex, new OAuthCredential
        {
            AccessToken = Jwt("same-account", DateTimeOffset.UtcNow.AddDays(-1)),
            ExpiresAt = 1,
            SourcePath = Path.Combine(_home, "auth.json")
        }, "codex");
        Assert.Same(account, Assert.Single(CredentialStore.SelectAccounts([account])));
    }

    [Fact]
    public async Task ReloadDoesNotSilentlyAssignAnotherAccountsQuota()
    {
        var path = Path.Combine(_home, "auth.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            tokens = new
            { access_token = Jwt("different-account", DateTimeOffset.UtcNow.AddDays(1)) }
        }));
        using var handler = new Handler(_ => throw new InvalidOperationException("Must not issue HTTP for another account"));
        using var http = new HttpClient(handler);
        using var client = new ClaudeApiClient(new AccountInfo(ServiceType.Codex, new OAuthCredential
        {
            AccessToken = Jwt("original-account", DateTimeOffset.UtcNow.AddDays(1)),
            ExpiresAt = long.MaxValue,
            SourcePath = path
        }, "codex"), http);
        Assert.Null(await client.GetUsageAsync());
        Assert.Contains("account changed", client.LastError);
        Assert.Empty(handler.Tokens);
    }

    private static HttpResponseMessage UsageResponse(DateTimeOffset reset)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("anthropic-ratelimit-unified-7d-utilization", "0.17");
        response.Headers.Add("anthropic-ratelimit-unified-7d-reset", reset.ToUnixTimeSeconds().ToString());
        return response;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static ClaudeApiClient Claude(HttpClient http) => new(new AccountInfo(ServiceType.Claude,
        new OAuthCredential { AccessToken = "dummy", ExpiresAt = long.MaxValue }, "claude"), http);

    internal static string Jwt(string id, DateTimeOffset expiry) => "e30." + Convert.ToBase64String(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { sub = id, exp = expiry.ToUnixTimeSeconds() })))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".dummy";

    internal sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string?> Tokens { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Tokens.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(respond(request));
        }
    }
}
