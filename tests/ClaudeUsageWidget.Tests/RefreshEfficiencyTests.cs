using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed partial class RefreshEfficiencyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("widget-history-").FullName;
    private readonly Clock _clock = new();
    private string FileName => Path.Combine(_folder, "test.json");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static UsageData Sample(double used = 17) => new()
    {
        Limits = [new() { Label = "session-7d", Utilization = used, ResetsAt = DateTimeOffset.UnixEpoch.AddDays(1) }]
    };

    [Fact]
    public void EqualValuesSkipDiskWriteOnlyInsideTheSameBucket()
    {
        var store = new UsageHistoryStore(_folder, _clock);
        var usage = Sample();
        usage.Limits.Add(new() { Label = "session-5h", Utilization = 10 });
        store.Append("test", usage);
        var sentinel = DateTime.UnixEpoch.AddDays(100);
        File.SetLastWriteTimeUtc(FileName, sentinel);
        usage.Limits.Reverse();
        _clock.Now = _clock.Now.AddMinutes(9);
        store.Append("test", usage);
        Assert.Equal(sentinel, File.GetLastWriteTimeUtc(FileName));

        store.Append("test", Sample(17.01));
        var updated = Assert.Single(new UsageHistoryStore(_folder, _clock).GetHistory("test"));
        Assert.Equal(17.01, Assert.Single(updated.Limits).Value);
        _clock.Now = _clock.Now.AddMinutes(1);
        store.Append("test", Sample(17.01));
        Assert.Equal(2, new UsageHistoryStore(_folder, _clock).GetHistory("test").Count);
    }

    [Fact]
    public void FailedReplacementIsRetriedEvenIfValuesAreUnchanged()
    {
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append("test", Sample());
        var tmp = Path.ChangeExtension(FileName, ".tmp");
        Directory.CreateDirectory(tmp);
        store.Append("test", Sample(21));
        Assert.Equal(17, Assert.Single(new UsageHistoryStore(_folder, _clock).GetHistory("test")).Limits["session-7d"]);
        Directory.Delete(tmp);
        store.Append("test", Sample(21));
        Assert.Equal(21, Assert.Single(new UsageHistoryStore(_folder, _clock).GetHistory("test")).Limits["session-7d"]);
        File.Delete(FileName);
        store.Append("test", Sample(21));
        Assert.True(File.Exists(FileName));
    }

    [Fact]
    public void LargeHistoryStillTrimsAndUpdatesTheCorrectBucketAfterClockMovesBack()
    {
        var records = Enumerable.Range(0, 4321).Select(i => new HistoryRecord
        {
            Timestamp = _clock.Now.AddMinutes((i - 4320) * 10).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Limits = new() { ["session-7d"] = 17 }
        });
        File.WriteAllText(FileName, JsonSerializer.Serialize(records));
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append("test", Sample());
        _clock.Now = _clock.Now.AddMinutes(-10);
        store.Append("test", Sample(23));
        var saved = new UsageHistoryStore(_folder, _clock).GetHistory("test");
        Assert.Equal(4320, saved.Count);
        Assert.Equal(23, saved[^2].Limits["session-7d"]);
        Assert.Equal(17, saved[^1].Limits["session-7d"]);
    }

    [Fact]
    public void SettingsReadsOnlyCurrentLabelsAndSkipsInvalidRoots()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_folder, "ClaudeUsageWidget", "history"));
        File.WriteAllText(Path.Combine(directory.FullName, "codex.json"),
            """[{"Limits":{"old":2}},{"Limits":{"session-7d":8}}]""", System.Text.Encoding.UTF8);
        File.WriteAllText(Path.Combine(directory.FullName, "other.json"), "{}");
        File.WriteAllText(Path.Combine(directory.FullName, "empty.json"), "[]");
        File.WriteAllText(Path.Combine(directory.FullName, "truncated.json"), "[{");
        var labels = SettingsStore.GetKnownLabelsFromHistory(_ => _folder);
        Assert.Equal("session-7d", Assert.Single(labels).Label);
    }

    [Fact]
    public void SettingsLabelIndexRechecksChangedRemovedAndRecoveredFiles()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_folder, "ClaudeUsageWidget", "history"));
        var path = Path.Combine(dir.FullName, "codex.json");
        var settings = new SettingsStore((_, fallback) => fallback, _ => _folder);
        string[] Labels() => settings.GetKnownLabels().Select(l => l.Label).ToArray();
        File.WriteAllText(path, """[{"Limits":{"first":10}}]""");
        Assert.Equal(["first"], Labels());
        Assert.Equal(["first"], Labels());
        File.WriteAllText(path, """[{"Limits":{"other":10}}]""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-10));
        Assert.Equal(["other"], Labels());
        File.WriteAllText(path, "[{");
        Assert.Empty(Labels());
        File.WriteAllText(path, """[{"Limits":{"current":10}}]""");
        Assert.Equal(["current"], Labels());
        File.Delete(path);
        Assert.Empty(Labels());
    }

    [Fact]
    public void SettingsLabelsIdentifyProviderAndQuotaWithoutRawPrefixes()
    {
        Assert.Equal("Antigravity · Claude/GPT 每周", SettingsWindow.DisplayLabel(
            "antigravity-claude-gpt-weekly", "Antigravity / antigravity-claude-gpt-weekly"));
        Assert.Equal("Antigravity · Gemini 5小时", SettingsWindow.DisplayLabel(
            "antigravity-gemini-5h", "antigravity-gemini-5h"));
        Assert.Equal("Codex · 每周", SettingsWindow.DisplayLabel("session-7d", "Codex / session-7d"));
        Assert.Equal("Codex / model-custom", SettingsWindow.DisplayLabel("model-custom", "Codex / model-custom"));
    }

    [Fact]
    public void TransientReadFailureDoesNotDiscardEarlierHistory()
    {
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append("test", Sample(9));
        _clock.Now = _clock.Now.AddMinutes(10);
        var restarted = new UsageHistoryStore(_folder, _clock);
        using (File.Open(FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            restarted.Append("test", Sample(17));
        restarted.Append("test", Sample(17));
        Assert.Equal([9d, 17d], new UsageHistoryStore(_folder, _clock).GetUtilizationHistory("test", "session-7d"));
    }

    [Fact]
    public void NeverReplaceUnreadableHistoryWithOneSample()
    {
        File.WriteAllText(FileName, "[{\"Timestamp\":");
        var original = File.ReadAllBytes(FileName);
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append("test", Sample());
        Assert.Equal(original, File.ReadAllBytes(FileName));
        File.WriteAllText(FileName, "[]");
        store.Append("test", Sample());
        Assert.Single(new UsageHistoryStore(_folder, _clock).GetHistory("test"));
    }

    [Theory]
    [InlineData("antigravity:cli", "codex:new")]
    [InlineData("codex:first", "codex:other")]
    [InlineData("grok:account", "claude:win")]
    [InlineData("claude:first", "claude:other")]
    public void OrphanHistoryDoesNotTransferToAnUnrelatedAccount(string previous, string next)
    {
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append(previous, Sample(77));
        store.MigrateOrphanedHistory(next, [next]);
        Assert.Empty(store.GetHistory(next));
        Assert.Single(store.GetHistory(previous));
    }

    [Fact]
    public void CollapsedSummaryReusesUnaffectedAccountsAndUpdatesAtColorThresholds() => RunSta(() =>
    {
        var (window, accounts, refresh, _) = Taskbar(2);
        var panel = (StackPanel)typeof(MainWindow).GetField("CollapsedAccountsPanel", Flags)!.GetValue(window)!;
        var limit = accounts[0].LastUsage!.Limits[0];
        limit.Utilization = 74.9999;
        refresh();
        var first = panel.Children[0];
        var second = panel.Children[1];
        limit.Utilization = 75.0001;
        refresh();
        Assert.NotSame(first, panel.Children[0]);
        Assert.Same(second, panel.Children[1]);
        var changed = panel.Children[0];
        limit.Utilization = 25;
        refresh();
        Assert.NotSame(changed, panel.Children[0]);
        Assert.Same(second, panel.Children[1]);
    });

    [Fact]
    public void MinuteTickUpdatesExistingCountdownAndTooltipWithoutReplacingItsGroup() => RunSta(() =>
    {
        var (window, accounts, refresh, _) = Taskbar(1);
        var limit = accounts[0].LastUsage!.Limits[0];
        var now = DateTimeOffset.UtcNow;
        limit.ResetsAt = now.AddMinutes(55);
        refresh();
        var panel = (StackPanel)typeof(MainWindow).GetField("CollapsedAccountsPanel", Flags)!.GetValue(window)!;
        var group = (Border)panel.Children[0];
        var gauge = Assert.Single(((Grid)group.Child).Children.OfType<Grid>());
        var details = Assert.Single(gauge.Children.OfType<StackPanel>());
        var tick = typeof(MainWindow).GetMethod("RefreshCollapsedClocks", Flags)!.CreateDelegate<Action<DateTimeOffset>>(window);
        tick(now.AddMinutes(2));
        Assert.Same(group, panel.Children[0]);
        Assert.Equal("剩 53分", ((TextBlock)details.Children[0]).Text);
        Assert.Contains("距离重置 53分", gauge.ToolTip.ToString());
    });

    [Fact]
    public void LeavingFullscreenDropsExpiredCodexDataBeforeTheNextTimerTick() => RunSta(() =>
    {
        var (window, accounts, draw, _) = Taskbar(0);
        var client = new ControlledClient(ServiceType.Codex, Task.FromResult<UsageData?>(null));
        var usage = Sample(100);
        accounts.Add((client, new AccountPanel(ServiceType.Codex), usage));
        draw();
        var enter = typeof(MainWindow).GetMethod("EnterFullscreenMode", Flags)!.CreateDelegate<Action>(window);
        var exit = typeof(MainWindow).GetMethod("ExitFullscreenMode", Flags)!.CreateDelegate<Action>(window);
        enter();
        exit();
        Assert.Empty(accounts[0].LastUsage!.Limits);
        Assert.Single(usage.Limits);
        Assert.Equal(0, client.Requests);
    });

    [Fact]
    public void OnlyUnambiguousLegacyClaudeHistoryCanFollowTheOpaqueKey()
    {
        var store = new UsageHistoryStore(_folder, _clock);
        store.Append("claude:former", Sample(17));
        store.MigrateOrphanedHistory("claude:win", ["claude:win", "claude:wsl"]);
        Assert.Empty(Directory.GetFiles(_folder, "claude_win.json"));
        store.MigrateOrphanedHistory("claude:win", ["claude:win"]);
        Assert.Equal(17, Assert.Single(store.GetHistory("claude:win")).Limits["session-7d"]);
        Assert.Single(store.GetHistory("claude:former"));
    }

    [Fact]
    public void ServiceLogosAreFrozenAndReused() => RunSta(() =>
    {
        foreach (var service in new[] { ServiceType.Codex, ServiceType.Claude, ServiceType.Antigravity, ServiceType.Grok })
        {
            var image = AccountPanel.CreateServiceLogo(service);
            Assert.Same(image, AccountPanel.CreateServiceLogo(service));
            Assert.True(image.IsFrozen);
        }
    });

    [Fact]
    public void EqualSamplesReuseCardsButErrorsChangesAndLoadingDoNotLeaveStaleContent() => RunSta(() =>
    {
        var panel = new AccountPanel(ServiceType.Codex);
        var grid = (Grid)panel.FindName("BarsPanel");
        panel.UpdateBars(Sample());
        var first = grid.Children[0];
        var next = Sample();
        next.ObservedAt = DateTimeOffset.UtcNow.AddHours(-1);
        panel.UpdateBars(next);
        Assert.Same(first, grid.Children[0]);
        Assert.Equal($"更新 {next.ObservedAt.Value.ToLocalTime():HH:mm}", ((TextBlock)panel.FindName("LastUpdatedText")).Text);
        next.Limits[0].Utilization = 42;
        panel.UpdateBars(next);
        Assert.NotSame(first, grid.Children[0]);
        var current = grid.Children[0];
        next.Limits[0].ResetsAt = next.Limits[0].ResetsAt.AddHours(1);
        panel.UpdateBars(next);
        Assert.NotSame(current, grid.Children[0]);
        panel.ShowErrorState("offline");
        panel.UpdateBars(next);
        Assert.Null(((Border)grid.Children[0]).ToolTip);
        panel.ShowLoadingState();
        panel.UpdateBars(next);
        var content = (Grid)((Border)grid.Children[0]).Child;
        Assert.Equal(42, Assert.Single(content.Children.OfType<ProgressBar>()).Value);
    });

    [Fact]
    public void TaskbarWidthTracksVisibleCardsAndModeWithoutRecalculatingLayouts() => RunSta(() =>
    {
        var (window, accounts, refresh, width) = Taskbar(1);
        refresh();
        Assert.Equal(142, width()); // one weekly slot, plus outer padding
        accounts[0].LastUsage!.Limits.Add(new() { Label = "session-5h", Utilization = 40 });
        refresh();
        Assert.Equal(246, width());
        typeof(MainWindow).GetField("_taskbarMode", Flags)!.SetValue(window, false);
        refresh();
        Assert.Equal(106, width());
        accounts[0].Panel.Visibility = Visibility.Collapsed;
        refresh();
        Assert.Equal(52, width());
        accounts[0].Panel.Visibility = Visibility.Visible;
        refresh();
        var before = GC.GetAllocatedBytesForCurrentThread();
        double total = 0;
        for (int i = 0; i < 100; i++) total += width();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10600, total);
        Assert.True(bytes < 1024, $"Repeated width queries allocated {bytes} bytes");
    });

    [Fact]
    public void DelayedAccountDoesNotBlockFastAccountOrOverwriteANewerResult() => RunSta(() =>
    {
        var (window, accounts, _, _) = Taskbar(0);
        using var slots = new SemaphoreSlim(6);
        void Set(string name, object value) => typeof(MainWindow).GetField(name, Flags)!.SetValue(window, value);
        Set("_fetchSlots", slots);
        Set("_fetchRevision", new Dictionary<int, long>());
        Set("_summaryQueued", true); // no native dispatcher window in this fixture
        var slow = new TaskCompletionSource<UsageData?>();
        var time = DateTimeOffset.UtcNow;
        UsageData Data(double used)
        {
            var data = Sample(used);
            data.ObservedAt = time; // same observation, no history or notification side effects
            return data;
        }
        var slowClient = new ControlledClient(ServiceType.Antigravity, slow.Task);
        var fastClient = new ControlledClient(ServiceType.Codex, Task.FromResult<UsageData?>(Data(50)));
        var hidden = new ControlledClient(ServiceType.Kimi, Task.FromResult<UsageData?>(null));
        accounts.Add((slowClient, new AccountPanel(ServiceType.Antigravity), Data(10)));
        accounts.Add((fastClient, new AccountPanel(ServiceType.Codex), Data(20)));
        accounts.Add((hidden, new AccountPanel(ServiceType.Kimi) { Visibility = Visibility.Collapsed }, null));
        var refresh = typeof(MainWindow).GetMethod("RefreshVisibleAccountsAsync", Flags)!.CreateDelegate<Func<Task<int>>>(window);
        var pending = refresh();
        Assert.False(pending.IsCompleted);
        Assert.Equal(50, accounts[1].LastUsage!.Limits[0].Utilization);
        Assert.Equal(0, hidden.Requests);
        slowClient.Result = Task.FromResult<UsageData?>(Data(80));
        Assert.True(refresh().IsCompletedSuccessfully);
        slow.SetResult(Data(30));
        Assert.True(pending.IsCompletedSuccessfully);
        Assert.Equal(80, accounts[0].LastUsage!.Limits[0].Utilization);
    });

    internal sealed class ControlledClient(ServiceType service, Task<UsageData?> result) : IUsageClient
    {
        public ServiceType AccountService => service;
        public string? AccountKey => null;
        public string CredentialPath => "";
        public string? LastError => null;
        public Task<UsageData?> Result { get; set; } = result;
        public int Requests { get; private set; }
        public Task<UsageData?> GetUsageAsync(bool forceRefresh = false) { Requests++; return Result; }
        public void Dispose() { }
    }

    [Fact]
    public void GitDetailsGroupFilesByRepositoryAndOmitAllNamesInPrivateMode() => RunSta(() =>
    {
        var workspace = new GitWorkspace([
            new("widget", GitStatus.Parse("## work\0 M src/one.cs\0?? two.cs\0"), null),
            new("companion", GitStatus.Parse("## main\0 D readme.md\0"), null)
        ]);
        var tile = new GitTile();
        foreach (var hideNames in new[] { false, true })
        {
            tile.Render(2, workspace, hideNames, true);
            Assert.Contains("3 个待提交", tile.ToolTip.ToString());
            var details = tile.CreateDetails();
            var groups = ((StackPanel)details.FindName("Repositories")).Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().ToArray();
            var files = (ItemsControl)details.FindName("Files");
            Assert.Equal(2, groups.Length);
            Assert.Equal(hideNames ? "仓库 1" : "widget", System.Windows.Automation.AutomationProperties.GetName(groups[0]));
            Assert.Equal(hideNames ? 0 : 2, files.Items.Count);
            if (!hideNames)
            {
                var file = Assert.IsType<GitChange>(files.Items[0]);
                Assert.Equal("M 修改", file.Caption);
                Assert.Equal("one.cs", file.FileName);
                Assert.Equal("src", file.DirectoryName);
                groups[1].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal("readme.md", Assert.IsType<GitChange>(Assert.Single(files.Items.Cast<object>())).FileName);
                Assert.False(groups[0].IsChecked);
                Assert.True(groups[1].IsChecked);
                groups[1].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Empty(files.Items);
            }
            else Assert.All(groups, g => Assert.Null(g.ToolTip));
        }
    });

    [Fact]
    public void TaskbarNamesThePinnedRepoAndShowsCombinedTrackingCounts() => RunSta(() =>
    {
        var workspace = new GitWorkspace([
            new("one", GitStatus.Parse("## main...origin/main [ahead 1]\0"), null, "本地组件"),
            new("other", GitStatus.Parse("## main...origin/main [behind 2]\0"), null)
        ]);
        var tile = new GitTile();
        tile.Render(2, workspace, false, true);
        var body = Assert.IsType<StackPanel>(tile.Child);
        var title = Assert.Single(Assert.IsType<DockPanel>(body.Children[0]).Children.OfType<TextBlock>());
        Assert.Equal("本地组件 +1", title.Text);
        Assert.Contains("↑1 ↓2", Assert.IsType<TextBlock>(body.Children[1]).Text);
        tile.Render(2, workspace, true, true);
        Assert.DoesNotContain("本地组件", title.Text);
        Assert.DoesNotContain("other", tile.ToolTip.ToString());
    });

    [Fact]
    public void GitPopupIsCenteredWithGapAndCanFlipBelow()
    {
        var placements = GitTile.PlaceDetails(new Size(460, 440), new Size(114, 46), new Point());
        Assert.Equal(2, placements.Length);
        Assert.Equal(57, placements[0].Point.X + 230);
        Assert.True(placements[0].Point.Y + 440 < 0);
        Assert.True(placements[1].Point.Y > 46);
        Assert.All(placements, p => Assert.Equal(System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal, p.PrimaryAxis));
    }

    [Fact]
    public void GitTileShowsCountsInBothModesAndHidesNamesInPrivateMode() => RunSta(() =>
    {
        var tile = new GitTile();
        var status = GitStatus.Parse("## feature/test\0 M tracked\0?? new\0");
        var workspace = new GitWorkspace([new("sample-repo", status, null)]);
        foreach (var compact in new[] { false, true })
        {
            tile.Width = compact ? 114 : 166;
            tile.Height = compact ? 46 : 88;
            tile.Render(1, workspace, false, compact);
            tile.Measure(new Size(tile.Width, tile.Height));
            tile.Arrange(new Rect(0, 0, tile.Width, tile.Height));
            Assert.Contains("feature/test", tile.ToolTip.ToString());
            Assert.Contains("2 个待提交", tile.ToolTip.ToString());
            Assert.True(tile.Child.DesiredSize.Height <= tile.Height);
            tile.Render(1, workspace, true, compact);
            Assert.DoesNotContain("feature/test", tile.ToolTip.ToString());
            Assert.DoesNotContain("sample-repo", tile.ToolTip.ToString());
            tile.Render(1, new GitWorkspace([new("sample-repo", null, "检查超时")]), false, compact);
            Assert.DoesNotContain("工作区干净", tile.ToolTip.ToString());
            tile.Render(0, null, false, compact);
            Assert.Equal(Visibility.Collapsed, tile.Visibility);
        }
    });

    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    // Match QuotaRefreshDisplayTests: no native window, credential loading or timers.
    internal static (MainWindow Window, List<(IUsageClient Client, AccountPanel Panel, UsageData? LastUsage)> Accounts,
        Action Refresh, Func<double> Width) Taskbar(int count)
    {
        var window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        var accounts = new List<(IUsageClient, AccountPanel, UsageData?)>();
        for (int i = 0; i < count; i++)
            accounts.Add((new Client(), new AccountPanel(ServiceType.Codex), Sample()));
        void Set(string name, object value) => typeof(MainWindow).GetField(name, Flags)!.SetValue(window, value);
        Set("_accounts", accounts);
        Set("_taskbarMode", true);
        Set("_collapsedSpinners", new List<TextBlock>());
        Set("CollapsedAccountsPanel", new StackPanel());
        return (window, accounts,
            typeof(MainWindow).GetMethod("UpdateFloatingSummary", Flags)!.CreateDelegate<Action>(window),
            typeof(MainWindow).GetMethod("CalculateCollapsedWidth", Flags)!.CreateDelegate<Func<double>>(window));
    }

    private sealed class Client : IUsageClient
    {
        public ServiceType AccountService => ServiceType.Codex;
        public string AccountKey { get; } = Guid.NewGuid().ToString("N");
        public string CredentialPath => "";
        public string? LastError => null;
        public Task<UsageData?> GetUsageAsync(bool forceRefresh = false) => throw new NotSupportedException();
        public void Dispose() { }
    }

    internal static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
