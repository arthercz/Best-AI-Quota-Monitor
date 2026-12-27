using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class KimiUiContractTests
{
    [Theory]
    [InlineData("kimi-5h", "5小时", false)]
    [InlineData("kimi-weekly", "每周", true)]
    public void UsageFormat_RecognizesKimiWindows(string label, string text, bool weekly)
    {
        Assert.True(UsageFormat.IsPrimaryWindow(label));
        Assert.Equal(text, UsageFormat.WindowLabelZh(label));
        Assert.Equal(weekly, UsageFormat.IsWeekly(label));
    }

    [Fact]
    public void HistoryChart_UsesFourteenDaysForKimiWeekly()
    {
        Assert.Equal(14d * 24d, HistoryChart.GetDefaultHours("kimi-weekly"));
    }

    [Fact]
    public void StartupDiagnosticsOmitAccountLabelsAndExceptionDetails()
    {
        var lines = ReadSource("ClaudeUsageWidget", "Program.cs").Split('\n')
            .Where(line => line.Contains("WriteCrashLog(")).ToArray();
        Assert.Contains(lines, line => line.Contains("LoadAllAccounts:"));
        foreach (var line in lines)
        {
            Assert.DoesNotContain(".Label", line);
            Assert.DoesNotContain(".ToString()", line);
            Assert.DoesNotContain(".Message", line);
            Assert.DoesNotContain("+ ex);", line);
            Assert.DoesNotContain("+ exception);", line);
        }
    }

    [Fact]
    public void Program_LoadsKimiCredentialsAndBuildsClientsAfterClaudeClients()
    {
        var source = ReadSource("ClaudeUsageWidget", "Program.cs");

        Assert.Contains("var clients = new List<IUsageClient>();", source);
        Assert.Equal(1, CountOccurrences(source, "new KimiCredentialStore()"));
        Assert.Contains("await kimiStore.LoadAllAsync()", source);
        Assert.Contains("new KimiApiClient(credential, kimiStore)", source);

        var claudeClientIndex = source.IndexOf("foreach (var account in accounts)", StringComparison.Ordinal);
        var kimiClientIndex = source.IndexOf(
            "foreach (var credential in kimiCredentials)",
            StringComparison.Ordinal);
        Assert.True(claudeClientIndex >= 0);
        Assert.True(kimiClientIndex > claudeClientIndex);
        Assert.DoesNotContain("accounts.Select(a => new ClaudeApiClient(a))", source);
        Assert.DoesNotContain(
            "kimiCredentials.Select(c => new KimiApiClient(c, kimiStore))",
            source);

        Assert.DoesNotContain("AccessToken", source);
        Assert.DoesNotContain("RefreshToken", source);
    }

    [Fact]
    public void Program_IsolatesKimiFailuresWithSafeFixedLogs()
    {
        var source = ReadSource("ClaudeUsageWidget", "Program.cs");

        Assert.Contains("Kimi credentials loaded: {kimiCredentials.Count} account(s)", source);
        Assert.Contains(
            "Kimi credential loading failed; continuing without Kimi accounts.",
            source);
        Assert.Contains(
            "Usage client setup failed for {service}; continuing.",
            source);
    }

    [Fact]
    public void Program_ConstructsEveryAccountInsideAnIndependentSafeBoundary()
    {
        var source = ReadSource("ClaudeUsageWidget", "Program.cs");
        var dispatcherAssembly = Slice(
            source,
            "await Dispatcher.InvokeAsync",
            "// Migrate orphaned history");
        var safeFactory = Slice(
            source,
            "private static void AddUsageClientSafely",
            "private static async Task AttachUsageClientsSafelyAsync");

        AssertAppearsBefore(
            dispatcherAssembly,
            "foreach (var account in accounts)",
            "foreach (var credential in kimiCredentials)");
        Assert.Contains("() => new ClaudeApiClient(account)", dispatcherAssembly);
        Assert.Contains("() => new KimiApiClient(credential, kimiStore)", dispatcherAssembly);
        Assert.Equal(2, CountOccurrences(dispatcherAssembly, "AddUsageClientSafely("));
        Assert.DoesNotContain("clients.AddRange(", dispatcherAssembly);

        Assert.Contains("try", safeFactory);
        Assert.Contains("clients.Add(createClient());", safeFactory);
        Assert.Contains("catch", safeFactory);
        Assert.Contains(
            """WriteCrashLog($"Usage client setup failed for {service}; continuing.")""",
            safeFactory);
        AssertAppearsBefore(
            source,
            "foreach (var credential in kimiCredentials)",
            "return AttachUsageClientsSafelyAsync(");
    }

    [Fact]
    public void Program_OwnsOneClientListAndItsDisposal()
    {
        var program = ReadSource("ClaudeUsageWidget", "Program.cs");
        var mainWindow = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains("AttachUsageClientsSafelyAsync(", program);
        Assert.DoesNotContain("_ = primaryWindow.AddAccountsAsync", program);
        Assert.DoesNotContain("_ = sw.AddAccountsAsync", program);
        Assert.Equal(1, CountOccurrences(program, "new KimiApiClient("));
        Assert.Contains("foreach (var client in clients)", program);
        Assert.Equal(1, CountOccurrences(program, "client.Dispose();"));
        Assert.DoesNotContain("client.Dispose();", mainWindow);
    }

    [Fact]
    public void Program_AwaitsWindowAttachmentAndObservesTheBackgroundLoad()
    {
        var source = ReadSource("ClaudeUsageWidget", "Program.cs");
        var attachHelper = Slice(
            source,
            "private static async Task AttachUsageClientsSafelyAsync",
            "private static async Task ObserveUsageLoadSafelyAsync");
        var loadObserver = Slice(
            source,
            "private static async Task ObserveUsageLoadSafelyAsync",
            "protected override void OnExit");

        Assert.Contains("await primaryWindow.AddAccountsAsync(clients);", attachHelper);
        Assert.DoesNotContain("secondaryWindow", attachHelper);
        Assert.True(CountOccurrences(attachHelper, "catch") >= 1);
        Assert.Contains(
            "Usage clients could not be attached to a window: ",
            attachHelper);
        Assert.Contains("catch (Exception exception)", attachHelper);
        Assert.Contains("+ exception", attachHelper);

        Assert.Contains("_ = ObserveUsageLoadSafelyAsync(Task.Run(async () =>", source);
        Assert.Contains("var attachTask = await Dispatcher.InvokeAsync(() =>", source);
        Assert.Contains("return AttachUsageClientsSafelyAsync(", source);
        Assert.Contains("await attachTask;", source);
        Assert.DoesNotContain("Dispatcher.InvokeAsync(async", source);
        Assert.Contains("await loadTask.ConfigureAwait(false);", loadObserver);
        Assert.Contains("catch", loadObserver);
        Assert.Contains("Usage account loading failed; continuing.", loadObserver);
    }

    [Fact]
    public void MainWindow_UsesUsageClientInterfaceForQuotaAccounts()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains(
            "List<(IUsageClient Client, AccountPanel Panel, UsageData? LastUsage)>",
            source);
        Assert.Contains("MainWindow(List<IUsageClient> clients", source);
        Assert.Contains("AppendAccountPanel(IUsageClient client)", source);
        Assert.Contains("AddAccountsAsync(List<IUsageClient> clients)", source);
        Assert.DoesNotContain("List<(ClaudeApiClient Client, AccountPanel Panel", source);
        Assert.DoesNotContain("AppendAccountPanel(ClaudeApiClient client)", source);
        Assert.DoesNotContain("AddAccountsAsync(List<ClaudeApiClient> clients)", source);
    }

    [Fact]
    public void MainWindow_UsesKimiVisibilityAndWidthSettings()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains("ServiceType.Kimi => settings.ShowKimi", source);
        Assert.Contains("ServiceType.Kimi => settings.KimiWidth", source);
        Assert.Contains("public bool ShowKimi { get; set; } = true;", settings);
        Assert.Contains(
            "public double KimiWidth { get; set; } = DefaultUsageTileWidth;",
            settings);
    }

    [Fact]
    public void MainWindow_HiddenKimiAndClaudeSkipUsageFetch()
    {
        var method = typeof(MainWindow).GetMethod(
            "ShouldFetchUsage",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: [typeof(ServiceType), typeof(bool)],
            modifiers: null);

        Assert.NotNull(method);
        Assert.False((bool)method!.Invoke(null, [ServiceType.Kimi, false])!);
        Assert.True((bool)method.Invoke(null, [ServiceType.Kimi, true])!);
        Assert.False((bool)method.Invoke(null, [ServiceType.Claude, false])!);
    }

    [Fact]
    public void MainWindow_InitialAppendPathChecksKimiVisibilityBeforeHttp()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var constructor = Slice(
            source,
            "internal MainWindow(List<IUsageClient> clients",
            "private void StartSpinnerTimer");
        Assert.Contains("await RefreshVisibleAccountsAsync();", constructor);
        AssertVisibilityBeforeBatchFetch(source);
    }

    [Fact]
    public void MainWindow_DelayedAddChecksVisibilityAndSecondaryBeforeHttp()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var addAccounts = Slice(
            source,
            "internal async Task AddAccountsAsync",
            "private void StopSpinner");
        var secondaryGuard = addAccounts.IndexOf("if (!_isPrimary)", StringComparison.Ordinal);
        var firstFetch = addAccounts.IndexOf("await RefreshVisibleAccountsAsync();", StringComparison.Ordinal);

        Assert.True(secondaryGuard >= 0);
        Assert.True(firstFetch > secondaryGuard);
        Assert.Contains("return;", addAccounts[secondaryGuard..firstFetch]);
        AssertVisibilityBeforeBatchFetch(source);
    }

    [Fact]
    public void MainWindow_PeriodicRefreshChecksKimiVisibilityBeforeHttp()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var refresh = Slice(
            source,
            "private async Task RefreshUsageAsync()",
            "private async Task RecoverMissingClaudeAccountAsync()");

        Assert.Contains("await RefreshVisibleAccountsAsync();", refresh);
        AssertVisibilityBeforeBatchFetch(source);
    }

    private static void AssertVisibilityBeforeBatchFetch(string source)
    {
        var batch = Slice(source, "private async Task<int> RefreshVisibleAccountsAsync()", "private void StopSpinner");
        AssertAppearsBefore(batch,
            "if (!ShouldFetchUsage(client.AccountService, panel.Visibility == Visibility.Visible)) continue;",
            "tasks.Add(FetchAccountAsync(i, client, false))");
        AssertAppearsBefore(batch, "if (!Current()) return;", "await client.GetUsageAsync(forceRefresh)");
    }

    [Fact]
    public void MainWindow_ForceRefreshChecksKimiVisibilityBeforeHttp()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var forceRefresh = Slice(
            source,
            "private async Task ForceRefreshAccount(int index)",
            "private void OnRightClick");

        AssertAppearsBefore(
            forceRefresh,
            "if (!ShouldFetchUsage(client.AccountService)) return;",
            "await FetchAccountAsync(index, client, true)");
        AssertVisibilityBeforeBatchFetch(source);
    }

    [Fact]
    public void MainWindow_ShowTransitionPolicyFetchesPrimaryKimiWithOrWithoutCache()
    {
        var method = typeof(MainWindow).GetMethod(
            "ShouldFetchWhenShown",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        Assert.True((bool)method!.Invoke(
            null,
            [true, ServiceType.Kimi, false, true, false])!);
        Assert.False((bool)method.Invoke(
            null,
            [false, ServiceType.Kimi, false, true, false])!);
        Assert.True((bool)method.Invoke(
            null,
            [true, ServiceType.Kimi, false, true, true])!);
        Assert.False((bool)method.Invoke(
            null,
            [true, ServiceType.Kimi, true, true, false])!);
        Assert.True((bool)method.Invoke(
            null,
            [true, ServiceType.Claude, false, true, false])!);
    }

    [Fact]
    public void MainWindow_VisibilityChangeQueuesOneObservedFetchAndRedrawsCache()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var visibility = Slice(
            source,
            "private void OnVisibilityChanged()",
            "private void OnIncognitoChanged()");
        var queue = Slice(
            source,
            "private void QueueForceRefreshAccount(int index)",
            "private async Task ForceRefreshVisibleAccountAsync(int index)");
        var observedFetch = Slice(
            source,
            "private async Task ForceRefreshVisibleAccountAsync(int index)",
            "private void OnIncognitoChanged()");

        AssertAppearsBefore(visibility, "accountWasVisible", "ApplyTileVisibility();");
        Assert.Contains("ShouldFetchWhenShown(", visibility);
        Assert.Contains("QueueForceRefreshAccount(i);", visibility);
        Assert.Contains("panel.UpdateBars(lastUsage);", visibility);
        AssertAppearsBefore(
            visibility,
            "panel.UpdateBars(lastUsage);",
            "QueueForceRefreshAccount(i);");

        Assert.Contains("_visibilityRefreshInFlight.Add(index)", queue);
        Assert.Contains("_ = ForceRefreshVisibleAccountAsync(index);", queue);
        Assert.Contains("try", observedFetch);
        Assert.Contains("await ForceRefreshAccount(index);", observedFetch);
        Assert.Contains("catch", observedFetch);
        Assert.Contains("finally", observedFetch);
        Assert.Contains("_visibilityRefreshInFlight.Remove(index);", observedFetch);
    }

    [Fact]
    public void LinuxDaemon_DoesNotAssembleKimi()
    {
        var source = ReadSource("src", "ClaudeUsageWidget.LinuxDaemon", "Program.cs");

        Assert.DoesNotContain("KimiCredentialStore", source);
        Assert.DoesNotContain("KimiApiClient", source);
        Assert.DoesNotContain("ServiceType.Kimi", source);
    }

    [Fact]
    public void SettingsAndPanel_ContainCompleteKimiControlsAndLogo()
    {
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");
        var xaml = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml");
        var window = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml.cs");
        var panel = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("public bool ShowKimi { get; set; } = true;", settings);
        Assert.Contains("public double KimiWidth { get; set; } = DefaultUsageTileWidth;", settings);
        Assert.Contains("x:Name=\"ShowKimiCheck\"", xaml);
        Assert.Contains("x:Name=\"KimiWidthBox\"", xaml);
        AssertAppearsBefore(xaml, "x:Name=\"CodexWidthBox\"", "x:Name=\"KimiWidthBox\"");
        AssertAppearsBefore(xaml, "x:Name=\"KimiWidthBox\"", "x:Name=\"GrokWidthBox\"");

        Assert.Contains("ShowKimiCheck.IsChecked = settings.ShowKimi;", window);
        Assert.Contains("KimiWidthBox.Text = settings.KimiWidth.ToString", window);
        Assert.Contains("KimiWidthBox.TextChanged += (_, _) => SaveVisibility();", window);
        Assert.Contains("ShowKimiCheck.Checked += (_, _) => SaveVisibility();", window);
        Assert.Contains("ShowKimiCheck.Unchecked += (_, _) => SaveVisibility();", window);
        Assert.Contains("settings.ShowKimi = ShowKimiCheck.IsChecked == true;", window);
        Assert.Contains(
            "settings.KimiWidth = ParseWidthOrDefault(KimiWidthBox.Text, settings.KimiWidth);",
            window);

        Assert.Contains("ServiceType.Kimi => LoadPng(\"kimi-logo.png\")", panel);
        Assert.DoesNotContain("KimiLogoPath", panel);
        Assert.DoesNotContain("Color.FromRgb(0x4D, 0x8D, 0xFF)", panel);
    }

    [Theory]
    [InlineData((int)ServiceType.Claude, "Claude")]
    [InlineData((int)ServiceType.Codex, "Codex")]
    [InlineData((int)ServiceType.Kimi, "Kimi")]
    [InlineData((int)ServiceType.Toggl, "Toggl")]
    [InlineData((int)ServiceType.Jira, "Jira")]
    public void SettingsLabels_KnowEveryService(int serviceValue, string expected)
    {
        Assert.Equal(expected, SettingsStore.ServiceDisplayName((ServiceType)serviceValue));
    }

    [Fact]
    public void SettingsStore_PersistsKimiRegistryKeys()
    {
        var source = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains(
            "key.SetValue(\"ShowKimi\", ShowKimi ? 1 : 0, RegistryValueKind.DWord);",
            source);
        Assert.Contains("key.SetValue(\"KimiWidth\", KimiWidth.ToString", source);
    }

    [Fact]
    public void SettingsRuntimeLabels_UseKimiDisplayName()
    {
        var settings = new SettingsStore((_, fallback) => fallback);

        settings.RegisterKnownLabels(
            ServiceType.Kimi,
            new UsageData
            {
                Limits = [new RateLimitEntry { Label = "kimi-runtime-contract" }]
            });

        Assert.Contains(settings.GetKnownLabels(), item =>
            item.Label == "kimi-runtime-contract" &&
            item.Display == "Kimi / kimi-runtime-contract");
    }

    [Fact]
    public void AccountPanel_BundlesExactOfficialKimiWebsiteIcon()
    {
        var assetPath = RepositoryPath("ClaudeUsageWidget", "Assets", "kimi-logo.png");

        Assert.True(File.Exists(assetPath));
        var bytes = File.ReadAllBytes(assetPath);
        Assert.Equal(
            "4ba96a6bd822227312f89ef65c383a5c77b699c18f36108926b55c5777369ae8",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                .ToLowerInvariant());

        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
            new Uri(assetPath),
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = Assert.Single(decoder.Frames);
        Assert.Equal(112, frame.PixelWidth);
        Assert.Equal(112, frame.PixelHeight);
        Assert.True(frame.Format.BitsPerPixel >= 32);
    }

    [Fact]
    public void SettingsHistory_ReadsKimiLabelsFromCurrentAndLegacyDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kimi-settings-history-{Guid.NewGuid():N}");
        var currentRoot = Path.Combine(root, "common");
        var legacyRoot = Path.Combine(root, "legacy");
        var currentHistory = Path.Combine(currentRoot, "ClaudeUsageWidget", "history");
        var legacyHistory = Path.Combine(legacyRoot, "ClaudeUsageWidget", "history");

        try
        {
            Directory.CreateDirectory(currentHistory);
            Directory.CreateDirectory(legacyHistory);
            File.WriteAllText(
                Path.Combine(currentHistory, "kimi_current.json"),
                """[{"Timestamp":"2026-08-19T00:00:00Z","Limits":{"kimi-weekly":12}}]""");
            File.WriteAllText(
                Path.Combine(legacyHistory, "kimi_legacy.json"),
                """[{"Timestamp":"2026-08-18T00:00:00Z","Limits":{"kimi-5h":34}}]""");

            var requestedFolders = new List<Environment.SpecialFolder>();
            string ResolveFolder(Environment.SpecialFolder folder)
            {
                requestedFolders.Add(folder);
                return folder == Environment.SpecialFolder.CommonApplicationData
                    ? currentRoot
                    : legacyRoot;
            }

            var labels = SettingsStore.GetKnownLabelsFromHistory(ResolveFolder);

            Assert.Equal(
                [Environment.SpecialFolder.CommonApplicationData,
                    Environment.SpecialFolder.ApplicationData],
                requestedFolders);
            Assert.Contains(labels, item =>
                item.Label == "kimi-weekly" && item.Display == "Kimi / kimi-weekly");
            Assert.Contains(labels, item =>
                item.Label == "kimi-5h" && item.Display == "Kimi / kimi-5h");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SettingsHistory_SkipsNullRecordsAndNullLimitsWithoutHidingValidKimi()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kimi-settings-damaged-{Guid.NewGuid():N}");
        var currentRoot = Path.Combine(root, "common");
        var legacyRoot = Path.Combine(root, "legacy");
        var currentHistory = Path.Combine(currentRoot, "ClaudeUsageWidget", "history");
        var legacyHistory = Path.Combine(legacyRoot, "ClaudeUsageWidget", "history");

        try
        {
            Directory.CreateDirectory(currentHistory);
            Directory.CreateDirectory(legacyHistory);
            File.WriteAllText(Path.Combine(currentHistory, "kimi_null_record.json"), "[null]");
            File.WriteAllText(
                Path.Combine(legacyHistory, "kimi_null_limits.json"),
                """[{"Timestamp":"2026-08-18T00:00:00Z","Limits":null}]""");
            File.WriteAllText(
                Path.Combine(currentHistory, "kimi_valid.json"),
                """[{"Timestamp":"2026-08-19T00:00:00Z","Limits":{"kimi-5h":45}}]""");

            string ResolveFolder(Environment.SpecialFolder folder) =>
                folder == Environment.SpecialFolder.CommonApplicationData
                    ? currentRoot
                    : legacyRoot;

            IReadOnlyList<(string Label, string Display)> labels = [];
            var exception = Record.Exception(() =>
            {
                labels = SettingsStore.GetKnownLabelsFromHistory(ResolveFolder);
            });

            Assert.Null(exception);
            Assert.Contains(labels, item =>
                item.Label == "kimi-5h" && item.Display == "Kimi / kimi-5h");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("50", 50d)]
    [InlineData("600", 600d)]
    [InlineData("49", SettingsStore.DefaultUsageTileWidth)]
    [InlineData("601", SettingsStore.DefaultUsageTileWidth)]
    [InlineData("not-a-width", SettingsStore.DefaultUsageTileWidth)]
    public void SettingsRegistry_KimiWidthUsesExistingSafeBounds(
        string rawWidth,
        double expectedWidth)
    {
        var values = new Dictionary<string, object?>
        {
            ["ShowKimi"] = 0,
            ["KimiWidth"] = rawWidth
        };

        var settings = new SettingsStore(
            (name, fallback) => values.TryGetValue(name, out var value) ? value : fallback);

        Assert.False(settings.ShowKimi);
        Assert.Equal(expectedWidth, settings.KimiWidth);
    }

    [Fact]
    public void SettingsRegistry_BadKimiValuesDoNotBlockFollowingServices()
    {
        var values = new Dictionary<string, object?>
        {
            ["ShowKimi"] = "not-a-dword",
            ["KimiWidth"] = new object(),
            ["ShowToggl"] = 0,
            ["ShowJira"] = 0,
            ["TogglApiKey"] = "toggl-value-loaded-after-kimi",
            ["JiraUrl"] = "https://jira.example.test"
        };

        var settings = new SettingsStore(
            (name, fallback) => values.TryGetValue(name, out var value) ? value : fallback);

        Assert.True(settings.ShowKimi);
        Assert.Equal(SettingsStore.DefaultUsageTileWidth, settings.KimiWidth);
        Assert.False(settings.ShowToggl);
        Assert.False(settings.ShowJira);
        Assert.Equal("toggl-value-loaded-after-kimi", settings.TogglApiKey);
        Assert.Equal("https://jira.example.test", settings.JiraUrl);
    }

    [Fact]
    public void Readme_ExplainsKimiCodeSetupWithoutSecrets()
    {
        var readme = ReadSource("README.md");

        Assert.Contains("~/.kimi-code/credentials/kimi-code.json", readme);
        Assert.Contains("5-hour", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("weekly", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kimi login", readme);
        Assert.DoesNotContain("access_token", readme, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", readme, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Readme_SeparatesKimiDiscoveryOrderFromClaudeCodexWslPreference()
    {
        var readme = ReadSource("README.md");
        var kimiSection = Slice(readme, "**Kimi Code:**", "Credentials are generated");

        Assert.Contains("For Claude and Codex, WSL credentials take priority", readme);
        Assert.Contains("1. **KIMI_CODE_HOME**", kimiSection);
        Assert.Contains("2. **Windows**", kimiSection);
        Assert.Contains("3. **WSL**", kimiSection);
        AssertAppearsBefore(kimiSection, "1. **KIMI_CODE_HOME**", "2. **Windows**");
        AssertAppearsBefore(kimiSection, "2. **Windows**", "3. **WSL**");
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found: {endMarker}");
        return source[start..end];
    }

    private static void AssertAppearsBefore(string source, string earlier, string later)
    {
        var earlierIndex = source.IndexOf(earlier, StringComparison.Ordinal);
        var laterIndex = source.IndexOf(later, StringComparison.Ordinal);
        Assert.True(earlierIndex >= 0, $"Earlier marker not found: {earlier}");
        Assert.True(laterIndex > earlierIndex, $"Marker did not appear later: {later}");
    }

    private static string ReadSource(params string[] pathParts)
        => File.ReadAllText(RepositoryPath(pathParts));

    private static string RepositoryPath(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null &&
               !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
        {
            directory = directory.Parent;
        }

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException("Repository root not found.");
        return Path.Combine([root, .. pathParts]);
    }
}
