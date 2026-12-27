using System.Globalization;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeUsageWidgetProvider;

internal sealed record GrokCredentialSource(string Path, string EntryKey)
{
    public string DisplayPath => Path;
}

internal sealed record GrokCredential(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset ExpiresAt,
    string UserId,
    string? PrincipalType,
    string? PrincipalId,
    string OidcIssuer,
    string OidcClientId,
    string AccountKey,
    GrokCredentialSource Source,
    string OriginalJson)
{
    public override string ToString() =>
        $"GrokCredential {{ AccountKey = {AccountKey}, Source = {Source.DisplayPath}, " +
        $"ExpiresAt = {ExpiresAt:O} }}";
}

internal interface IGrokCredentialPersistence
{
    Task<GrokCredential?> ReadAsync(
        GrokCredentialSource source,
        CancellationToken cancellationToken = default);

    Task<bool> ReplaceIfUnchangedAsync(
        GrokCredential expected,
        GrokCredential updated,
        CancellationToken cancellationToken = default);
}

internal sealed class GrokCredentialStore : IGrokCredentialPersistence
{
    private const string InvalidCredentialMessage = "Grok credential data is invalid.";

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string? _windowsHome;
    private readonly Func<string, CancellationToken, Task<string?>> _readWindowsFile;
    private readonly Func<string, string, CancellationToken, Task>? _writeWindowsFile;

    internal GrokCredentialStore()
        : this(
            Environment.GetEnvironmentVariable,
            Environment.GetEnvironmentVariable("USERPROFILE")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            null,
            null)
    {
    }

    internal GrokCredentialStore(
        Func<string, string?> getEnvironmentVariable,
        string? windowsHome,
        Func<string, CancellationToken, Task<string?>>? readWindowsFile = null,
        Func<string, string, CancellationToken, Task>? writeWindowsFile = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable;
        _windowsHome = windowsHome;
        _readWindowsFile = readWindowsFile ?? DefaultReadWindowsFileAsync;
        _writeWindowsFile = writeWindowsFile;
    }

    /// <summary>Rozparsuje ~/.grok/auth.json — objekt-mapu "{issuer}::{client_id}" → credential záznam.</summary>
    internal static IReadOnlyList<GrokCredential> ParseEntries(string json, string path)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new FormatException(InvalidCredentialMessage);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException(InvalidCredentialMessage);

            var credentials = new List<GrokCredential>();
            foreach (var property in root.EnumerateObject())
            {
                var credential = TryParseEntry(property.Name, property.Value, path);
                if (credential is not null)
                    credentials.Add(credential);
            }

