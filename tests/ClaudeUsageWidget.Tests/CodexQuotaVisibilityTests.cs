using System.Runtime.ExceptionServices;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class CodexQuotaVisibilityTests
{
    [Theory]
    [InlineData(false, 34)]
    [InlineData(true, 104)]
    public void CollapsedView_RemovesFiveHourGaugeAndItsWidth(bool taskbarMode, double removedWidth)
        => RunOnUiThread(() =>
        {
            // Exercise the real quota controls without starting the window's unrelated
            // account clients, timers, settings subscriptions, or native window lifecycle.
            var window = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(MainWindow));
            typeof(MainWindow).GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, new List<(IUsageClient, AccountPanel, UsageData?)>());
            typeof(MainWindow).GetField("_taskbarMode", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, taskbarMode);
            var createGroup = typeof(MainWindow).GetMethod(
                "CreateCollapsedAccountGroup", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var weekly = new RateLimitEntry
            {
                Label = "session-7d",
                Utilization = 64,
                ResetsAt = DateTimeOffset.Now.AddDays(6)
            };
            var fiveHour = new RateLimitEntry { Label = "session-5h", Utilization = 0 };
            Border Render(params RateLimitEntry[] limits) => (Border)createGroup.Invoke(window,
            [
                new CodexClient(), FloatingUsageSummary.CalculateAccount(limits, false, false),
                QuotaCardLayout.Create(limits, ServiceType.Codex)
            ])!;

            var full = Render(fiveHour, weekly);
            var weeklyOnly = Render(weekly);
            var grid = Assert.IsType<Grid>(weeklyOnly.Child);
            Assert.Equal(full.Width - removedWidth, weeklyOnly.Width);
            Assert.Equal(2, grid.ColumnDefinitions.Count);
            Assert.Equal(2, grid.Children.Count); // Service icon and weekly quota.
            Assert.Equal(1, Grid.GetColumn(grid.Children[1]));
            Assert.DoesNotContain(Texts(grid), text => text == "5h");
            Assert.Contains("周", Texts(grid));
            Assert.Contains("64", Texts(grid));
            Assert.Contains("5h", Texts(full));
        });

    private static IEnumerable<string> Texts(DependencyObject element)
    {
        if (element is TextBlock text) yield return text.Text;
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); index++)
            foreach (var value in Texts(System.Windows.Media.VisualTreeHelper.GetChild(element, index)))
                yield return value;
    }

    private sealed class CodexClient : IUsageClient
    {
        public ServiceType AccountService => ServiceType.Codex;
        public string AccountKey => "quota-visibility-test";
        public string CredentialPath => "";
        public string? LastError => null;
        public Task<UsageData?> GetUsageAsync(bool forceRefresh = false) => Task.FromResult<UsageData?>(null);
        public void Dispose() { }
    }

    [Fact]
    public void Panel_RechecksEachResponseAndKeepsKnownLayoutDuringLoadingOrFailure()
        => RunOnUiThread(VerifyPanelUpdates);

    private static void RunOnUiThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifyPanelUpdates()
    {
        var panel = new AccountPanel(ServiceType.Codex);
        var cards = (Grid)panel.FindName("BarsPanel");
        var weekly = new RateLimitEntry
        {
            Label = "session-7d",
            Utilization = 64,
            ResetsAt = DateTimeOffset.Now.AddDays(6)
        };
        var fiveHour = new RateLimitEntry
        {
            Label = "session-5h",
            Utilization = 0,
            ResetsAt = DateTimeOffset.Now.AddHours(4)
        };

        panel.ShowErrorState("offline");
        Assert.Equal(2, cards.Children.Count);
        panel.UpdateBars(new UsageData { Limits = [weekly] });
        AssertSingleWeeklyCard(cards);
        panel.ShowLoadingState();
        AssertSingleWeeklyCard(cards);
        panel.ShowErrorState("offline");
        AssertSingleWeeklyCard(cards);
        panel.UpdateBars(new UsageData { Limits = [weekly, fiveHour] });
        Assert.Equal(2, cards.Children.Count);
        Assert.Equal(2, cards.ColumnDefinitions.Count);
        panel.UpdateBars(new UsageData { Limits = [weekly] });
        AssertSingleWeeklyCard(cards);
    }

    private static void AssertSingleWeeklyCard(Grid cards)
    {
        Assert.Single(cards.Children.Cast<UIElement>());
        Assert.Single(cards.ColumnDefinitions);
        Assert.Equal(0, Grid.GetColumn(cards.Children[0]));
        var content = Assert.IsType<Grid>(Assert.IsType<Border>(cards.Children[0]).Child);
        Assert.Contains(content.Children.OfType<TextBlock>(), text => text.Text == "每周");
        Assert.DoesNotContain(content.Children.OfType<TextBlock>(), text => text.Text == "5小时");
    }
}
