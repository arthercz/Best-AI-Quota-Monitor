using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUsageWidgetProvider;

internal enum KimiCredentialOrigin { Windows, Wsl }

internal sealed record KimiCredentialSource(KimiCredentialOrigin Origin, string Path)
{
    public string DisplayPath => Origin == KimiCredentialOrigin.Wsl ? $"wsl:{Path}" : Path;
}

internal sealed record KimiCredential(
    string AccessToken,
    string RefreshToken,
    long ExpiresAtUnixSeconds,
    int ExpiresInSeconds,
    string Scope,
    string TokenType,
    string AccountKey,
    KimiCredentialSource Source,
    string OriginalJson)
{
    public override string ToString() =>
        $"KimiCredential {{ AccountKey = {AccountKey}, Source = {Source.DisplayPath}, " +
        $"ExpiresAtUnixSeconds = {ExpiresAtUnixSeconds} }}";
}

internal interface IKimiCredentialPersistence
{
    Task<KimiCredential?> ReadAsync(
        KimiCredentialSource source,
        CancellationToken cancellationToken = default);

    Task<bool> ReplaceIfUnchangedAsync(
        KimiCredential expected,
        KimiCredential updated,
        CancellationToken cancellationToken = default);
}

internal enum KimiWslStatus { Success, NotFound, Conflict, Failure }

internal readonly record struct KimiWslResult(KimiWslStatus Status, string? Output = null)
{
    public override string ToString() =>
        $"KimiWslResult {{ Status = {Status}, HasOutput = {Output is not null}, " +
        $"OutputLength = {Output?.Length ?? 0} }}";
}

internal interface IKimiWslRunner
{
    Task<KimiWslResult> RunAsync(
        string script,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken);
}

