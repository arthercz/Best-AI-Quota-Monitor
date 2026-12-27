using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

[CollectionDefinition("UI language", DisableParallelization = true)]
public class LanguageCollection { }

[Collection("UI language")]
public class LanguageTests
{
    [Theory]
    [InlineData(null, "zh-CN", false)]
    [InlineData(null, "zh-TW", false)]
    [InlineData(null, "fr-FR", true)]
    [InlineData("en", "zh-CN", true)]
    [InlineData("zh", "en-US", false)]
    [InlineData("invalid", "en-GB", true)]
    public void SavedChoiceOverridesWindowsLanguage(string? setting, string culture, bool english) =>
        Assert.Equal(english, Ui.UseEnglish(setting, new System.Globalization.CultureInfo(culture)));

    [Fact]
    public void ToggleUpdatesExistingSettingsWithoutLosingPendingRepositories() => RefreshEfficiencyTests.RunSta(() =>
    {
        var settings = new SettingsStore((key, fallback) => key == "UiLanguage" ? "zh" : fallback, _ => Path.GetTempPath());
        Assert.Equal("zh", settings.UiLanguage);
        foreach (var label in new[] { "unified-5h", "session-7d", "kimi-weekly", "grok-weekly", "antigravity-gemini-5h", "antigravity-claude-gpt-weekly" })
            settings.ChartWindowHours[label] = UsageFormat.IsWeekly(label) ? 336 : 48;
        var view = new SettingsWindow(settings);
        try
        {
            Assert.Equal("平台显示", view.PlatformTab.Header);
            view.Pages.SelectedIndex = 1;
            view.ShowDiscovery(new GitDiscovery([@"C:\Projects\展示", @"C:\Projects\Demo"], 1, true), true);
            ((CheckBox)view.GitChoices.Children[0]).IsChecked = false;
            view.LanguageButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(Ui.English);
            Assert.Equal("Providers", view.PlatformTab.Header);
            Assert.Equal("简体中文", view.LanguageButton.Content);
            Assert.Equal("Add selected", view.GitConfirmButton.Content);
            Assert.Contains("2", view.GitPickStatus.Text);
            Assert.DoesNotMatch("[一-龥]", view.GitPickStatus.Text);
            Assert.Equal(1, view.Pages.SelectedIndex);
            Assert.False(((CheckBox)view.GitChoices.Children[0]).IsChecked);
            Assert.Empty(settings.Git.Folders);
            view.GitCancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            foreach (int i in new[] { 0, 1, 2, 3 })
            {
                view.Pages.SelectedIndex = i;
                Render((Border)view.Content, 760, 600, $"settings-en-{i}");
            }
            view.Pages.SelectedIndex = 2;
            Render((Border)view.Content, 612, 430, "settings-en-small");
            view.LanguageButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(Ui.English);
            Assert.Equal("平台显示", view.PlatformTab.Header);
            Assert.Equal("English", view.LanguageButton.Content);
        }
        finally { view.Close(); Ui.SetEnglish(false); }
    });

    [Fact]
    public void EnglishGitUsesStableFilterKeysAndNeverTranslatesFilenames() => RefreshEfficiencyTests.RunSta(() =>
    {
        var status = GitStatus.Parse("## main...origin/main\0 M tracked.cs\0?? 已同步.txt\0");
        try
        {
            Ui.SetEnglish(true);
            var details = new GitDetails();
            details.Render(new GitWorkspace([new("demo-web", status, null)]), false);
            Assert.Equal("Check remote", details.CheckRemote.Content);
            Assert.Equal("Local refs only", details.SyncHint.Text);
            Assert.Contains("Untracked", details.Counts.Text);
            Assert.Equal("2", details.Total.Text);
            var filter = (RadioButton)details.Filters.Children[3];
            Assert.Equal("Untracked", filter.Content);
            filter.IsChecked = true;
            Assert.Equal("已同步.txt", Assert.Single(details.Files.Items.Cast<GitChange>()).FileName);
            details.AllFiles.IsChecked = true;
            details.Render(new GitWorkspace([new("demo-web", GitStatus.Parse("## main...origin/main [behind 2]\0 M src/Widget.cs\0?? docs/Guide.md\0"), null)]), false);
            details.ShowRevision(new GitRevision(new DateTimeOffset(2026, 12, 20, 10, 15, 0, TimeSpan.Zero), "Update docs", 12, 3, 0));
            Render(details, 510, 310, "git-en");
            Assert.Equal("In sync", Ui.Status("已同步"));
            Assert.Equal("↓22", Ui.Status("↓22"));
        }
        finally { Ui.SetEnglish(false); }
    });

