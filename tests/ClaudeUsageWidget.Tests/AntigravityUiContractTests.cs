using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class AntigravityUiContractTests
{
    [Fact]
    public void MainCardsAndFloatingSummary_UseMostConstrainedPool()
    {
        RateLimitEntry[] limits =
        [
            new() { Label = "antigravity-gemini-5h", Utilization = 20 },
            new() { Label = "antigravity-claude-gpt-5h", Utilization = 60 },
            new() { Label = "antigravity-gemini-weekly", Utilization = 75 },
            new() { Label = "antigravity-claude-gpt-weekly", Utilization = 50 }
        ];

        var layout = QuotaCardLayout.Create(limits, ServiceType.Antigravity);
        var summary = FloatingUsageSummary.CalculateAccount(
            limits,
            isLoading: false,
            failed: false,
            ServiceType.Antigravity);

        Assert.Equal(60, layout.FiveHour.Limit?.Utilization);
        Assert.Equal(75, layout.Weekly.Limit?.Utilization);
        Assert.Equal(60, summary.FiveHour.Percent);
        Assert.Equal(75, summary.Weekly.Percent);
        Assert.True(layout.ShowFiveHour);
    }

    [Fact]
    public void AllFourWindows_AreExposedForCollapsedTaskbarAndExpandedViews()
    {
        RateLimitEntry[] limits =
        [
            new() { Label = "antigravity-gemini-weekly", Utilization = 17 },
            new() { Label = "antigravity-gemini-5h", Utilization = 50 },
            new() { Label = "antigravity-claude-gpt-weekly", Utilization = 60 },
            new() { Label = "antigravity-claude-gpt-5h", Utilization = 0 }
        ];

        var layout = QuotaCardLayout.Create(limits, ServiceType.Antigravity);
        var summary = FloatingUsageSummary.CalculateAccount(
            limits, false, false, ServiceType.Antigravity);

        Assert.Equal(
            [
                "antigravity-gemini-5h",
                "antigravity-gemini-weekly",
                "antigravity-claude-gpt-5h",
                "antigravity-claude-gpt-weekly"
            ],
            layout.DisplaySlots.Select(slot => slot.Limit?.Label));
        Assert.Equal(50, summary.FiveHour.Percent);
        Assert.Equal(60, summary.Weekly.Percent);
        Assert.Equal(
            ["G5h", "G周", "C5h", "C周"],
            layout.DisplaySlots.Select(slot => UsageFormat.AntigravityGaugeLabel(slot.Limit!.Label)));
        Assert.Equal(464, AccountPanel.EffectiveTileWidth(ServiceType.Antigravity, 185));
    }

    [Fact]
    public void FloatingFailure_IsShownOnlyWithoutCachedUsage()
    {
        Assert.True(MainWindow.ShouldShowFloatingError("network", null));
        Assert.False(MainWindow.ShouldShowFloatingError("network", new UsageData()));
        Assert.False(MainWindow.ShouldShowFloatingError(null, null));
    }

    [Fact]
    public void RealWpfViews_RenderAllFourQuotas()
        => RunOnUiThread(() =>
        {
            RateLimitEntry[] limits =
            [
                new() { Label = "antigravity-gemini-5h", Utilization = 50, ResetsAt = DateTimeOffset.Now.AddHours(2) },
                new() { Label = "antigravity-gemini-weekly", Utilization = 17, ResetsAt = DateTimeOffset.Now.AddDays(5) },
                new() { Label = "antigravity-claude-gpt-5h", Utilization = 0, ResetsAt = DateTimeOffset.Now.AddHours(4) },
                new() { Label = "antigravity-claude-gpt-weekly", Utilization = 60, ResetsAt = DateTimeOffset.Now.AddDays(3) }
            ];
            var layout = QuotaCardLayout.Create(limits, ServiceType.Antigravity);
            var summary = FloatingUsageSummary.CalculateAccount(
                limits, false, false, ServiceType.Antigravity);
            var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(MainWindow));
            typeof(MainWindow).GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, new List<(IUsageClient, AccountPanel, UsageData?)>());
            var createGroup = typeof(MainWindow).GetMethod(
                "CreateCollapsedAccountGroup", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var group = (Border)createGroup.Invoke(window, [new TestClient(), summary, layout])!;
            var collapsed = Assert.IsType<Grid>(group.Child);
            Assert.Equal(5, collapsed.ColumnDefinitions.Count);
            Assert.Equal(5, collapsed.Children.Count);

            var panel = new AccountPanel(ServiceType.Antigravity);
            panel.UpdateBars(new UsageData { Limits = limits.ToList() });
            var expanded = Assert.IsType<Grid>(panel.FindName("BarsPanel"));
            Assert.Equal(4, expanded.ColumnDefinitions.Count);
            Assert.Equal(4, expanded.Children.Count);

            panel.UpdateBars(new UsageData
            {
                Limits = limits.Where(limit => UsageFormat.IsWeekly(limit.Label)).ToList()
            });
            Assert.Equal(2, expanded.ColumnDefinitions.Count);
            Assert.Equal(2, expanded.Children.Count);
        });

    [Fact]
    public void OfficialRemainingValues_MapToUsedPercentAndNamedPools()
    {
        RateLimitEntry[] limits =
        [
            new() { Label = "antigravity-gemini-5h", Utilization = 50 },
            new() { Label = "antigravity-claude-gpt-5h", Utilization = 0 },
            new() { Label = "antigravity-gemini-weekly", Utilization = 17 },
            new() { Label = "antigravity-claude-gpt-weekly", Utilization = 60 }
        ];

        var layout = QuotaCardLayout.Create(limits, ServiceType.Antigravity);

        Assert.Equal(50, layout.FiveHour.Limit?.Utilization);
        Assert.Equal("Gemini 5小时", layout.FiveHour.Title);
        Assert.Equal(60, layout.Weekly.Limit?.Utilization);
        Assert.Equal("Claude/GPT 每周", layout.Weekly.Title);
    }

    [Theory]
    [InlineData("antigravity-gemini-5h", "Gemini 5小时", false)]
    [InlineData("antigravity-gemini-weekly", "Gemini 每周", true)]
    [InlineData("antigravity-claude-gpt-5h", "Claude/GPT 5小时", false)]
    [InlineData("antigravity-claude-gpt-weekly", "Claude/GPT 每周", true)]
    public void UsageFormat_RecognizesSharedPoolWindows(
        string label,
        string display,
        bool weekly)
    {
        Assert.True(UsageFormat.IsPrimaryWindow(label));
        Assert.Equal(display, UsageFormat.WindowLabelZh(label));
        Assert.Equal(weekly, UsageFormat.IsWeekly(label));
    }

    [Fact]
    public void Antigravity_IsFullyWiredIntoProgramSettingsAndLogo()
    {
        var program = ReadSource("ClaudeUsageWidget", "Program.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");
        var settingsWindow = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml.cs");
        var settingsXaml = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml");
        var panel = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var project = ReadSource("ClaudeUsageWidget", "ClaudeUsageWidget.csproj");

        Assert.Contains("AntigravityCliClient.IsSupportedAsync()", program);
        Assert.Contains("new AntigravityCliClient()", program);
        Assert.Contains("new AntigravityCredentialStore()", program);
        Assert.Contains("new AntigravityApiClient(antigravityCredentialToAttach, antigravityStore)", program);
        Assert.Contains("ServiceType.Antigravity => settings.ShowAntigravity", main);
        Assert.Contains("ServiceType.Antigravity => settings.AntigravityWidth", main);
        Assert.Contains("ServiceType.Antigravity => LoadPng(\"antigravity-logo.png\")", panel);
        Assert.Contains("ServiceType.Antigravity => \"Antigravity\"", settings);
        Assert.Contains("public bool ShowAntigravity { get; set; } = true;", settings);
        Assert.Contains("public double AntigravityWidth { get; set; } = DefaultUsageTileWidth;", settings);
        Assert.Contains("x:Name=\"ShowAntigravityCheck\"", settingsXaml);
        Assert.Contains("x:Name=\"AntigravityWidthBox\"", settingsXaml);
        Assert.Contains("settings.ShowAntigravity = ShowAntigravityCheck.IsChecked == true;", settingsWindow);
        Assert.Contains("<Resource Include=\"Assets\\antigravity-logo.png\" />", project);
        Assert.Contains("Microsoft.Data.Sqlite", project);
    }

    private static void RunOnUiThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void OfficialZeroWithNoResetHasNoEpochOrExpiredCountdownInEitherView() => RunOnUiThread(() =>
    {
        var usage = new UsageData
        {
            Limits = [new() { Label = "antigravity-claude-gpt-weekly", Utilization = 0, ResetsAt = DateTimeOffset.UnixEpoch }]
        };
        var panel = new AccountPanel(ServiceType.Antigravity);
        panel.UpdateBars(usage);
        panel.RefreshText(usage);
        var cards = Assert.IsType<Grid>(panel.FindName("BarsPanel"));
        var card = Assert.IsType<Grid>(Assert.IsType<Border>(cards.Children[0]).Child);
        var labels = card.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.Contains("0%", labels);
        Assert.Contains("重置时间未提供", labels);

        var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, new List<(IUsageClient, AccountPanel, UsageData?)>());
        typeof(MainWindow).GetField("_taskbarMode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        var create = typeof(MainWindow).GetMethod("CreateCollapsedAccountGroup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var summary = FloatingUsageSummary.CalculateAccount(usage.Limits, false, false, ServiceType.Antigravity);
        var layout = QuotaCardLayout.Create(usage.Limits, ServiceType.Antigravity);
        var group = (Border)create.Invoke(window, [new TestClient(), summary, layout])!;
        var gauge = Assert.Single(Assert.IsType<Grid>(group.Child).Children.OfType<Grid>());
        var details = Assert.Single(gauge.Children.OfType<StackPanel>());
        Assert.Equal(["重置时间", "未提供"], details.Children.OfType<TextBlock>().Select(t => t.Text));
    });

    [Fact]
    public void TaskbarShowsLoginActionInsteadOfGenericFetchFailure() => RunOnUiThread(() =>
    {
        var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, new List<(IUsageClient, AccountPanel, UsageData?)>());
        typeof(MainWindow).GetField("_taskbarMode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        var create = typeof(MainWindow).GetMethod("CreateCollapsedAccountGroup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var client = new TestClient { LastError = "Antigravity 登录已过期，请在 Antigravity 中重新登录" };
        var summary = FloatingUsageSummary.CalculateAccount([], false, true, ServiceType.Antigravity);
        var layout = QuotaCardLayout.Create([], ServiceType.Antigravity, false);
        var group = (Border)create.Invoke(window, [client, summary, layout])!;
        var grid = Assert.IsType<Grid>(group.Child);
        var columns = grid.Children.OfType<Grid>().ToArray();
        Assert.NotEmpty(columns);
        foreach (var column in columns)
        {
            Assert.Contains("重新登录", column.ToolTip.ToString());
            var details = Assert.Single(column.Children.OfType<StackPanel>());
            Assert.Contains(details.Children.OfType<TextBlock>(), t => t.Text == "需重新登录");
        }
    });

    private sealed class TestClient : IUsageClient
    {
        public ServiceType AccountService => ServiceType.Antigravity;
        public string AccountKey => "antigravity:test";
        public string CredentialPath => "";
        public string? LastError { get; init; }
        public Task<UsageData?> GetUsageAsync(bool forceRefresh = false) =>
            Task.FromResult<UsageData?>(null);
        public void Dispose() { }
    }

    private static string ReadSource(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null &&
               !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException("Repository root not found.");
        return File.ReadAllText(Path.Combine([root, .. pathParts]));
    }
}
