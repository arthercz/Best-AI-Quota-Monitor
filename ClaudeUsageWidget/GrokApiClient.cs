using System.Net;
using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class GrokApiClient : IUsageClient
{
    private const string MissingLoginError = "未找到 Grok 登录，请运行 grok login";
    private const string InvalidLoginError = "登录已失效，请运行 grok login";
    private const string UnavailableError = "Grok 暂时无法读取额度";
    private const string TimeoutError = "Grok 请求超时，请稍后重试";
    private const string NetworkError = "Grok 网络暂时不可用";
    private const string ServiceError = "Grok 服务暂时不可用";
    private const string RequestError = "Grok 请求暂时失败";
    private const string IdentityChangedError = "Grok 登录账户已变更，请重启小组件";
    private const string TokenAuthHeader = "X-XAI-Token-Auth";
    private const string TokenAuthValue = "xai-grok-cli";
    private const string UserIdHeader = "x-userid";
    private const string ClientVersionHeader = "x-grok-client-version";
    private const string ClientVersion = "1.0.34";
    private static readonly Uri UsageEndpoint =
        new("https://cli-chat-proxy.grok.com/v1/billing?format=credits");
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly GrokCredential _initialCredential;
    private readonly IGrokCredentialPersistence _persistence;
    private readonly HttpClient _usageHttpClient;
    private readonly GrokTokenRefresher _refresher;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly bool _ownsUsageHttpClient;
    private readonly object _sync = new();

    private UsageData? _cachedUsage;
    private DateTimeOffset _lastFetchUtc = DateTimeOffset.MinValue;
    private Task<UsageData?>? _inFlight;
    private bool _disposed;

    internal GrokApiClient(GrokCredential credential, GrokCredentialStore store)
        : this(credential, store, CreateProductionDependencies(store))
    {
    }

    private GrokApiClient(
        GrokCredential credential,
        IGrokCredentialPersistence persistence,
        ProductionDependencies dependencies)
        : this(
            credential,
            persistence,
            dependencies.HttpClient,
            dependencies.Refresher,
            null,
            null,
            ownsUsageHttpClient: true)
    {
    }

    internal GrokApiClient(
        GrokCredential credential,
        IGrokCredentialPersistence persistence,
        HttpClient usageHttpClient,
        GrokTokenRefresher refresher,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        bool ownsUsageHttpClient = false)
    {
        _initialCredential = credential ?? throw new ArgumentNullException(nameof(credential));
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _usageHttpClient = usageHttpClient ?? throw new ArgumentNullException(nameof(usageHttpClient));
        _refresher = refresher ?? throw new ArgumentNullException(nameof(refresher));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? Task.Delay;
        _ownsUsageHttpClient = ownsUsageHttpClient;
    }

    public ServiceType AccountService => ServiceType.Grok;
    public string? AccountKey => _initialCredential.AccountKey;
    public string CredentialPath => _initialCredential.Source.DisplayPath;
    public string? LastError { get; private set; }

    public Task<UsageData?> GetUsageAsync(bool forceRefresh = false)
    {
        TaskCompletionSource<UsageData?> completion;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!forceRefresh && _cachedUsage is not null)
            {
                var cacheAge = _utcNow() - _lastFetchUtc;
                if (cacheAge >= TimeSpan.Zero && cacheAge < CacheDuration)
                    return Task.FromResult<UsageData?>(_cachedUsage);
            }

            if (_inFlight is not null)
                return _inFlight;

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
        GrokCredential? current;
        try
        {
            current = await _persistence.ReadAsync(_initialCredential.Source)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsOperationalException(exception))
        {
            return Fail(UnavailableError);
        }

        if (current is null)
            return Fail(MissingLoginError);
        if (!MatchesInitialIdentity(current))
            return Fail(IdentityChangedError);

        try
        {
            current = await _refresher.EnsureFreshAsync(current, forceRefresh: false)
                .ConfigureAwait(false);
        }
        catch (GrokAuthenticationException)
        {
            return Fail(InvalidLoginError);
        }
        catch (OperationCanceledException)
        {
            return Fail(TimeoutError);
        }
        catch (HttpRequestException)
        {
            return Fail(NetworkError);
        }
        catch (Exception exception) when (IsOperationalException(exception))
        {
            return Fail(UnavailableError);
        }
        if (!MatchesInitialIdentity(current))
            return Fail(IdentityChangedError);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            UsageAttempt result;
            try
            {
                result = await SendUsageRequestAsync(current).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (attempt == 2)
                    return Fail(TimeoutError);
                await DelayBeforeRetryAsync().ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException)
            {
                if (attempt == 2)
                    return Fail(NetworkError);
                await DelayBeforeRetryAsync().ConfigureAwait(false);
                continue;
            }
            catch (IOException)
            {
                if (attempt == 2)
                    return Fail(NetworkError);
                await DelayBeforeRetryAsync().ConfigureAwait(false);
                continue;
            }

            switch (result.Kind)
            {
                case UsageAttemptKind.Success:
                    return Succeed(result.Usage!);
                case UsageAttemptKind.Unauthorized when attempt == 1:
                    try
                    {
                        current = await _refresher.EnsureFreshAsync(
                                current,
                                forceRefresh: true)
                            .ConfigureAwait(false);
                    }
                    catch (GrokAuthenticationException)
                    {
                        return Fail(InvalidLoginError);
                    }
                    catch (OperationCanceledException)
                    {
                        return Fail(TimeoutError);
                    }
                    catch (HttpRequestException)
                    {
                        return Fail(NetworkError);
                    }
                    catch (Exception exception) when (IsOperationalException(exception))
                    {
                        return Fail(UnavailableError);
                    }
                    if (!MatchesInitialIdentity(current))
                        return Fail(IdentityChangedError);
                    continue;
                case UsageAttemptKind.Unauthorized:
                case UsageAttemptKind.Forbidden:
                    return Fail(InvalidLoginError);
                case UsageAttemptKind.Temporary when attempt == 1:
                    await DelayBeforeRetryAsync().ConfigureAwait(false);
                    continue;
                case UsageAttemptKind.Temporary:
                    return Fail(ServiceError);
                case UsageAttemptKind.Unavailable:
                    return Fail(UnavailableError);
                default:
                    return Fail(RequestError);
            }
        }

        return Fail(ServiceError);
    }

    private async Task<UsageAttempt> SendUsageRequestAsync(GrokCredential credential)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", credential.AccessToken);
        request.Headers.TryAddWithoutValidation(TokenAuthHeader, TokenAuthValue);
        request.Headers.TryAddWithoutValidation(UserIdHeader, credential.UserId);
        request.Headers.TryAddWithoutValidation(ClientVersionHeader, ClientVersion);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _usageHttpClient.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new UsageAttempt(UsageAttemptKind.Unauthorized);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            return new UsageAttempt(UsageAttemptKind.Forbidden);
        if (IsTemporary(response.StatusCode))
            return new UsageAttempt(UsageAttemptKind.Temporary);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new UsageAttempt(UsageAttemptKind.Unavailable);
        if (!response.IsSuccessStatusCode)
            return new UsageAttempt(UsageAttemptKind.RequestFailure);

        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return new UsageAttempt(UsageAttemptKind.Success, GrokUsageParser.Parse(body));
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or InvalidOperationException)
        {
            return new UsageAttempt(UsageAttemptKind.Unavailable);
        }
    }

    private async Task DelayBeforeRetryAsync()
    {
        try
        {
            await _delayAsync(RetryDelay, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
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
                App.WriteCrashLog($"Grok fetch failed: {error}");
            return _cachedUsage;
        }
    }

    private static bool IsTemporary(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private bool MatchesInitialIdentity(GrokCredential credential)
    {
        if (!string.Equals(
                credential.AccountKey,
                _initialCredential.AccountKey,
                StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(
            credential.Source.Path,
            _initialCredential.Source.Path,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOperationalException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            HttpRequestException or OperationCanceledException or GrokOAuthException or
            FormatException or InvalidOperationException or ArgumentException or
            NotSupportedException;

    private static ProductionDependencies CreateProductionDependencies(
        IGrokCredentialPersistence persistence)
    {
        var httpClient = SharedHttp.Create(TimeSpan.FromSeconds(8));
        return new ProductionDependencies(
            httpClient,
            new GrokTokenRefresher(httpClient, persistence));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        if (_ownsUsageHttpClient)
            _usageHttpClient.Dispose();
    }

    private enum UsageAttemptKind
    {
        Success,
        Unauthorized,
        Forbidden,
        Temporary,
        Unavailable,
        RequestFailure
    }

    private sealed record UsageAttempt(UsageAttemptKind Kind, UsageData? Usage = null);
    private sealed record ProductionDependencies(
        HttpClient HttpClient,
        GrokTokenRefresher Refresher);
}
