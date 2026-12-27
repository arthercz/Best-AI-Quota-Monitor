using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class AntigravityApiClientTests
{
    private static readonly DateTimeOffset SampleNow = DateTimeOffset.Parse("2026-12-08T15:00:00Z");
    private static readonly AntigravityCredential Credential = new(
        "access-token",
        "user@example.com",
        @"C:\state.vscdb",
        SampleNow.AddHours(2));

    [Fact]
    public async Task GetUsageAsync_LoadsProjectAndFetchesSharedQuotaSummary()
    {
        var handler = new RecordingHandler(
            JsonResponse("""{"cloudaicompanionProject":"project-123"}"""),
            JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(
            Credential,
            new FakePersistence(Credential),
            http, () => SampleNow);

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(usage);
        Assert.Equal(4, usage.Limits.Count);
        Assert.Equal(ServiceType.Antigravity, client.AccountService);
        Assert.Equal(Credential.AccountKey, client.AccountKey);
        Assert.Null(client.LastError);
        Assert.Equal(2, handler.Requests.Count);

        var setup = handler.Requests[0];
        Assert.Equal(
            "https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist",
            setup.Uri?.AbsoluteUri);
        Assert.Equal("Bearer", setup.AuthorizationScheme);
        Assert.Equal("access-token", setup.AuthorizationParameter);
        Assert.Equal("ANTIGRAVITY", ReadJson(setup.Body).GetProperty("metadata").GetProperty("ideType").GetString());

        var quota = handler.Requests[1];
        Assert.Equal(
            "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary",
            quota.Uri?.AbsoluteUri);
        Assert.Equal("project-123", ReadJson(quota.Body).GetProperty("project").GetString());
        Assert.Contains("antigravity/", quota.UserAgent);
    }

    [Fact]
    public async Task GetUsageAsync_FillsOnlyMissingSummaryBucketsFromModelQuota()
    {
        var handler = new RecordingHandler(
            JsonResponse("""{"cloudaicompanionProject":"project-123"}"""),
            JsonResponse(
                """
                {"groups":[
                  {"displayName":"Gemini Models","buckets":[
                    {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.8,"resetTime":"2026-12-11T12:00:00Z"},
                    {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9,"resetTime":"2026-12-08T17:00:00Z"}
                  ]},
                  {"displayName":"Claude and GPT models","buckets":[
                    {"bucketId":"3p-weekly","window":"weekly","remainingFraction":0.4,"resetTime":"2026-12-10T08:00:00Z"}
                  ]}
                ]}
                """),
            JsonResponse(
                """
                {"models":{
                  "gemini-3-pro":{"displayName":"Gemini 3 Pro","quotaInfo":{"remainingFraction":0.1,"resetTime":"2026-12-08T19:00:00Z"}},
                  "claude-opus":{"displayName":"Claude Opus","quotaInfo":{"remainingFraction":1,"resetTime":"2026-12-08T18:00:00Z"}}
                }}
                """));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(
            Credential,
            new FakePersistence(Credential),
            http, () => SampleNow);

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(usage);
        Assert.Equal(4, usage.Limits.Count);
        Assert.Equal(10, usage.Limits.Single(limit => limit.Label == "antigravity-gemini-5h").Utilization, precision: 6);
        Assert.Equal(0, usage.Limits.Single(limit => limit.Label == "antigravity-claude-gpt-5h").Utilization);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(
            "https://daily-cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels",
            handler.Requests[2].Uri?.AbsoluteUri);
        Assert.Equal("project-123", ReadJson(handler.Requests[2].Body).GetProperty("project").GetString());
    }

    [Fact]
    public async Task GetUsageAsync_NetworkFailureFallsBackToNextOfficialHost()
    {
        var handler = new RecordingHandler(
            new HttpRequestException("temporary"),
            JsonResponse("""{"cloudaicompanionProject":"project-123"}"""),
            JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(
            Credential,
            new FakePersistence(Credential),
            http, () => SampleNow);

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(usage);
        Assert.Equal(4, usage.Limits.Count);
        Assert.Equal(
            "https://daily-cloudcode-pa.sandbox.googleapis.com/v1internal:loadCodeAssist",
            handler.Requests[1].Uri?.AbsoluteUri);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsCachedUsageWhenLaterRequestFails()
    {
        var handler = new RecordingHandler(
            JsonResponse("""{"cloudaicompanionProject":"project-123"}"""),
            JsonResponse(QuotaJson),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(
            Credential,
            new FakePersistence(Credential),
            http, () => SampleNow);

        var first = await client.GetUsageAsync(forceRefresh: true);
        Assert.NotNull(first);
        var second = await client.GetUsageAsync(forceRefresh: true);

        Assert.Same(first, second);
        Assert.Equal("Antigravity 服务暂时不可用", client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_RejectsProjectlessResponseInsteadOfInventingFullQuota()
    {
        var handler = new RecordingHandler(JsonResponse("{}"));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(
            Credential,
            new FakePersistence(Credential),
            http, () => SampleNow);

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(usage);
        Assert.Equal("Antigravity 暂时无法读取额度", client.LastError);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetUsageAsync_RefreshesExpiredDesktopTokenInMemoryAndRetries()
    {
        var expired = Credential with
        {
            AccessToken = "expired-access-token",
            RefreshToken = "refresh-token",
            ExpiresAt = SampleNow.AddMinutes(-1)
        };
        var handler = new RecordingHandler(
            JsonResponse("""{"access_token":"new-access-token","expires_in":3599}"""),
            JsonResponse("""{"cloudaicompanionProject":"project-123"}"""),
            JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, new FakePersistence(expired), http, () => SampleNow, oauthClientSecret: "test-only");

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(usage);
        Assert.Equal(4, usage.Limits.Count);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("https://oauth2.googleapis.com/token", handler.Requests[0].Uri?.AbsoluteUri);
        Assert.Contains("grant_type=refresh_token", handler.Requests[0].Body);
        Assert.Contains("refresh_token=refresh-token", handler.Requests[0].Body);
        Assert.Equal("new-access-token", handler.Requests[1].AuthorizationParameter);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task ExpiredDesktopLoginCanUseCurrentSameAccountLoginWithoutRefreshSecret()
    {
        var expired = Credential with { ExpiresAt = SampleNow.AddMinutes(-1), AccessToken = "expired-test" };
        var current = Credential with { SourcePath = "other-configured-source", Email = "USER@example.com" };
        var handler = new RecordingHandler(JsonResponse("""{"cloudaicompanionProject":"project-123"}"""), JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, new FakePersistence(expired, current), http, () => SampleNow);

        var usage = await client.GetUsageAsync();

        Assert.NotNull(usage);
        Assert.Equal(4, usage.Limits.Count);
        Assert.Null(client.LastError);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("different@example.com", "user@example.com", 10)]
    [InlineData(null, null, 10)]
    [InlineData("user@example.com", "user@example.com", -1)]
    [InlineData("user@example.com", "user@example.com", null)]
    public async Task ExpiredLoginNeverBorrowsUnknownDifferentOrExpiredAccount(string? initialEmail, string? otherEmail, int? minutes)
    {
        var expired = Credential with { Email = initialEmail, ExpiresAt = SampleNow.AddMinutes(-1) };
        var other = Credential with { Email = otherEmail, AccessToken = "other-test", SourcePath = "other", ExpiresAt = minutes is int m ? SampleNow.AddMinutes(m) : null };
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, new FakePersistence(expired, other), http, () => SampleNow);
        Assert.Null(await client.GetUsageAsync());
        Assert.Contains("登录已过期", client.LastError);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task OfficialSignInRecoversWithoutRestartOrSecret()
    {
        var expired = Credential with { ExpiresAt = SampleNow.AddMinutes(-1), AccessToken = "expired-test" };
        var store = new FakePersistence(expired);
        var handler = new RecordingHandler(JsonResponse("""{"cloudaicompanionProject":"project-123"}"""), JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, store, http, () => SampleNow);
        Assert.Null(await client.GetUsageAsync());
        Assert.Empty(handler.Requests);
        store.Current = Credential;
        var recovered = await client.GetUsageAsync();
        Assert.NotNull(recovered);
        Assert.Equal(4, recovered.Limits.Count);
        Assert.Null(client.LastError);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectedLoginDoesNotTriggerAlternateSourceRequests()
    {
        var other = Credential with { AccessToken = "alternate-test", SourcePath = "other" };
        var store = new FakePersistence(Credential, other);
        var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(Credential, store, http, () => SampleNow);
        Assert.Null(await client.GetUsageAsync());
        Assert.Single(handler.Requests);
        Assert.Equal(0, store.AlternativeReads);
        Assert.Contains("重新登录", client.LastError);
    }

    [Fact]
    public async Task FreshOfficialLoginReplacesPreviouslyRefreshedRuntimeLogin()
    {
        var expired = Credential with { ExpiresAt = SampleNow.AddMinutes(-1), RefreshToken = "test-refresh" };
        var store = new FakePersistence(expired);
        var handler = new RecordingHandler(
            JsonResponse("""{"access_token":"runtime-test","expires_in":3600}"""),
            JsonResponse("""{"cloudaicompanionProject":"first"}"""), JsonResponse(QuotaJson),
            JsonResponse("""{"cloudaicompanionProject":"second"}"""), JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, store, http, () => SampleNow, oauthClientSecret: "test-only");
        Assert.NotNull(await client.GetUsageAsync());
        store.Current = Credential with { AccessToken = "fresh-test", ExpiresAt = SampleNow.AddMinutes(30) };
        Assert.NotNull(await client.GetUsageAsync(true));
        Assert.Equal("fresh-test", handler.Requests.Last().AuthorizationParameter);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task ForbiddenIsNotReportedAsAnExpiredSession()
    {
        var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(Credential, new FakePersistence(Credential), http, () => SampleNow);
        Assert.Null(await client.GetUsageAsync());
        Assert.Contains("权限", client.LastError);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetUsageAsync_ExpiredLoginHasActionableSafeError()
    {
        var expired = Credential with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(expired, new FakePersistence(expired), http);

        var usage = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(usage);
        Assert.Equal("Antigravity 登录已过期，请在 Antigravity 中重新登录", client.LastError);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain("access-token", client.LastError);
    }

    [Fact]
    public void MissingPoolIsMarkedUntilResetWithoutMutatingTheFreshSample()
    {
        var first = new UsageData
        {
            ObservedAt = SampleNow,
            Limits = [new() { Label = "antigravity-gemini-5h", Utilization = 60, ResetsAt = SampleNow.AddMinutes(3) }]
        };
        var fresh = new UsageData
        {
            ObservedAt = SampleNow.AddMinutes(1),
            Limits = [new() { Label = "antigravity-gemini-weekly", Utilization = 22, ResetsAt = SampleNow.AddDays(2) }]
        };
        var display = QuotaDisplay.MergeMissing(fresh, first, SampleNow.AddMinutes(1));
        Assert.Single(fresh.Limits);
        Assert.Equal(2, display.Limits.Count);
        Assert.Equal(SampleNow, display.Limits[1].CachedAt);
        var repeated = QuotaDisplay.MergeMissing(fresh, display, SampleNow.AddMinutes(2));
        Assert.Equal(SampleNow, repeated.Limits[1].CachedAt);
        Assert.Single(QuotaDisplay.WithoutExpired(repeated, SampleNow.AddMinutes(3)).Limits);
        first.Limits[0].ResetsAt = SampleNow.AddHours(2);
        Assert.Same(fresh, QuotaDisplay.MergeMissing(fresh, first, SampleNow.AddMinutes(5)));
    }

    [Fact]
    public async Task StableAccountRevalidatesProjectEveryTenMinutesOverOneThousandPolls()
    {
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        var login = Credential with { ExpiresAt = now.AddDays(2) };
        var responses = new List<object>();
        for (int i = 0; i < 1000; i++)
        {
            if (i % 10 == 0) responses.Add(JsonResponse("""{"cloudaicompanionProject":"test"}"""));
            responses.Add(JsonResponse(QuotaJson));
        }
        var handler = new RecordingHandler(responses.ToArray());
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(login, new FakePersistence(login), http, () => now);
        for (int i = 0; i < 1000; i++)
        {
            var data = await client.GetUsageAsync();
            Assert.Null(client.LastError);
            Assert.Equal(now, data!.ObservedAt);
            Assert.Equal(4, data.Limits.Count);
            now = now.AddMinutes(1);
        }
        Assert.Equal(1100, handler.Requests.Count);
        Assert.Equal(100, handler.Requests.Count(r => r.Uri!.AbsolutePath.EndsWith(":loadCodeAssist")));
    }

    [Fact]
    public async Task InvalidProjectIsRediscoveredOnNextAttempt()
    {
        var handler = new RecordingHandler(JsonResponse("""{"cloudaicompanionProject":"old"}"""), JsonResponse(QuotaJson),
            new HttpResponseMessage(HttpStatusCode.NotFound),
            JsonResponse("""{"cloudaicompanionProject":"new"}"""), JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(Credential, new FakePersistence(Credential), http, () => SampleNow);
        var original = await client.GetUsageAsync();
        Assert.NotNull(original);
        Assert.Same(original, await client.GetUsageAsync(true));
        Assert.NotNull(client.LastError);
        Assert.NotNull(await client.GetUsageAsync());
        Assert.Null(client.LastError);
        Assert.Equal("new", ReadJson(handler.Requests.Last().Body).GetProperty("project").GetString());
    }

    [Fact]
    public async Task ResetBypassesFreshCacheAndReusesTheSameProject()
    {
        var now = DateTimeOffset.Parse("2026-12-08T15:59:50Z");
        var handler = new RecordingHandler(
            JsonResponse("""{"cloudaicompanionProject":"first"}"""), JsonResponse(QuotaJson),
            JsonResponse(QuotaJson.Replace("T16:00:00Z", "T21:00:00Z")));
        using var http = new HttpClient(handler);
        var login = Credential with { ExpiresAt = now.AddDays(1) };
        using var client = new AntigravityApiClient(login, new FakePersistence(login), http, () => now);
        var first = await client.GetUsageAsync();
        Assert.NotNull(first);
        Assert.Same(first, await client.GetUsageAsync());
        now = now.AddSeconds(10);
        var second = await client.GetUsageAsync();
        Assert.NotSame(first, second);
        Assert.NotNull(second);
        Assert.All(second.Limits, limit => Assert.True(limit.ResetsAt > now));
        Assert.Equal(3, handler.Requests.Count);
        Assert.EndsWith(":retrieveUserQuotaSummary", handler.Requests.Last().Uri!.AbsoluteUri);
    }

    [Fact]
    public async Task OptionalModelsTimeoutDoesNotEraseValidSummary()
    {
        var handler = new RecordingHandler(JsonResponse("""{"cloudaicompanionProject":"first"}"""),
            JsonResponse(QuotaJson.Replace("\"3p-5h\",\"window\":\"5h\"", "\"3p-5h\",\"window\":\"unknown\"")),
            new TaskCanceledException(), new TaskCanceledException(), new TaskCanceledException());
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(Credential, new FakePersistence(Credential), http,
            () => DateTimeOffset.Parse("2026-12-08T15:00:00Z"));
        var data = await client.GetUsageAsync();
        Assert.NotNull(data);
        Assert.Equal(3, data.Limits.Count);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task RateLimitStopsHostFanoutAndHonorsRetryAfter()
    {
        var now = DateTimeOffset.Parse("2026-12-08T15:00:00Z");
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(40));
        var handler = new RecordingHandler(limited, JsonResponse("""{"cloudaicompanionProject":"first"}"""), JsonResponse(QuotaJson));
        using var http = new HttpClient(handler);
        using var client = new AntigravityApiClient(Credential, new FakePersistence(Credential), http, () => now);
        Assert.Null(await client.GetUsageAsync());
        Assert.Null(await client.GetUsageAsync(true));
        Assert.Single(handler.Requests);
        now = now.AddSeconds(41);
        Assert.NotNull(await client.GetUsageAsync());
        Assert.Null(client.LastError);
    }

    private const string QuotaJson =
        """
        {
          "groups": [
            {
              "displayName": "Gemini Models",
              "buckets": [
                {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.75,"resetTime":"2026-12-11T12:00:00Z"},
                {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9,"resetTime":"2026-12-08T17:00:00Z"}
              ]
            },
            {
              "displayName": "Claude and GPT models",
              "buckets": [
                {"bucketId":"3p-weekly","window":"weekly","remainingFraction":0.5,"resetTime":"2026-12-10T08:00:00Z"},
                {"bucketId":"3p-5h","window":"5h","remainingFraction":0.4,"resetTime":"2026-12-08T16:00:00Z"}
              ]
            }
          ]
        }
        """;

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static JsonElement ReadJson(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class FakePersistence(AntigravityCredential? credential, AntigravityCredential? alternative = null)
        : IAntigravityCredentialPersistence
    {
        public AntigravityCredential? Current { get; set; } = credential;
        public Task<AntigravityCredential?> ReadAsync(string sourcePath) => Task.FromResult(Current);
        public int AlternativeReads { get; private set; }
        public Task<AntigravityCredential?> FindActiveLoginAsync(AntigravityCredential expired, DateTimeOffset now)
        {
            AlternativeReads++;
            return Task.FromResult(alternative);
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string Body,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string UserAgent);

    private sealed class RecordingHandler(params object[] responses) : HttpMessageHandler
    {
        private int _index;
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Headers.UserAgent.ToString()));
            if (_index >= responses.Length)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            var next = responses[_index++];
            if (next is Exception exception)
                throw exception;
            return (HttpResponseMessage)next;
        }
    }
}
