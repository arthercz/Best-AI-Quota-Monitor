using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClaudeUsageWidgetProvider;

internal sealed record AntigravityCredential(
    string AccessToken,
    string? Email,
    string SourcePath,
    DateTimeOffset? ExpiresAt,
    string? RefreshToken = null)
{
    public string AccountKey => string.IsNullOrWhiteSpace(Email)
        ? "antigravity:default"
        : "antigravity:" + Email.Trim().ToLowerInvariant();

    // The shared "default" key is not proof that two provider logins are the same person.
    internal bool CanReplaceExpired(AntigravityCredential expired, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(expired.Email) && !string.IsNullOrWhiteSpace(Email) &&
        AccountKey == expired.AccountKey && ExpiresAt > now.AddSeconds(30) &&
        !string.IsNullOrWhiteSpace(AccessToken) && AccessToken != expired.AccessToken;
}

internal interface IAntigravityCredentialPersistence
{
    Task<AntigravityCredential?> ReadAsync(string sourcePath);
    Task<AntigravityCredential?> FindActiveLoginAsync(AntigravityCredential expired, DateTimeOffset now);
}

internal sealed class AntigravityCredentialStore : IAntigravityCredentialPersistence
{
    private const string OAuthTokenKey = "antigravityUnifiedStateSync.oauthToken";
    private const string AuthStatusKey = "antigravityAuthStatus";
    private const string CredentialManagerTarget = "gemini:antigravity";
    private const string CredentialManagerSource = "credential-manager:" + CredentialManagerTarget;
    private readonly IReadOnlyList<string> _databasePaths;

    public AntigravityCredentialStore()
        : this(GetDefaultDatabasePaths())
    {
    }

    internal AntigravityCredentialStore(IEnumerable<string> databasePaths)
    {
        _databasePaths = databasePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<AntigravityCredential?> LoadAsync()
    {
        try
        {
            var desktopCredential = await Task.Run(ReadCredentialManager).ConfigureAwait(false);
            if (desktopCredential is not null)
                return desktopCredential;
        }
        catch (Exception exception) when (IsOperationalException(exception))
        {
        }

        foreach (var path in _databasePaths)
        {
            try
            {
                var credential = await ReadAsync(path).ConfigureAwait(false);
                if (credential is not null)
                    return credential;
            }
            catch (Exception exception) when (IsOperationalException(exception))
            {
            }
        }

        return null;
    }

    public async Task<AntigravityCredential?> FindActiveLoginAsync(AntigravityCredential expired, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(expired.Email)) return null;
        foreach (var source in _databasePaths.Prepend(CredentialManagerSource))
        {
            if (source.Equals(expired.SourcePath, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var login = await ReadAsync(source).ConfigureAwait(false);
                if (login?.CanReplaceExpired(expired, now) == true) return login;
            }
            catch (Exception ex) when (IsOperationalException(ex))
            {
                // Another configured provider store may not be installed or currently available.
            }
        }
        return null;
    }

    public Task<AntigravityCredential?> ReadAsync(string sourcePath)
    {
        if (sourcePath.Equals(CredentialManagerSource, StringComparison.OrdinalIgnoreCase))
            return Task.Run(ReadCredentialManager);
        return Task.Run(() => ReadDatabase(sourcePath));
    }

    private static AntigravityCredential? ReadDatabase(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            return null;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();

        var authStatus = ReadValue(connection, AuthStatusKey);
        var email = ReadEmail(authStatus);
        var encodedToken = ReadValue(connection, OAuthTokenKey);
        return DecodeOAuthToken(encodedToken, sourcePath, email)
            ?? DecodeOAuthToken(authStatus, sourcePath);
    }

    internal static AntigravityCredential? DecodeCredentialManagerPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (!root.TryGetProperty("token", out var tokenInfo) ||
                tokenInfo.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var accessToken = ReadJsonString(tokenInfo, "access_token");
            if (!IsUsableToken(accessToken))
                return null;

            DateTimeOffset? expiresAt = null;
            var expiry = ReadJsonString(tokenInfo, "expiry");
            if (DateTimeOffset.TryParse(
                    expiry,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedExpiry))
            {
                expiresAt = parsedExpiry;
            }

            var email = ReadJsonString(root, "email") ?? ReadJsonString(tokenInfo, "email");
            return new AntigravityCredential(
                accessToken!,
                email,
                CredentialManagerSource,
                expiresAt,
                ReadJsonString(tokenInfo, "refresh_token"));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static AntigravityCredential? ReadCredentialManager()
    {
        if (!OperatingSystem.IsWindows() ||
            !CredRead(CredentialManagerTarget, 1, 0, out var credentialPointer))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize == 0 ||
                credential.CredentialBlobSize > 1_048_576 ||
                credential.CredentialBlob == IntPtr.Zero)
            {
                return null;
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            try
            {
                var payload = new UTF8Encoding(false, true).GetString(bytes);
                return DecodeCredentialManagerPayload(payload);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    private static string? ReadValue(SqliteConnection connection, string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM ItemTable WHERE key = $key LIMIT 1";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    internal static AntigravityCredential? DecodeOAuthToken(
        string? stored,
        string sourcePath,
        string? email = null)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return null;

        stored = stored.Trim();
        if (stored.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(stored);
                var root = document.RootElement;
                var jsonToken = ReadJsonString(root, "apiKey") ?? ReadJsonString(root, "accessToken");
                var jsonEmail = ReadJsonString(root, "email") ?? email;
                return IsUsableToken(jsonToken)
                    ? new AntigravityCredential(jsonToken!, jsonEmail, sourcePath, null)
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(stored);
        }
        catch (FormatException)
        {
            return null;
        }

        return TryFindTokenInfo(bytes, 0, out var token, out var expiresAt)
            ? new AntigravityCredential(token, email, sourcePath, expiresAt)
            : null;
    }

    private static bool TryFindTokenInfo(
        byte[] bytes,
        int depth,
        out string token,
        out DateTimeOffset? expiresAt)
    {
        token = string.Empty;
        expiresAt = null;
        if (depth > 6 || bytes.Length == 0 || bytes.Length > 1_048_576 ||
            !TryParseFields(bytes, out var fields))
        {
            return false;
        }

        if (TryReadTokenInfo(fields, out token, out expiresAt))
            return true;

        foreach (var field in fields.Where(field => field.WireType == 2))
        {
            var nested = field.Bytes!;
            if (TryFindTokenInfo(nested, depth + 1, out token, out expiresAt))
                return true;

            if (!TryDecodeBase64Text(nested, out var decoded))
                continue;
            if (TryFindTokenInfo(decoded, depth + 1, out token, out expiresAt))
                return true;
        }

        token = string.Empty;
        expiresAt = null;
        return false;
    }

    private static bool TryReadTokenInfo(
        IReadOnlyList<ProtoField> fields,
        out string token,
        out DateTimeOffset? expiresAt)
    {
        token = string.Empty;
        expiresAt = null;
        var candidate = fields.FirstOrDefault(field => field.Number == 1 && field.WireType == 2);
        if (candidate?.Bytes is null ||
            !TryUtf8(candidate.Bytes, out var value) ||
            value.Equals("oauthTokenInfoSentinelKey", StringComparison.Ordinal))
        {
            return false;
        }

        var expiryField = fields.FirstOrDefault(field => field.Number == 4 && field.WireType == 2);
        if (expiryField?.Bytes is not null &&
            TryParseFields(expiryField.Bytes, out var timestampFields))
        {
            var seconds = timestampFields.FirstOrDefault(field => field.Number == 1 && field.WireType == 0);
            if (seconds is not null)
            {
                try
                {
                    expiresAt = DateTimeOffset.FromUnixTimeSeconds((long)seconds.Varint);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return false;
                }
            }
        }

        if (!IsUsableToken(value) || (expiresAt is null &&
            !value.StartsWith("ya29.", StringComparison.Ordinal)))
        {
            return false;
        }

        token = value;
        return true;
    }

    private static bool TryDecodeBase64Text(byte[] bytes, out byte[] decoded)
    {
        decoded = [];
        if (!TryUtf8(bytes, out var text) || text.Length < 8 || text.Length > 1_398_100)
            return false;
        try
        {
            decoded = Convert.FromBase64String(text);
            return decoded.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryParseFields(byte[] bytes, out IReadOnlyList<ProtoField> fields)
    {
        var result = new List<ProtoField>();
        var position = 0;
        while (position < bytes.Length)
        {
            if (!TryReadVarint(bytes, ref position, out var tag) || tag >> 3 == 0)
                return Failure(out fields);
            var number = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            switch (wireType)
            {
                case 0:
                    if (!TryReadVarint(bytes, ref position, out var value))
                        return Failure(out fields);
                    result.Add(new ProtoField(number, wireType, null, value));
                    break;
                case 1:
                    if (!TrySkip(bytes, ref position, 8))
                        return Failure(out fields);
                    break;
                case 2:
                    if (!TryReadVarint(bytes, ref position, out var length) ||
                        length > int.MaxValue ||
                        position + (int)length > bytes.Length)
                    {
                        return Failure(out fields);
                    }
                    var size = (int)length;
                    result.Add(new ProtoField(
                        number,
                        wireType,
                        bytes.AsSpan(position, size).ToArray(),
                        0));
                    position += size;
                    break;
                case 5:
                    if (!TrySkip(bytes, ref position, 4))
                        return Failure(out fields);
                    break;
                default:
                    return Failure(out fields);
            }
        }

        fields = result;
        return true;

        static bool Failure(out IReadOnlyList<ProtoField> output)
        {
            output = [];
            return false;
        }
    }

    private static bool TryReadVarint(byte[] bytes, ref int position, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= bytes.Length)
                return false;
            var current = bytes[position++];
            value |= (ulong)(current & 0x7f) << shift;
            if (current < 0x80)
                return true;
        }
        return false;
    }

    private static bool TrySkip(byte[] bytes, ref int position, int count)
    {
        if (position + count > bytes.Length)
            return false;
        position += count;
        return true;
    }

    private static bool TryUtf8(byte[] bytes, out string text)
    {
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool IsUsableToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) &&
        token.Length is >= 10 and <= 8192 &&
        !token.Any(char.IsWhiteSpace) &&
        !token.Any(char.IsControl);

    private static string? ReadEmail(string? authStatus)
    {
        if (string.IsNullOrWhiteSpace(authStatus) || !authStatus.TrimStart().StartsWith('{'))
            return null;
        try
        {
            using var document = JsonDocument.Parse(authStatus);
            return ReadJsonString(document.RootElement, "email");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadJsonString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static IReadOnlyList<string> GetDefaultDatabasePaths()
    {
        var overridePath = Environment.GetEnvironmentVariable("ANTIGRAVITY_STATE_DB");
        if (!string.IsNullOrWhiteSpace(overridePath))
            return [overridePath];

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return
        [
            Path.Combine(roaming, "Antigravity", "User", "globalStorage", "state.vscdb"),
            Path.Combine(roaming, "Antigravity IDE", "User", "globalStorage", "state.vscdb")
        ];
    }

    private static bool IsOperationalException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or
            SqliteException or InvalidOperationException or ArgumentException or NotSupportedException;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(
        string target,
        uint type,
        uint reservedFlag,
        out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    private sealed record ProtoField(int Number, int WireType, byte[]? Bytes, ulong Varint);
}