internal interface IKimiProcessAdapter : IDisposable
{
    Stream StandardInput { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    bool Start();
    void Kill(bool entireProcessTree);
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal interface IKimiProcessFactory
{
    IKimiProcessAdapter Create(ProcessStartInfo processInfo);
}

internal sealed class KimiWslProcessRunner(IKimiProcessFactory processFactory) : IKimiWslRunner
{
    public async Task<KimiWslResult> RunAsync(
        string script,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken)
    {
        var processInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        processInfo.ArgumentList.Add("--exec");
        processInfo.ArgumentList.Add("bash");
        processInfo.ArgumentList.Add("-c");
        processInfo.ArgumentList.Add(script);

        using var process = processFactory.Create(processInfo);
        var started = false;
        try
        {
            if (!process.Start())
                return new KimiWslResult(KimiWslStatus.Failure);
            started = true;

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            if (standardInput is { } input)
            {
                await process.StandardInput.WriteAsync(input, cancellationToken)
                    .ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            process.StandardInput.Dispose();

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            _ = await errorTask.ConfigureAwait(false);

            return process.ExitCode switch
            {
                0 => new KimiWslResult(KimiWslStatus.Success, output),
                42 => new KimiWslResult(KimiWslStatus.Conflict),
                44 => new KimiWslResult(KimiWslStatus.NotFound),
                _ => new KimiWslResult(KimiWslStatus.Failure)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (started)
                await TerminateAsync(process).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (
            exception is Win32Exception or IOException or InvalidOperationException)
        {
            if (started)
                await TerminateAsync(process).ConfigureAwait(false);
            return new KimiWslResult(KimiWslStatus.Failure);
        }
    }

    private static async Task TerminateAsync(IKimiProcessAdapter process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (
            exception is Win32Exception or IOException or InvalidOperationException)
        {
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is Win32Exception or IOException or InvalidOperationException)
        {
        }
    }
}

internal sealed class KimiSystemProcessFactory : IKimiProcessFactory
{
    public IKimiProcessAdapter Create(ProcessStartInfo processInfo) =>
        new KimiSystemProcessAdapter(processInfo);
}

internal sealed class KimiSystemProcessAdapter : IKimiProcessAdapter
{
    private readonly Process _process;

    internal KimiSystemProcessAdapter(ProcessStartInfo processInfo)
    {
        _process = new Process { StartInfo = processInfo };
    }

    public Stream StandardInput => _process.StandardInput.BaseStream;
    public StreamReader StandardOutput => _process.StandardOutput;
    public StreamReader StandardError => _process.StandardError;
    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;
    public bool Start() => _process.Start();
    public void Kill(bool entireProcessTree) => _process.Kill(entireProcessTree);
    public Task WaitForExitAsync(CancellationToken cancellationToken) =>
        _process.WaitForExitAsync(cancellationToken);
    public void Dispose() => _process.Dispose();
}

internal sealed class KimiLegacyWslRunner(
    Func<string, string?, CancellationToken, Task<string?>> runner) : IKimiWslRunner
{
    public async Task<KimiWslResult> RunAsync(
        string script,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken)
    {
        var input = standardInput is { } bytes ? Encoding.UTF8.GetString(bytes.Span) : null;
        var output = await runner(script, input, cancellationToken).ConfigureAwait(false);
        if (output is not null)
            return new KimiWslResult(KimiWslStatus.Success, output);
        return new KimiWslResult(
            standardInput is null ? KimiWslStatus.NotFound : KimiWslStatus.Failure);
    }
}

internal sealed class KimiCredentialStore : IKimiCredentialPersistence
{
    private const string InvalidCredentialMessage = "Kimi credential data is invalid.";
    private const string WslCredentialPath = "~/.kimi-code/credentials/kimi-code.json";
    private const string WslReadScript = """
        test -f "$HOME/.kimi-code/credentials/kimi-code.json" || exit 44
        cat -- "$HOME/.kimi-code/credentials/kimi-code.json"
        """;
    private const string WslWriteScriptTemplate = """
        set -eu
        umask 077
        dir="$HOME/.kimi-code/credentials"
        target="$dir/kimi-code.json"
        tmp="$(mktemp "$dir/.kimi-code.json.XXXXXX")"
        trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
        cat > "$tmp"
        payload_length="$(wc -c < "$tmp" | tr -d "[:space:]")"
        payload_digest="$(sha256sum -- "$tmp")"
        payload_digest="${payload_digest%% *}"
        [ "$payload_length" = "__PAYLOAD_LENGTH__" ] || exit 43
        [ "$payload_digest" = "__PAYLOAD_DIGEST__" ] || exit 43
        sync -f -- "$tmp"
        test -f "$target" || exit 44
        current_digest="$(sha256sum -- "$target")"
        current_digest="${current_digest%% *}"
        [ "$current_digest" = "__EXPECTED_DIGEST__" ] || exit 42
        mv -f -- "$tmp" "$target"
        trap - EXIT HUP INT TERM
        """;

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly string? _windowsHome;
    private readonly Func<string, CancellationToken, Task<string?>> _readWindowsFile;
    private readonly IKimiWslRunner _wslRunner;
    private readonly Func<string, string, CancellationToken, Task>? _writeWindowsFile;

    // WSL čtení spawnovalo wsl.exe při KAŽDÉM refreshi (1-5s cold start). Rutinní ReadAsync
    // proto používá per-path TTL cache 75 s (delší než 60s refresh interval — cache přežije
    // celý cyklus); invaliduje ji každý write i úspěšný replace.
    private static readonly TimeSpan WslReadCacheTtl = TimeSpan.FromSeconds(75);
    private readonly Dictionary<string, (KimiCredential? Credential, DateTimeOffset ReadAt)> _readCache = new();
    private readonly object _readCacheLock = new();

    private bool TryGetCachedRead(string path, out KimiCredential? credential)
    {
        lock (_readCacheLock)
        {
            if (_readCache.TryGetValue(path, out var entry) &&
                DateTimeOffset.UtcNow - entry.ReadAt < WslReadCacheTtl)
            {
                credential = entry.Credential;
                return true;
            }
        }
        credential = null;
        return false;
    }

    private void StampCachedRead(string path, KimiCredential? credential)
    {
        lock (_readCacheLock)
            _readCache[path] = (credential, DateTimeOffset.UtcNow);
    }

    private void InvalidateCachedRead(string path)
    {
        lock (_readCacheLock)
            _readCache.Remove(path);
    }

    internal KimiCredentialStore()
        : this(
            Environment.GetEnvironmentVariable,
            Environment.GetEnvironmentVariable("USERPROFILE")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            DefaultReadWindowsFileAsync,
            new KimiWslProcessRunner(new KimiSystemProcessFactory()),
            null!)
    {
    }

    internal KimiCredentialStore(
        Func<string, string?> getEnvironmentVariable,
        string? windowsHome,
        Func<string, CancellationToken, Task<string?>> readWindowsFile,
        Func<string, string?, CancellationToken, Task<string?>> runWsl,
        Func<string, string, CancellationToken, Task> writeWindowsFile)
        : this(
            getEnvironmentVariable,
            windowsHome,
            readWindowsFile,
            new KimiLegacyWslRunner(runWsl),
            writeWindowsFile)
    {
    }

    internal KimiCredentialStore(
        Func<string, string?> getEnvironmentVariable,
        string? windowsHome,
        Func<string, CancellationToken, Task<string?>> readWindowsFile,
        IKimiWslRunner wslRunner,
        Func<string, string, CancellationToken, Task> writeWindowsFile)
    {
        _getEnvironmentVariable = getEnvironmentVariable;
        _windowsHome = windowsHome;
        _readWindowsFile = readWindowsFile ?? DefaultReadWindowsFileAsync;
        _wslRunner = wslRunner;
        _writeWindowsFile = writeWindowsFile;
    }

    internal static KimiCredential Parse(string json, KimiCredentialSource source)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException();

            var accessToken = RequiredString(root, "access_token");
            var refreshToken = RequiredString(root, "refresh_token");
            if (!root.TryGetProperty("expires_at", out var expiresAtElement) ||
                !expiresAtElement.TryGetInt64(out var expiresAt) ||
                expiresAt <= 0)
            {
                throw new FormatException();
            }

            if (!root.TryGetProperty("expires_in", out var expiresInElement) ||
                !expiresInElement.TryGetInt32(out var expiresIn) ||
                expiresIn <= 0)
            {
                throw new FormatException();
            }

            var scope = OptionalString(root, "scope", string.Empty);
            var tokenType = OptionalString(root, "token_type", "Bearer");

            return new KimiCredential(
                accessToken,
                refreshToken,
                expiresAt,
                expiresIn,
                scope,
                tokenType,
                BuildAccountKey(accessToken, source),
                source,
                json);
        }
        catch (JsonException)
        {
            throw new FormatException(InvalidCredentialMessage);
        }
        catch (FormatException exception) when (exception.Message != InvalidCredentialMessage)
        {
            throw new FormatException(InvalidCredentialMessage);
        }
        catch (InvalidOperationException)
        {
            throw new FormatException(InvalidCredentialMessage);
        }
    }

    private static string RequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw new FormatException();
        }

        return element.GetString()!;
    }

    private static string OptionalString(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }
        if (element.ValueKind != JsonValueKind.String)
            throw new FormatException();
        return element.GetString() ?? fallback;
    }

