using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GrokTokenRefresherTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly GrokCredentialSource Source =
        new(@"C:\fake\auth.json", "https://auth.x.ai::client-1");

    [Fact]
    public async Task EnsureFreshAsync_FreshCredential_DoesNotSendRequestAndReturnsCurrentFile()
    {
        var supplied = Credential("supplied-access", "supplied-refresh", Now.AddHours(1));
        var current = Credential("current-access", "current-refresh", Now.AddHours(1));
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler();
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(supplied);

        Assert.True(ReferenceEquals(current, result), "The current persisted credential was not returned.");
        Assert.Equal(0, handler.Attempts);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(119)]
    public async Task EnsureFreshAsync_AtOrInsideThreshold_RefreshesOnce(int remainingSeconds)
    {
        var current = Credential("old-access", "old-refresh", Now.AddSeconds(remainingSeconds));
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, handler.Attempts);
        Assert.True(result.AccessToken == "new-access", "The refreshed access token was not returned.");
    }

    [Fact]
    public async Task EnsureFreshAsync_ForceRefreshesFreshCredential()
    {
        var current = Credential("old-access", "old-refresh", Now.AddHours(10));
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current, forceRefresh: true);

        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_SendsOfficialFormRequest()
    {
        var current = Credential(
            "old-access",
            "old-refresh",
            Now,
            principalType: "Team",
            principalId: "principal-9");
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://auth.x.ai/oauth2/token", request.Uri?.AbsoluteUri);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal(5, request.Form.Count);
        Assert.True(request.Form.TryGetValue("grant_type", out var grantType), "grant_type is missing.");
        Assert.True(grantType == "refresh_token", "grant_type is incorrect.");
        Assert.True(request.Form.TryGetValue("refresh_token", out var refreshToken), "refresh_token is missing.");
        Assert.True(refreshToken == "old-refresh", "refresh_token is incorrect.");
        Assert.True(request.Form.TryGetValue("client_id", out var clientId), "client_id is missing.");
        Assert.True(clientId == "client-1", "client_id is incorrect.");
        Assert.True(request.Form.TryGetValue("principal_type", out var principalType), "principal_type is missing.");
        Assert.True(principalType == "Team", "principal_type is incorrect.");
        Assert.True(request.Form.TryGetValue("principal_id", out var principalId), "principal_id is missing.");
        Assert.True(principalId == "principal-9", "principal_id is incorrect.");
    }

    [Fact]
    public async Task EnsureFreshAsync_OmitsPrincipalFieldsWhenAbsent()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await refresher.EnsureFreshAsync(current);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(3, request.Form.Count);
        Assert.False(request.Form.ContainsKey("principal_type"));
        Assert.False(request.Form.ContainsKey("principal_id"));
    }

    [Fact]
    public async Task EnsureFreshAsync_MapsSuccessfulResponseAndWritesWithCas()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(1, persistence.WriteAttempts);
        Assert.True(ReferenceEquals(current, persistence.LastExpected), "CAS did not receive the current credential.");
        Assert.True(ReferenceEquals(result, persistence.LastUpdated), "CAS did not receive the returned update.");
        Assert.Equal("new-access", result.AccessToken);
        Assert.Equal("new-refresh", result.RefreshToken);
        Assert.Equal(Now.AddHours(1), result.ExpiresAt);
        Assert.Equal(current.AccountKey, result.AccountKey);
        Assert.Equal(current.Source, result.Source);
        Assert.Equal(current.OriginalJson, result.OriginalJson);
    }

    [Fact]
    public async Task EnsureFreshAsync_KeepsRefreshTokenAndDefaultsExpiryWhenResponseOmitsThem()
    {
        var current = Credential("old-access", "old-refresh", Now.AddMinutes(30));
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(HttpStatusCode.OK, """
        {
          "access_token": "new-access",
          "id_token": "id-token-secret"
        }
        """));
        var refresher = CreateRefresher(handler, persistence);

        var result = await refresher.EnsureFreshAsync(current, forceRefresh: true);

        Assert.Equal("new-access", result.AccessToken);
        Assert.Equal("old-refresh", result.RefreshToken);
        // Bez expires_in se konzervativně počítá 1 hodina, ne opakovaná refresh smyčka.
        Assert.Equal(Now.AddHours(1), result.ExpiresAt);
        Assert.Equal(1, persistence.WriteAttempts);
    }

    [Fact]
    public async Task EnsureFreshAsync_InvalidGrant_ThrowsAuthenticationErrorWithoutWrite()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            HttpStatusCode.BadRequest,
            """{"error":"invalid_grant","detail":"response-secret"}"""));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<GrokAuthenticationException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task EnsureFreshAsync_AuthenticationStatus_DoesNotRetry(HttpStatusCode statusCode)
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(statusCode, "[]"));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<GrokAuthenticationException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_RetryableStatusThenSuccess_RetriesOnce()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var delays = new List<TimeSpan>();
        var handler = new QueueHandler(
            JsonResponse(HttpStatusCode.ServiceUnavailable, """{"detail":"response-secret"}"""),
            SuccessResponse());
        var refresher = CreateRefresher(handler, persistence, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var result = await refresher.EnsureFreshAsync(current);

        Assert.Equal(2, handler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
        Assert.Equal("new-access", result.AccessToken);
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenCasLosesRace_ReturnsConcurrentCredential()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var cliCredential = Credential("cli-access", "cli-refresh", Now.AddHours(10));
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
    public async Task EnsureFreshAsync_InvalidSuccessResponse_DoesNotWrite()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(JsonResponse(
            HttpStatusCode.OK,
            """{"refresh_token":"new-refresh","expires_in":3600}"""));
        var refresher = CreateRefresher(handler, persistence);

        var exception = await Assert.ThrowsAsync<GrokOAuthException>(
            () => refresher.EnsureFreshAsync(current));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(0, persistence.WriteAttempts);
        AssertSafe(exception);
    }

    [Fact]
    public async Task EnsureFreshAsync_InvalidGrant_IsLatchedUntilCredentialChanges()
    {
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            JsonResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""),
            SuccessResponse());
        var refresher = CreateRefresher(handler, persistence);

        await Assert.ThrowsAsync<GrokAuthenticationException>(() => refresher.EnsureFreshAsync(current));
        // Stejný otisk během cooldownu — žádný další POST na token endpoint.
        await Assert.ThrowsAsync<GrokAuthenticationException>(() => refresher.EnsureFreshAsync(current));
        Assert.Equal(1, handler.Attempts);

        // CLI mezitím otočilo token — otisk se změnil a refresh se zkusí znovu.
        var rotated = Credential("cli-access", "cli-refresh", Now.AddSeconds(30));
        persistence.SetCurrent(rotated);
        var result = await refresher.EnsureFreshAsync(rotated);

        Assert.Equal(2, handler.Attempts);
        Assert.Equal("new-access", result.AccessToken);
    }

    [Fact]
    public async Task EnsureFreshAsync_InvalidGrantLatch_ExpiresAfterCooldown()
    {
        var now = Now;
        var current = Credential("old-access", "old-refresh", Now);
        var persistence = new FakePersistence(current);
        var handler = new QueueHandler(
            JsonResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""),
            JsonResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        var refresher = CreateRefresher(handler, persistence, utcNow: () => now);

        await Assert.ThrowsAsync<GrokAuthenticationException>(() => refresher.EnsureFreshAsync(current));
        await Assert.ThrowsAsync<GrokAuthenticationException>(() => refresher.EnsureFreshAsync(current));
        Assert.Equal(1, handler.Attempts);

        now = now.AddMinutes(16);
        await Assert.ThrowsAsync<GrokAuthenticationException>(() => refresher.EnsureFreshAsync(current));
        Assert.Equal(2, handler.Attempts);
    }

    private static void AssertSafe(Exception exception)
    {
        var text = exception.ToString();
        Assert.True(!text.Contains("old-access", StringComparison.Ordinal), "Exception text leaked a fake access token.");
        Assert.True(!text.Contains("old-refresh", StringComparison.Ordinal), "Exception text leaked a fake refresh token.");
        Assert.True(!text.Contains("new-access", StringComparison.Ordinal), "Exception text leaked a refreshed access token.");
        Assert.True(!text.Contains("new-refresh", StringComparison.Ordinal), "Exception text leaked a refreshed refresh token.");
        Assert.True(!text.Contains("response-secret", StringComparison.Ordinal), "Exception text leaked a fake response.");
    }

    private static GrokTokenRefresher CreateRefresher(
        QueueHandler handler,
        FakePersistence persistence,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? utcNow = null) =>
        new(
            new HttpClient(handler),
            persistence,
            utcNow ?? (() => Now),
            delay ?? ((_, _) => Task.CompletedTask));

    private static GrokCredential Credential(
        string access,
        string refresh,
        DateTimeOffset expiresAt,
        string? principalType = null,
        string? principalId = null) =>
        new(
            access,
            refresh,
            expiresAt,
            "user-1",
            principalType,
            principalId,
            "https://auth.x.ai",
            "client-1",
            "grok:fake-account",
            Source,
            "{}");

    private static HttpResponseMessage SuccessResponse(
        string accessToken = "new-access",
        string refreshToken = "new-refresh",
        int expiresIn = 3600) => JsonResponse(HttpStatusCode.OK, $$"""
    {
      "access_token": "{{accessToken}}",
      "refresh_token": "{{refreshToken}}",
      "expires_in": {{expiresIn}},
      "id_token": "id-token-secret"
    }
    """);

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class FakePersistence(GrokCredential? current) : IGrokCredentialPersistence
    {
        private readonly object _sync = new();
        private GrokCredential? _current = current;

        internal int WriteAttempts { get; private set; }
        internal GrokCredential? LastExpected { get; private set; }
        internal GrokCredential? LastUpdated { get; private set; }
        internal bool ReplaceSucceeds { get; init; } = true;
        internal GrokCredential? ConflictCredential { get; init; }

        internal void SetCurrent(GrokCredential? value)
        {
            lock (_sync)
                _current = value;
        }

        public Task<GrokCredential?> ReadAsync(
            GrokCredentialSource source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            {
                WriteAttempts++;
                LastExpected = expected;
                LastUpdated = updated;
                _current = ReplaceSucceeds ? updated : ConflictCredential;
                return Task.FromResult(ReplaceSucceeds);
            }
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Uri,
        string? ContentType,
        IReadOnlyDictionary<string, string> Form);

    private sealed class QueueHandler(params object[] responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<object> _responses = new(responses);
        private int _attempts;

        internal int Attempts => Volatile.Read(ref _attempts);
        internal List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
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
                form));
            if (!_responses.TryDequeue(out var response))
                throw new InvalidOperationException("No fake response was configured.");
            return response switch
            {
                HttpResponseMessage message => message,
                Exception exception => throw exception,
                _ => throw new InvalidOperationException("Unsupported fake response.")
            };
        }
    }
}
