using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ClaudeUsageWidgetProvider;

public sealed class RateLimitEntry
{
    public string Label { get; set; } = "";
    public double Utilization { get; set; }
    public DateTimeOffset ResetsAt { get; set; }
    internal DateTimeOffset? CachedAt { get; init; }
    // agy usage reports the Unix epoch for an unused window with no scheduled reset.
    internal bool ResetUnknown => ResetsAt == DateTimeOffset.UnixEpoch && Utilization == 0 &&
        Label.StartsWith("antigravity-", StringComparison.Ordinal);
}

public sealed class UsageData
{
    public DateTimeOffset? ObservedAt { get; set; }
    public List<RateLimitEntry> Limits { get; set; } = [];
    public double? SpendUsed { get; set; }
    public double? SpendLimit { get; set; }
}

internal sealed class ClaudeApiClient : IUsageClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    private readonly HttpClient _http = Http;
    private readonly TimeProvider _clock = TimeProvider.System;

    private DateTimeOffset _lastFetchTime = DateTimeOffset.MinValue;
    private UsageData? _cachedUsage;
    private List<OAuthCredential> _credentials = [];
    private int _credentialIndex;
    private bool _noReload;
    private readonly ServiceType _service;

    private OAuthCredential? _credential => _credentialIndex < _credentials.Count ? _credentials[_credentialIndex] : null;
    private readonly string? _accountKey;

    internal ClaudeApiClient() { }

    internal ClaudeApiClient(AccountInfo account, HttpClient? http = null, TimeProvider? clock = null)
    {
        _http = http ?? Http;
        _clock = clock ?? TimeProvider.System;
        _credentials = [account.Credential];
        _credentialIndex = 0;
        _noReload = true;
        _service = account.Service;
        _accountKey = CredentialStore.GetAccountKey(account);
        _fetchInterval = account.Service == ServiceType.Claude ? TimeSpan.FromMinutes(5) : DefaultFetchInterval;
    }

    public ServiceType AccountService => _service;
    public string? AccountKey => _accountKey;

    public string CredentialPath => _credential?.SourcePath ?? "";
    public string? LastError { get; private set; }

    private static readonly TimeSpan DefaultFetchInterval = TimeSpan.FromSeconds(60);
    private TimeSpan _fetchInterval = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, CodexSessionUsageReader.CachedFile> _snapshotFiles = new();
    private Task<UsageData?>? _codexFetch;
    private DateTimeOffset _codexRetryAfter;

    public Task<UsageData?> GetUsageAsync(bool forceRefresh = false)
    {
        if (_service != ServiceType.Codex) return GetUsageCoreAsync(forceRefresh);
        lock (_snapshotFiles)
        {
            if (_codexFetch is { IsCompleted: false }) return _codexFetch;
            if (forceRefresh) _snapshotFiles.Clear();
            return _codexFetch = GetUsageCoreAsync(forceRefresh);
        }
    }

    private async Task<UsageData?> GetUsageCoreAsync(bool forceRefresh, bool allowReload = true)
    {
        // Reload credentials from disk on each fresh attempt so changes (add/remove file) take effect immediately
        if (_credentialIndex == 0 && !_noReload)
            _credentials = CredentialStore.LoadAllCredentials();

        if (_credential == null)
        {
            LastError = "No credentials found";
            return null;
        }

        var now = _clock.GetUtcNow();
        var cacheAge = now - _lastFetchTime;
        if (!forceRefresh && LastError == null && _cachedUsage != null &&
            cacheAge >= TimeSpan.Zero && cacheAge < _fetchInterval &&
            (_service != ServiceType.Codex || _cachedUsage.ObservedAt >= now - CodexSessionUsageReader.MaxSnapshotAge) &&
            _cachedUsage.Limits.All(limit => limit.ResetsAt > now))
        {
            return _cachedUsage;
        }

        // Either CLI may already have renewed its token. Reload the service's
        // format before trying the older in-memory credential.
        if (!string.IsNullOrEmpty(CredentialPath))
        {
            var sourcePath = CredentialPath;
            var freshCred = await Task.Run(() => CredentialStore.LoadCredentialFromPath(sourcePath, _service));
            if (_service == ServiceType.Codex && freshCred == null)
            {
                LastError = "无法读取 Codex 登录状态，请检查 CLI 登录";
                _cachedUsage = null;
                _snapshotFiles.Clear();
                return null;
            }
            if (freshCred != null && !TryAdoptCredential(freshCred)) return _cachedUsage;
        }

        if (_credential!.IsExpired && !await RefreshTokenAsync())
        {
            var sourcePath = _credential?.SourcePath;
            if (string.IsNullOrEmpty(sourcePath))
            {
                LastError = "Token expired and refresh failed";
                return _cachedUsage;
            }
            var freshCred = await Task.Run(() => CredentialStore.LoadCredentialFromPath(sourcePath, _service, fresh: true));
            if (freshCred == null || freshCred.IsExpired || freshCred.AccessToken == _credential?.AccessToken)
            {
                LastError = "Token expired and refresh failed";
                return _cachedUsage;
            }
            if (!TryAdoptCredential(freshCred)) return _cachedUsage;
        }

        try
        {
            var usage = await FetchWithRetryAsync();
            if (usage != null)
            {
                LastError = null;
                usage.ObservedAt ??= _clock.GetUtcNow();
                _cachedUsage = usage;
                _lastFetchTime = _clock.GetUtcNow();
            }
            else
            {
                LastError = "No usage data available";
            }
            return _cachedUsage;
        }
        catch (UnauthorizedAccessException)
        {
            if (await RefreshTokenAsync())
            {
                try
                {
                    var usage = await FetchUsageAsync();
                    if (usage != null)
                    {
                        LastError = null;
                        usage.ObservedAt ??= _clock.GetUtcNow();
                        _cachedUsage = usage;
                        _lastFetchTime = _clock.GetUtcNow();
                    }
                    else LastError = "No usage data available";
                    return _cachedUsage;
                }
                catch { }
            }
            var sourcePath = _credential?.SourcePath;
            if (allowReload && !string.IsNullOrEmpty(sourcePath))
            {
                var freshCred = await Task.Run(() => CredentialStore.LoadCredentialFromPath(sourcePath, _service, fresh: true));
                if (freshCred != null && freshCred.AccessToken != _credential?.AccessToken)
                {
                    if (!TryAdoptCredential(freshCred)) return _cachedUsage;
                    return await GetUsageCoreAsync(forceRefresh: true, allowReload: false);
                }
            }
            LastError = $"Invalid credentials — re-login with {(_service == ServiceType.Codex ? "Codex" : "Claude")} CLI";
            return _cachedUsage;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return _cachedUsage;
        }
    }

    private bool TryAdoptCredential(OAuthCredential credential)
    {
        var key = CredentialStore.GetAccountKey(new AccountInfo(_service, credential, ""));
        if (key != _accountKey && (_service == ServiceType.Codex || (_accountKey != null && key != null)))
        {
            if (_service == ServiceType.Codex)
            {
                _cachedUsage = null;
                _snapshotFiles.Clear();
            }
            LastError = "CLI account changed — restart the widget to load the new account";
            return false;
        }
        _credentials[_credentialIndex] = credential;
        return true;
    }

    private bool IsTransient(Exception ex) =>
        ex is TaskCanceledException || ex is HttpRequestException http &&
        (_service != ServiceType.Codex || http.StatusCode == null || (int)http.StatusCode >= 500 ||
            http.StatusCode == System.Net.HttpStatusCode.RequestTimeout);

    private async Task<UsageData?> FetchWithRetryAsync()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await FetchUsageAsync();
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)));
            }
        }
        return await FetchUsageAsync();
    }

    private async Task<UsageData?> FetchUsageAsync()
    {
        if (_service == ServiceType.Codex)
            return await FetchCodexUsageAsync();
        return await FetchFromRateLimitHeadersAsync();
    }

    private async Task<UsageData?> FetchFromRateLimitHeadersAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        request.Headers.Add("Authorization", "Bearer " + _credential!.AccessToken);
        request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        request.Headers.Add("anthropic-version", "2023-06-01");
        request.Content = new StringContent(
            "{\"model\":\"claude-haiku-4-5-20251001\",\"max_tokens\":1,\"messages\":[{\"role\":\"user\",\"content\":\".\"}]}",
            Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                                  or System.Net.HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"{(int)response.StatusCode} {response.StatusCode} — invalid or expired credentials");

        // 429 = limiter odmítl požadavek, ale hlavičky nesou platný stav limitu
        // (utilization 1.0 + reset) — zobrazit ho, ne hlásit chybu.
        if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
            response.EnsureSuccessStatusCode();

        var limits = new List<RateLimitEntry>();
        foreach (var window in new[] { "5h", "7d" })
        {
            var utilHeader = $"anthropic-ratelimit-unified-{window}-utilization";
            var resetHeader = $"anthropic-ratelimit-unified-{window}-reset";
            if (!response.Headers.TryGetValues(utilHeader, out var utilValues))
                continue;

            var utilStr = utilValues.FirstOrDefault();
            if (!double.TryParse(utilStr, CultureInfo.InvariantCulture, out var util))
                continue;

            var resetsAt = DateTimeOffset.UtcNow;
            if (response.Headers.TryGetValues(resetHeader, out var resetValues))
            {
                var resetStr = resetValues.FirstOrDefault();
                if (long.TryParse(resetStr, out var resetUnix))
                    resetsAt = DateTimeOffset.FromUnixTimeSeconds(resetUnix);
            }

            limits.Add(new RateLimitEntry
            {
                Label = $"unified-{window}",
                Utilization = util * 100,
                ResetsAt = resetsAt
            });
        }

        if (limits.Count == 0) return null;
        return new UsageData { Limits = limits };
    }

    private async Task<UsageData?> FetchCodexUsageAsync()
    {
        // Primární zdroj: rate_limits, které Codex CLI samo dostalo (lokální rollout soubory)
        // — wham/usage u některých účtů hlásí jinou spotřebu než samotný limiter.
        var codexHome = CodexHome();
        if (codexHome != null && AccountKey != null)
        {
            var snapshot = await Task.Run(() =>
            {
                var sample = CodexSessionUsageReader.TryReadLatestSnapshot(codexHome, _clock.GetUtcNow(), _snapshotFiles);
                // Discard rollouts from before the most recent CLI login or renewal.
                return sample?.ObservedAt is { } observed && File.Exists(CredentialPath) &&
                    observed.UtcDateTime >= File.GetLastWriteTimeUtc(CredentialPath) ? sample : null;
            });
            if (snapshot != null) return snapshot;
        }
        if (_clock.GetUtcNow() < _codexRetryAfter)
            throw new InvalidOperationException("Codex 请求受限，稍后自动重试");

        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://chatgpt.com/backend-api/wham/usage");
        request.Headers.Add("Authorization", $"Bearer {_credential!.AccessToken}");
        request.Headers.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36");
        request.Headers.Add("oai-client-build-number", "5146072");
        request.Headers.Add("oai-language", "en-US");
        request.Headers.Add("Referer", "https://chatgpt.com/codex/settings/usage");
        request.Headers.Add("sec-fetch-mode", "cors");
        request.Headers.Add("sec-fetch-site", "same-origin");

        using var response = await _http.SendAsync(request);

        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                                  or System.Net.HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"{(int)response.StatusCode} {response.StatusCode} — invalid or expired credentials");

        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            _codexRetryAfter = retry?.Date ?? _clock.GetUtcNow() + (retry?.Delta ?? DefaultFetchInterval);
            throw new InvalidOperationException("Codex 请求受限，稍后自动重试");
        }
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonNode.Parse(json);
        if (doc == null) return null;

        var limits = new List<RateLimitEntry>();

        // Labels derivované z response — žádné hardcoded "5h"/"7d", používáme limit_window_seconds.
        AddRateLimit(limits, doc["rate_limit"], "session");
        AddRateLimit(limits, doc["code_review_rate_limit"], "review");

        // Per-model limity (např. GPT-5.3-Codex-Spark) — name přímo z response.
        if (doc["additional_rate_limits"] is JsonArray extras)
        {
            foreach (var item in extras)
            {
                var name = item?["limit_name"]?.GetValue<string>() ?? "extra";
                AddRateLimit(limits, item?["rate_limit"], name);
            }
        }

        void AddRateLimit(List<RateLimitEntry> list, JsonNode? rl, string baseLabel)
        {
            if (rl == null) return;
            AddWindow(list, rl["primary_window"], baseLabel);
            AddWindow(list, rl["secondary_window"], baseLabel);
        }

        void AddWindow(List<RateLimitEntry> list, JsonNode? window, string baseLabel)
        {
            if (window is not JsonObject ||
                window["used_percent"] is not JsonValue percent || !percent.TryGetValue<double>(out var used) ||
                !double.IsFinite(used) || window["reset_at"] is not JsonValue reset ||
                !reset.TryGetValue<long>(out var unix) || unix <= _clock.GetUtcNow().ToUnixTimeSeconds() ||
                unix > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
                window["limit_window_seconds"] is not JsonValue duration ||
                !duration.TryGetValue<long>(out var seconds) || seconds <= 0) return;
            var windowLabel = seconds switch
            {
                0 => "",
                _ when seconds % 86400 == 0 => $"{seconds / 86400}d",
                _ when seconds % 3600 == 0 => $"{seconds / 3600}h",
                _ when seconds % 60 == 0 => $"{seconds / 60}m",
                _ => $"{seconds}s"
            };
            list.Add(new RateLimitEntry
            {
                Label = string.IsNullOrEmpty(windowLabel) ? baseLabel : $"{baseLabel}-{windowLabel}",
                Utilization = Math.Clamp(used, 0, 100),
                ResetsAt = DateTimeOffset.FromUnixTimeSeconds(unix)
            });
        }

        if (limits.Count == 0) return null;
        return new UsageData { Limits = limits };
    }

    private string? CodexHome()
    {
        var path = CredentialPath;
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("wsl:", StringComparison.Ordinal))
            return null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            // WSL cesty lokálně neexistují — tam fallback přes wham.
            return dir != null && !string.Equals(Path.GetFileName(dir), ".hermes", StringComparison.OrdinalIgnoreCase)
                ? dir : null;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public async Task<bool> RefreshTokenAsync()
    {
        if (_credential == null || string.IsNullOrEmpty(_credential.RefreshToken))
            return false;

        // Codex refresh not implemented — token valid for ~10 days, user can re-login
        if (_service == ServiceType.Codex) return false;

        try
        {
            var content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("refresh_token", _credential.RefreshToken)
            ]);
            using var response = await _http.PostAsync("https://console.anthropic.com/v1/oauth/token", content);
            response.EnsureSuccessStatusCode();

            var doc = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            if (doc == null) return false;

            var newAccessToken = doc["access_token"]?.GetValue<string>();
            var newRefreshToken = doc["refresh_token"]?.GetValue<string>();
            var expiresIn = doc["expires_in"]?.GetValue<long>() ?? 0;
            if (string.IsNullOrEmpty(newAccessToken))
                return false;

            _credential.AccessToken = newAccessToken;
            if (!string.IsNullOrEmpty(newRefreshToken))
                _credential.RefreshToken = newRefreshToken;
            _credential.ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + expiresIn * 1000;
            CredentialStore.SaveCredential(_credential);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose() { }
}
