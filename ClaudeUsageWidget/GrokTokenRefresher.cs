using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class GrokAuthenticationException(string message) : Exception(message);

internal sealed class GrokOAuthException(string message) : Exception(message);

internal sealed class GrokTokenRefresher
{
    private const string AuthenticationError = "Grok OAuth authentication failed.";
    private const string RefreshError = "Grok OAuth token refresh failed.";
    private const string InvalidResponseError = "Grok OAuth token response was invalid.";
    private static readonly TimeSpan RefreshThreshold = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AuthFailureCooldown = TimeSpan.FromMinutes(15);

    private readonly HttpClient _httpClient;
    private readonly IGrokCredentialPersistence _persistence;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<GrokCredential, HttpRequestMessage> _requestFactory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string? _authFailureFingerprint;
    private DateTimeOffset _authFailureUtc;

    internal GrokTokenRefresher(
        HttpClient httpClient,
        IGrokCredentialPersistence persistence,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<GrokCredential, HttpRequestMessage>? requestFactory = null)
    {
        _httpClient = httpClient;
        _persistence = persistence;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? Task.Delay;
        _requestFactory = requestFactory ?? CreateRefreshRequest;
    }

    internal async Task<GrokCredential> EnsureFreshAsync(
        GrokCredential credential,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _persistence.ReadAsync(credential.Source, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new IOException("Grok credential is unavailable.");
            if (!SameVersion(current, credential))
                return current;
            if (!forceRefresh && current.ExpiresAt - _utcNow() > RefreshThreshold)
                return current;

            // Západka na invalid_grant: stejný otisk se během cooldownu neposílá znovu
            // na token endpoint; po přihlášení/rotaci v CLI se otisk změní a refresh se obnoví.
            var fingerprint = current.AccessToken + "\n" + current.RefreshToken;
            if (_authFailureFingerprint == fingerprint &&
                _utcNow() - _authFailureUtc < AuthFailureCooldown)
            {
                throw new GrokAuthenticationException(AuthenticationError);
            }

            GrokCredential updated;
            try
            {
                updated = await RefreshWithRetryAsync(current, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (GrokAuthenticationException)
            {
                _authFailureFingerprint = fingerprint;
                _authFailureUtc = _utcNow();
                throw;
            }
            _authFailureFingerprint = null;

            if (await _persistence.ReplaceIfUnchangedAsync(current, updated, cancellationToken)
                    .ConfigureAwait(false))
            {
                return updated;
            }

            return await _persistence.ReadAsync(current.Source, cancellationToken)
                    .ConfigureAwait(false)
                ?? throw new IOException("Grok credential update could not be confirmed.");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private static bool SameVersion(GrokCredential left, GrokCredential right) =>
        string.Equals(left.AccessToken, right.AccessToken, StringComparison.Ordinal) &&
        string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal) &&
        left.ExpiresAt == right.ExpiresAt;

    private async Task<GrokCredential> RefreshWithRetryAsync(
        GrokCredential current,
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
            catch (GrokAuthenticationException)
            {
                throw;
            }
            catch (GrokOAuthException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is RetryableRefreshException or HttpRequestException or IOException or
                    OperationCanceledException)
            {
                if (attempt == 3)
                    throw new GrokOAuthException(RefreshError);
                await _delayAsync(TimeSpan.FromSeconds(attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new GrokOAuthException(RefreshError);
    }

    private async Task<GrokCredential> SendRefreshRequestAsync(
        GrokCredential current,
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
            throw new GrokAuthenticationException(AuthenticationError);
        }
        if (HasInvalidGrant(body))
            throw new GrokAuthenticationException(AuthenticationError);
        if (IsRetryable(response.StatusCode))
            throw new RetryableRefreshException();
        if (!response.IsSuccessStatusCode)
            throw new GrokOAuthException(RefreshError);

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new GrokOAuthException(InvalidResponseError);
            var accessToken = ReadRequiredString(root, "access_token");
            var refreshToken = ReadOptionalString(root, "refresh_token");
            if (string.IsNullOrWhiteSpace(refreshToken))
                refreshToken = current.RefreshToken;
            // expires_in je volitelné — bez něj počítej konzervativně 1 hodinu,
            // jinak by se refresh opakoval každou minutu (starý expires_at je u konce).
            var expiresAt = TryReadPositiveInt64(root, "expires_in", out var expiresIn)
                ? _utcNow() + TimeSpan.FromSeconds(expiresIn)
                : _utcNow() + TimeSpan.FromHours(1);
            return current with
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresAt = expiresAt
            };
        }
        catch (JsonException)
        {
            throw new GrokOAuthException(InvalidResponseError);
        }
    }

    private static HttpRequestMessage CreateRefreshRequest(GrokCredential current)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, BuildTokenEndpoint(current.OidcIssuer));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = current.RefreshToken,
            ["client_id"] = current.OidcClientId
        };
        if (!string.IsNullOrWhiteSpace(current.PrincipalType))
            form["principal_type"] = current.PrincipalType;
        if (!string.IsNullOrWhiteSpace(current.PrincipalId))
            form["principal_id"] = current.PrincipalId;
        request.Content = new FormUrlEncodedContent(form);
        return request;
    }

    private static Uri BuildTokenEndpoint(string oidcIssuer) =>
        new(oidcIssuer.TrimEnd('/') + "/oauth2/token");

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
            ? throw new GrokOAuthException(InvalidResponseError)
            : value;
    }

    private static string? ReadOptionalString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new GrokOAuthException(InvalidResponseError);
    }

    private static bool TryReadPositiveInt64(JsonElement root, string propertyName, out long value)
    {
        value = 0;
        if (!root.TryGetProperty(propertyName, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        long parsed;
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (!element.TryGetInt64(out parsed))
                throw new GrokOAuthException(InvalidResponseError);
        }
        else if (element.ValueKind == JsonValueKind.String &&
                 long.TryParse(
                     element.GetString(),
                     NumberStyles.Integer,
                     CultureInfo.InvariantCulture,
                     out parsed))
        {
        }
        else
        {
            throw new GrokOAuthException(InvalidResponseError);
        }

        if (parsed <= 0)
            throw new GrokOAuthException(InvalidResponseError);
        value = parsed;
        return true;
    }

    private sealed class RetryableRefreshException : Exception;
}
