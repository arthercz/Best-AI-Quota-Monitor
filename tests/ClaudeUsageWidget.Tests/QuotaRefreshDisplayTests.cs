using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class QuotaRefreshDisplayTests
{
    [Fact]
    public void CachedAndFailedResultsDoNotAdvanceTimestampOrAppendHistory()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyDisplay(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifyDisplay()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var panel = new AccountPanel(ServiceType.Codex);
        var observed = DateTimeOffset.UtcNow.AddMinutes(-20);
        var usage = new UsageData
        {
            ObservedAt = observed,
            Limits = [new RateLimitEntry { Label = "session-7d", Utilization = 6, ResetsAt = observed.AddDays(5) }]
        };
        var client = new Client();
        var accounts = new List<(IUsageClient Client, AccountPanel Panel, UsageData? LastUsage)>
        { (client, panel, usage) };
        // As in the quota visibility tests, avoid starting native windows/timers.
        // Leave historyStore null: touching it for a cache/failure fails this test.
        var window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("_accounts", flags)!.SetValue(window, accounts);
        var apply = typeof(MainWindow).GetMethod("ApplyAccountUsageResult", flags)!;
        var signature = typeof(MainWindow).GetMethod("BuildFloatingSummarySignature", flags)!;
        var sharedError = typeof(MainWindow).GetMethod("GetAccountError", BindingFlags.Static | BindingFlags.NonPublic)!;
        var errors = (Dictionary<string, string?>)typeof(MainWindow)
            .GetField("SharedErrors", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var shared = (Dictionary<string, UsageData>)typeof(MainWindow)
            .GetField("SharedUsage", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        try
        {
            apply.Invoke(window, [0, usage]);
            var text = (TextBlock)panel.FindName("LastUpdatedText");
            Assert.Equal($"更新 {observed.ToLocalTime():HH:mm}", text.Text);
            var before = signature.Invoke(window, null);
            client.LastError = "offline";
            apply.Invoke(window, [0, usage]);
            Assert.Contains("刷新失败", text.Text);
            Assert.Contains(observed.ToLocalTime().ToString("HH:mm"), text.Text);
            Assert.Same(usage, accounts[0].LastUsage);
            Assert.Equal(observed, usage.ObservedAt);
            Assert.NotEqual(before, signature.Invoke(window, null));
            Assert.Equal("offline", sharedError.Invoke(null, [new Client { AccountKey = client.AccountKey }]));
            client.LastError = null;
            apply.Invoke(window, [0, usage]);
            Assert.Equal($"更新 {observed.ToLocalTime():HH:mm}", text.Text);
            Assert.Null(sharedError.Invoke(null, [client]));
        }
        finally
        {
            errors.Remove(client.AccountKey);
            shared.Remove(client.AccountKey);
        }
    }

    private sealed class Client : IUsageClient
    {
        public ServiceType AccountService => ServiceType.Codex;
        public string AccountKey { get; init; } = "quota-ui-" + Guid.NewGuid().ToString("N");
        public string CredentialPath => "";
        public string? LastError { get; set; }
        public Task<UsageData?> GetUsageAsync(bool forceRefresh = false) => Task.FromResult<UsageData?>(null);
        public void Dispose() { }
    }
}
