using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GrokApiClientTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly GrokCredentialSource Source =
        new(@"C:\fake\auth.json", "https://auth.x.ai::client-1");

    [Fact]
    public async Task GetUsageAsync_SendsOfficialRequestAndReturnsLimit()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(result);
        var limit = Assert.Single(result.Limits);
        Assert.Equal("grok-weekly", limit.Label);
        Assert.Equal(42.5, limit.Utilization);
        var request = Assert.Single(usageHandler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(
            "https://cli-chat-proxy.grok.com/v1/billing?format=credits",
            request.Uri?.AbsoluteUri);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal(credential.AccessToken, request.AuthorizationParameter);
        Assert.Equal("xai-grok-cli", request.Header("X-XAI-Token-Auth"));
        Assert.Equal(credential.UserId, request.Header("x-userid"));
        Assert.Equal("1.0.34", request.Header("x-grok-client-version"));
        Assert.Contains("application/json", request.Accept);
        Assert.Equal(ServiceType.Grok, client.AccountService);
        Assert.Equal(credential.AccountKey, client.AccountKey);
        Assert.Equal(Source.DisplayPath, client.CredentialPath);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_UsesFreshCacheWithoutRequestingAndForceBypassesIt()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(percent: 50));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var now = Now;
        var client = CreateClient(
            credential,
            persistence,
            usageHttp,
            oauthHttp,
            utcNow: () => now);

        var first = await client.GetUsageAsync(forceRefresh: true);
        var readsAfterFirst = persistence.ReadAttempts;
        now = now.AddSeconds(59);
        var cached = await client.GetUsageAsync();

        Assert.Same(first, cached);
        Assert.Equal(readsAfterFirst, persistence.ReadAttempts);
        Assert.Equal(1, usageHandler.Attempts);

        var forced = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotSame(first, forced);
        Assert.Equal(2, usageHandler.Attempts);
        Assert.True(persistence.ReadAttempts > readsAfterFirst);
    }

    [Fact]
    public async Task GetUsageAsync_CoalescesConcurrentForcedFetches()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse()) { HoldResponse = true };
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var firstTask = client.GetUsageAsync(forceRefresh: true);
        await usageHandler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var secondTask = client.GetUsageAsync(forceRefresh: true);
        usageHandler.ReleaseResponse.TrySetResult(true);

        var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(1));
        var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Same(first, second);
        Assert.Equal(1, usageHandler.Attempts);
    }

    [Fact]
    public async Task GetUsageAsync_ForcesOneRefreshAfterUnauthorizedThenUsesNewToken()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized),
            UsageResponse());
        var oauthHandler = new QueueHandler(OAuthResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(oauthHandler);
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(result);
        Assert.Equal(2, usageHandler.Attempts);
        Assert.Equal(1, oauthHandler.Attempts);
        Assert.Equal("new-access", usageHandler.Requests[1].AuthorizationParameter);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsCachedValueAfterRetryableFailureWithChineseError()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            UsageResponse(),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("raw-body-secret")
            },
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("raw-body-secret")
            });
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var delays = new List<TimeSpan>();
        var client = CreateClient(
            credential,
            persistence,
            usageHttp,
            oauthHttp,
            delay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var first = await client.GetUsageAsync(forceRefresh: true);
        var fallback = await client.GetUsageAsync(forceRefresh: true);

        Assert.Same(first, fallback);
        Assert.Equal("Grok 服务暂时不可用", client.LastError);
        Assert.Equal(3, usageHandler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
        AssertSafe(client);
    }

    [Fact]
    public async Task GetUsageAsync_PromptsForLoginWhenCredentialIsMissing()
    {
        var credential = Credential();
        var persistence = new FakePersistence(null);
        using var usageHttp = new HttpClient(new QueueHandler());
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal("未找到 Grok 登录，请运行 grok login", client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotRetryProtocolOrPayloadFailure()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(JsonResponse(HttpStatusCode.NotFound, "{}"));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(1, usageHandler.Attempts);
        Assert.Equal("Grok 暂时无法读取额度", client.LastError);
        AssertSafe(client);
    }

    private static GrokApiClient CreateClient(
        GrokCredential credential,
        IGrokCredentialPersistence persistence,
        HttpClient usageHttp,
        HttpClient oauthHttp,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var refresher = new GrokTokenRefresher(
            oauthHttp,
            persistence,
            utcNow ?? (() => Now),
            (_, _) => Task.CompletedTask);
        return new GrokApiClient(
            credential,
            persistence,
            usageHttp,
            refresher,
            utcNow ?? (() => Now),
            delay ?? ((_, _) => Task.CompletedTask));
    }

    private static GrokCredential Credential() => new(
        "access-secret",
        "refresh-secret",
        Now.AddHours(1),
        "user-1",
        null,
        null,
        "https://auth.x.ai",
        "client-1",
        "grok:fake-account",
        Source,
        "{}");

    private static HttpResponseMessage UsageResponse(double percent = 42.5) =>
        JsonResponse(HttpStatusCode.OK, $$"""
        {
          "config": {
            "creditUsagePercent": {{percent}},
            "currentPeriod": {
              "type": "USAGE_PERIOD_TYPE_WEEKLY",
              "start": "2026-09-15T00:00:00Z",
              "end": "2026-09-22T00:00:00Z"
            },
            "monthlyLimit": { "val": 2000 },
            "used": { "val": 850 }
          }
        }
        """);

    private static HttpResponseMessage OAuthResponse() =>
        JsonResponse(HttpStatusCode.OK, """
        {
          "access_token": "new-access",
          "refresh_token": "new-refresh",
          "expires_in": 3600
        }
        """);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static void AssertSafe(GrokApiClient client)
    {
        var text = client.LastError ?? string.Empty;
        Assert.DoesNotContain("access-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("new-access", text, StringComparison.Ordinal);
        Assert.DoesNotContain("new-refresh", text, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-body-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Source.Path, text, StringComparison.Ordinal);
    }

    private sealed class FakePersistence(GrokCredential? current) : IGrokCredentialPersistence
    {
        private readonly object _sync = new();
        private GrokCredential? _current = current;
        private int _readAttempts;

        internal int ReadAttempts => Volatile.Read(ref _readAttempts);

        public Task<GrokCredential?> ReadAsync(
            GrokCredentialSource source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _readAttempts);
            lock (_sync)
                return Task.FromResult(_current);
        }

        public Task<bool> ReplaceIfUnchangedAsync(
            GrokCredential expected,
            GrokCredential updated,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
                _current = updated;
            return Task.FromResult(true);
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        IReadOnlyList<string> Accept,
        IReadOnlyDictionary<string, string> Headers)
    {
        internal string? Header(string name) =>
            Headers.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class QueueHandler(params object[] responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<object> _responses = new(responses);
        private int _attempts;

        internal int Attempts => Volatile.Read(ref _attempts);
        internal List<CapturedRequest> Requests { get; } = [];
        internal bool HoldResponse { get; init; }
        internal TaskCompletionSource<bool> RequestStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> ReleaseResponse { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
                headers[header.Key] = string.Join(",", header.Value);
            lock (Requests)
            {
                Requests.Add(new CapturedRequest(
                    request.Method,
                    request.RequestUri,
                    request.Headers.Authorization?.Scheme,
                    request.Headers.Authorization?.Parameter,
                    request.Headers.Accept.Select(value => value.MediaType ?? string.Empty).ToArray(),
                    headers));
            }
            RequestStarted.TrySetResult(true);
            if (HoldResponse)
                await ReleaseResponse.Task.WaitAsync(cancellationToken);
            if (!_responses.TryDequeue(out var response))
                throw new InvalidOperationException("No fake response configured.");
            return response switch
            {
                HttpResponseMessage message => message,
                Exception exception => throw exception,
                _ => throw new InvalidOperationException("Unsupported fake response.")
            };
        }
    }
}
