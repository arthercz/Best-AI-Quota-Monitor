using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed partial class RefreshEfficiencyTests
{
    [Fact]
    public void OnlyExplicitGitRemoteCheckCanShowSyncedAndPrivacyDisablesIt() => RunSta(() =>
    {
        var view = new GitDetails();
        var workspace = new GitWorkspace([
            new("demo-web", GitStatus.Parse("## main...origin/main\0"), null),
            new("demo-api", GitStatus.Parse("## main...origin/main\0 M file.cs\0"), null),
            new("demo-tools", GitStatus.Parse("## main...origin/main\0"), null)
        ]);
        string Sync(int index)
        {
            var button = (System.Windows.Controls.Primitives.ToggleButton)view.Repositories.Children[index];
            return ((Grid)button.Content).Children.OfType<TextBlock>().Single(t => Grid.GetColumn(t) == 2).Text;
        }
        int calls = 0;
        Task<string> Check(GitRepositoryResult repo, CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(repo.Folder == "demo-web" ? "↓22" : "已同步");
        }
        view.Render(workspace, false);
        Assert.Equal("远端未核对", Sync(0));
        Assert.Equal(0, calls);
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var frame = new System.Windows.Threading.DispatcherFrame();
        var check = dispatcher.InvokeAsync(async () =>
        {
            try { await view.CheckRemoteAsync(Check); }
            finally { frame.Continue = false; }
        }).Task.Unwrap();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        check.GetAwaiter().GetResult();
        Assert.Equal("↓22", Sync(0));
        Assert.Equal("提交一致", Sync(1));
        Assert.Equal("已同步", Sync(2));
        Assert.Equal("1", view.Total.Text); // file count does not include remote commits
        Assert.StartsWith("GitHub", view.SyncHint.Text);
        var output = Environment.GetEnvironmentVariable("WIDGET_SETTINGS_PREVIEW");
        if (!string.IsNullOrEmpty(output))
        {
            view.ShowRevision(new GitRevision(DateTimeOffset.Now, "更新使用说明", 0, 0, 0));
            view.Measure(new Size(view.Width, 700));
            view.Arrange(new Rect(view.DesiredSize));
            view.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, "git-remote.png"));
            encoder.Save(file);
        }
        view.Render(workspace, true);
        Assert.Equal(Visibility.Collapsed, view.CheckRemote.Visibility);
        Assert.True(view.CheckRemoteAsync(Check).IsCompletedSuccessfully);
        Assert.Equal(3, calls);
        Assert.Equal("远端未核对", Sync(0));
    });

    [Fact]
    public void GitPreviewKeepsRepoNamesAndCountsAboveTheScrollingList() => RunSta(() =>
    {
        var changes = " M ClaudeUsageWidget/MainWindow.xaml.cs\0 M ClaudeUsageWidget/NotificationService.cs\0" +
            "?? ClaudeUsageWidget/GitDetails.xaml\0 M ClaudeUsageWidget/SettingsWindow.xaml.cs\0" +
            "A  docs/使用指南.md\0 M README.md\0 D scripts/legacy-check.cmd\0" +
            "?? tests/ClaudeUsageWidget.Tests/AntigravityCredentialStoreTests.cs\0" +
            " M .github/workflows/ci.yml\0 M ClaudeUsageWidget/UsageFormat.cs\0" +
            string.Concat(Enumerable.Range(1, 35).Select(i => $" M src/Services/Example{i}.cs\0"));
        var first = new GitRepositoryResult("claude-usage-widget", GitStatus.Parse("## custom-zh-resettimes...personal/main [ahead 2]\0" + changes), null, "用量组件");
        var second = new GitRepositoryResult("claude-usage-widget-rs", GitStatus.Parse("## main...origin/main\0 M .github/workflows/windows.yml\0 M README.md\0"), null, "Rust 版");
        var view = new GitDetails();
        view.Render(new GitWorkspace([first, second]), false);
        view.ShowRevision(new GitRevision(DateTimeOffset.Parse("2026-12-27T10:15:00"), "优化额度刷新与 Git 变更列表", 128, 43, 0));
        Assert.Equal("+128", view.Added.Text);
        Assert.Equal("−43", view.Removed.Text);
        void Layout()
        {
            view.Measure(new Size(view.Width, 700));
            view.Arrange(new Rect(view.DesiredSize));
            view.UpdateLayout();
        }
        Layout();
        Assert.Equal("47", view.Total.Text);
        Assert.Equal(45, view.Files.Items.Count);
        Assert.True(view.FileScroll.ScrollableHeight > 0);
        var output = Environment.GetEnvironmentVariable("WIDGET_SETTINGS_PREVIEW");
        if (!string.IsNullOrEmpty(output))
        {
            var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(output, "git-details.png"));
            encoder.Save(file);

            var tile = new GitTile { Width = 152, Height = 46 };
            tile.Render(2, new GitWorkspace([first, second]), false, true);
            tile.Measure(new Size(152, 46));
            tile.Arrange(new Rect(tile.DesiredSize));
            tile.UpdateLayout();
            var small = new RenderTargetBitmap(304, 92, 192, 192, PixelFormats.Pbgra32);
            small.Render(tile);
            var compact = new PngBitmapEncoder();
            compact.Frames.Add(BitmapFrame.Create(small));
            using var compactFile = File.Create(Path.Combine(output, "git-compact.png"));
            compact.Save(compactFile);
        }
        view.Search.Text = "usageformat";
        Assert.Single(view.Files.Items.Cast<object>());
        view.Search.Clear();
        var untracked = Assert.IsType<RadioButton>(view.Filters.Children[3]);
        untracked.IsChecked = true;
        Assert.Equal(2, view.Files.Items.Count);
        view.AllFiles.IsChecked = true;
        Layout();
        var position = view.Repositories.TranslatePoint(new Point(), view);
        view.FileScroll.ScrollToVerticalOffset(180);
        view.UpdateLayout();
        Assert.True(view.FileScroll.VerticalOffset > 0);
        Assert.Equal(position, view.Repositories.TranslatePoint(new Point(), view));
        view.Render(new GitWorkspace([first, second with { Status = GitStatus.Parse("## main\0") }]), false);
        Layout();
        Assert.Equal("45", view.Total.Text);
        Assert.Equal(180, view.FileScroll.VerticalOffset);
        view.Render(new GitWorkspace([first, second]), true);
        Assert.Empty(view.Files.Items);
        Assert.Equal(Visibility.Collapsed, view.ListArea.Visibility);
        Assert.Equal(Visibility.Collapsed, view.RepoInfo.Visibility);
        Assert.Empty(view.CommitText.Text);
        Assert.Empty(view.Search.Text);
    });

    [Fact]
    public void GitPickerConfirmsInferredRootsAndCanCancelWithoutChangingExistingSelections() => RunSta(() =>
    {
        var settings = new SettingsStore((_, fallback) => fallback, _ => _folder);
        var window = new SettingsWindow(settings);
        try
        {
            var tabs = (TabControl)window.FindName("Pages");
            tabs.SelectedIndex = 1;
            var results = new GitDiscovery([@"C:\Projects\claude-usage-widget", @"C:\Projects\claude-usage-widget-rs"], 1, true);
            window.ShowDiscovery(results, false);
            Assert.Empty(settings.Git.Folders);
            Assert.Equal(2, window.GitChoices.Children.Count);
            Assert.Contains("跳过 1", window.GitPickStatus.Text);
            Assert.Equal(Visibility.Visible, window.GitCandidates.Visibility);
            Assert.Equal(Visibility.Collapsed, window.GitSavedFolders.Visibility);
            var root = Assert.IsType<Border>(window.Content);
            root.Measure(new Size(760, 600));
            root.Arrange(new Rect(0, 0, 760, 600));
            root.UpdateLayout();
            var output = Environment.GetEnvironmentVariable("WIDGET_SETTINGS_PREVIEW");
            if (!string.IsNullOrEmpty(output))
            {
                var image = new RenderTargetBitmap(760, 600, 96, 96, PixelFormats.Pbgra32);
                image.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(output, "git-discovery.png"));
                encoder.Save(file);
            }
            window.GitCancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, window.GitCandidates.Visibility);
            Assert.Empty(settings.Git.Folders);
            settings.Git = settings.Git.Add([results.Folders[0]]);
            settings.IncognitoMode = true;
            window.ShowDiscovery(results, true);
            var only = Assert.Single(window.GitChoices.Children.OfType<CheckBox>());
            Assert.Null(only.ToolTip);
            Assert.Equal("仓库 1", ((TextBlock)only.Content).Text);
            only.IsChecked = false;
            window.GitConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(settings.Git.Folders);
            Assert.Contains("至少选择一个", window.GitPickStatus.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SettingsPagesKeepHistoryLazyAndFitShortWorkAreas() => RunSta(() =>
    {
        int lookups = 0;
        var settings = new SettingsStore((_, fallback) => fallback, _ => { lookups++; return _folder; })
        {
            ShowClaude = false,
            ShowKimi = false,
            ShowToggl = true, // old preferences must not revive retired tools
            ShowJira = true,
            Git = new GitPreferences([new(@"C:\Projects\widget", "用量组件"), new(@"C:\Projects\widget-rs", "Rust 版")])
        };
        foreach (var label in new[] { "unified-7d", "session-7d", "kimi-5h", "kimi-weekly", "grok-weekly",
                     "antigravity-gemini-5h", "antigravity-gemini-weekly", "antigravity-claude-gpt-5h", "antigravity-claude-gpt-weekly" })
            settings.ChartWindowHours[label] = UsageFormat.IsWeekly(label) ? 336 : 48;

        var window = new SettingsWindow(settings);
        try
        {
            var root = Assert.IsType<Border>(window.Content);
            var tabs = Assert.IsType<TabControl>(window.FindName("Pages"));
            var history = Assert.IsType<StackPanel>(window.FindName("ChartWindowsPanel"));
            Assert.Equal(["平台显示", "Git 待提交", "额度窗口", "通知与启动"],
                tabs.Items.Cast<TabItem>().Select(t => t.Header.ToString()));
            foreach (var name in new[] { "ShowTogglCheck", "ShowJiraCheck", "TogglWidthBox", "JiraWidthBox", "TogglTab", "JiraTab" })
                Assert.Null(window.FindName(name));
            Assert.Equal(0, lookups);
            Assert.Empty(history.Children);
            var output = Environment.GetEnvironmentVariable("WIDGET_SETTINGS_PREVIEW");
            void Layout(int index, int width, int height)
            {
                tabs.SelectedIndex = index;
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
                Assert.True(root.DesiredSize.Height <= height);
                Assert.True(root.DesiredSize.Width <= width);
                var content = Assert.IsAssignableFrom<FrameworkElement>(tabs.SelectedContent);
                Assert.True(content.ActualWidth > 250 && content.ActualHeight > 150);
                if (string.IsNullOrEmpty(output)) return;
                var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                image.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(output, $"settings-{index}-{width}.png"));
                encoder.Save(file);
            }

            Layout(0, 760, 600);
            Assert.Contains("3 / 5", System.Windows.Automation.AutomationProperties.GetHelpText((TabItem)tabs.Items[0]));
            Layout(1, 760, 600);
            Assert.Equal(2, ((StackPanel)window.FindName("GitFoldersPanel")).Children.Count);
            Assert.Equal(0, lookups);
            Layout(2, 760, 600);
            Assert.Equal(9, history.Children.Count);
            Assert.Equal(2, lookups);
            for (int i = 3; i < tabs.Items.Count; i++) Layout(i, 760, 600);
            Layout(2, 612, 430);
            Layout(0, 612, 430);
            Assert.Equal(2, lookups);
        }
        finally { window.Close(); }
    });
}
