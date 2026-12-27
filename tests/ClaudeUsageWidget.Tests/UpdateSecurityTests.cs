using System.Security.Cryptography;
using System.Text;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class UpdateSecurityTests
{
    private const string TrustedBase =
        "https://github.com/arthercz/Best-AI-Quota-Monitor/releases/download/v1.2.3/";

    [Fact]
    public void ParseRelease_AcceptsExpectedExecutableAndChecksum()
    {
        var json = ReleaseJson(
            ("ClaudeUsageWidget-win-x64.exe", TrustedBase + "ClaudeUsageWidget-win-x64.exe"),
            ("ClaudeUsageWidget-win-x64.exe.sha256", TrustedBase + "ClaudeUsageWidget-win-x64.exe.sha256"));

        var update = UpdateSecurity.ParseRelease(json, "x64");

        Assert.NotNull(update);
        Assert.Equal("1.2.3", update.Version);
        Assert.Equal(TrustedBase + "ClaudeUsageWidget-win-x64.exe", update.DownloadUrl);
        Assert.Equal(TrustedBase + "ClaudeUsageWidget-win-x64.exe.sha256", update.ChecksumUrl);
        Assert.True(update.CanAutoInstall);
    }

    [Theory]
    [InlineData("https://example.com/ClaudeUsageWidget-win-x64.exe")]
    [InlineData("https://github.com/other/repository/releases/download/v1.2.3/ClaudeUsageWidget-win-x64.exe")]
    [InlineData("https://github.com/Zrnik/claude-usage-windows-taskbar-widget/releases/download/v1.2.3/ClaudeUsageWidget-win-x64.exe")]
    [InlineData("https://github.com/arthercz/claude-usage-widget/releases/download/v1.2.3/ClaudeUsageWidget-win-x64.exe")]
    [InlineData("http://github.com/arthercz/Best-AI-Quota-Monitor/releases/download/v1.2.3/ClaudeUsageWidget-win-x64.exe")]
    [InlineData("https://github.com/arthercz/Best-AI-Quota-Monitor/releases/download/v9.9.9/ClaudeUsageWidget-win-x64.exe")]
    public void ParseRelease_RejectsUnexpectedExecutableLocation(string downloadUrl)
    {
        var json = ReleaseJson(
            ("ClaudeUsageWidget-win-x64.exe", downloadUrl),
            ("ClaudeUsageWidget-win-x64.exe.sha256", TrustedBase + "ClaudeUsageWidget-win-x64.exe.sha256"));

        var update = UpdateSecurity.ParseRelease(json, "x64");

        Assert.NotNull(update);
        Assert.False(update.CanAutoInstall);
    }

    [Fact]
    public void ParseRelease_DisablesAutoInstallWhenChecksumIsMissing()
    {
        var json = ReleaseJson(
            ("ClaudeUsageWidget-win-x64.exe", TrustedBase + "ClaudeUsageWidget-win-x64.exe"));

        var update = UpdateSecurity.ParseRelease(json, "x64");

        Assert.NotNull(update);
        Assert.False(update.CanAutoInstall);
    }

    [Fact]
    public void VerifySha256_AcceptsMatchingHashAndRejectsBadValues()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "verified update", Encoding.UTF8);
            var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

            Assert.True(UpdateSecurity.VerifySha256(path, expected + "  ClaudeUsageWidget.exe"));
            Assert.False(UpdateSecurity.VerifySha256(path, new string('0', 64)));
            Assert.False(UpdateSecurity.VerifySha256(path, "not-a-checksum"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BuildInstallerScript_VerifiesBeforeStoppingAndContainsRollback()
    {
        var update = new UpdateInfo
        {
            Version = "1.2.3",
            DownloadUrl = TrustedBase + "ClaudeUsageWidget-win-x64.exe",
            ChecksumUrl = TrustedBase + "ClaudeUsageWidget-win-x64.exe.sha256"
        };

        var script = UpdateSecurity.BuildInstallerScript(
            update,
            @"C:\Tools\ClaudeUsageWidget.exe",
            1234,
            @"C:\Temp\update.exe",
            @"C:\Temp\update.sha256",
            @"C:\Temp\backup.exe",
            @"C:\Temp\update.ps1");

        Assert.Contains("$ErrorActionPreference = 'Stop'", script);
        Assert.Contains("Get-FileHash", script);
        Assert.Contains("arthercz/Best-AI-Quota-Monitor", script);
        Assert.Contains("release download", script);
        Assert.Contains("Copy-Item $backupExe $currentExe -Force", script);
        Assert.Contains("catch", script);
        Assert.True(script.IndexOf("Get-FileHash", StringComparison.Ordinal) <
                    script.IndexOf("Stop-Process", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.2.4", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("1.2.2", "1.2.3", false)]
    [InlineData("invalid", "1.2.3", false)]
    public void IsNewerVersion_AllowsOnlyStrictlyNewerValidVersions(
        string candidate,
        string current,
        bool expected)
    {
        Assert.Equal(expected, UpdateSecurity.IsNewerVersion(candidate, current));
    }

    private static string ReleaseJson(params (string Name, string Url)[] assets)
    {
        var assetJson = string.Join(",", assets.Select(asset =>
            $$"""{"name":"{{asset.Name}}","browser_download_url":"{{asset.Url}}"}"""));
        return $$"""{"tag_name":"v1.2.3","assets":[{{assetJson}}]}""";
    }
}