    private static string BuildAccountKey(string accessToken, KimiCredentialSource source)
    {
        var stable = ReadJwtClaim(accessToken, "sub")
            ?? ReadJwtClaim(accessToken, "user_id")
            ?? NormalizeAccountSource(source);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(stable));
        return "kimi:" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static string? ReadJwtClaim(string accessToken, string claimName)
    {
        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
                return null;

            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + ((4 - encoded.Length % 4) % 4), '=');
            var payload = Convert.FromBase64String(encoded);
            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty(claimName, out var claim) ||
                claim.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(claim.GetString()) ? null : claim.GetString();
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal async Task<IReadOnlyList<KimiCredential>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        var credentials = new List<KimiCredential>();
        var accountKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in DiscoverSources())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var credential = await ReadAsync(source, cancellationToken).ConfigureAwait(false);
            if (credential is not null && accountKeys.Add(credential.AccountKey))
                credentials.Add(credential);
        }

        return credentials;
    }

    public async Task<KimiCredential?> ReadAsync(
        KimiCredentialSource source,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string? json;
            if (source.Origin == KimiCredentialOrigin.Windows)
            {
                json = await _readWindowsFile(source.Path, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (TryGetCachedRead(source.Path, out var cached))
                    return cached;
                var result = await _wslRunner.RunAsync(WslReadScript, null, cancellationToken)
                    .ConfigureAwait(false);
                json = result.Status == KimiWslStatus.Success ? result.Output : null;
                var parsed = string.IsNullOrWhiteSpace(json) ? null : Parse(json, source);
                StampCachedRead(source.Path, parsed);
                return parsed;
            }
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return Parse(json, source);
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
        KimiCredential expected,
        KimiCredential updated,
        CancellationToken cancellationToken = default)
    {
        ValidateUpdatedCredential(updated);
        cancellationToken.ThrowIfCancellationRequested();
        var current = await ReadAsync(expected.Source, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            !string.Equals(current.AccessToken, expected.AccessToken, StringComparison.Ordinal) ||
            !string.Equals(current.RefreshToken, expected.RefreshToken, StringComparison.Ordinal))
        {
            return false;
        }

        var mergedJson = MergeUpdatedFields(current.OriginalJson, updated);
        cancellationToken.ThrowIfCancellationRequested();
        if (expected.Source.Origin == KimiCredentialOrigin.Windows)
        {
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
            if (finalCurrent is null ||
                !FingerprintMatches(finalCurrent, expectedFingerprint))
            {
                return false;
            }

            await _writeWindowsFile(expected.Source.Path, mergedJson, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var payload = Encoding.UTF8.GetBytes(mergedJson);
        var expectedWslDigest = ComputeSha256Hex(
            Encoding.UTF8.GetBytes(expected.OriginalJson));
        var payloadDigest = ComputeSha256Hex(payload);
        var writeScript = WslWriteScriptTemplate
            .Replace("__EXPECTED_DIGEST__", expectedWslDigest, StringComparison.Ordinal)
            .Replace("__PAYLOAD_LENGTH__", payload.Length.ToString(), StringComparison.Ordinal)
            .Replace("__PAYLOAD_DIGEST__", payloadDigest, StringComparison.Ordinal);
        var result = await _wslRunner.RunAsync(writeScript, payload, cancellationToken)
            .ConfigureAwait(false);
        var replaced = result.Status switch
        {
            KimiWslStatus.Success => true,
            KimiWslStatus.Conflict => false,
            _ => throw new IOException("Kimi WSL credential write failed.")
        };
        if (replaced)
            InvalidateCachedRead(expected.Source.Path);
        return replaced;
    }

    private IEnumerable<KimiCredentialSource> DiscoverSources()
    {
        var seenWindowsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kimiCodeHome = SafeGetEnvironmentVariable("KIMI_CODE_HOME");
        if (!string.IsNullOrWhiteSpace(kimiCodeHome))
        {
            var source = TryCreateWindowsSource(kimiCodeHome, includeDotKimiDirectory: false);
            if (source is not null && seenWindowsPaths.Add(source.Path))
                yield return source;
        }

        if (!string.IsNullOrWhiteSpace(_windowsHome))
        {
            var source = TryCreateWindowsSource(_windowsHome, includeDotKimiDirectory: true);
            if (source is not null && seenWindowsPaths.Add(source.Path))
                yield return source;
        }

        yield return new KimiCredentialSource(KimiCredentialOrigin.Wsl, WslCredentialPath);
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

    private static string NormalizeWindowsPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or
                SecurityException)
        {
            return path;
        }
    }

    private static string NormalizeAccountSource(KimiCredentialSource source) =>
        (source.Origin == KimiCredentialOrigin.Windows
            ? NormalizeWindowsPath(source.Path)
            : source.DisplayPath).ToUpperInvariant();

    private static KimiCredentialSource? TryCreateWindowsSource(
        string root,
        bool includeDotKimiDirectory)
    {
        try
        {
            var path = includeDotKimiDirectory
                ? Path.Combine(root, ".kimi-code", "credentials", "kimi-code.json")
                : Path.Combine(root, "credentials", "kimi-code.json");
            return new KimiCredentialSource(
                KimiCredentialOrigin.Windows,
                Path.GetFullPath(path));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or
                SecurityException)
        {
            return null;
        }
    }

    private static void ValidateUpdatedCredential(KimiCredential updated)
    {
        if (string.IsNullOrWhiteSpace(updated.AccessToken) ||
            string.IsNullOrWhiteSpace(updated.RefreshToken) ||
            updated.ExpiresAtUnixSeconds <= 0 ||
            updated.ExpiresInSeconds <= 0 ||
            string.IsNullOrWhiteSpace(updated.TokenType))
        {
            throw new ArgumentException("Updated Kimi credential is invalid.");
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
        KimiCredentialSource source,
        string expectedFingerprint,
        string json,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = source.Path;
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            throw new IOException("Kimi credential path has no parent directory.");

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
            var finalJson = await _readWindowsFile(path, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(finalJson))
                return false;

            KimiCredential finalCurrent;
            try
            {
                finalCurrent = Parse(finalJson, source);
            }
            catch (FormatException)
            {
                return false;
            }
            if (!FingerprintMatches(finalCurrent, expectedFingerprint))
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
                throw new IOException("Kimi credential temporary file cleanup failed.");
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
            throw new IOException("Kimi credential temporary file ACL setup failed.");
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
            ?? throw new IOException("Kimi credential temporary file ACL setup failed.");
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
                throw new IOException("Kimi credential target ACL verification failed.");
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException or UnauthorizedAccessException or
                PlatformNotSupportedException or SecurityException)
        {
            throw new IOException("Kimi credential target ACL verification failed.");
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
        KimiCredential credential,
        string expectedFingerprint) =>
        string.Equals(
            ComputeCredentialFingerprint(credential.AccessToken, credential.RefreshToken),
            expectedFingerprint,
            StringComparison.Ordinal);

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string MergeUpdatedFields(string originalJson, KimiCredential updated)
    {
        try
        {
            var root = JsonNode.Parse(originalJson) as JsonObject
                ?? throw new FormatException();
            root["access_token"] = updated.AccessToken;
            root["refresh_token"] = updated.RefreshToken;
            root["expires_at"] = updated.ExpiresAtUnixSeconds;
            root["expires_in"] = updated.ExpiresInSeconds;
            root["scope"] = updated.Scope;
            root["token_type"] = updated.TokenType;
            return root.ToJsonString();
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException or InvalidOperationException)
        {
            throw new FormatException(InvalidCredentialMessage);
        }
    }

}
