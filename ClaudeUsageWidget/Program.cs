using System.Runtime.InteropServices;
using System.Windows;

namespace ClaudeUsageWidgetProvider;

internal class App : Application
{
    private SingleInstanceGuard? _instanceGuard;
    private MainWindow? _widgetWindow;

    [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string appId);

    [STAThread]
    static void Main(string[] args)
    {
        WriteCrashLog("started");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrashLog("[AppDomain] " + e.ExceptionObject?.GetType().Name);

        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("[UnobservedTask] " + e.Exception?.GetType().Name);
            e.SetObserved();
        };

        var app = new App();
        app.DispatcherUnhandledException += (_, e) =>
        {
            WriteCrashLog("[Dispatcher] " + e.Exception?.GetType().Name);
            e.Handled = true;
        };
        app.Run();
    }

    internal static void WriteCrashLog(string? message)
    {
        try
        {
            var exePath = Environment.ProcessPath ?? "";
            var logPath = Path.ChangeExtension(exePath, ".log");
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]{Environment.NewLine}{message}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try { SetCurrentProcessExplicitAppUserModelId("ClaudeUsageWidget"); } catch { }
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Classes\AppUserModelId\ClaudeUsageWidget");
            key.SetValue("DisplayName", "Claude Usage Widget");
        }
        catch { }

        _instanceGuard = SingleInstanceGuard.TryAcquire(
            "Local\\ClaudeUsageWidget",
            () =>
            {
                // Druhé spuštění (dvojklik na exe) — probudit okno první instance.
                var window = _widgetWindow;
                if (window != null)
                    window.Dispatcher.BeginInvoke(window.ReactivateFromExternal);
            });
        if (_instanceGuard == null)
        {
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Ui.SetEnglish(Ui.UseEnglish(SettingsStore.Instance.UiLanguage, System.Globalization.CultureInfo.CurrentUICulture));
        Ui.Changed += SettingsStore.Instance.SaveLanguage;

        // Migrate history from %AppData% to %ProgramData% (persists across reinstalls)
        UsageHistoryStore.Instance.MigrateFromAppData();

        var clients = new List<IUsageClient>();
        Exit += (_, _) =>
        {
            foreach (var client in clients)
                client.Dispose();
        };

        // Okno UKÁZAT IHNED — bez Claude účtů. Credential loading volá wsl.exe (1-5s cold start),
        // synchronní načtení by zdrželo zobrazení widgetu o několik sekund.
        var primaryWindow = new MainWindow([]);
        _widgetWindow = primaryWindow;
        MainWindow = primaryWindow;
        primaryWindow.Show();

        // Asynchronní načtení credentials → push do všech oken.
        // Jednotlivé store loady běží paralelně — wsl.exe cold start (1-5s) by jinak
        // serializoval Kimi/Grok/Antigravity za Claudiem.
        _ = ObserveUsageLoadSafelyAsync(Task.Run(async () =>
        {
            var loadStopwatch = System.Diagnostics.Stopwatch.StartNew();

            var claudeStoreTask = Task.Run(() =>
            {
                try
                {
                    return (List<AccountInfo>?)CredentialStore.LoadAllAccounts();
                }
                catch (Exception ex)
                {
                    WriteCrashLog("LoadAllAccounts FAILED: " + ex.GetType().Name);
                    return (List<AccountInfo>?)[];
                }
            });

            var kimiStoreTask = Task.Run(async () =>
            {
                try
                {
                    var kimiStore = new KimiCredentialStore();
                    var credentials = await kimiStore.LoadAllAsync().ConfigureAwait(false);
                    return (Store: (KimiCredentialStore?)kimiStore, Credentials: credentials);
                }
                catch
                {
                    WriteCrashLog("Kimi credential loading failed; continuing without Kimi accounts.");
                    return (Store: (KimiCredentialStore?)null, Credentials: (IReadOnlyList<KimiCredential>)[]);
                }
            });

            var grokStoreTask = Task.Run(async () =>
            {
                try
                {
                    var grokStore = new GrokCredentialStore();
                    var credentials = await grokStore.LoadAllAsync().ConfigureAwait(false);
                    return (Store: (GrokCredentialStore?)grokStore, Credentials: credentials);
                }
                catch
                {
                    WriteCrashLog("Grok credential loading failed; continuing without Grok accounts.");
                    return (Store: (GrokCredentialStore?)null, Credentials: (IReadOnlyList<GrokCredential>)[]);
                }
            });

            var antigravityStoreTask = Task.Run(async () =>
            {
                try
                {
                    if (await AntigravityCliClient.IsSupportedAsync().ConfigureAwait(false))
                        return (Cli: true, Store: (AntigravityCredentialStore?)null, Credential: (AntigravityCredential?)null);
                    var store = new AntigravityCredentialStore();
                    var credential = await store.LoadAsync().ConfigureAwait(false);
                    return (Cli: false, Store: (AntigravityCredentialStore?)store, Credential: credential);
                }
                catch
                {
                    WriteCrashLog("Antigravity credential loading failed; continuing without Antigravity accounts.");
                    return (Cli: false, Store: (AntigravityCredentialStore?)null, Credential: (AntigravityCredential?)null);
                }
            });

            await Task.WhenAll(claudeStoreTask, kimiStoreTask, grokStoreTask, antigravityStoreTask)
                .ConfigureAwait(false);

            List<AccountInfo> accounts = claudeStoreTask.Result ?? [];
            var loadedKimiStore = kimiStoreTask.Result.Store;
            var loadedGrokStore = grokStoreTask.Result.Store;
            var loadedAntigravityStore = antigravityStoreTask.Result.Store;
            var kimiCredentials = kimiStoreTask.Result.Credentials;
            var grokCredentials = grokStoreTask.Result.Credentials;
            var antigravityCredential = antigravityStoreTask.Result.Credential;

            WriteCrashLog($"Kimi credentials loaded: {kimiCredentials.Count} account(s)");
            WriteCrashLog($"Grok credentials loaded: {grokCredentials.Count} account(s)");
            WriteCrashLog(antigravityStoreTask.Result.Cli ? "Antigravity quota source: agy usage" :
                $"Antigravity credentials loaded: {(antigravityCredential is null ? 0 : 1)} account(s)");
            WriteCrashLog($"LoadAllAccounts: {accounts.Count} accounts");
            Perf.Log($"credential stores loaded in {loadStopwatch.ElapsedMilliseconds} ms");

            if (accounts.Count == 0)
                accounts.Add(new AccountInfo(ServiceType.Claude, new OAuthCredential(), "no-credentials"));

            var attachTask = await Dispatcher.InvokeAsync(() =>
            {
                foreach (var account in accounts)
                {
                    AddUsageClientSafely(
                        clients,
                        account.Service,
                        () => new ClaudeApiClient(account));
                }

                if (loadedKimiStore is { } kimiStore)
                {
                    foreach (var credential in kimiCredentials)
                    {
                        AddUsageClientSafely(
                            clients,
                            ServiceType.Kimi,
                            () => new KimiApiClient(credential, kimiStore));
                    }
                }

                // Migrate orphaned history (po načtení účtů)
                var activeKeys = clients.Select(c => c.AccountKey).OfType<string>().ToList();
                foreach (var client in clients)
                    if (client.AccountKey != null)
                        UsageHistoryStore.Instance.MigrateOrphanedHistory(client.AccountKey, activeKeys);

                if (loadedGrokStore is { } grokStore)
                {
                    foreach (var credential in grokCredentials)
                    {
                        AddUsageClientSafely(
                            clients,
                            ServiceType.Grok,
                            () => new GrokApiClient(credential, grokStore));
                    }
                }

                if (antigravityStoreTask.Result.Cli)
                {
                    AddUsageClientSafely(clients, ServiceType.Antigravity, () => new AntigravityCliClient());
                }
                else if (loadedAntigravityStore is { } antigravityStore &&
                    antigravityCredential is { } antigravityCredentialToAttach)
                {
                    AddUsageClientSafely(
                        clients,
                        ServiceType.Antigravity,
                        () => new AntigravityApiClient(antigravityCredentialToAttach, antigravityStore));
                }

                return AttachUsageClientsSafelyAsync(primaryWindow, clients);
            });
            await attachTask;
        }));
    }

    private static void AddUsageClientSafely(
        List<IUsageClient> clients,
        ServiceType service,
        Func<IUsageClient> createClient)
    {
        try
        {
            clients.Add(createClient());
        }
        catch
        {
            WriteCrashLog($"Usage client setup failed for {service}; continuing.");
        }
    }

    private static async Task AttachUsageClientsSafelyAsync(
        MainWindow primaryWindow,
        List<IUsageClient> clients)
    {
        try
        {
            await primaryWindow.AddAccountsAsync(clients);
        }
        catch (Exception exception)
        {
            WriteCrashLog("Usage clients could not be attached to a window: " + exception.GetType().Name);
        }
    }

    private static async Task ObserveUsageLoadSafelyAsync(Task loadTask)
    {
        try
        {
            await loadTask.ConfigureAwait(false);
        }
        catch
        {
            WriteCrashLog("Usage account loading failed; continuing.");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceGuard?.Dispose();
        base.OnExit(e);
    }
}

internal static class TimeFormatter
{
    internal static string FormatResetTime(DateTimeOffset resetTime)
    {
        var remaining = resetTime - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return "now";
        if (remaining.TotalHours >= 1)
            return $"in {(int)remaining.TotalHours}h {remaining.Minutes}m";
        return $"in {remaining.Minutes}m";
    }
}
