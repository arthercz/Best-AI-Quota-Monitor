using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class UsageDisplayContractTests
{
    [Fact]
    public void AccountPanel_ShowsCompactUsedPercentage()
    {
        var source = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("UsageFormat.FormatCompactPercent(limit.Utilization)", source);
        Assert.DoesNotContain("100 - limit.Utilization", source);
        Assert.DoesNotContain("Text = $\"剩{remaining}%\"", source);
    }

    [Fact]
    public void Popup_ShowsAndFillsUsedPercentage()
    {
        var source = ReadSource("ClaudeUsageWidget", "PopupWindow.xaml.cs");

        Assert.Contains(
            "Text = UsageFormat.FormatUsedPercentZh(limit.Utilization, includeSpace: true)",
            source);
        Assert.Contains("ConverterParameter = limit.Utilization", source);
        Assert.DoesNotContain("100 - limit.Utilization", source);
        Assert.DoesNotContain("ConverterParameter = remaining", source);
    }

    [Fact]
    public void AccountPanel_UsesWholeTransparentSurfaceForPointerHitTesting()
    {
        var xaml = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml");

        Assert.Contains("Background=\"Transparent\"", xaml);
    }

    [Fact]
    public void AccountPanel_UsesIndependentPlatformCardLayout()
    {
        var xaml = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml");
        var source = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("x:Name=\"CardSurface\"", xaml);
        Assert.Contains("x:Name=\"ServiceName\"", xaml);
        Assert.Contains("x:Name=\"LastUpdatedText\"", xaml);
        Assert.Contains("CornerRadius=\"12\"", xaml);
        Assert.Contains("ServiceName.Text = SettingsStore.ServiceDisplayName(service)", source);
    }

    [Fact]
    public void UsageAccountPanel_RendersAvailableQuotaCards()
    {
        var source = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains("QuotaCardLayout.Create(data.Limits, _service)", source);
        Assert.Contains("CreateQuotaCard(layout.FiveHour)", source);
        Assert.Contains("CreateQuotaCard(layout.Weekly)", source);
        Assert.Contains("Grid.SetColumn(fiveHourCard, 0)", source);
        Assert.Contains("Grid.SetColumn(weeklyCard, layout.ShowFiveHour ? 1 : 0)", source);
        Assert.Contains("private const double ExpandedHeight = 104;", main);
        Assert.Contains("UsageFormat.FormatCompactPercent(limit.Utilization)", source);
    }

    [Theory]
    [InlineData((int)ServiceType.Claude, 185, 232)]
    [InlineData((int)ServiceType.Codex, 220, 232)]
    [InlineData((int)ServiceType.Kimi, 240, 240)]
    [InlineData((int)ServiceType.Toggl, 170, 170)]
    public void UsageCards_UseReadableMinimumWidth(
        int serviceValue,
        double configured,
        double expected)
        => Assert.Equal(expected,
            AccountPanel.EffectiveTileWidth((ServiceType)serviceValue, configured));

    [Fact]
    public void MissingQuota_UsesOneClearEmptyMessage()
    {
        var source = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("\"暂无数据\"", source);
        Assert.Contains("Grid.SetRowSpan(value, 3)", source);
        Assert.DoesNotContain("Text = limit == null ? \"--\"", source);
    }

    [Theory]
    [InlineData("Program.cs")]
    [InlineData("MainWindow.xaml.cs")]
    [InlineData("SettingsWindow.xaml.cs")]
    public void WindowsWidgetDoesNotStartRetiredIntegrations(string file)
    {
        var source = ReadSource("ClaudeUsageWidget", file);
        Assert.DoesNotContain("TogglApiClient", source);
        Assert.DoesNotContain("JiraApiClient", source);
        Assert.DoesNotContain("ServiceType.Toggl", source);
        Assert.DoesNotContain("ServiceType.Jira", source);
    }

    [Fact]
    public void MainWindow_UsesUnifiedDarkBackgroundWithoutBlockingPointerInput()
    {
        var xaml = ReadSource("ClaudeUsageWidget", "MainWindow.xaml");

        var backgroundIndex = xaml.IndexOf(
            "<Border x:Name=\"WidgetBackground\"",
            StringComparison.Ordinal);
        var accountsIndex = xaml.IndexOf(
            "<StackPanel x:Name=\"AccountsPanel\"",
            StringComparison.Ordinal);

        Assert.True(backgroundIndex >= 0, "The unified widget background is missing.");
        Assert.True(
            accountsIndex > backgroundIndex,
            "The background must be declared behind the interactive account panels.");
        Assert.Contains("Background=\"#F0141518\"", xaml);
        Assert.Contains("BorderBrush=\"#665A5D66\"", xaml);
        Assert.Contains("BorderThickness=\"1\"", xaml);
        Assert.Contains("CornerRadius=\"12\"", xaml);
        Assert.Contains("IsHitTestVisible=\"False\"", xaml);
    }

    [Fact]
    public void FloatingWidget_UsesNeutralMonochromeSurfacesButKeepsQuotaColors()
    {
        var mainXaml = ReadSource("ClaudeUsageWidget", "MainWindow.xaml");
        var mainSource = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var panelXaml = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml");
        var panelSource = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("Background=\"#E21B1C20\"", panelXaml);
        Assert.Contains("BorderBrush=\"#3DFFFFFF\"", panelXaml);
        Assert.Contains("Background=\"#F0141518\"", mainXaml);
        Assert.DoesNotContain("#8000FF", mainSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0x2B, 0x2C, 0x40", panelSource);
        Assert.Contains("#4CAF50", panelSource);
        Assert.Contains("#FF9800", panelSource);
        Assert.Contains("#F44336", panelSource);
    }

    [Fact]
    public void TaskbarMode_ShowsPermanentDetailsBesideCircularGauges()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.DoesNotContain("ShowPopupForToggl", source);
        Assert.DoesNotContain("ShowPopupForJira", source);
        Assert.Contains("ToolTip = CreateQuotaGaugeTooltip(slot, summary)", source);
        Assert.Contains("private const double TaskbarAccountWidth", source);
        Assert.Contains("CreateTaskbarQuotaGauge(summary.FiveHour, quotaLayout.FiveHour)", source);
        Assert.Contains("CreateTaskbarQuotaGauge(summary.Weekly, quotaLayout.Weekly)", source);
        Assert.Contains("UsageFormat.FormatCountdownZh(limit.ResetsAt)", source);
        Assert.Contains("UsageFormat.FormatAbsoluteZh(limit.ResetsAt, slot.IsWeekly)", source);
        Assert.Contains("private const double TaskbarAccountWidth = 238;", source);
        Assert.Contains("private const double TaskbarQuotaWidth = 104;", source);
        Assert.Contains("FontSize = 11", source);
        Assert.Contains("FontSize = 10", source);
        Assert.Contains("Margin = new Thickness(4, 10, 1, 0)", source);
        Assert.Contains("FontWeight = FontWeights.SemiBold", source);
        Assert.Contains("Color.FromRgb(0xF1, 0xF2, 0xF4)", source);
        Assert.Contains("TextFormattingMode.Display", source);
        Assert.DoesNotContain("group.MouseEnter += (_, _) => ShowPopupForAccount", source);
    }

    private static string ReadSource(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
            directory = directory.Parent;

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException("Repository root not found.");
        return File.ReadAllText(Path.Combine([root, .. pathParts]));
    }
}
