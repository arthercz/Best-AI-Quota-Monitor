using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Core.Tests;

public sealed class SettingsTransportTests
{
    [Fact]
    public void RedactSecrets_RemovesValuesAndKeepsPresenceFlags()
    {
        var stored = new SettingsSnapshot
        {
            ShowClaude = false,
            TogglApiKey = "toggl-secret",
            JiraApiToken = "jira-secret"
        };

        var transport = stored.RedactSecrets();

        Assert.Null(transport.TogglApiKey);
        Assert.Null(transport.JiraApiToken);
        Assert.True(transport.HasTogglApiKey);
        Assert.True(transport.HasJiraApiToken);
        Assert.False(transport.ShowClaude);
    }

    [Theory]
    [InlineData(null, false, "stored", "stored")]
    [InlineData("", false, "stored", "stored")]
    [InlineData("   ", false, "stored", "stored")]
    [InlineData("replacement", false, "stored", "replacement")]
    [InlineData("replacement", true, "stored", "")]
    [InlineData(null, true, "stored", "")]
    public void ResolveSecret_UsesPreserveReplaceAndClearRules(
        string? incoming,
        bool clear,
        string stored,
        string expected)
    {
        Assert.Equal(expected, SettingsSnapshot.ResolveSecret(incoming, clear, stored));
    }

    [Fact]
    public void AccountState_DoesNotExposeCredentialPath()
    {
        Assert.Null(typeof(AccountState).GetProperty("CredentialPath"));
    }

    [Fact]
    public void ValidateForApply_RejectsMalformedCollectionsBeforeMutation()
    {
        var malformed = new SettingsSnapshot
        {
            HiddenLimits = null!
        };

        Assert.Throws<ArgumentException>(() => malformed.ValidateForApply());
    }

    [Fact]
    public void Apply_DoesNotPartiallyMutateWhenNormalizationFails()
    {
        var store = SettingsStore.Instance;
        var originalShowClaude = store.ShowClaude;
        var malformed = store.ToSnapshot();
        malformed.ShowClaude = !originalShowClaude;
        malformed.ChartWindowHours = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["same"] = 24,
            ["SAME"] = 48
        };

        try
        {
            Assert.Throws<ArgumentException>(() => store.Apply(malformed));
            Assert.Equal(originalShowClaude, store.ShowClaude);
        }
        finally
        {
            store.ShowClaude = originalShowClaude;
        }
    }
}
