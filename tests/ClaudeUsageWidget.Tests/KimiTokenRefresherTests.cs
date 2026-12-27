using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class KimiTokenRefresherTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
    private static readonly KimiCredentialSource Source =
        new(KimiCredentialOrigin.Windows, @"C:\fake\kimi-code.json");

    [Fact]
    public async Task EnsureFreshAsync_FarFromThreshold_DoesNotSendRequestAndReturnsCurrentFile()
    {
        var supplied = Credential("supplied-access", "supplied-refresh", expiresAt: Now.ToUnixTimeSeconds() + 700);
        var current = Credential("current-access", "current-refresh", expiresAt: Now.ToUnixTimeSeconds() + 700);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler();
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(supplied);

        Assert.True(ReferenceEquals(current, result), "The current persisted credential was not returned.");
        Assert.Equal(0, handler.Attempts);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(299)]
    public async Task EnsureFreshAsync_AtOrInsideThreshold_RefreshesOnce(long remainingSeconds)
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds() + remainingSeconds, expiresIn: 600);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, handler.Attempts);
        Assert.True(result.AccessToken == "new-access", "The refreshed access token was not returned.");
    }

    [Fact]
    public async Task EnsureFreshAsync_UsesHalfExpiresInWhenItExceedsFiveMinutes()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds() + 600, expiresIn: 1_200);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_ForceRefreshesFreshCredential()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds() + 10_000);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current, forceRefresh: true);

        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_ForcedAgainAfterStoreReserializesJson_SendsAnotherRequest()
    {
        var current = Credential(
            "old-access",
            "old-refresh",
            Now.ToUnixTimeSeconds() + 10_000,
            originalJson: """{"future":true}""");
        var persistence = new FakePersistence(current)
        {
            ReserializeOriginalJsonOnReplace = true
        };
        var handler = new QueueHandler(
            SuccessResponse(),
            SuccessResponse("newer-access", "newer-refresh"));
        var refresher = CreateRefresher(handler, persistence);

        var firstResult = await refresher.EnsureFreshAsync(current, forceRefresh: true);
        var secondResult = await refresher.EnsureFreshAsync(firstResult, forceRefresh: true);

        Assert.Equal(2, handler.Attempts);
        Assert.Equal("newer-access", secondResult.AccessToken);
        Assert.Equal("newer-refresh", secondResult.RefreshToken);
    }

    [Fact]
    public async Task EnsureFreshAsync_SendsOfficialFormRequest()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://auth.kimi.com/api/oauth/token", request.Uri?.AbsoluteUri);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Contains("application/json", request.Accept);
        Assert.Equal(3, request.Form.Count);
        Assert.True(request.Form.TryGetValue("client_id", out var clientId), "client_id is missing.");
        Assert.True(clientId == "17e5f671-d194-4dfb-9706-5516cb48c098", "client_id is incorrect.");
        Assert.True(request.Form.TryGetValue("grant_type", out var grantType), "grant_type is missing.");
        Assert.True(grantType == "refresh_token", "grant_type is incorrect.");
        Assert.True(request.Form.TryGetValue("refresh_token", out var refreshToken), "refresh_token is missing.");
        Assert.True(refreshToken == "old-refresh", "refresh_token is incorrect.");
    }

    [Fact]
    public async Task EnsureFreshAsync_MapsSuccessfulResponseAndWritesWithCas()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds(), originalJson: "{\"future\":true}");
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(HttpStatusCode.OK, """
        {
          "access_token":"new-access",
          "refresh_token":"new-refresh",
          "expires_in":"900",
          "scope":null,
          "token_type":null
        }
        """));
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, persistence.WriteAttempts);
        Assert.True(ReferenceEquals(current, persistence.LastExpected), "CAS did not receive the current credential.");
        Assert.True(ReferenceEquals(result, persistence.LastUpdated), "CAS did not receive the returned update.");
        Assert.True(result.AccessToken == "new-access", "The access token was not mapped.");
        Assert.True(result.RefreshToken == "new-refresh", "The refresh token was not mapped.");
        Assert.Equal(900, result.ExpiresInSeconds);
        Assert.Equal(Now.ToUnixTimeSeconds() + 900, result.ExpiresAtUnixSeconds);
        Assert.Equal(string.Empty, result.Scope);
        Assert.Equal("Bearer", result.TokenType);
        Assert.Equal(current.AccountKey, result.AccountKey);
        Assert.Equal(current.Source, result.Source);
        Assert.Equal(current.OriginalJson, result.OriginalJson);
    }

    [Fact]
    public async Task EnsureFreshAsync_BlankTokenType_FallsBackToBearerBeforePersistence()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current)
        {
            RejectBlankTokenType = true
        };
        var handler = new QueueHandler(JsonResponse(HttpStatusCode.OK, """
        {
          "access_token":"new-access",
          "refresh_token":"new-refresh",
          "expires_in":900,
          "token_type":"   ",
          "detail":"response-secret"
        }
        """));
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal("Bearer", result.TokenType);
        Assert.Equal(1, persistence.WriteAttempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_TwoConcurrentCallsForOldCredential_SendOneRequest()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse()) { HoldResponse = true };
        var refresher = CreateRefresher(handler, persistence);

        var firstTask = refresher.EnsureFreshAsync(current);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = refresher.EnsureFreshAsync(current);
        handler.ReleaseResponse.TrySetResult(true);
        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(1, handler.Attempts);
        Assert.All(results, result =>
            Assert.True(result.AccessToken == "new-access", "A concurrent caller did not receive the new access token."));
    }

    [Fact]
    public async Task EnsureFreshAsync_TwoConcurrentForcedCallsForOldCredential_SendOneRequest()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds() + 10_000);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse()) { HoldResponse = true };
        var refresher = CreateRefresher(handler, persistence);

        var firstTask = refresher.EnsureFreshAsync(current, forceRefresh: true);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = refresher.EnsureFreshAsync(current, forceRefresh: true);
        handler.ReleaseResponse.TrySetResult(true);
        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(1, handler.Attempts);
        Assert.All(results, result =>
            Assert.True(result.AccessToken == "new-access", "A forced concurrent caller did not receive the new access token."));
    }

    [Fact]
    public async Task EnsureFreshAsync_TwoConcurrentCalls_WhenRefreshRemainsInsideThreshold_SendOneRequest()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            SuccessResponse(expiresIn: 120),
            SuccessResponse(expiresIn: 120))
        {
            HoldResponse = true
        };
        var refresher = CreateRefresher(handler, persistence);

        var firstTask = refresher.EnsureFreshAsync(current);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = refresher.EnsureFreshAsync(current);
        Assert.False(secondTask.IsCompleted, "The second caller did not wait behind the active refresh.");
        handler.ReleaseResponse.TrySetResult(true);
        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(1, handler.Attempts);
        Assert.All(results, result =>
            Assert.Equal(Now.ToUnixTimeSeconds() + 120, result.ExpiresAtUnixSeconds));
    }

    [Fact]
    public async Task EnsureFreshAsync_TwoConcurrentForcedCalls_WhenTokensStaySame_SendOneRequest()
    {
        var current = Credential("same-access", "same-refresh", Now.ToUnixTimeSeconds() + 10_000);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            SuccessResponse("same-access", "same-refresh", expiresIn: 900),
            SuccessResponse("same-access", "same-refresh", expiresIn: 1_200))
        {
            HoldResponse = true
        };
        var refresher = CreateRefresher(handler, persistence);

        var firstTask = refresher.EnsureFreshAsync(current, forceRefresh: true);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondTask = refresher.EnsureFreshAsync(current, forceRefresh: true);
        Assert.False(secondTask.IsCompleted, "The second forced caller did not wait behind the active refresh.");
        handler.ReleaseResponse.TrySetResult(true);
        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(1, handler.Attempts);
        Assert.All(results, result =>
        {
            Assert.Equal("same-access", result.AccessToken);
            Assert.Equal("same-refresh", result.RefreshToken);
            Assert.Equal(Now.ToUnixTimeSeconds() + 900, result.ExpiresAtUnixSeconds);
        });
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenCliAlreadyStoredFreshCredential_ReturnsItWithoutRequest()
    {
        var supplied = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var cliCredential = Credential("cli-access", "cli-refresh", Now.ToUnixTimeSeconds() + 10_000);
        var persistence = new FakePersistence(cliCredential);
        var handler = new QueueHandler();
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(supplied);

        Assert.Equal(0, handler.Attempts);
        Assert.True(ReferenceEquals(cliCredential, result), "The fresh CLI credential was not returned.");
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenCasLosesRace_ReturnsCliCredential()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var cliCredential = Credential("cli-access", "cli-refresh", Now.ToUnixTimeSeconds() + 10_000);
        var persistence = new FakePersistence(current)
        {
            ReplaceSucceeds = false,
            ConflictCredential = cliCredential
        };
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, handler.Attempts);
        Assert.True(ReferenceEquals(cliCredential, result), "The credential written by the CLI was not returned.");
        Assert.True(result.AccessToken != "new-access", "An unpersisted refresh result was returned.");
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenCasLosesRaceAndCredentialDisappears_ThrowsSafeIOException()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current) { ReplaceSucceeds = false };
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<IOException>(() => refresher.EnsureFreshAsync(current));

        AssertSafe(exception);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task EnsureFreshAsync_AuthenticationStatus_DoesNotRetry(HttpStatusCode statusCode)
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            statusCode,
            "[]"));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<KimiAuthenticationException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_InvalidGrant_DoesNotRetry()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            HttpStatusCode.BadRequest,
            """{"error":"invalid_grant","detail":"response-secret"}"""));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<KimiAuthenticationException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        AssertSafe(exception);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task EnsureFreshAsync_RetryableStatusThenSuccess_RetriesOnce(HttpStatusCode statusCode)
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var delays = new List<TimeSpan>();
        var handler = new QueueHandler(
            JsonResponse(statusCode, """{"detail":"response-secret"}"""),
            SuccessResponse());
        var refresher = CreateRefresher(handler, persistence, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(2, handler.Attempts);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(1), delays[0]);
        Assert.True(result.AccessToken == "new-access", "The retry did not return the refreshed access token.");
    }

    [Fact]
    public async Task EnsureFreshAsync_TransportFailureThenSuccess_RetriesOnce()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            new HttpRequestException("simulated transport failure"),
            SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(2, handler.Attempts);
        Assert.True(result.AccessToken == "new-access", "The transport retry did not return the refreshed access token.");
    }

    [Fact]
    public async Task EnsureFreshAsync_TransportTimeoutThenSuccess_RetriesOnce()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            new TaskCanceledException("simulated timeout detail"),
            SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(2, handler.Attempts);
        Assert.Equal("new-access", result.AccessToken);
    }

    [Fact]
    public async Task EnsureFreshAsync_ThreeTransportTimeouts_StopsAfterThirdAttemptWithSafeError()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            new TaskCanceledException("simulated timeout detail"),
            new TaskCanceledException("simulated timeout detail"),
            new TaskCanceledException("simulated timeout detail"));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<KimiOAuthException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(3, handler.Attempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_ThreeRetryableFailures_ThrowsSafeErrorAfterBackoff()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var delays = new List<TimeSpan>();
        var handler = new QueueHandler(
            JsonResponse(HttpStatusCode.ServiceUnavailable, """{"detail":"response-secret"}"""),
            new HttpRequestException("simulated transport failure"),
            JsonResponse(HttpStatusCode.GatewayTimeout, """{"detail":"response-secret"}"""));
        var refresher = CreateRefresher(handler, persistence, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var exception = await Assert.ThrowsAsync<KimiOAuthException>(() => refresher.EnsureFreshAsync(current));

        Assert.Equal(3, handler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_OtherClientError_DoesNotRetry()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            HttpStatusCode.BadRequest,
            """{"error":"unsupported_grant_type","detail":"response-secret"}"""));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<KimiOAuthException>(() => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Theory]
    [InlineData(InvalidResponseCase.MissingAccess)]
    [InlineData(InvalidResponseCase.MissingRefresh)]
    [InlineData(InvalidResponseCase.NonPositiveExpires)]
    [InlineData(InvalidResponseCase.InvalidExpires)]
    [InlineData(InvalidResponseCase.BadJson)]
    [InlineData(InvalidResponseCase.NonObjectJson)]
    public async Task EnsureFreshAsync_InvalidSuccessResponse_DoesNotWrite(InvalidResponseCase responseCase)
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            HttpStatusCode.OK,
            InvalidResponseBody(responseCase)));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<KimiOAuthException>(() => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_CallerCancellation_DoesNotRetry()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        using var cancellation = new CancellationTokenSource();
        var handler = new QueueHandler(new Func<CancellationToken, Task<HttpResponseMessage>>(token =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));
        var refresher = CreateRefresher(handler, persistence);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => refresher.EnsureFreshAsync(current, cancellationToken: cancellation.Token));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_CallerCancellationDuringBackoff_DoesNotSendAnotherRequest()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(HttpStatusCode.ServiceUnavailable, "{}"));
        using var cancellation = new CancellationTokenSource();
        var delayStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var refresher = CreateRefresher(handler, persistence, async (_, token) =>
        {
            delayStarted.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var refreshTask = refresher.EnsureFreshAsync(
            current,
            cancellationToken: cancellation.Token);
        var delayToken = await delayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cancellation.Token, delayToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refreshTask);
        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_RetryCreatesAndDisposesEachRequestAndResponse()
    {
        var current = Credential("old-access", "old-refresh", Now.ToUnixTimeSeconds());
        var persistence = new FakePersistence(current);
        var firstResponseContent = new TrackingHttpContent("{}");
        var secondResponseContent = new TrackingHttpContent("""
        {
          "access_token":"new-access",
          "refresh_token":"new-refresh",
          "expires_in":900
        }
        """);
        var firstResponse = new TrackingHttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = firstResponseContent
        };
        var secondResponse = new TrackingHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = secondResponseContent
        };
        var handler = new QueueHandler(firstResponse, secondResponse);
        var requestContents = new List<TrackingHttpContent>();
        HttpRequestMessage RequestFactory(KimiCredential _)
        {
            var content = new TrackingHttpContent("x=y", "application/x-www-form-urlencoded");
            requestContents.Add(content);
            return new HttpRequestMessage(HttpMethod.Post, "https://auth.kimi.com/api/oauth/token")
            {
                Content = content
            };
        }
        var refresher = CreateRefresher(
            handler,
            persistence,
            requestFactory: RequestFactory);

        await refresher.EnsureFreshAsync(current);

        Assert.Equal(2, handler.Attempts);
        Assert.Equal(2, handler.RequestInstances.Count);
        Assert.NotSame(handler.RequestInstances[0], handler.RequestInstances[1]);
        Assert.Equal(2, requestContents.Count);
        Assert.NotSame(requestContents[0], requestContents[1]);
        Assert.All(requestContents, content => Assert.True(content.IsDisposed));
        Assert.True(firstResponse.IsDisposed);
        Assert.True(secondResponse.IsDisposed);
        Assert.True(firstResponseContent.IsDisposed);
        Assert.True(secondResponseContent.IsDisposed);
    }

    private static void AssertSafe(Exception exception)
    {
        var text = exception.ToString();
        Assert.True(!text.Contains("old-access", StringComparison.Ordinal), "Exception text leaked a fake access token.");
        Assert.True(!text.Contains("old-refresh", StringComparison.Ordinal), "Exception text leaked a fake refresh token.");
        Assert.True(!text.Contains("new-access", StringComparison.Ordinal), "Exception text leaked a refreshed access token.");
        Assert.True(!text.Contains("new-refresh", StringComparison.Ordinal), "Exception text leaked a refreshed refresh token.");
        Assert.True(!text.Contains("response-secret", StringComparison.Ordinal), "Exception text leaked a fake response.");
        Assert.True(!text.Contains("simulated transport failure", StringComparison.Ordinal), "Exception text leaked a transport detail.");
        Assert.True(!text.Contains("simulated timeout detail", StringComparison.Ordinal), "Exception text leaked a timeout detail.");
    }

    private static string InvalidResponseBody(InvalidResponseCase responseCase) => responseCase switch
    {
        InvalidResponseCase.MissingAccess =>
            """{"refresh_token":"new-refresh","expires_in":900}""",
        InvalidResponseCase.MissingRefresh =>
            """{"access_token":"new-access","expires_in":900}""",
        InvalidResponseCase.NonPositiveExpires =>
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":0}""",
        InvalidResponseCase.InvalidExpires =>
            """{"access_token":"new-access","refresh_token":"new-refresh","expires_in":"not-a-number"}""",
        InvalidResponseCase.BadJson => "{broken-json response-secret",
        _ => "[]"
    };

    public enum InvalidResponseCase
    {
        MissingAccess,
        MissingRefresh,
        NonPositiveExpires,
        InvalidExpires,
        BadJson,
        NonObjectJson
    }

    private static KimiTokenRefresher CreateRefresher(
        QueueHandler handler,
        FakePersistence persistence,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<KimiCredential, HttpRequestMessage>? requestFactory = null)
    {
        return new KimiTokenRefresher(
            new HttpClient(handler),
            persistence,
            () => Now,
            delay ?? ((_, _) => Task.CompletedTask),
            requestFactory);
    }

    private static KimiCredential Credential(
        string access,
        string refresh,
        long expiresAt,
        int expiresIn = 900,
        string originalJson = "{}") =>
        new(access, refresh, expiresAt, expiresIn, "openid", "Bearer", "kimi:fake-account", Source, originalJson);

    private static HttpResponseMessage SuccessResponse(
        string accessToken = "new-access",
        string refreshToken = "new-refresh",
        int expiresIn = 900) => JsonResponse(HttpStatusCode.OK, $$"""
    {
      "access_token":"{{accessToken}}",
      "refresh_token":"{{refreshToken}}",
      "expires_in":{{expiresIn}},
      "scope":"openid",
      "token_type":"Bearer"
    }
    """);

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class FakePersistence(KimiCredential? current) : IKimiCredentialPersistence
    {
        private readonly object _sync = new();
        private KimiCredential? _current = current;

        internal int WriteAttempts { get; private set; }
        internal KimiCredential? LastExpected { get; private set; }
        internal KimiCredential? LastUpdated { get; private set; }
        internal bool ReplaceSucceeds { get; init; } = true;
        internal KimiCredential? ConflictCredential { get; init; }
        internal bool ReserializeOriginalJsonOnReplace { get; init; }
        internal bool RejectBlankTokenType { get; init; }

        public Task<KimiCredential?> ReadAsync(KimiCredentialSource source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            {
                if (RejectBlankTokenType && string.IsNullOrWhiteSpace(updated.TokenType))
                    throw new ArgumentException("Updated Kimi credential is invalid.");
                WriteAttempts++;
                LastExpected = expected;
                LastUpdated = updated;
                _current = ReplaceSucceeds
                    ? ReserializeOriginalJsonOnReplace
                        ? updated with { OriginalJson = """
                            {
                              "future": true
                            }
                            """ }
                        : updated
                    : ConflictCredential;
                return Task.FromResult(ReplaceSucceeds);
            }
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? ContentType,
        IReadOnlyList<string> Accept,
        IReadOnlyDictionary<string, string> Form);

    private sealed class QueueHandler(params object[] responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<object> _responses = new(responses);
        private int _attempts;

        internal int Attempts => Volatile.Read(ref _attempts);
        internal List<CapturedRequest> Requests { get; } = [];
        internal List<HttpRequestMessage> RequestInstances { get; } = [];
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
            RequestInstances.Add(request);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var form = body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(
                    pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                    pair => pair.Length == 2
                        ? Uri.UnescapeDataString(pair[1].Replace('+', ' '))
                        : string.Empty,
                    StringComparer.Ordinal);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Content?.Headers.ContentType?.MediaType,
                request.Headers.Accept.Select(value => value.MediaType ?? string.Empty).ToArray(),
                form));
            RequestStarted.TrySetResult(true);
            if (HoldResponse)
                await ReleaseResponse.Task.WaitAsync(cancellationToken);
            if (!_responses.TryDequeue(out var response))
                throw new InvalidOperationException("No fake response was configured.");
            return response switch
            {
                HttpResponseMessage message => message,
                Exception exception => throw exception,
                Func<CancellationToken, Task<HttpResponseMessage>> factory =>
                    await factory(cancellationToken),
                _ => throw new InvalidOperationException("Unsupported fake response.")
            };
        }
    }

    private sealed class TrackingHttpContent : HttpContent
    {
        private readonly byte[] _body;

        internal TrackingHttpContent(string body, string mediaType = "application/json")
        {
            _body = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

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
