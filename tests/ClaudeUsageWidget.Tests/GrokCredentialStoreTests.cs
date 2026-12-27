using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GrokCredentialStoreTests
{
    private const string EntryKey = "https://auth.x.ai::client-1";
    private static readonly string DefaultPath = Path.Combine(@"X:\profile", ".grok", "auth.json");

    [Fact]
    public void ParseEntries_ReadsEveryOidcEntryWithoutLeakingIdentity()
    {
        var credentials = GrokCredentialStore.ParseEntries(
            AuthJson(
                Entry(EntryKey, "access-secret", "refresh-secret", userId: "user-1"),
                Entry("https://auth.x.ai::client-2", "access-2", "refresh-2", userId: "user-2")),
            DefaultPath);

        Assert.Equal(2, credentials.Count);
        var first = credentials[0];
        Assert.Equal("access-secret", first.AccessToken);
        Assert.Equal("refresh-secret", first.RefreshToken);
        Assert.Equal(
            new DateTimeOffset(2026, 9, 19, 12, 36, 0, TimeSpan.Zero),
            first.ExpiresAt);
        Assert.Equal("user-1", first.UserId);
        Assert.Equal("User", first.PrincipalType);
        Assert.Equal("principal-1", first.PrincipalId);
        Assert.Equal("https://auth.x.ai", first.OidcIssuer);
        Assert.Equal("client-1", first.OidcClientId);
        Assert.Equal(EntryKey, first.Source.EntryKey);
        Assert.Equal(DefaultPath, first.Source.Path);
        Assert.StartsWith("grok:", first.AccountKey);
        Assert.DoesNotContain("user-1", first.AccountKey);
        Assert.DoesNotContain("refresh-secret", first.AccountKey);
        Assert.DoesNotContain("access-secret", credentials.ToString()!);
        Assert.Contains("future_field", first.OriginalJson);
    }

    [Fact]
    public void ParseEntries_SkipsNonOidcAndIncompleteEntries()
    {
        var credentials = GrokCredentialStore.ParseEntries(
            """
            {
              "https://auth.x.ai::api-key": { "key": "raw-api-key", "auth_mode": "api_key" },
              "https://auth.x.ai::no-refresh": {
                "key": "access", "auth_mode": "oidc",
                "oidc_issuer": "https://auth.x.ai", "oidc_client_id": "no-refresh"
              },
              "https://auth.x.ai::no-issuer": {
                "key": "access", "auth_mode": "oidc", "refresh_token": "refresh",
                "oidc_client_id": "no-issuer"
              },
              "https://auth.x.ai::no-key": {
                "auth_mode": "oidc", "refresh_token": "refresh",
                "oidc_issuer": "https://auth.x.ai", "oidc_client_id": "no-key"
              },
              "https://auth.x.ai::not-an-object": "broken",
              "https://auth.x.ai::good": {
                "key": "access-good", "auth_mode": "oidc", "refresh_token": "refresh-good",
                "user_id": "user-1",
                "expires_at": "2026-09-19T12:36:00Z",
                "oidc_issuer": "https://auth.x.ai", "oidc_client_id": "good"
              }
            }
            """,
            DefaultPath);

        var credential = Assert.Single(credentials);
        Assert.Equal("access-good", credential.AccessToken);
        Assert.Equal("https://auth.x.ai::good", credential.Source.EntryKey);
    }

    [Fact]
    public void ParseEntries_SkipsEntryWhenUserIdIsMissing()
    {
        var credentials = GrokCredentialStore.ParseEntries(
            AuthJson(Entry(EntryKey, "access-secret", "refresh-secret", userId: null)),
            DefaultPath);

        Assert.Empty(credentials);
    }

    [Theory]
    [InlineData("{broken access-secret refresh-secret")]
    [InlineData("[]")]
    public void ParseEntries_ThrowsSafeFormatExceptionForMalformedFile(string json)
    {
        var exception = Assert.Throws<FormatException>(() =>
            GrokCredentialStore.ParseEntries(json, DefaultPath));

        Assert.Equal("Grok credential data is invalid.", exception.Message);
        Assert.DoesNotContain("access-secret", exception.ToString());
        Assert.DoesNotContain("refresh-secret", exception.ToString());
    }

    [Fact]
    public async Task LoadAllAsync_UsesEnvOverrideBeforeHomeAndDeduplicatesAccounts()
    {
        var customPath = Path.Combine("X:\\custom", "auth.json");
        var events = new List<string>();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [customPath] = AuthJson(Entry(EntryKey, "custom-access", "custom-refresh", userId: "user-1")),
            [DefaultPath] = AuthJson(
                Entry(EntryKey, "home-access", "home-refresh", userId: "user-1"),
                Entry("https://auth.x.ai::client-2", "home-access-2", "home-refresh-2", userId: "user-2"))
        };
        var store = CreateStore(
            environment: name => name == "GROK_AUTH_PATH" ? @"X:\custom\auth.json" : null,
            windowsHome: @"X:\profile",
            readWindows: (path, _) =>
            {
                events.Add(path);
                return Task.FromResult(files.GetValueOrDefault(path));
            });

        var credentials = await store.LoadAllAsync();

        Assert.Equal([Path.GetFullPath(customPath), Path.GetFullPath(DefaultPath)], events);
        Assert.Collection(credentials,
            custom => Assert.Equal("custom-refresh", custom.RefreshToken),
            home => Assert.Equal("home-refresh-2", home.RefreshToken));
    }

    [Fact]
    public async Task ReadAsync_FindsEntryByKeyAndReturnsNullForMissingOrMalformedFiles()
    {
        var store = CreateStore(readWindows: (_, _) =>
            Task.FromResult<string?>(AuthJson(
                Entry(EntryKey, "access-secret", "refresh-secret", userId: "user-1"))));

        var found = await store.ReadAsync(new GrokCredentialSource(DefaultPath, EntryKey));
        var missingEntry = await store.ReadAsync(
            new GrokCredentialSource(DefaultPath, "https://auth.x.ai::other"));

        Assert.NotNull(found);
        Assert.Equal("access-secret", found.AccessToken);
        Assert.Null(missingEntry);

        var missingFileStore = CreateStore(
            readWindows: (_, _) => Task.FromResult<string?>(null));
        Assert.Null(await missingFileStore.ReadAsync(new GrokCredentialSource(DefaultPath, EntryKey)));

        var malformedStore = CreateStore(
            readWindows: (_, _) => Task.FromResult<string?>("{broken"));
        Assert.Null(await malformedStore.ReadAsync(new GrokCredentialSource(DefaultPath, EntryKey)));
    }

    [Fact]
    public async Task ReplaceIfUnchangedAsync_MergesTokensAndPreservesOtherEntriesAndFields()
    {
        var originalJson = AuthJson(
            Entry(EntryKey, "old-access", "old-refresh", userId: "user-1"),
            Entry("https://auth.x.ai::client-2", "other-access", "other-refresh", userId: "user-2"));
        var expected = GrokCredentialStore.ParseEntries(originalJson, DefaultPath)[0];
        var updated = expected with
        {
            AccessToken = "new-access",
            RefreshToken = "new-refresh",
            ExpiresAt = new DateTimeOffset(2026, 9, 20, 0, 0, 0, TimeSpan.Zero)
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
        Assert.Equal(expected.Source.Path, writtenPath);
        using var document = JsonDocument.Parse(Assert.IsType<string>(writtenJson));
        var entry = document.RootElement.GetProperty(EntryKey);
        Assert.Equal("new-access", entry.GetProperty("key").GetString());
        Assert.Equal("new-refresh", entry.GetProperty("refresh_token").GetString());
        Assert.Equal(
            updated.ExpiresAt,
            DateTimeOffset.Parse(entry.GetProperty("expires_at").GetString()!));
        Assert.True(entry.GetProperty("future_field").GetProperty("keep").GetBoolean());
        Assert.Equal("oidc", entry.GetProperty("auth_mode").GetString());
        var other = document.RootElement.GetProperty("https://auth.x.ai::client-2");
        Assert.Equal("other-access", other.GetProperty("key").GetString());
        Assert.Equal("other-refresh", other.GetProperty("refresh_token").GetString());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReplaceIfUnchangedAsync_RefusesWhenEntryTokensChanged(
        bool accessChanged,
        bool refreshChanged)
    {
        var expected = GrokCredentialStore.ParseEntries(
            AuthJson(Entry(EntryKey, "old-access", "old-refresh")),
            DefaultPath)[0];
        var currentJson = AuthJson(Entry(
            EntryKey,
            accessChanged ? "cli-access" : "old-access",
            refreshChanged ? "cli-refresh" : "old-refresh"));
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
    public async Task ReplaceIfUnchangedAsync_RejectsInvalidUpdatedCredentialBeforeWriting(
        int invalidField)
    {
        var expected = GrokCredentialStore.ParseEntries(
            AuthJson(Entry(EntryKey, "old-access", "old-refresh")),
            DefaultPath)[0];
        var updated = invalidField == 0
            ? expected with { AccessToken = string.Empty }
            : expected with { RefreshToken = " " };
        var readCount = 0;
        var store = CreateStore(
            readWindows: (_, _) =>
            {
                readCount++;
                return Task.FromResult<string?>(expected.OriginalJson);
            });

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ReplaceIfUnchangedAsync(expected, updated));

        Assert.Equal("Updated Grok credential is invalid.", exception.Message);
        Assert.Equal(0, readCount);
        Assert.DoesNotContain("old-access", exception.ToString());
        Assert.DoesNotContain("old-refresh", exception.ToString());
    }

    [Fact]
    public void CredentialToString_DoesNotRevealTokensOrOriginalJson()
    {
        var credential = GrokCredentialStore.ParseEntries(
            AuthJson(Entry(EntryKey, "to-string-access-secret", "to-string-refresh-secret")),
            DefaultPath)[0];

        var text = credential.ToString();

        Assert.DoesNotContain("to-string-access-secret", text);
        Assert.DoesNotContain("to-string-refresh-secret", text);
        Assert.DoesNotContain("refresh_token", text);
        Assert.Contains(credential.AccountKey, text);
    }

    private static GrokCredentialStore CreateStore(
        Func<string, string?>? environment = null,
        string? windowsHome = @"X:\profile",
        Func<string, CancellationToken, Task<string?>>? readWindows = null,
        Func<string, string, CancellationToken, Task>? writeWindows = null) =>
        new(
            environment ?? (_ => null),
            windowsHome,
            readWindows ?? ((_, _) => Task.FromResult<string?>(null)),
            writeWindows ?? ((_, _, _) => Task.CompletedTask));

    private static string AuthJson(params string[] entries) =>
        "{" + string.Join(",", entries) + "}";

    private static string Entry(
        string key,
        string accessToken,
        string refreshToken,
        string? userId = "user-1") => $$"""
        "{{key}}": {
          "key": "{{accessToken}}",
          "auth_mode": "oidc",
          "create_time": "2026-09-18T12:36:00.000000Z",
          {{(userId is null ? "" : $"\"user_id\": \"{userId}\",")}}
          "principal_type": "User",
          "principal_id": "principal-1",
          "refresh_token": "{{refreshToken}}",
          "expires_at": "2026-09-19T12:36:00.000000000Z",
          "oidc_issuer": "https://auth.x.ai",
          "oidc_client_id": "client-1",
          "future_field": { "keep": true }
        }
        """;
}
