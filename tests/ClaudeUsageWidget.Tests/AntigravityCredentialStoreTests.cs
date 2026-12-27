using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class AntigravityCredentialStoreTests
{
    [Fact]
    public void DecodeOAuthToken_ReadsCurrentSentinelEnvelope()
    {
        var tokenInfo = Message(
            StringField(1, "ya29.test-access-token"),
            StringField(2, "Bearer"),
            StringField(3, "refresh-token-not-returned"),
            Field(4, Message(VarintField(1, 1_800_000_000))));
        var payload = Message(StringField(1, Convert.ToBase64String(tokenInfo)));
        var wrapper = Message(
            StringField(1, "oauthTokenInfoSentinelKey"),
            Field(2, payload));
        var stored = Convert.ToBase64String(Message(Field(1, wrapper)));

        var credential = AntigravityCredentialStore.DecodeOAuthToken(
            stored,
            @"C:\state.vscdb",
            "user@example.com");

        Assert.NotNull(credential);
        Assert.Equal("ya29.test-access-token", credential.AccessToken);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), credential.ExpiresAt);
        Assert.Equal("antigravity:user@example.com", credential.AccountKey);
        Assert.Equal(@"C:\state.vscdb", credential.SourcePath);
    }

    [Fact]
    public void DecodeOAuthToken_ReadsLegacyAuthStatusJson()
    {
        var credential = AntigravityCredentialStore.DecodeOAuthToken(
            """{"apiKey":"ya29.legacy-access-token","email":"legacy@example.com"}""",
            @"C:\legacy-state.vscdb");

        Assert.NotNull(credential);
        Assert.Equal("ya29.legacy-access-token", credential.AccessToken);
        Assert.Equal("antigravity:legacy@example.com", credential.AccountKey);
        Assert.Null(credential.ExpiresAt);
    }

    [Fact]
    public void DecodeCredentialManagerPayload_ReadsDesktopTokenAndSixDigitExpiry()
    {
        var credential = AntigravityCredentialStore.DecodeCredentialManagerPayload(
            """
            {
              "token": {
                "access_token": "ya29.desktop-access-token",
                "token_type": "Bearer",
                "refresh_token": "not-copied",
                "expiry": "2027-01-13T10:40:00.000000Z"
              },
              "auth_method": "consumer"
            }
            """);

        Assert.NotNull(credential);
        Assert.Equal("ya29.desktop-access-token", credential.AccessToken);
        Assert.Equal("not-copied", credential.RefreshToken);
        Assert.Equal(new DateTimeOffset(2027, 1, 13, 10, 40, 0, TimeSpan.Zero), credential.ExpiresAt);
        Assert.Equal("antigravity:default", credential.AccountKey);
        Assert.Equal("credential-manager:gemini:antigravity", credential.SourcePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64")]
    [InlineData("e30=")]
    public void DecodeOAuthToken_RejectsInvalidValues(string stored)
    {
        Assert.Null(AntigravityCredentialStore.DecodeOAuthToken(stored, @"C:\state.vscdb"));
    }

    private static byte[] Message(params byte[][] fields) =>
        fields.Aggregate(Array.Empty<byte>(), (current, field) => [.. current, .. field]);

    private static byte[] StringField(int number, string value) =>
        Field(number, Encoding.UTF8.GetBytes(value));

    private static byte[] Field(int number, byte[] value) =>
        [.. Varint((ulong)(number << 3 | 2)), .. Varint((ulong)value.Length), .. value];

    private static byte[] VarintField(int number, ulong value) =>
        [.. Varint((ulong)(number << 3)), .. Varint(value)];

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return [.. bytes];
    }
}
