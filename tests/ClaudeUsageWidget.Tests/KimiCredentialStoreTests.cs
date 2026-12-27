using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class KimiCredentialStoreTests
{
    private static readonly KimiCredentialSource WindowsSource =
        new(KimiCredentialOrigin.Windows, @"C:\fake\kimi-code.json");

    [Fact]
    public void Parse_ReadsSnakeCaseCredentialWithoutLeakingIdentity()
    {
        var token = JwtWithPayload("{\"user_id\":\"kimi-user-1\"}");
        var credential = KimiCredentialStore.Parse($$"""
        {
          "access_token":{{System.Text.Json.JsonSerializer.Serialize(token)}},
          "refresh_token":"refresh-secret",
          "expires_at":1787126984,
          "expires_in":900,
          "scope":"openid",
          "token_type":"Bearer",
          "future_field":"keep-me"
        }
        """, WindowsSource);

        Assert.Equal(1787126984, credential.ExpiresAtUnixSeconds);
        Assert.Equal(900, credential.ExpiresInSeconds);
        Assert.Equal("openid", credential.Scope);
        Assert.Equal("Bearer", credential.TokenType);
        Assert.StartsWith("kimi:", credential.AccountKey);
        Assert.DoesNotContain("kimi-user-1", credential.AccountKey);
        Assert.DoesNotContain("refresh-secret", credential.AccountKey);
    }

    [Fact]
    public void Parse_UsesUserIdWhenSubIsMissing()
    {
        var token = JwtWithPayload("{\"user_id\":\"fallback-user\"}");

        var first = KimiCredentialStore.Parse(ValidJson(token), WindowsSource);
        var second = KimiCredentialStore.Parse(
            ValidJson(token, refreshToken: "other-refresh"),
            new KimiCredentialSource(KimiCredentialOrigin.Wsl, "~/.kimi-code/credentials/kimi-code.json"));

        Assert.Equal(first.AccountKey, second.AccountKey);
        Assert.DoesNotContain("fallback-user", first.AccountKey);
    }

    [Fact]
    public void Parse_UsesNormalizedSourceWhenJwtCannotBeParsed()
    {
        var lower = KimiCredentialStore.Parse(
            ValidJson("not-a-jwt"),
            new KimiCredentialSource(KimiCredentialOrigin.Windows, @"C:\fake\path.json"));
        var upper = KimiCredentialStore.Parse(
            ValidJson("not-a-jwt"),
            new KimiCredentialSource(KimiCredentialOrigin.Windows, @"c:\FAKE\PATH.JSON"));

        Assert.Equal(lower.AccountKey, upper.AccountKey);
    }

    [Fact]
    public void Parse_FallbackAccountKeyNormalizesEquivalentWindowsFullPaths()
    {
        var fullPath = Path.Combine(Path.GetTempPath(), "kimi-account", "credential.json");
        var equivalentPath = Path.Combine(
            Path.GetDirectoryName(fullPath)!,
            ".",
            Path.GetFileName(fullPath));

        var full = KimiCredentialStore.Parse(
            ValidJson("not-a-jwt"),
            new KimiCredentialSource(KimiCredentialOrigin.Windows, fullPath));
        var equivalent = KimiCredentialStore.Parse(
            ValidJson("not-a-jwt"),
            new KimiCredentialSource(KimiCredentialOrigin.Windows, equivalentPath));

        Assert.Equal(full.AccountKey, equivalent.AccountKey);
    }

    [Fact]
    public void Parse_AllowsExpiredCredentialForLaterRefresh()
    {
        var credential = KimiCredentialStore.Parse(
            ValidJson("expired-token", expiresAt: 1),
            WindowsSource);

        Assert.Equal(1, credential.ExpiresAtUnixSeconds);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"refresh_token\":\"refresh-secret\",\"expires_at\":1,\"expires_in\":900}")]
    [InlineData("{\"access_token\":\"access-secret\",\"expires_at\":1,\"expires_in\":900}")]
    [InlineData("{\"access_token\":\"access-secret\",\"refresh_token\":\"refresh-secret\",\"expires_at\":1}")]
    [InlineData("{\"access_token\":\"access-secret\",\"refresh_token\":\"refresh-secret\",\"expires_at\":\"bad\",\"expires_in\":900}")]
    [InlineData("{\"access_token\":\"access-secret\",\"refresh_token\":\"refresh-secret\",\"expires_at\":1,\"expires_in\":0}")]
    [InlineData("{broken access-secret refresh-secret")]
    public void Parse_InvalidCredentialThrowsSafeFormatException(string json)
    {
        var exception = Assert.Throws<FormatException>(() =>
            KimiCredentialStore.Parse(json, WindowsSource));

        Assert.Equal("Kimi credential data is invalid.", exception.Message);
        Assert.DoesNotContain("access-secret", exception.ToString());
        Assert.DoesNotContain("refresh-secret", exception.ToString());
        Assert.DoesNotContain(json, exception.ToString());
    }

    [Fact]
    public void Parse_DefaultsOptionalFields()
    {
        var credential = KimiCredentialStore.Parse("""
        {
          "access_token":"access",
          "refresh_token":"refresh",
          "expires_at":123,
          "expires_in":900
        }
        """, WindowsSource);

        Assert.Equal(string.Empty, credential.Scope);
        Assert.Equal("Bearer", credential.TokenType);
    }

    [Fact]
    public void Parse_DefaultsExplicitNullOptionalFields()
    {
        var credential = KimiCredentialStore.Parse("""
        {
          "access_token":"access",
          "refresh_token":"refresh",
          "expires_at":123,
          "expires_in":900,
          "scope":null,
          "token_type":null
        }
        """, WindowsSource);

        Assert.Equal(string.Empty, credential.Scope);
        Assert.Equal("Bearer", credential.TokenType);
    }

    [Theory]
    [InlineData("{\"unexpected\":true}", "\"openid\"")]
    [InlineData("\"openid\"", "42")]
    public void Parse_RejectsNonStringNonNullOptionalFields(string scope, string tokenType)
    {
        var json = $$"""
        {
          "access_token":"access-secret",
          "refresh_token":"refresh-secret",
          "expires_at":123,
          "expires_in":900,
          "scope":{{scope}},
          "token_type":{{tokenType}}
        }
        """;

        var exception = Assert.Throws<FormatException>(() =>
            KimiCredentialStore.Parse(json, WindowsSource));

        Assert.Equal("Kimi credential data is invalid.", exception.Message);
        Assert.DoesNotContain("access-secret", exception.ToString());
        Assert.DoesNotContain("refresh-secret", exception.ToString());
    }

    [Fact]
    public void CredentialToString_DoesNotRevealTokensOrOriginalJson()
    {
        var credential = KimiCredentialStore.Parse(
            ValidJson("to-string-access-secret", "to-string-refresh-secret"),
            WindowsSource);

        var text = credential.ToString();

        Assert.DoesNotContain("to-string-access-secret", text);
        Assert.DoesNotContain("to-string-refresh-secret", text);
        Assert.DoesNotContain("access_token", text);
        Assert.Contains(credential.AccountKey, text);
    }

    [Fact]
    public void WslResultToString_DoesNotRevealOutputOrCredentialJson()
    {
        var result = new KimiWslResult(
            KimiWslStatus.Success,
            ValidJson("result-access-secret", "result-refresh-secret"));

        var text = result.ToString();

        Assert.Contains("Success", text);
        Assert.Contains("HasOutput = True", text);
        Assert.DoesNotContain("result-access-secret", text);
        Assert.DoesNotContain("result-refresh-secret", text);
        Assert.DoesNotContain("access_token", text);
    }

    [Fact]
    public async Task LoadAllAsync_UsesFixedSourceOrderAndDeduplicatesAccounts()
    {
        var customPath = Path.Combine("X:\\custom", "credentials", "kimi-code.json");
        var defaultPath = Path.Combine("X:\\profile", ".kimi-code", "credentials", "kimi-code.json");
        var events = new List<string>();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [customPath] = ValidJson(JwtWithPayload("{\"sub\":\"custom-account\"}"), "custom-refresh"),
            [defaultPath] = ValidJson(JwtWithPayload("{\"sub\":\"windows-account\"}"), "windows-refresh")
        };
        var store = CreateStore(
            environment: name => name == "KIMI_CODE_HOME" ? @"X:\custom" : null,
            windowsHome: @"X:\profile",
            readWindows: (path, _) =>
            {
                events.Add(path);
                return Task.FromResult(files.GetValueOrDefault(path));
            },
            runWsl: (_, stdin, _) =>
            {
                Assert.Null(stdin);
                events.Add("wsl:~/.kimi-code/credentials/kimi-code.json");
                return Task.FromResult<string?>(ValidJson(
                    JwtWithPayload("{\"sub\":\"wsl-account\"}"),
                    "wsl-refresh"));
            });

        var credentials = await store.LoadAllAsync();

        Assert.Collection(credentials,
            custom =>
            {
                Assert.Equal("custom-refresh", custom.RefreshToken);
                Assert.Equal(customPath, custom.Source.Path);
            },
            windows => Assert.Equal("windows-refresh", windows.RefreshToken),
            wsl => Assert.Equal("wsl-refresh", wsl.RefreshToken));
        Assert.Equal(
            [customPath, defaultPath, "wsl:~/.kimi-code/credentials/kimi-code.json"],
            events);
    }

    [Fact]
    public async Task LoadAllAsync_DeduplicatesSameJwtAcrossWindowsAndWsl()
    {
        var sharedToken = JwtWithPayload("{\"sub\":\"shared-account\"}");
        var store = CreateStore(
            environment: name => name == "KIMI_CODE_HOME" ? @"X:\custom" : null,
            readWindows: (_, _) => Task.FromResult<string?>(ValidJson(sharedToken, "windows-refresh")),
            runWsl: (_, _, _) => Task.FromResult<string?>(ValidJson(sharedToken, "wsl-refresh")));

        var credentials = await store.LoadAllAsync();

        var credential = Assert.Single(credentials);
        Assert.Equal("windows-refresh", credential.RefreshToken);
    }

    [Fact]
    public async Task LoadAllAsync_DoesNotReadSameWindowsPathTwice()
    {
        var readCount = 0;
        var sharedHome = @"X:\profile\.kimi-code";
        var store = CreateStore(
            environment: name => name == "KIMI_CODE_HOME" ? sharedHome : null,
            windowsHome: @"X:\profile",
            readWindows: (_, _) =>
            {
                readCount++;
                return Task.FromResult<string?>(null);
            });

        await store.LoadAllAsync();

        Assert.Equal(1, readCount);
    }

    [Theory]
    [InlineData(@"C::\bad-home")]
    [InlineData("http://bad-home")]
    public async Task LoadAllAsync_BadCustomPathDoesNotBlockLaterSources(string badHome)
    {
        var defaultPath = Path.Combine(
            @"X:\profile",
            ".kimi-code",
            "credentials",
            "kimi-code.json");
        var store = CreateStore(
            environment: name => name == "KIMI_CODE_HOME" ? badHome : null,
            windowsHome: @"X:\profile",
            readWindows: (path, _) =>
            {
                if (!string.Equals(path, defaultPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (badHome.StartsWith("C::", StringComparison.Ordinal))
                        throw new ArgumentException("bad custom path");
                    throw new NotSupportedException("bad custom path");
                }

                return Task.FromResult<string?>(ValidJson("valid-default-token"));
            });

        var credentials = await store.LoadAllAsync();

        var credential = Assert.Single(credentials);
        Assert.Equal(defaultPath, credential.Source.Path);
    }

    [Fact]
    public async Task LoadAllAsync_EnvironmentLookupFailureDoesNotBlockLaterSources()
    {
        var defaultPath = Path.Combine(
            @"X:\profile",
            ".kimi-code",
            "credentials",
            "kimi-code.json");
        var store = CreateStore(
            environment: _ => throw new System.Security.SecurityException("denied"),
            windowsHome: @"X:\profile",
            readWindows: (path, _) => Task.FromResult<string?>(
                string.Equals(path, defaultPath, StringComparison.OrdinalIgnoreCase)
                    ? ValidJson("valid-default-token")
                    : null));

        var credentials = await store.LoadAllAsync();

        var credential = Assert.Single(credentials);
        Assert.Equal(defaultPath, credential.Source.Path);
    }

    [Fact]
    public async Task ReadAsync_ReadsWindowsAndWslThroughInjectedBoundaries()
    {
        var windowsSource = new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\credential.json");
        var wslSource = new KimiCredentialSource(KimiCredentialOrigin.Wsl, "~/.kimi-code/credentials/kimi-code.json");
        var store = CreateStore(
            readWindows: (path, _) => Task.FromResult<string?>(
                path == windowsSource.Path ? ValidJson("windows-token") : null),
            runWsl: (script, stdin, _) =>
            {
                Assert.Contains("cat", script);
                Assert.Null(stdin);
                return Task.FromResult<string?>(ValidJson("wsl-token"));
            });

        var windows = await store.ReadAsync(windowsSource);
        var wsl = await store.ReadAsync(wslSource);

        Assert.Equal("windows-token", windows?.AccessToken);
        Assert.Equal("wsl-token", wsl?.AccessToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReadAsync_ReturnsNullForMissingOrMalformedCredential(int originValue)
    {
        var origin = (KimiCredentialOrigin)originValue;
        var store = CreateStore(
            readWindows: (_, _) => Task.FromResult<string?>("{malformed secret-token"),
            runWsl: (_, _, _) => Task.FromResult<string?>("{malformed secret-token"));
        var source = new KimiCredentialSource(origin, origin == KimiCredentialOrigin.Windows
            ? @"X:\missing-or-bad.json"
            : "~/.kimi-code/credentials/kimi-code.json");

        var result = await store.ReadAsync(source);

        Assert.Null(result);
    }

    [Fact]
    public async Task ReadAsync_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var store = CreateStore(
            readWindows: (_, token) => Task.FromCanceled<string?>(token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadAsync(
                new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\credential.json"),
                cancellation.Token));
    }

    [Fact]
    public async Task ReadAsync_PropagatesCancellationRaisedByWslRunner()
    {
        using var cancellation = new CancellationTokenSource();
        var store = CreateStore(runWsl: (_, _, token) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<string?>(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadAsync(
                new KimiCredentialSource(
                    KimiCredentialOrigin.Wsl,
                    "~/.kimi-code/credentials/kimi-code.json"),
                cancellation.Token));
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WindowsMergesKnownFieldsAndPreservesUnknownFields()
    {
        var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\credential.json");
        var originalJson = ValidJson("old-access", "old-refresh").Replace(
            "\"token_type\":\"Bearer\"",
            "\"token_type\":\"Bearer\",\"future_field\":{\"keep\":true}");
        var expected = KimiCredentialStore.Parse(originalJson, source);
        var updated = expected with
        {
            AccessToken = "new-access",
            RefreshToken = "new-refresh",
            ExpiresAtUnixSeconds = 200,
            ExpiresInSeconds = 300,
            Scope = "new-scope",
            TokenType = "DPoP",
            AccountKey = "must-not-be-written",
            Source = new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\wrong.json")
        };
        string? writtenPath = null;
        string? writtenJson = null;
        var store = CreateStore(
            readWindows: (_, _) => Task.FromResult<string?>(originalJson),
            writeWindows: (path, json, _) =>
            {
                writtenPath = path;
                writtenJson = json;
                return Task.CompletedTask;
            });

        var replaced = await store.ReplaceIfUnchangedAsync(expected, updated);

        Assert.True(replaced);
        Assert.Equal(source.Path, writtenPath);
        using var document = JsonDocument.Parse(Assert.IsType<string>(writtenJson));
        var root = document.RootElement;
        Assert.Equal("new-access", root.GetProperty("access_token").GetString());
        Assert.Equal("new-refresh", root.GetProperty("refresh_token").GetString());
        Assert.Equal(200, root.GetProperty("expires_at").GetInt64());
        Assert.Equal(300, root.GetProperty("expires_in").GetInt32());
        Assert.Equal("new-scope", root.GetProperty("scope").GetString());
        Assert.Equal("DPoP", root.GetProperty("token_type").GetString());
        Assert.True(root.GetProperty("future_field").GetProperty("keep").GetBoolean());
        Assert.False(root.TryGetProperty("AccountKey", out _));
        Assert.DoesNotContain("must-not-be-written", writtenJson);
        Assert.DoesNotContain(@"X:\wrong.json", writtenJson);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReplaceIfUnchangedAsync_RefusesWhenEitherCurrentTokenChanged(
        bool accessChanged,
        bool refreshChanged)
    {
        var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\credential.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var currentJson = ValidJson(
            accessChanged ? "cli-access" : expected.AccessToken,
            refreshChanged ? "cli-refresh" : expected.RefreshToken);
        var writeCount = 0;
        var store = CreateStore(
            readWindows: (_, _) => Task.FromResult<string?>(currentJson),
            writeWindows: (_, _, _) =>
            {
                writeCount++;
                return Task.CompletedTask;
            });

        var replaced = await store.ReplaceIfUnchangedAsync(
            expected,
            expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

        Assert.False(replaced);
        Assert.Equal(0, writeCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ReplaceIfUnchangedAsync_RejectsInvalidUpdatedCredentialBeforeWriting(
        int invalidField)
    {
        var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, @"X:\credential.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var updated = invalidField switch
        {
            0 => expected with { AccessToken = string.Empty },
            1 => expected with { RefreshToken = " " },
            2 => expected with { ExpiresAtUnixSeconds = 0 },
            3 => expected with { ExpiresInSeconds = 0 },
            _ => expected with { TokenType = string.Empty }
        };
        var readCount = 0;
        var writeCount = 0;
        var store = CreateStore(
            readWindows: (_, _) =>
            {
                readCount++;
                return Task.FromResult<string?>(expected.OriginalJson);
            },
            writeWindows: (_, _, _) =>
            {
                writeCount++;
                return Task.CompletedTask;
            });

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ReplaceIfUnchangedAsync(expected, updated));

        Assert.Equal("Updated Kimi credential is invalid.", exception.Message);
        Assert.Equal(0, readCount);
        Assert.Equal(0, writeCount);
        Assert.DoesNotContain("old-access", exception.ToString());
        Assert.DoesNotContain("old-refresh", exception.ToString());
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WslUsesFixedScriptAndSendsMergedJsonOnlyOnStdin()
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh").Replace(
            "\"token_type\":\"Bearer\"",
            "\"token_type\":\"Bearer\",\"future_field\":\"keep\"");
        var expected = KimiCredentialStore.Parse(originalJson, source);
        string? writeScript = null;
        string? writeStdin = null;
        var store = CreateStore(runWsl: (script, stdin, _) =>
        {
            if (stdin is null)
                return Task.FromResult<string?>(originalJson);
            writeScript = script;
            writeStdin = stdin;
            return Task.FromResult<string?>(string.Empty);
        });

        var replaced = await store.ReplaceIfUnchangedAsync(
            expected,
            expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

        Assert.True(replaced);
        Assert.NotNull(writeScript);
        Assert.Contains("umask 077", writeScript);
        Assert.Contains("mktemp", writeScript);
        Assert.Contains("mv ", writeScript);
        Assert.DoesNotContain("old-access", writeScript);
        Assert.DoesNotContain("old-refresh", writeScript);
        Assert.DoesNotContain("new-access", writeScript);
        Assert.DoesNotContain("new-refresh", writeScript);
        Assert.Contains("new-access", Assert.IsType<string>(writeStdin));
        Assert.Contains("new-refresh", writeStdin);
        Assert.Contains("future_field", writeStdin);
        Assert.DoesNotContain("python3", writeScript);
        Assert.DoesNotContain("jq ", writeScript);
        Assert.Contains("wc -c", writeScript);
        Assert.Contains("sha256sum -- \"$tmp\"", writeScript);
        Assert.Contains("sync -f -- \"$tmp\"", writeScript);
        Assert.Contains("sha256sum -- \"$target\"", writeScript);
        Assert.Contains(Sha256Hex(expected.OriginalJson), writeScript);
        Assert.Contains(Sha256Hex(Assert.IsType<string>(writeStdin)), writeScript);
        AssertOrdered(
            writeScript,
            "wc -c",
            "sha256sum -- \"$tmp\"",
            "sync -f -- \"$tmp\"",
            "sha256sum -- \"$target\"",
            "mv -f");
    }

    [Fact]
    public async Task ReadAsync_WslSourceUsesTtlCacheAndSkipsRepeatedWslSpawns()
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var credential = KimiCredentialStore.Parse(
            ValidJson("cached-access", "cached-refresh"), source);
        var runner = new QueueWslRunner(
            new KimiWslResult(KimiWslStatus.Success, credential.OriginalJson));
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var first = await store.ReadAsync(source);
        var second = await store.ReadAsync(source);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal("cached-access", second.AccessToken);
        // Two reads must cost exactly one wsl.exe spawn (TTL cache hit on the second).
        Assert.Equal(0, runner.RemainingCount);
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WslSuccessInvalidatesReadCache()
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var expected = KimiCredentialStore.Parse(
            ValidJson("old-access", "old-refresh"), source);
        var updatedJson = ValidJson("new-access", "new-refresh");
        var runner = new QueueWslRunner(
            new KimiWslResult(KimiWslStatus.Success, expected.OriginalJson), // read inside replace
            new KimiWslResult(KimiWslStatus.Success),                        // write
            new KimiWslResult(KimiWslStatus.Success, updatedJson));          // post-replace read
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var replaced = await store.ReplaceIfUnchangedAsync(
            expected,
            expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });
        var afterReplace = await store.ReadAsync(source);

        Assert.True(replaced);
        Assert.NotNull(afterReplace);
        Assert.Equal("new-access", afterReplace.AccessToken);
        Assert.Equal(0, runner.RemainingCount);
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WslFinalFingerprintConflictReturnsFalse()
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var runner = new QueueWslRunner(
            new KimiWslResult(KimiWslStatus.Success, expected.OriginalJson),
            new KimiWslResult(KimiWslStatus.Conflict));
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var replaced = await store.ReplaceIfUnchangedAsync(
            expected,
            expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

        Assert.False(replaced);
        Assert.Equal(0, runner.RemainingCount);
        Assert.DoesNotContain("old-access", runner.LastScript);
        Assert.DoesNotContain("old-refresh", runner.LastScript);
        Assert.Contains(Sha256Hex(expected.OriginalJson), runner.LastScript);
        Assert.Contains("new-access", Encoding.UTF8.GetString(runner.LastInput.Span));
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WslFailureThrowsSafeIOException()
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var runner = new QueueWslRunner(
            new KimiWslResult(KimiWslStatus.Success, expected.OriginalJson),
            new KimiWslResult(KimiWslStatus.Failure));
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" }));

        Assert.Equal("Kimi WSL credential write failed.", exception.Message);
        Assert.DoesNotContain("old-access", exception.ToString());
        Assert.DoesNotContain("old-refresh", exception.ToString());
        Assert.DoesNotContain("new-access", exception.ToString());
        Assert.DoesNotContain("new-refresh", exception.ToString());
    }

    [Fact]
    public async Task WslProcessRunner_CancellationKillsTreeAndWaitsWithoutCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var process = FakeProcess.ForCancelingWrite(cancellation);
        var runner = new KimiWslProcessRunner(new SingleProcessFactory(process));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync("fixed-script", Encoding.UTF8.GetBytes("partial-payload"), cancellation.Token));

        Assert.True(process.KillCalled);
        Assert.True(process.KillEntireTree);
        Assert.True(process.WaitAfterKillCalled);
        Assert.False(process.WaitAfterKillToken.CanBeCanceled);
    }

    [Fact]
    public async Task WslProcessRunner_StartsPipeDrainsBeforeWritingStdin()
    {
        var state = new PipeOrderState();
        var process = FakeProcess.ForPipeOrdering(state);
        var runner = new KimiWslProcessRunner(new SingleProcessFactory(process));

        var result = await runner.RunAsync(
            "fixed-script",
            Encoding.UTF8.GetBytes("payload"),
            CancellationToken.None);

        Assert.Equal(KimiWslStatus.Success, result.Status);
        Assert.True(state.OutputReadStarted);
        Assert.True(state.InputWriteStarted);
    }

    [Fact]
    public async Task WslProcessRunner_WaitCancellationKillsTreeAndWaitsWithoutCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var process = FakeProcess.ForCancelingWait(cancellation);
        var runner = new KimiWslProcessRunner(new SingleProcessFactory(process));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync("fixed-script", Encoding.UTF8.GetBytes("payload"), cancellation.Token));

        Assert.True(process.KillCalled);
        Assert.True(process.KillEntireTree);
        Assert.True(process.WaitAfterKillCalled);
        Assert.False(process.WaitAfterKillToken.CanBeCanceled);
    }

    [Theory]
    [InlineData(42, 2)]
    [InlineData(44, 1)]
    public async Task WslProcessRunner_ClassifiesConflictAndNotFoundExitCodes(
        int exitCode,
        int expectedStatusValue)
    {
        var runner = new KimiWslProcessRunner(
            new SingleProcessFactory(FakeProcess.ForExitCode(exitCode)));

        var result = await runner.RunAsync(
            "fixed-script",
            ReadOnlyMemory<byte>.Empty,
            CancellationToken.None);

        Assert.Equal((KimiWslStatus)expectedStatusValue, result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WslProcessRunner_ClassifiesStartNonzeroAndIoFailures(int failureMode)
    {
        var process = failureMode switch
        {
            0 => FakeProcess.ForStartFailure(),
            1 => FakeProcess.ForExitCode(1),
            _ => FakeProcess.ForWriteFailure()
        };
        var runner = new KimiWslProcessRunner(new SingleProcessFactory(process));

        var result = await runner.RunAsync(
            "fixed-script",
            Encoding.UTF8.GetBytes("payload"),
            CancellationToken.None);

        Assert.Equal(KimiWslStatus.Failure, result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReplaceIfUnchangedAsync_RealWslRunnerFailuresThrowSafeIOException(
        int failureMode)
    {
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var failedWrite = failureMode switch
        {
            0 => FakeProcess.ForStartFailure(),
            1 => FakeProcess.ForExitCode(1),
            _ => FakeProcess.ForWriteFailure()
        };
        var runner = new KimiWslProcessRunner(new QueueProcessFactory(
            FakeProcess.ForSuccessOutput(expected.OriginalJson),
            failedWrite));
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" }));

        Assert.Equal("Kimi WSL credential write failed.", exception.Message);
        Assert.DoesNotContain("old-access", exception.ToString());
        Assert.DoesNotContain("new-access", exception.ToString());
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_NonzeroWslStderrIsNeverExposed()
    {
        const string sensitiveStderr =
            "fake-stderr access-stderr-secret refresh-stderr-secret";
        var source = new KimiCredentialSource(
            KimiCredentialOrigin.Wsl,
            "~/.kimi-code/credentials/kimi-code.json");
        var expected = KimiCredentialStore.Parse(ValidJson("old-access", "old-refresh"), source);
        var runner = new KimiWslProcessRunner(new QueueProcessFactory(
            FakeProcess.ForSuccessOutput(expected.OriginalJson),
            FakeProcess.ForExitCode(1, sensitiveStderr)));
        var store = new KimiCredentialStore(
            _ => null,
            @"X:\profile",
            (_, _) => Task.FromResult<string?>(null),
            runner,
            (_, _, _) => Task.CompletedTask);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" }));

        Assert.Equal("Kimi WSL credential write failed.", exception.Message);
        Assert.DoesNotContain("access-stderr-secret", exception.ToString());
        Assert.DoesNotContain("refresh-stderr-secret", exception.ToString());
        Assert.DoesNotContain(sensitiveStderr, exception.ToString());
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WindowsWriteFailurePreservesOriginalAndCleansTempFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kimi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh");
        await File.WriteAllTextAsync(path, originalJson);
        FileStream? lockStream = null;
        try
        {
            var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, path);
            var expected = KimiCredentialStore.Parse(originalJson, source);
            var store = new KimiCredentialStore(
                _ => null,
                directory,
                async (readPath, token) =>
                {
                    var json = await File.ReadAllTextAsync(readPath, token);
                    lockStream ??= new FileStream(
                        readPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read);
                    return json;
                },
                (_, _, _) => Task.FromResult<string?>(null),
                null!);

            var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
                store.ReplaceIfUnchangedAsync(
                    expected,
                    expected with { AccessToken = "new-access", RefreshToken = "new-refresh" }));

            Assert.True(exception is IOException or UnauthorizedAccessException);
            Assert.DoesNotContain("new-access", exception.ToString());
            Assert.DoesNotContain("new-refresh", exception.ToString());
            var current = KimiCredentialStore.Parse(await File.ReadAllTextAsync(path), source);
            Assert.Equal(expected.AccessToken, current.AccessToken);
            Assert.Equal(expected.RefreshToken, current.RefreshToken);
            Assert.Equal([path], Directory.GetFiles(directory));
        }
        finally
        {
            lockStream?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_DefaultWindowsWriterAtomicallyReplacesFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kimi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh").Replace(
            "\"token_type\":\"Bearer\"",
            "\"token_type\":\"Bearer\",\"future_field\":\"keep\"");
        await File.WriteAllTextAsync(path, originalJson);
        try
        {
            var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, path);
            var expected = KimiCredentialStore.Parse(originalJson, source);
            var store = new KimiCredentialStore(
                _ => null,
                directory,
                null!,
                (_, _, _) => Task.FromResult<string?>(null),
                null!);

            var replaced = await store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

            Assert.True(replaced);
            var saved = await File.ReadAllTextAsync(path);
            Assert.Contains("new-access", saved);
            Assert.Contains("new-refresh", saved);
            Assert.Contains("future_field", saved);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WindowsFinalCheckPreservesConcurrentCliUpdate()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kimi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh");
        var cliJson = ValidJson("cli-access", "cli-refresh");
        await File.WriteAllTextAsync(path, originalJson);
        try
        {
            var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, path);
            var expected = KimiCredentialStore.Parse(originalJson, source);
            var readCount = 0;
            var store = new KimiCredentialStore(
                _ => null,
                directory,
                async (readPath, token) =>
                {
                    readCount++;
                    if (readCount == 2)
                        await File.WriteAllTextAsync(readPath, cliJson, token);
                    return await File.ReadAllTextAsync(readPath, token);
                },
                (_, _, _) => Task.FromResult<string?>(null),
                null!);

            var replaced = await store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

            Assert.False(replaced);
            Assert.Equal(2, readCount);
            var current = KimiCredentialStore.Parse(await File.ReadAllTextAsync(path), source);
            Assert.Equal("cli-access", current.AccessToken);
            Assert.Equal("cli-refresh", current.RefreshToken);
            Assert.Equal([path], Directory.GetFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_WindowsPreservesProtectedTargetDacl()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(Path.GetTempPath(), $"kimi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh");
        await File.WriteAllTextAsync(path, originalJson);
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Current Windows identity has no SID.");
            var protectedAcl = new FileSecurity();
            protectedAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            protectedAcl.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(protectedAcl);
            var before = new FileInfo(path)
                .GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

            var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, path);
            var expected = KimiCredentialStore.Parse(originalJson, source);
            var store = new KimiCredentialStore(
                _ => null,
                directory,
                null!,
                (_, _, _) => Task.FromResult<string?>(null),
                null!);

            var replaced = await store.ReplaceIfUnchangedAsync(
                expected,
                expected with { AccessToken = "new-access", RefreshToken = "new-refresh" });

            Assert.True(replaced);
            var afterSecurity = new FileInfo(path)
                .GetAccessControl(AccessControlSections.Access);
            Assert.True(afterSecurity.AreAccessRulesProtected);
            Assert.Equal(
                before,
                afterSecurity.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_TempCleanupFailureThrowsSafeIOException()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kimi-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "kimi-code.json");
        var originalJson = ValidJson("old-access", "old-refresh");
        var cliJson = ValidJson("cli-access", "cli-refresh");
        await File.WriteAllTextAsync(path, originalJson);
        FileStream? tempLock = null;
        try
        {
            var source = new KimiCredentialSource(KimiCredentialOrigin.Windows, path);
            var expected = KimiCredentialStore.Parse(originalJson, source);
            var readCount = 0;
            var store = new KimiCredentialStore(
                _ => null,
                directory,
                async (readPath, token) =>
                {
                    readCount++;
                    if (readCount == 2)
                    {
                        var tempPath = Directory.GetFiles(directory)
                            .Single(candidate => !string.Equals(
                                candidate,
                                path,
                                StringComparison.OrdinalIgnoreCase));
                        tempLock = new FileStream(
                            tempPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read);
                        return cliJson;
                    }
                    return await File.ReadAllTextAsync(readPath, token);
                },
                (_, _, _) => Task.FromResult<string?>(null),
                null!);

            var exception = await Assert.ThrowsAsync<IOException>(() =>
                store.ReplaceIfUnchangedAsync(
                    expected,
                    expected with { AccessToken = "new-access", RefreshToken = "new-refresh" }));

            Assert.Equal("Kimi credential temporary file cleanup failed.", exception.Message);
            Assert.DoesNotContain("new-access", exception.ToString());
            Assert.DoesNotContain("new-refresh", exception.ToString());
        }
        finally
        {
            tempLock?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void WindowsWriter_UsesOneOverwriteMoveWithoutReplaceFallback()
    {
        var source = ReadProductionSource();

        Assert.DoesNotContain("File.Replace(", source);
        Assert.Contains("File.Move(temporaryPath, path, overwrite: true);", source);
        Assert.DoesNotContain("File.Exists(temporaryPath)", source);
        Assert.Contains("using var identity = WindowsIdentity.GetCurrent();", source);
    }

    private static string ValidJson(
        string accessToken,
        string refreshToken = "refresh",
        long expiresAt = 1787126984) => $$"""
        {
          "access_token":{{System.Text.Json.JsonSerializer.Serialize(accessToken)}},
          "refresh_token":{{System.Text.Json.JsonSerializer.Serialize(refreshToken)}},
          "expires_at":{{expiresAt}},
          "expires_in":900,
          "scope":"openid",
          "token_type":"Bearer"
        }
        """;

    private static string JwtWithPayload(string payload) =>
        $"e30.{Base64Url(payload)}.";

    private static string Base64Url(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void AssertOrdered(string value, params string[] fragments)
    {
        var previous = -1;
        foreach (var fragment in fragments)
        {
            var current = value.IndexOf(fragment, StringComparison.Ordinal);
            Assert.True(current > previous, $"Expected '{fragment}' after index {previous}.");
            previous = current;
        }
    }

    private static KimiCredentialStore CreateStore(
        Func<string, string?>? environment = null,
        string? windowsHome = @"X:\profile",
        Func<string, CancellationToken, Task<string?>>? readWindows = null,
        Func<string, string?, CancellationToken, Task<string?>>? runWsl = null,
        Func<string, string, CancellationToken, Task>? writeWindows = null) =>
        new(
            environment ?? (_ => null),
            windowsHome,
            readWindows ?? ((_, _) => Task.FromResult<string?>(null)),
            runWsl ?? ((_, _, _) => Task.FromResult<string?>(null)),
            writeWindows ?? ((_, _, _) => Task.CompletedTask));

    private static string ReadProductionSource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var path = Path.Combine(directory.FullName, "ClaudeUsageWidget", "KimiCredentialStore.cs");
            if (File.Exists(path))
                return File.ReadAllText(path);
            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root was not found.");
    }

    private sealed class QueueWslRunner(params KimiWslResult[] results) : IKimiWslRunner
    {
        private readonly Queue<KimiWslResult> _results = new(results);

        public int RemainingCount => _results.Count;
        public string LastScript { get; private set; } = string.Empty;
        public ReadOnlyMemory<byte> LastInput { get; private set; }

        public Task<KimiWslResult> RunAsync(
            string script,
            ReadOnlyMemory<byte>? standardInput,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastScript = script;
            LastInput = standardInput ?? ReadOnlyMemory<byte>.Empty;
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class SingleProcessFactory(IKimiProcessAdapter process) : IKimiProcessFactory
    {
        public IKimiProcessAdapter Create(ProcessStartInfo processInfo) => process;
    }

    private sealed class QueueProcessFactory(params IKimiProcessAdapter[] processes)
        : IKimiProcessFactory
    {
        private readonly Queue<IKimiProcessAdapter> _processes = new(processes);

        public IKimiProcessAdapter Create(ProcessStartInfo processInfo) =>
            _processes.Dequeue();
    }

    private sealed class FakeProcess : IKimiProcessAdapter
    {
        private readonly bool _startResult;
        private readonly Stream _input;
        private readonly CancellationTokenSource? _cancelOnFirstWait;
        private bool _hasExited;
        private int _waitCount;

        private FakeProcess(
            bool startResult,
            Stream input,
            int exitCode,
            string output = "",
            Stream? outputStream = null,
            string stderr = "",
            CancellationTokenSource? cancelOnFirstWait = null)
        {
            _startResult = startResult;
            _input = input;
            _cancelOnFirstWait = cancelOnFirstWait;
            ExitCode = exitCode;
            StandardOutput = new StreamReader(
                outputStream ?? new MemoryStream(Encoding.UTF8.GetBytes(output)));
            StandardError = new StreamReader(
                new MemoryStream(Encoding.UTF8.GetBytes(stderr)));
        }

        public Stream StandardInput => _input;
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public bool HasExited => _hasExited;
        public int ExitCode { get; }
        public bool KillCalled { get; private set; }
        public bool KillEntireTree { get; private set; }
        public bool WaitAfterKillCalled { get; private set; }
        public CancellationToken WaitAfterKillToken { get; private set; }

        public static FakeProcess ForCancelingWrite(CancellationTokenSource cancellation) =>
            new(true, new CancelingWriteStream(cancellation), 0);

        public static FakeProcess ForStartFailure() =>
            new(false, new MemoryStream(), 0);

        public static FakeProcess ForExitCode(int exitCode, string stderr = "") =>
            new(true, new MemoryStream(), exitCode, stderr: stderr);

        public static FakeProcess ForSuccessOutput(string output) =>
            new(true, new MemoryStream(), 0, output);

        public static FakeProcess ForWriteFailure() =>
            new(true, new ThrowingWriteStream(), 0);

        public static FakeProcess ForPipeOrdering(PipeOrderState state) =>
            new(
                true,
                new OrderingWriteStream(state),
                0,
                outputStream: new TrackingReadStream(state));

        public static FakeProcess ForCancelingWait(CancellationTokenSource cancellation) =>
            new(
                true,
                new MemoryStream(),
                0,
                cancelOnFirstWait: cancellation);

        public bool Start() => _startResult;

        public void Kill(bool entireProcessTree)
        {
            KillCalled = true;
            KillEntireTree = entireProcessTree;
            _hasExited = true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            _waitCount++;
            if (_waitCount == 1 &&
                _cancelOnFirstWait is not null &&
                cancellationToken.CanBeCanceled)
            {
                _cancelOnFirstWait.Cancel();
                return Task.FromCanceled(cancellationToken);
            }
            if (KillCalled)
            {
                WaitAfterKillCalled = true;
                WaitAfterKillToken = cancellationToken;
            }
            _hasExited = true;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _input.Dispose();
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }

    private sealed class CancelingWriteStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled(cancellationToken);
        }
    }

    private sealed class ThrowingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("simulated sensitive stderr"));
    }

    private sealed class PipeOrderState
    {
        public bool OutputReadStarted { get; set; }
        public bool InputWriteStarted { get; set; }
    }

    private sealed class TrackingReadStream(PipeOrderState state) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            state.OutputReadStarted = true;
            return ValueTask.FromResult(0);
        }
    }

    private sealed class OrderingWriteStream(PipeOrderState state) : MemoryStream
    {
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            state.InputWriteStarted = true;
            if (!state.OutputReadStarted)
                return ValueTask.FromException(
                    new InvalidOperationException("Output drain was not started."));
            return ValueTask.CompletedTask;
        }
    }
}