            return credentials;
        }
    }

    private static GrokCredential? TryParseEntry(string entryKey, JsonElement element, string path)
    {
        try
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !string.Equals(OptionalString(element, "auth_mode"), "oidc", StringComparison.Ordinal))
            {
                return null;
            }

            var accessToken = OptionalString(element, "key");
            var refreshToken = OptionalString(element, "refresh_token");
            var issuer = OptionalString(element, "oidc_issuer");
            var clientId = OptionalString(element, "oidc_client_id");
            if (string.IsNullOrWhiteSpace(accessToken) ||
                string.IsNullOrWhiteSpace(refreshToken) ||
                string.IsNullOrWhiteSpace(issuer) ||
                string.IsNullOrWhiteSpace(clientId))
            {
                return null;
            }

            // user_id je povinné — billing endpoint ho vyžaduje v hlavičce x-userid.
            var userId = OptionalString(element, "user_id");
            if (string.IsNullOrWhiteSpace(userId))
            {
                return null;
            }
            var expiresAt = TryParseExpiresAt(element, out var parsedExpiresAt)
                ? parsedExpiresAt
                : DateTimeOffset.MinValue;
            return new GrokCredential(
                accessToken,
                refreshToken,
                expiresAt,
                userId,
                OptionalString(element, "principal_type"),
                OptionalString(element, "principal_id"),
                issuer,
                clientId,
                BuildAccountKey(userId, entryKey),
                new GrokCredentialSource(path, entryKey),
                element.GetRawText());
        }
        catch (Exception exception) when (
            exception is FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? OptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (element.ValueKind != JsonValueKind.String)
            throw new FormatException();
        return element.GetString();
    }

    private static bool TryParseExpiresAt(JsonElement entry, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (!entry.TryGetProperty("expires_at", out var element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (text is null || !Regex.IsMatch(
                text,
                @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$"))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal,
            out expiresAt);
    }

    private static string BuildAccountKey(string userId, string entryKey)
    {
        var stable = string.IsNullOrWhiteSpace(userId) ? entryKey : userId;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(stable));
        return "grok:" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    internal async Task<IReadOnlyList<GrokCredential>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        var credentials = new List<GrokCredential>();
        var accountKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in DiscoverPaths())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? json;
            try
            {
                json = await _readWindowsFile(path, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException or
                    NotSupportedException or SecurityException or PathTooLongException)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(json))
                continue;

            IReadOnlyList<GrokCredential> parsed;
            try
            {
                parsed = ParseEntries(json, path);
            }
            catch (FormatException)
            {
                continue;
            }

            foreach (var credential in parsed)
            {
                if (accountKeys.Add(credential.AccountKey))
                    credentials.Add(credential);
            }
        }

        return credentials;
    }

    public async Task<GrokCredential?> ReadAsync(
        GrokCredentialSource source,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var json = await _readWindowsFile(source.Path, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return ParseEntries(json, source.Path)
                .FirstOrDefault(credential => string.Equals(
                    credential.Source.EntryKey,
                    source.EntryKey,
                    StringComparison.Ordinal));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is FormatException or IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or SecurityException or
                PathTooLongException)
        {
            return null;
        }
    }

    public async Task<bool> ReplaceIfUnchangedAsync(
        GrokCredential expected,
        GrokCredential updated,
        CancellationToken cancellationToken = default)
    {
        ValidateUpdatedCredential(updated);
        cancellationToken.ThrowIfCancellationRequested();
        var fileJson = await _readWindowsFile(expected.Source.Path, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(fileJson))
            return false;

        string mergedJson;
        try
        {
            var root = JsonNode.Parse(fileJson) as JsonObject;
            var entry = root?[expected.Source.EntryKey] as JsonObject;
            if (root is null || entry is null ||
                !string.Equals(
                    entry["key"]?.GetValue<string>(),
                    expected.AccessToken,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    entry["refresh_token"]?.GetValue<string>(),
                    expected.RefreshToken,
                    StringComparison.Ordinal))
            {
                return false;
            }

            entry["key"] = updated.AccessToken;
            entry["refresh_token"] = updated.RefreshToken;
            entry["expires_at"] = updated.ExpiresAt.ToUniversalTime()
                .ToString("O", CultureInfo.InvariantCulture);
            mergedJson = root.ToJsonString();
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or InvalidOperationException)
        {
            throw new FormatException(InvalidCredentialMessage);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var expectedFingerprint = ComputeCredentialFingerprint(
            expected.AccessToken,
            expected.RefreshToken);
        if (_writeWindowsFile is null)
        {
            return await DefaultWriteWindowsFileAsync(
                    expected.Source,
                    expectedFingerprint,
                    mergedJson,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var finalCurrent = await ReadAsync(expected.Source, cancellationToken)
            .ConfigureAwait(false);
        if (finalCurrent is null || !FingerprintMatches(finalCurrent, expectedFingerprint))
            return false;

        await _writeWindowsFile(expected.Source.Path, mergedJson, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private IEnumerable<string> DiscoverPaths()
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var authPathOverride = SafeGetEnvironmentVariable("GROK_AUTH_PATH");
        if (!string.IsNullOrWhiteSpace(authPathOverride))
        {
            var path = TryNormalizePath(authPathOverride);
            if (path is not null && seenPaths.Add(path))
                yield return path;
        }

        if (!string.IsNullOrWhiteSpace(_windowsHome))
        {
            var path = TryNormalizePath(Path.Combine(_windowsHome, ".grok", "auth.json"));
            if (path is not null && seenPaths.Add(path))
                yield return path;
        }
    }

    private string? SafeGetEnvironmentVariable(string name)
    {
        try
        {
            return _getEnvironmentVariable(name);
        }
        catch (Exception exception) when (
            exception is SecurityException or ArgumentException)
        {
            return null;
        }
    }

    private static string? TryNormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or
                SecurityException)
        {
            return null;
        }
    }

    private static void ValidateUpdatedCredential(GrokCredential updated)
    {
        if (string.IsNullOrWhiteSpace(updated.AccessToken) ||
            string.IsNullOrWhiteSpace(updated.RefreshToken))
        {
            throw new ArgumentException("Updated Grok credential is invalid.");
        }
    }

    private static async Task<string?> DefaultReadWindowsFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<bool> DefaultWriteWindowsFileAsync(
        GrokCredentialSource source,
        string expectedFingerprint,
        string json,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = source.Path;
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            throw new IOException("Grok credential path has no parent directory.");

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
            }

            var expectedAccessSddl = ApplySecureTempAcl(path, temporaryPath);

            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4096,
                leaveOpen: true))
            {
                await writer.WriteAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var finalCurrent = await ReadAsync(source, cancellationToken).ConfigureAwait(false);
            if (finalCurrent is null || !FingerprintMatches(finalCurrent, expectedFingerprint))
                return false;

            File.Move(temporaryPath, path, overwrite: true);
            VerifyTargetAcl(path, expectedAccessSddl);
            return true;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Grok credential temporary file cleanup failed.");
            }
        }
    }

    private static string ApplySecureTempAcl(string targetPath, string temporaryPath)
    {
        try
        {
            var security = File.Exists(targetPath)
                ? CloneAccessSecurity(
                    new FileInfo(targetPath).GetAccessControl(AccessControlSections.Access))
                : CreatePrivateFileSecurity();
            new FileInfo(temporaryPath).SetAccessControl(security);
            return new FileInfo(temporaryPath)
                .GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or
                PlatformNotSupportedException or SecurityException)
        {
            throw new IOException("Grok credential temporary file ACL setup failed.");
        }
    }

    private static FileSecurity CloneAccessSecurity(FileSecurity source)
    {
        var clone = new FileSecurity();
        clone.SetSecurityDescriptorSddlForm(
            source.GetSecurityDescriptorSddlForm(AccessControlSections.Access),
            AccessControlSections.Access);
        return clone;
    }

    private static FileSecurity CreatePrivateFileSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User
            ?? throw new IOException("Grok credential temporary file ACL setup failed.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControl(security, currentUser);
        AddFullControl(
            security,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null));
        AddFullControl(
            security,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null));
        return security;
    }

    private static void AddFullControl(FileSecurity security, IdentityReference identity) =>
        security.AddAccessRule(new FileSystemAccessRule(
            identity,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

    private static void VerifyTargetAcl(string targetPath, string expectedAccessSddl)
    {
        try
        {
            var actual = new FileInfo(targetPath)
                .GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            if (!string.Equals(actual, expectedAccessSddl, StringComparison.Ordinal))
                throw new IOException("Grok credential target ACL verification failed.");
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException or UnauthorizedAccessException or
                PlatformNotSupportedException or SecurityException)
        {
            throw new IOException("Grok credential target ACL verification failed.");
        }
    }

    private static string ComputeCredentialFingerprint(
        string accessToken,
        string refreshToken)
    {
        var bytes = Encoding.UTF8.GetBytes(accessToken + "\0" + refreshToken);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static bool FingerprintMatches(
        GrokCredential credential,
        string expectedFingerprint) =>
        string.Equals(
            ComputeCredentialFingerprint(credential.AccessToken, credential.RefreshToken),
            expectedFingerprint,
            StringComparison.Ordinal);
}
