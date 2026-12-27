using System.Net.Http.Headers;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class KimiAuthenticationException(string message) : Exception(message);

internal sealed class KimiOAuthException(string message) : Exception(message);

internal sealed class KimiTokenRefresher
{
    private const string ClientId = "17e5f671-d194-4dfb-9706-5516cb48c098";
    private const string AuthenticationError = "Kimi OAuth authentication failed.";
    private const string RefreshError = "Kimi OAuth token refresh failed.";
    private const string InvalidResponseError = "Kimi OAuth token response was invalid.";
    private static readonly Uri TokenEndpoint = new("https://auth.kimi.com/api/oauth/token");

    private readonly HttpClient _httpClient;
    private readonly IKimiCredentialPersistence _persistence;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<KimiCredential, HttpRequestMessage> _requestFactory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    internal KimiTokenRefresher(
        HttpClient httpClient,
        IKimiCredentialPersistence persistence,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<KimiCredential, HttpRequestMessage>? requestFactory = null)
    {
        _httpClient = httpClient;
        _persistence = persistence;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? Task.Delay;
        _requestFactory = requestFactory ?? CreateRefreshRequest;
    }

    internal async Task<KimiCredential> EnsureFreshAsync(
        KimiCredential credential,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _persistence.ReadAsync(credential.Source, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new IOException("Kimi credential is unavailable.");
            if (!SameVersion(current, credential))
                return current;
            var remaining = current.ExpiresAtUnixSeconds - _utcNow().ToUnixTimeSeconds();
            var threshold = Math.Max(300, current.ExpiresInSeconds / 2);
            if (!forceRefresh && remaining > threshold)
                return current;

            var updated = await RefreshWithRetryAsync(current, cancellationToken)
                .ConfigureAwait(false);
            if (await _persistence.ReplaceIfUnchangedAsync(current, updated, cancellationToken)
                    .ConfigureAwait(false))
            {
                return updated;
            }

            return await _persistence.ReadAsync(current.Source, cancellationToken)
                    .ConfigureAwait(false)
                ?? throw new IOException("Kimi credential update could not be confirmed.");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private static bool SameVersion(KimiCredential left, KimiCredential right) =>
        string.Equals(left.AccessToken, right.AccessToken, StringComparison.Ordinal) &&
        string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal) &&
        left.ExpiresAtUnixSeconds == right.ExpiresAtUnixSeconds &&
        left.ExpiresInSeconds == right.ExpiresInSeconds &&
        string.Equals(left.Scope, right.Scope, StringComparison.Ordinal) &&
        string.Equals(left.TokenType, right.TokenType, StringComparison.Ordinal);

    private async Task<KimiCredential> RefreshWithRetryAsync(
        KimiCredential current,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                return await SendRefreshRequestAsync(current, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (KimiAuthenticationException)
            {
                throw;
            }
            catch (KimiOAuthException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is RetryableRefreshException or HttpRequestException or IOException or
                    OperationCanceledException)
            {
                if (attempt == 3)
                    throw new KimiOAuthException(RefreshError);
                await _delayAsync(TimeSpan.FromSeconds(attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new KimiOAuthException(RefreshError);
    }

    private async Task<KimiCredential> SendRefreshRequestAsync(
        KimiCredential current,
        CancellationToken cancellationToken)
    {
        using var request = _requestFactory(current);
        using var response = await _httpClient.SendAsync(request, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or
            System.Net.HttpStatusCode.Forbidden)
        {
            throw new KimiAuthenticationException(AuthenticationError);
        }
        if (HasInvalidGrant(body))
            throw new KimiAuthenticationException(AuthenticationError);
        if (IsRetryable(response.StatusCode))
            throw new RetryableRefreshException();
        if (!response.IsSuccessStatusCode)
            throw new KimiOAuthException(RefreshError);

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new KimiOAuthException(InvalidResponseError);
            var accessToken = ReadRequiredString(root, "access_token");
            var refreshToken = ReadRequiredString(root, "refresh_token");
            var expiresIn = ReadPositiveInt32(root, "expires_in");
            var scope = ReadOptionalString(root, "scope") ?? string.Empty;
            var tokenType = ReadOptionalString(root, "token_type");
            if (string.IsNullOrWhiteSpace(tokenType))
                tokenType = "Bearer";
            return current with
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresInSeconds = expiresIn,
                ExpiresAtUnixSeconds = _utcNow().ToUnixTimeSeconds() + expiresIn,
                Scope = scope,
                TokenType = tokenType
            };
        }
        catch (JsonException)
        {
            throw new KimiOAuthException(InvalidResponseError);
        }
    }

    private static HttpRequestMessage CreateRefreshRequest(KimiCredential current)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = current.RefreshToken
        });
        return request;
    }

    private static bool HasInvalidGrant(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("error", out var error) &&
                   error.ValueKind == JsonValueKind.String &&
                   string.Equals(error.GetString(), "invalid_grant", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsRetryable(System.Net.HttpStatusCode statusCode) =>
        statusCode is System.Net.HttpStatusCode.TooManyRequests or
            System.Net.HttpStatusCode.InternalServerError or
            System.Net.HttpStatusCode.BadGateway or
            System.Net.HttpStatusCode.ServiceUnavailable or
            System.Net.HttpStatusCode.GatewayTimeout;

    private static string ReadRequiredString(JsonElement root, string propertyName)
    {
        var value = ReadOptionalString(root, propertyName);
        return string.IsNullOrWhiteSpace(value)
            ? throw new KimiOAuthException(InvalidResponseError)
            : value;
    }

    private static string? ReadOptionalString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new KimiOAuthException(InvalidResponseError);
    }

    private static int ReadPositiveInt32(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
            throw new KimiOAuthException(InvalidResponseError);

        int result;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetInt32(out result))
                throw new KimiOAuthException(InvalidResponseError);
        }
        else if (value.ValueKind == JsonValueKind.String &&
                 int.TryParse(value.GetString(), out result))
        {
        }
        else
        {
            throw new KimiOAuthException(InvalidResponseError);
        }

        return result > 0
            ? result
            : throw new KimiOAuthException(InvalidResponseError);
    }

    private sealed class RetryableRefreshException : Exception;
}
