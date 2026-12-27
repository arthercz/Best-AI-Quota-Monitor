using System.Net;
using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class ClaudeAccountRecoveryTests
{
    [Fact]
    public void Startup_KeepsExpiredClaudeAccountWhenItCanRefresh()
    {
        var account = Account(expired: true);
        Assert.Same(account, Assert.Single(CredentialStore.SelectAccounts([account])));
    }

    [Fact]
    public void Startup_PrefersFreshWindowsTokenOverExpiredWslCopy()
    {
        var stale = Account(expired: true, source: "wsl:~/.claude/.credentials.json");
        var fresh = Account();
        Assert.Same(fresh, Assert.Single(CredentialStore.SelectAccounts([stale, fresh])));
    }

    [Fact]
    public void Startup_StillDeduplicatesValidClaudeAccounts()
    {
        var first = Account();
        Assert.Same(first, Assert.Single(CredentialStore.SelectAccounts([first, Account()])));
    }

    [Fact]
    public void Startup_DoesNotKeepUnrefreshableExpiredAccount()
    {
        var account = Account(expired: true);
        account.Credential.RefreshToken = "";
        Assert.Empty(CredentialStore.SelectAccounts([account]));
    }

    [Fact]
    public async Task Discovery_FindsClaudeAfterItWasMissingAtStartup()
    {
        using var codex = new ClaudeApiClient(new AccountInfo(ServiceType.Codex,
            new OAuthCredential { SourcePath = "codex-test-source" }, "codex"));
        var available = new List<AccountInfo>();
        Assert.Empty(await MainWindow.DiscoverMissingClaudeAccountsAsync([codex], () => available));

        var claude = Account();
        available.Add(claude);
        var recovered = await MainWindow.DiscoverMissingClaudeAccountsAsync([codex], () => available);
        Assert.Same(claude, Assert.Single(recovered));

        using var client = new ClaudeApiClient(recovered[0]);
        Assert.Empty(await MainWindow.DiscoverMissingClaudeAccountsAsync([codex, client],
            () => throw new InvalidOperationException("An existing account must not be rediscovered.")));
    }

    [Fact]
    public async Task Discovery_ReplacesNoCredentialsPlaceholder()
    {
        using var placeholder = new ClaudeApiClient(new AccountInfo(ServiceType.Claude,
            new OAuthCredential(), "no-credentials"));
        var account = Account();
        Assert.Same(account, Assert.Single(await MainWindow.DiscoverMissingClaudeAccountsAsync(
            [placeholder], () => [account])));
    }

    [Fact]
    public async Task Fetch_ReadsTokenRenewedByClaudeCodeBeforeRefreshingOldToken()
    {
        var path = Path.Combine(Path.GetTempPath(), $"claude-widget-test-{Guid.NewGuid():N}.json");
        try
        {
            var old = Account(expired: true, source: path);
            await WriteCredential(path, "cli-renewed-token");
            var tokens = new List<string?>();
            using var http = new HttpClient(new UsageHandler(tokens));
            using var client = new ClaudeApiClient(old, http);

            var usage = await client.GetUsageAsync();

            Assert.NotNull(usage);
            Assert.Equal(25, usage.Limits.Single(limit => limit.Label == "unified-5h").Utilization);
            Assert.Null(client.LastError);
            Assert.Equal(new[] { "cli-renewed-token" }, tokens);

            await WriteCredential(path, "cli-renewed-again");
            await client.GetUsageAsync(forceRefresh: true);
            Assert.Equal(new[] { "cli-renewed-token", "cli-renewed-again" }, tokens);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Fetch_TemporaryPartialCredentialWriteDoesNotDiscardWorkingToken()
    {
        var path = Path.Combine(Path.GetTempPath(), $"claude-widget-test-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{\"claudeAiOauth\":");
            var tokens = new List<string?>();
            using var http = new HttpClient(new UsageHandler(tokens));
            using var client = new ClaudeApiClient(Account(source: path), http);

            Assert.NotNull(await client.GetUsageAsync());
            Assert.Equal(new[] { "old-test-token" }, tokens);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Fetch_RateLimitedResponseStillShowsLimitState()
    {
        using var http = new HttpClient(new RateLimitedHandler());
        using var client = new ClaudeApiClient(Account(), http);

        var usage = await client.GetUsageAsync();

        Assert.NotNull(usage);
        var weekly = Assert.Single(usage.Limits);
        Assert.Equal("unified-7d", weekly.Label);
        Assert.Equal(100, weekly.Utilization);
        Assert.Null(client.LastError);
    }

    private static AccountInfo Account(bool expired = false, string source = "claude-test-source")
        => new(ServiceType.Claude, new OAuthCredential
        {
            AccessToken = "old-test-token",
            RefreshToken = "test-refresh",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(expired ? -1 : 1).ToUnixTimeMilliseconds(),
            SourcePath = source
        }, "claude-test");

    private static Task WriteCredential(string path, string accessToken)
        => File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            claudeAiOauth = new
            {
                accessToken,
                refreshToken = "test-refresh",
                expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds()
            }
        }));

    private sealed class RateLimitedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.Add("anthropic-ratelimit-unified-7d-utilization", "1.0");
            response.Headers.Add("anthropic-ratelimit-unified-7d-reset",
                DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds().ToString());
            return Task.FromResult(response);
        }
    }

    private sealed class UsageHandler(List<string?> tokens) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/v1/messages", request.RequestUri!.AbsolutePath);
            tokens.Add(request.Headers.Authorization?.Parameter);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("anthropic-ratelimit-unified-5h-utilization", "0.25");
            response.Headers.Add("anthropic-ratelimit-unified-5h-reset",
                DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds().ToString());
            return Task.FromResult(response);
        }
    }
}
