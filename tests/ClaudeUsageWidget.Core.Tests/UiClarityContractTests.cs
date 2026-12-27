using Xunit;

namespace ClaudeUsageWidget.Core.Tests;

public sealed class UiClarityContractTests
{
    [Fact]
    public void Usage_panel_uses_compact_quota_cards_for_available_windows()
    {
        var source = ReadRepositoryFile("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("private const double QuotaUsageFontSize = 14;", source);
        Assert.Contains("private const double QuotaTrackHeight = 4;", source);
        Assert.Contains("private const double QuotaVerticalPadding = 2;", source);
        Assert.Contains("private const double QuotaCountdownRowHeight = 12;", source);
        Assert.Contains("new GridLength(QuotaCountdownRowHeight)", source);
        Assert.Contains("CreateQuotaCard", source);
        Assert.Contains("QuotaCardLayout.Create(data.Limits, _service)", source);
    }

    [Fact]
    public void Usage_popup_uses_the_compact_details_card_surface()
    {
        var xaml = ReadRepositoryFile("ClaudeUsageWidget", "PopupWindow.xaml");
        var source = ReadRepositoryFile("ClaudeUsageWidget", "PopupWindow.xaml.cs");

        Assert.Contains("Width=\"320\"", xaml);
        Assert.Contains("CornerRadius=\"12\"", xaml);
        Assert.Contains("CreateUsageLimitCard", source);
        Assert.Contains("FormatAbsoluteFullZh", source);
    }

    [Fact]
    public void Settings_window_uses_shared_dark_control_styles()
    {
        var source = ReadRepositoryFile("ClaudeUsageWidget", "SettingsWindow.xaml");

        Assert.Contains("x:Key=\"PrimaryActionButton\"", source);
        Assert.Contains("x:Key=\"SettingsInput\"", source);
        Assert.Contains("Style=\"{StaticResource PrimaryActionButton}\"", source);
    }

    private static string ReadRepositoryFile(params string[] path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
            directory = directory.Parent;

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
        return File.ReadAllText(Path.Combine([root, .. path]));
    }
}
