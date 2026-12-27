using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Text;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class AntigravityApiClient : IUsageClient
{
    private const string MissingLoginError = "未找到 Antigravity 登录，请先登录 Antigravity";
    private const string InvalidLoginError = "Antigravity 登录已过期，请在 Antigravity 中重新登录";
    private const string PermissionError = "Antigravity 拒绝访问，请检查当前账户的额度权限";
    private const string ChangedLoginError = "Antigravity 登录账户已变更，请重启小组件";
    private const string UnavailableError = "Antigravity 暂时无法读取额度";
    private const string TimeoutError = "Antigravity 请求超时，请稍后重试";
    private const string NetworkError = "Antigravity 网络暂时不可用";
    private const string ServiceError = "Antigravity 服务暂时不可用";
    private const string RequestError = "Antigravity 请求暂时失败";
    private const string OAuthClientId = "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com";
    private readonly string? _oauthClientSecret;
    private static readonly Uri OAuthEndpoint = new("https://oauth2.googleapis.com/token");
    private static readonly Uri[] BaseUris =
    [
        new("https://daily-cloudcode-pa.googleapis.com"),
        new("https://daily-cloudcode-pa.sandbox.googleapis.com"),
        new("https://cloudcode-pa.googleapis.com")
    ];
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

    private readonly AntigravityCredential _initialCredential;
    private readonly IAntigravityCredentialPersistence _persistence;
    private readonly HttpClient _httpClient;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _ownsHttpClient;
    private readonly object _sync = new();
    private UsageData? _cachedUsage;
    private DateTimeOffset _lastFetchUtc = DateTimeOffset.MinValue;
    private Task<UsageData?>? _inFlight;
    private AntigravityCredential? _runtimeCredential;
    private string? _lastProviderToken;
    private string? _project;
    private string? _projectToken;
    private DateTimeOffset _projectUntil;
    private DateTimeOffset _retryAfter;
    private const string ThrottledError = "Antigravity 请求受限，稍后自动重试";
    private bool _disposed;

    internal AntigravityApiClient(
        AntigravityCredential credential,
        AntigravityCredentialStore store)
        : this(credential, store, SharedHttp.Create(TimeSpan.FromSeconds(8)), ownsHttpClient: true,
            oauthClientSecret: Environment.GetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_SECRET"))
    {
    }

    internal AntigravityApiClient(
        AntigravityCredential credential,
        IAntigravityCredentialPersistence persistence,
        HttpClient httpClient,
        Func<DateTimeOffset>? utcNow = null,
        bool ownsHttpClient = false,
        string? oauthClientSecret = null)
    {
        _initialCredential = credential ?? throw new ArgumentNullException(nameof(credential));
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _ownsHttpClient = ownsHttpClient;
        _oauthClientSecret = oauthClientSecret;
    }

    public ServiceType AccountService => ServiceType.Antigravity;
    public string? AccountKey => _initialCredential.AccountKey;
    public string CredentialPath => _initialCredential.SourcePath;
    public string? LastError { get; private set; }

    public Task<UsageData?> GetUsageAsync(bool forceRefresh = false)
    {
        TaskCompletionSource<UsageData?> completion;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_inFlight is not null)
                return _inFlight;
            var now = _utcNow();
            if (!forceRefresh && LastError == null && _cachedUsage is not null)
            {
                var cacheAge = now - _lastFetchUtc;
                if (cacheAge >= TimeSpan.Zero && cacheAge < CacheDuration &&
                    _cachedUsage.Limits.All(limit => limit.ResetsAt > now))
                    return Task.FromResult<UsageData?>(_cachedUsage);
            }
            completion = new TaskCompletionSource<UsageData?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlight = completion.Task;
        }

        _ = CompleteFetchAsync(completion);
        return completion.Task;
    }

    private async Task CompleteFetchAsync(TaskCompletionSource<UsageData?> completion)
    {
        UsageData? result;
        try
        {
            result = await FetchAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            result = Fail(UnavailableError);
        }

        lock (_sync)
        {
            completion.TrySetResult(result);
            if (ReferenceEquals(_inFlight, completion.Task))
                _inFlight = null;
        }
    }

    private async Task<UsageData?> FetchAsync()
    {
        AntigravityCredential? credential;
        try
        {
            credential = await _persistence.ReadAsync(_initialCredential.SourcePath)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsOperationalException(exception))
        {
            return Fail(UnavailableError);
        }

        if (credential is null || !MatchesInitialIdentity(credential))
        {
            _project = _projectToken = null;
            _runtimeCredential = null;
            _cachedUsage = null;
            return Fail(credential is null ? MissingLoginError : ChangedLoginError);
        }
        // A new official login supersedes a previously refreshed session, even if its TTL is shorter.
        if (credential.AccessToken != _lastProviderToken)
        {
            _lastProviderToken = credential.AccessToken;
            _runtimeCredential = null;
        }
        if (_utcNow() < _retryAfter) return Fail(ThrottledError);
        if (_runtimeCredential is { } runtime &&
            (credential.ExpiresAt is null || credential.ExpiresAt <= runtime.ExpiresAt))
        {
            credential = runtime;
        }

        try
        {
            var loginTime = _utcNow();
            if (credential.ExpiresAt is { } expiry && expiry <= loginTime.AddSeconds(30))
            {
                var renewed = await RefreshCredentialAsync(credential).ConfigureAwait(false);
                if (renewed != null)
                    credential = renewed;
                else if (expiry <= loginTime)
                {
                    // Only a locally expired login can use a verified same-account alternative.
                    // Never switch sources in response to a server-side denial.
                    if (string.IsNullOrWhiteSpace(credential.Email)) return Fail(InvalidLoginError);
                    var active = await _persistence.FindActiveLoginAsync(credential, loginTime).ConfigureAwait(false);
                    if (active == null || !active.CanReplaceExpired(credential, _utcNow()))
                        return Fail(InvalidLoginError);
                    credential = active;
                    _runtimeCredential = null;
                }
            }

            var project = _project;
            if (project == null || _projectToken != credential.AccessToken || _utcNow() >= _projectUntil)
            {
                const string metadata = """{"metadata":{"ideType":"ANTIGRAVITY"}}""";
                var setup = await SendWithHostFallbackAsync("loadCodeAssist", metadata, credential.AccessToken)
                    .ConfigureAwait(false);
                if (setup.IsAuthenticationFailure)
                {
                    credential = await RefreshCredentialAsync(credential).ConfigureAwait(false);
                    if (credential is null) return Fail(InvalidLoginError);
                    setup = await SendWithHostFallbackAsync("loadCodeAssist", metadata, credential.AccessToken)
                        .ConfigureAwait(false);
                }
                if (setup.Error is { } setupError) return Fail(setupError);
                project = ReadProject(setup.Body);
                if (string.IsNullOrWhiteSpace(project)) return Fail(UnavailableError);
                _project = project;
                _projectToken = credential.AccessToken;
                _projectUntil = _utcNow().AddMinutes(10);
            }

            var summary = await SendWithHostFallbackAsync(
                "retrieveUserQuotaSummary",
                JsonSerializer.Serialize(new { project }),
                credential.AccessToken).ConfigureAwait(false);
            if (summary.IsAuthenticationFailure)
            {
                credential = await RefreshCredentialAsync(credential).ConfigureAwait(false);
                if (credential is null)
                    return Fail(InvalidLoginError);
                summary = await SendWithHostFallbackAsync(
                    "retrieveUserQuotaSummary",
                    JsonSerializer.Serialize(new { project }),
                    credential.AccessToken).ConfigureAwait(false);
            }
            if (summary.Error is { } summaryError)
            {
                if (summary.IsAuthenticationFailure || summaryError is RequestError or PermissionError)
                    _project = _projectToken = null;
                return Fail(summaryError);
            }

            var usage = AntigravityUsageParser.Parse(summary.Body);
            var now = _utcNow();
            usage.Limits.RemoveAll(limit => limit.ResetsAt <= now);
            if (!HasAllSharedWindows(usage))
            {
                try
                {
                    var models = await SendWithHostFallbackAsync("fetchAvailableModels",
                        JsonSerializer.Serialize(new { project }), credential.AccessToken).ConfigureAwait(false);
                    if (models.Error is null)
                    {
                        var modelUsage = AntigravityUsageParser.ParseModels(models.Body);
                        foreach (var limit in modelUsage.Limits)
                            if (usage.Limits.All(existing => existing.Label != limit.Label))
                                usage.Limits.Add(limit);
                    }
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
                    or HttpRequestException or IOException or OperationCanceledException)
                {
                    // Model detail is optional. Never discard a valid summary when it fails.
                }
            }
            var observed = _utcNow();
            usage.Limits.RemoveAll(limit => limit.ResetsAt <= observed);
            if (usage.Limits.Count == 0) return Fail(UnavailableError);
            usage.ObservedAt = observed;
            return Succeed(usage);
        }
        catch (OperationCanceledException)
        {
            return Fail(TimeoutError);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Fail(NetworkError);
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or InvalidOperationException)
        {
            return Fail(UnavailableError);
        }
    }

    private static bool HasAllSharedWindows(UsageData usage)
    {
        string[] labels =
        [
            "antigravity-gemini-5h",
            "antigravity-gemini-weekly",
            "antigravity-claude-gpt-5h",
            "antigravity-claude-gpt-weekly"
        ];
        return labels.All(label => usage.Limits.Any(limit => limit.Label == label));
    }

    private async Task<AntigravityCredential?> RefreshCredentialAsync(AntigravityCredential credential)
    {
        if (string.IsNullOrWhiteSpace(credential.RefreshToken) || string.IsNullOrWhiteSpace(_oauthClientSecret))
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Post, OAuthEndpoint);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = OAuthClientId,
            ["client_secret"] = _oauthClientSecret,
            ["refresh_token"] = credential.RefreshToken,
            ["grant_type"] = "refresh_token"
        });
        using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("access_token", out var accessTokenElement) ||
            accessTokenElement.ValueKind != JsonValueKind.String ||
            accessTokenElement.GetString() is not { Length: > 0 } accessToken)
        {
            return null;
        }

        var expiresIn = 3600;
        if (root.TryGetProperty("expires_in", out var expiresElement))
        {
            if (expiresElement.ValueKind == JsonValueKind.Number &&
                expiresElement.TryGetInt32(out var seconds) && seconds > 0)
            {
                expiresIn = seconds;
            }
            else if (expiresElement.ValueKind == JsonValueKind.String &&
                     int.TryParse(expiresElement.GetString(), out seconds) && seconds > 0)
            {
                expiresIn = seconds;
            }
        }

        var refreshed = credential with
        {
            AccessToken = accessToken,
            ExpiresAt = _utcNow().AddSeconds(expiresIn),
            RefreshToken = root.TryGetProperty("refresh_token", out var refreshElement) &&
                           refreshElement.ValueKind == JsonValueKind.String &&
                           !string.IsNullOrWhiteSpace(refreshElement.GetString())
                ? refreshElement.GetString()
                : credential.RefreshToken
        };
        _runtimeCredential = refreshed;
        return refreshed;
    }

    private async Task<ResponseResult> SendWithHostFallbackAsync(
        string method,
        string body,
        string accessToken)
    {
        ResponseResult? last = null;
        Exception? lastTransportFailure = null;
        foreach (var baseUri in BaseUris)
        {
            ResponseResult result;
            try
            {
                result = await SendAsync(new Uri(baseUri, "/v1internal:" + method), body, accessToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or IOException or OperationCanceledException)
            {
                lastTransportFailure = exception;
                continue;
            }

            if (result.Error is null || result.IsAuthenticationFailure)
                return result;
            last = result;
            if (result.Error is RequestError or ThrottledError or PermissionError)
                return result;
        }
        if (lastTransportFailure is not null)
            ExceptionDispatchInfo.Capture(lastTransportFailure).Throw();
        return last ?? new ResponseResult(string.Empty, UnavailableError);
    }

    private async Task<ResponseResult> SendAsync(Uri uri, string body, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("User-Agent", "antigravity/hub/2.39.0 windows/amd64");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Forbidden)
            return new ResponseResult(string.Empty, PermissionError);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new ResponseResult(string.Empty, InvalidLoginError, IsAuthenticationFailure: true);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            _retryAfter = retry?.Date ?? _utcNow() + (retry?.Delta ?? CacheDuration);
            return new ResponseResult(string.Empty, ThrottledError);
        }
        if (IsTemporary(response.StatusCode))
            return new ResponseResult(string.Empty, ServiceError);
        if (!response.IsSuccessStatusCode)
            return new ResponseResult(string.Empty, RequestError);

        var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return new ResponseResult(responseBody, null);
    }

    private static string? ReadProject(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("cloudaicompanionProject", out var project))
            return null;
        if (project.ValueKind == JsonValueKind.String)
            return project.GetString();
        if (project.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "id", "projectId", "project_id" })
            {
                if (project.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
        }
        return null;
    }

    private UsageData Succeed(UsageData usage)
    {
        lock (_sync)
        {
            _cachedUsage = usage;
            _lastFetchUtc = _utcNow();
            LastError = null;
        }
        return usage;
    }

    private UsageData? Fail(string error)
    {
        lock (_sync)
        {
            var changed = LastError != error;
            LastError = error;
            if (changed)
                App.WriteCrashLog($"Antigravity fetch failed: {error}");
            return _cachedUsage;
        }
    }

    internal static string? TaskbarError(string? error) => error switch
    {
        MissingLoginError => "请先登录",
        InvalidLoginError => "需重新登录",
        ChangedLoginError => "请重启组件",
        PermissionError => "权限不足",
        ThrottledError => "请求受限",
        TimeoutError => "请求超时",
        NetworkError => "网络异常",
        _ => null
    };

    private bool MatchesInitialIdentity(AntigravityCredential credential) =>
        string.Equals(credential.AccountKey, _initialCredential.AccountKey, StringComparison.Ordinal) &&
        string.Equals(
            credential.SourcePath,
            _initialCredential.SourcePath,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsTemporary(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static bool IsOperationalException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            HttpRequestException or OperationCanceledException or InvalidOperationException or
            ArgumentException or NotSupportedException;

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private sealed record ResponseResult(
        string Body,
        string? Error,
        bool IsAuthenticationFailure = false);
}