    [Fact]
    public void LanguageChangesOnlyPresentationOfCachedUsage() => RefreshEfficiencyTests.RunSta(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var limit = new RateLimitEntry { Label = "session-7d", ResetsAt = now.AddHours(3.5), Utilization = 42 };
        var data = new UsageData { Limits = [limit], ObservedAt = now };
        var panel = new AccountPanel(ServiceType.Codex);
        panel.UpdateBars(data);
        Assert.StartsWith("更新", panel.LastUpdatedText.Text);
        try
        {
            Ui.SetEnglish(true);
            panel.RefreshLanguage(null);
            Assert.StartsWith("Updated", panel.LastUpdatedText.Text);
            var content = (Grid)((Border)panel.BarsPanel.Children[0]).Child;
            Assert.Contains(content.Children.OfType<TextBlock>(), b => b.Text == "Weekly");
            Assert.Equal(42, Assert.Single(content.Children.OfType<ProgressBar>()).Value);
            Assert.Equal("3h 30m", UsageFormat.FormatCountdownZh(limit.ResetsAt, now));
            Assert.Equal("Weekly", QuotaCardLayout.Create(data.Limits).Weekly.Title);
            Assert.True(QuotaCardLayout.Create([], hasUsage: false).Weekly.IsWeekly);
            Assert.Equal("GW", UsageFormat.AntigravityGaugeLabel("antigravity-gemini-weekly"));
            Assert.Contains("42% used", UsageFormat.FormatQuotaTooltip("Weekly", limit, now));
            Assert.Contains("Reset time unavailable", UsageFormat.FormatQuotaTooltip("Weekly", new RateLimitEntry { Label = "antigravity-claude-gpt-weekly", ResetsAt = DateTimeOffset.UnixEpoch }, now));
            Assert.Equal("Sign in again", Ui.Status("需重新登录"));
            Ui.SetEnglish(false);
            panel.RefreshLanguage(null);
            Assert.StartsWith("更新", panel.LastUpdatedText.Text);
            Assert.Equal("每周", QuotaCardLayout.Create(data.Limits).Weekly.Title);
            Assert.Equal("3时30分", UsageFormat.FormatCountdownZh(limit.ResetsAt, now));
            Assert.Equal(now, data.ObservedAt);
            Assert.Equal("session-7d", limit.Label);
        }
        finally { Ui.SetEnglish(false); }
    });

    [Fact]
    public void SwitchingRedrawsTheSameTaskbarSamplesWithoutProviderCalls() => RefreshEfficiencyTests.RunSta(() =>
    {
        var (window, accounts, draw, width) = RefreshEfficiencyTests.Taskbar(0);
        var now = DateTimeOffset.UtcNow;
        void Add(ServiceType service, params (string Label, int Used, int Minutes)[] samples)
        {
            var client = new RefreshEfficiencyTests.ControlledClient(service, Task.FromResult<UsageData?>(null));
            var panel = new AccountPanel(service);
            var data = new UsageData
            {
                ObservedAt = now,
                Limits = samples.Select(s => new RateLimitEntry
                {
                    Label = s.Label,
                    Utilization = s.Used,
                    ResetsAt = now.AddMinutes(s.Minutes)
                }).ToList()
            };
            panel.UpdateBars(data);
            accounts.Add((client, panel, data));
        }
        Add(ServiceType.Claude, ("unified-7d", 39, 6100));
        Add(ServiceType.Codex, ("session-5h", 24, 130), ("session-7d", 75, 4300));
        Add(ServiceType.Antigravity, ("antigravity-gemini-5h", 50, 140), ("antigravity-gemini-weekly", 18, 1600),
            ("antigravity-claude-gpt-5h", 9, 280), ("antigravity-claude-gpt-weekly", 60, 4590));
        var groups = window.CollapsedAccountsPanel;
        groups.Orientation = Orientation.Horizontal;
        var background = new Border { Background = Brushes.Black, Child = groups };
        draw();
        var before = groups.Children[0];
        Ui.Changed += window.RefreshQuotaLanguage;
        try
        {
            Ui.SetEnglish(true);
            Assert.NotSame(before, groups.Children[0]);
            Render(background, (int)width(), 50, "taskbar-en");
            Assert.All(accounts, a => Assert.StartsWith("Updated", a.Panel.LastUpdatedText.Text));
            Ui.SetEnglish(false);
            Assert.All(accounts, a => Assert.StartsWith("更新", a.Panel.LastUpdatedText.Text));
            Assert.All(accounts, a => Assert.Equal(0, ((RefreshEfficiencyTests.ControlledClient)a.Client).Requests));
            Assert.All(accounts, a => Assert.Equal(now, a.LastUsage!.ObservedAt));
        }
        finally { Ui.Changed -= window.RefreshQuotaLanguage; Ui.SetEnglish(false); }
    });

    private static void Render(FrameworkElement element, int width, int height, string name)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        Assert.True(element.ActualWidth <= width && element.ActualHeight <= height);
        var dir = Environment.GetEnvironmentVariable("WIDGET_SETTINGS_PREVIEW");
        if (string.IsNullOrEmpty(dir)) return;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(dir, name + ".png"));
        encoder.Save(file);
    }
}
