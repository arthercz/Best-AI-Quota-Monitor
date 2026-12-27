using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class KimiApiClientTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 8, 19, 20, 0, 0, TimeSpan.Zero);
    private static readonly KimiCredentialSource Source =
        new(KimiCredentialOrigin.Windows, @"C:\fake\kimi-code.json");

    [Fact]
    public async Task GetUsageAsync_SendsOfficialRequestAndReturnsBothLimits()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(result);
        Assert.Collection(result.Limits,
            fiveHour => Assert.Equal("kimi-5h", fiveHour.Label),
            weekly => Assert.Equal("kimi-weekly", weekly.Label));
        var request = Assert.Single(usageHandler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.kimi.com/coding/v1/usages", request.Uri?.AbsoluteUri);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.Equal(credential.AccessToken, request.AuthorizationParameter);
        Assert.Contains("application/json", request.Accept);
        Assert.Equal(ServiceType.Kimi, client.AccountService);
        Assert.Equal(credential.AccountKey, client.AccountKey);
        Assert.Equal(Source.DisplayPath, client.CredentialPath);
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_UsesFreshCacheWithoutReadingOrRequestingAndForceBypassesIt()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(used: 50));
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

    [Theory]
    [InlineData(FailureKind.Timeout, "超时")]
    [InlineData(FailureKind.Transport, "网络")]
    [InlineData(FailureKind.Server, "暂时")]
    public async Task GetUsageAsync_ReturnsCachedValueAfterRetryableFailure(
        FailureKind failureKind,
        string safeWord)
    {
        var credential = Credential();
        var failure = Failure(failureKind);
        var usageHandler = new QueueHandler(UsageResponse(), failure, Failure(failureKind));
        var persistence = new FakePersistence(credential);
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
        Assert.Contains(safeWord, client.LastError);
        Assert.Equal(3, usageHandler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
        AssertSafe(client);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsNullAfterRetryableFailureWithoutCache()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpRequestException("transport-detail"),
            new HttpRequestException("transport-detail"));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(2, usageHandler.Attempts);
        Assert.Contains("网络", client.LastError);
        AssertSafe(client);
    }

    [Fact]
    public async Task GetUsageAsync_ForcesOneRefreshAfterInitialUnauthorizedThenUsesNewToken()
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

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GetUsageAsync_StopsAfterAuthenticationRemainsInvalid(HttpStatusCode finalStatus)
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized),
            new HttpResponseMessage(finalStatus));
        var oauthHandler = new QueueHandler(OAuthResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(oauthHandler);
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(2, usageHandler.Attempts);
        Assert.Equal(1, oauthHandler.Attempts);
        Assert.Contains("登录已失效", client.LastError);
        AssertSafe(client);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task GetUsageAsync_RetriesTemporaryStatusOnce(HttpStatusCode statusCode)
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpResponseMessage(statusCode),
            UsageResponse());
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

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(result);
        Assert.Equal(2, usageHandler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }

    [Fact]
    public async Task GetUsageAsync_RetriesTransportFailureOnceThenSucceeds()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpRequestException("transport-detail"),
            UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.NotNull(result);
        Assert.Equal(2, usageHandler.Attempts);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "{raw-body-secret")]
    public async Task GetUsageAsync_DoesNotRetryProtocolOrPayloadFailure(
        HttpStatusCode statusCode,
        string body)
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(JsonResponse(statusCode, body));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(1, usageHandler.Attempts);
        Assert.Equal("Kimi 暂时无法读取额度", client.LastError);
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
        Assert.Equal("未找到 Kimi 登录，请运行 kimi login", client.LastError);
    }

    [Theory]
    [InlineData(RefreshFailure.Authentication, "登录已失效")]
    [InlineData(RefreshFailure.Io, "暂时")]
    public async Task GetUsageAsync_MapsRefreshFailureSafelyAndReturnsCache(
        RefreshFailure refreshFailure,
        string safeWord)
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        var oauthHandler = refreshFailure == RefreshFailure.Authentication
            ? new QueueHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized))
            : new QueueHandler();
        using var oauthHttp = new HttpClient(oauthHandler);
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);
        var cached = await client.GetUsageAsync(forceRefresh: true);

        persistence.ReadExceptionOnAttempt = refreshFailure == RefreshFailure.Io
            ? persistence.ReadAttempts + 2
            : null;
        persistence.ReadException = refreshFailure == RefreshFailure.Io
            ? new IOException("io-detail")
            : null;
        persistence.Current = credential with { ExpiresAtUnixSeconds = Now.ToUnixTimeSeconds() };

        var fallback = await client.GetUsageAsync(forceRefresh: true);

        Assert.Same(cached, fallback);
        Assert.Contains(safeWord, client.LastError);
        AssertSafe(client);
    }

    [Fact]
    public async Task GetUsageAsync_ClearsPreviousErrorAfterSuccess()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound),
            UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        Assert.Null(await client.GetUsageAsync(forceRefresh: true));
        Assert.NotNull(client.LastError);

        Assert.NotNull(await client.GetUsageAsync(forceRefresh: true));
        Assert.Null(client.LastError);
    }

    [Fact]
    public async Task GetUsageAsync_CreatesAndDisposesEveryRequestAndResponse()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var firstContent = new TrackingHttpContent("retry-body-secret");
        var secondContent = new TrackingHttpContent(UsageJson());
        var firstResponse = new TrackingHttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = firstContent
        };
        var secondResponse = new TrackingHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = secondContent
        };
        var usageHandler = new QueueHandler(firstResponse, secondResponse)
        {
            AttachRequestContentMarker = true
        };
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        Assert.NotNull(await client.GetUsageAsync(forceRefresh: true));

        Assert.Equal(2, usageHandler.RequestInstances.Count);
        Assert.NotSame(usageHandler.RequestInstances[0], usageHandler.RequestInstances[1]);
        Assert.All(usageHandler.RequestContentMarkers, marker => Assert.True(marker.IsDisposed));
        Assert.True(firstResponse.IsDisposed);
        Assert.True(secondResponse.IsDisposed);
        Assert.True(firstContent.IsDisposed);
        Assert.True(secondContent.IsDisposed);
    }

    [Fact]
    public void Dispose_ReleasesOnlyOwnedHttpClientAndIsIdempotent()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var injectedHandler = new QueueHandler();
        var injectedHttp = new HttpClient(injectedHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var injectedClient = CreateClient(credential, persistence, injectedHttp, oauthHttp);

        injectedClient.Dispose();
        injectedClient.Dispose();

        Assert.Equal(0, injectedHandler.DisposeCount);
        injectedHttp.Dispose();

        var ownedHandler = new QueueHandler();
        var ownedHttp = new HttpClient(ownedHandler);
        var ownedClient = CreateClient(
            credential,
            persistence,
            ownedHttp,
            oauthHttp,
            ownsUsageHttpClient: true);

        ownedClient.Dispose();
        ownedClient.Dispose();

        Assert.Equal(1, ownedHandler.DisposeCount);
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
    public async Task PublicTextAndToStringNeverExposeSensitiveDetails()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(JsonResponse(
            HttpStatusCode.BadRequest,
            "raw-body-secret"));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        await client.GetUsageAsync(forceRefresh: true);

        AssertSafe(client);
        Assert.DoesNotContain("access-secret", client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-secret", client.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("raw-body-secret", client.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetUsageAsync_CompletesSafelyWhenCredentialReadThrowsUnexpectedException()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential)
        {
            ReadExceptionOnAttempt = 1,
            ReadException = new Exception(Source.Path)
        };
        using var usageHttp = new HttpClient(new QueueHandler());
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Null(result);
        Assert.NotNull(client.LastError);
        AssertSafe(client);
    }

    [Theory]
    [InlineData(IdentityDrift.Account)]
    [InlineData(IdentityDrift.Source)]
    public async Task GetUsageAsync_RejectsCredentialIdentityDriftBeforeFirstRequest(
        IdentityDrift drift)
    {
        var credential = Credential();
        var persistence = new FakePersistence(Drift(credential, drift));
        var usageHandler = new QueueHandler(UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(0, usageHandler.Attempts);
        Assert.NotNull(client.LastError);
        AssertSafe(client);
    }

    [Theory]
    [InlineData(IdentityDrift.Account)]
    [InlineData(IdentityDrift.Source)]
    public async Task GetUsageAsync_ReturnsOldCacheWhenCredentialIdentityDrifts(
        IdentityDrift drift)
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(used: 80));
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);
        var cached = await client.GetUsageAsync(forceRefresh: true);
        persistence.Current = Drift(credential, drift);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Same(cached, result);
        Assert.Equal(1, usageHandler.Attempts);
        Assert.NotNull(client.LastError);
        AssertSafe(client);
    }

    [Theory]
    [InlineData(IdentityDrift.Account)]
    [InlineData(IdentityDrift.Source)]
    public async Task GetUsageAsync_RejectsIdentityDriftReturnedByRefresher(
        IdentityDrift drift)
    {
        var credential = Credential();
        var changed = Drift(credential, drift);
        var persistence = new FakePersistence(credential)
        {
            ReadResult = attempt => attempt == 2 ? changed : credential
        };
        var usageHandler = new QueueHandler(UsageResponse());
        using var usageHttp = new HttpClient(usageHandler);
        using var oauthHttp = new HttpClient(new QueueHandler());
        var client = CreateClient(credential, persistence, usageHttp, oauthHttp);

        var result = await client.GetUsageAsync(forceRefresh: true);

        Assert.Null(result);
        Assert.Equal(0, usageHandler.Attempts);
        Assert.NotNull(client.LastError);
        AssertSafe(client);
    }

    [Fact]
    public async Task GetUsageAsync_UsesCacheJustBeforeSixtySeconds()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(used: 80));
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
        now = now.AddMilliseconds(59_999);

        var result = await client.GetUsageAsync();

        Assert.Same(first, result);
        Assert.Equal(1, usageHandler.Attempts);
    }

    [Fact]
    public async Task GetUsageAsync_ExpiresCacheAtExactlySixtySeconds()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(used: 80));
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
        now = now.AddSeconds(60);

        var result = await client.GetUsageAsync();

        Assert.NotSame(first, result);
        Assert.Equal(2, usageHandler.Attempts);
    }

    [Fact]
    public async Task GetUsageAsync_ExpiresCacheWhenClockMovesBackward()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(UsageResponse(), UsageResponse(used: 80));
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
        now = now.AddSeconds(-1);

        var result = await client.GetUsageAsync();

        Assert.NotSame(first, result);
        Assert.Equal(2, usageHandler.Attempts);
    }

    [Fact]
    public async Task GetUsageAsync_ClearsFailedConcurrentFetchSoNextForceCanSucceed()
    {
        var credential = Credential();
        var persistence = new FakePersistence(credential);
        var usageHandler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            UsageResponse())
        {
            HoldResponse = true
        };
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
        Assert.Null(first);
        Assert.Equal(2, usageHandler.Attempts);

        var recovered = await client.GetUsageAsync(forceRefresh: true)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.NotNull(recovered);
        Assert.Equal(3, usageHandler.Attempts);
        Assert.Null(client.LastError);
    }

    private static KimiApiClient CreateClient(
        KimiCredential credential,
        IKimiCredentialPersistence persistence,
        HttpClient usageHttp,
        HttpClient oauthHttp,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        bool ownsUsageHttpClient = false)
    {
        var refresher = new KimiTokenRefresher(
            oauthHttp,
            persistence,
            utcNow ?? (() => Now),
            (_, _) => Task.CompletedTask);
        return new KimiApiClient(
            credential,
            persistence,
            usageHttp,
            refresher,
            utcNow ?? (() => Now),
            delay ?? ((_, _) => Task.CompletedTask),
            ownsUsageHttpClient);
    }

    private static KimiCredential Credential() => new(
        "access-secret",
        "refresh-secret",
        Now.AddHours(1).ToUnixTimeSeconds(),
        900,
        "openid",
        "Bearer",
        "kimi:stable-account",
        Source,
        "{}");

    private static KimiCredential Drift(KimiCredential credential, IdentityDrift drift) =>
        drift == IdentityDrift.Account
            ? credential with { AccountKey = credential.AccountKey + credential.AccountKey }
            : credential with
            {
                Source = new KimiCredentialSource(
                    credential.Source.Origin,
                    credential.Source.Path + credential.Source.Path)
            };

    private static HttpResponseMessage UsageResponse(double used = 25) =>
        JsonResponse(HttpStatusCode.OK, UsageJson(used));

    private static string UsageJson(double used = 25) => $$"""
        {
          "usage": { "used": "40", "limit": "1000", "resetTime": "2026-08-24T12:00:00Z" },
          "limits": [{
            "window": { "duration": 300, "timeUnit": "TIME_UNIT_MINUTE" },
            "detail": { "used": {{used}}, "limit": 100, "resetTime": "2026-08-19T21:00:00Z" }
          }]
        }
        """;

    private static HttpResponseMessage OAuthResponse() =>
        JsonResponse(HttpStatusCode.OK, """
        {
          "access_token":"new-access",
          "refresh_token":"new-refresh",
          "expires_in":900,
          "scope":"openid",
          "token_type":"Bearer"
        }
        """);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static object Failure(FailureKind kind) => kind switch
    {
        FailureKind.Timeout => new TaskCanceledException("timeout-detail"),
        FailureKind.Transport => new HttpRequestException("transport-detail"),
        _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("raw-body-secret")
        }
    };

    private static void AssertSafe(KimiApiClient client)
    {
        var text = client.LastError ?? string.Empty;
        Assert.DoesNotContain("access-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("new-access", text, StringComparison.Ordinal);
        Assert.DoesNotContain("new-refresh", text, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-body-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("transport-detail", text, StringComparison.Ordinal);
        Assert.DoesNotContain("timeout-detail", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Source.Path, text, StringComparison.Ordinal);
    }

    public enum FailureKind { Timeout, Transport, Server }
    public enum RefreshFailure { Authentication, Io }
    public enum IdentityDrift { Account, Source }

    private sealed class FakePersistence(KimiCredential? current) : IKimiCredentialPersistence
    {
        private readonly object _sync = new();
        private KimiCredential? _current = current;
        private int _readAttempts;

        internal KimiCredential? Current
        {
            get { lock (_sync) return _current; }
            set { lock (_sync) _current = value; }
        }

        internal int ReadAttempts => Volatile.Read(ref _readAttempts);
        internal int? ReadExceptionOnAttempt { get; set; }
        internal Exception? ReadException { get; set; }
        internal Func<int, KimiCredential?>? ReadResult { get; set; }

        public Task<KimiCredential?> ReadAsync(
            KimiCredentialSource source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = Interlocked.Increment(ref _readAttempts);
            if (ReadResult is not null)
                return Task.FromResult(ReadResult(attempt));
            if (attempt == ReadExceptionOnAttempt)
                throw ReadException ?? new IOException("io-detail");
            lock (_sync)
                return Task.FromResult(_current);
        }

        public Task<bool> ReplaceIfUnchangedAsync(
            KimiCredential expected,
            KimiCredential updated,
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
        IReadOnlyList<string> Accept);

    private sealed class QueueHandler(params object[] responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<object> _responses = new(responses);
        private int _attempts;
        private int _disposeCount;

        internal int Attempts => Volatile.Read(ref _attempts);
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal List<CapturedRequest> Requests { get; } = [];
        internal List<HttpRequestMessage> RequestInstances { get; } = [];
        internal List<TrackingHttpContent> RequestContentMarkers { get; } = [];
        internal bool AttachRequestContentMarker { get; init; }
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
            lock (Requests)
            {
                Requests.Add(new CapturedRequest(
                    request.Method,
                    request.RequestUri,
                    request.Headers.Authorization?.Scheme,
                    request.Headers.Authorization?.Parameter,
                    request.Headers.Accept.Select(value => value.MediaType ?? string.Empty).ToArray()));
                RequestInstances.Add(request);
                if (AttachRequestContentMarker)
                {
                    var marker = new TrackingHttpContent(string.Empty);
                    request.Content = marker;
                    RequestContentMarkers.Add(marker);
                }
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Increment(ref _disposeCount);
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingHttpContent(string body) : HttpContent
    {
        private readonly byte[] _body = Encoding.UTF8.GetBytes(body);
        internal bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingHttpResponseMessage(HttpStatusCode statusCode)
        : HttpResponseMessage(statusCode)
    {
        internal bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
