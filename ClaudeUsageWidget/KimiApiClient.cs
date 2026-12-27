using System.Net;
using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class KimiApiClient : IUsageClient
{
    private const string MissingLoginError = "未找到 Kimi 登录，请运行 kimi login";
    private const string InvalidLoginError = "登录已失效，请运行 kimi login";
    private const string UnavailableError = "Kimi 暂时无法读取额度";
    private const string TimeoutError = "Kimi 请求超时，请稍后重试";
    private const string NetworkError = "Kimi 网络暂时不可用";
    private const string ServiceError = "Kimi 服务暂时不可用";
    private const string RequestError = "Kimi 请求暂时失败";
    private const string IdentityChangedError = "Kimi 登录账户已变更，请重启小组件";
    private static readonly Uri UsageEndpoint =
        new("https://api.kimi.com/coding/v1/usages");
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly KimiCredential _initialCredential;
    private readonly IKimiCredentialPersistence _persistence;
    private readonly HttpClient _usageHttpClient;
    private readonly KimiTokenRefresher _refresher;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly bool _ownsUsageHttpClient;
    private readonly object _sync = new();

    private UsageData? _cachedUsage;
    private DateTimeOffset _lastFetchUtc = DateTimeOffset.MinValue;
    private Task<UsageData?>? _inFlight;
    private bool _disposed;

    internal KimiApiClient(KimiCredential credential, KimiCredentialStore store)
        : this(credential, store, CreateProductionDependencies(store))
    {
    }

    private KimiApiClient(
        KimiCredential credential,
        IKimiCredentialPersistence persistence,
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

    internal KimiApiClient(
        KimiCredential credential,
        IKimiCredentialPersistence persistence,
        HttpClient usageHttpClient,
        KimiTokenRefresher refresher,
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

    public ServiceType AccountService => ServiceType.Kimi;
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
        KimiCredential? current;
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
        catch (KimiAuthenticationException)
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
                    catch (KimiAuthenticationException)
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

    private async Task<UsageAttempt> SendUsageRequestAsync(KimiCredential credential)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", credential.AccessToken);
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
            return new UsageAttempt(UsageAttemptKind.Success, KimiUsageParser.Parse(body));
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
            LastError = error;
            return _cachedUsage;
        }
    }

    private static bool IsTemporary(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private bool MatchesInitialIdentity(KimiCredential credential)
    {
        if (!string.Equals(
                credential.AccountKey,
                _initialCredential.AccountKey,
                StringComparison.Ordinal) ||
            credential.Source.Origin != _initialCredential.Source.Origin)
        {
            return false;
        }

        var pathComparison = credential.Source.Origin == KimiCredentialOrigin.Windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            credential.Source.Path,
            _initialCredential.Source.Path,
            pathComparison);
    }

    private static bool IsOperationalException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            HttpRequestException or OperationCanceledException or KimiOAuthException or
            FormatException or InvalidOperationException or ArgumentException or
            NotSupportedException;

    private static ProductionDependencies CreateProductionDependencies(
        IKimiCredentialPersistence persistence)
    {
        var httpClient = SharedHttp.Create(TimeSpan.FromSeconds(8));
        return new ProductionDependencies(
            httpClient,
            new KimiTokenRefresher(httpClient, persistence));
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
        KimiTokenRefresher Refresher);
}
