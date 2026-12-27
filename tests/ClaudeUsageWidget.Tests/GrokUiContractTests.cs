using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GrokUiContractTests
{
    [Theory]
    [InlineData("grok-weekly", "每周", true)]
    [InlineData("grok-monthly", "每月", true)]
    public void UsageFormat_RecognizesGrokWindows(string label, string text, bool weekly)
    {
        Assert.True(UsageFormat.IsPrimaryWindow(label));
        Assert.Equal(text, UsageFormat.WindowLabelZh(label));
        Assert.Equal(weekly, UsageFormat.IsWeekly(label));
    }

    [Fact]
    public void Program_LoadsGrokCredentialsAndBuildsClients()
    {
        var source = ReadSource("ClaudeUsageWidget", "Program.cs");

        Assert.Equal(1, CountOccurrences(source, "new GrokCredentialStore()"));
        Assert.Contains("await grokStore.LoadAllAsync()", source);
        Assert.Contains("new GrokApiClient(credential, grokStore)", source);
        Assert.Contains("Grok credentials loaded: {grokCredentials.Count} account(s)", source);
        Assert.Contains(
            "Grok credential loading failed; continuing without Grok accounts.",
            source);
        AssertAppearsBefore(
            source,
            "new KimiCredentialStore()",
            "new GrokCredentialStore()");
    }

    [Fact]
    public void MainWindow_UsesGrokVisibilityAndWidthSettings()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains("ServiceType.Grok => settings.ShowGrok", source);
        Assert.Contains("ServiceType.Grok => settings.GrokWidth", source);
        Assert.Contains("public bool ShowGrok { get; set; } = true;", settings);
        Assert.Contains(
            "public double GrokWidth { get; set; } = DefaultUsageTileWidth;",
            settings);
    }

    [Fact]
    public void MainWindow_HiddenGrokAndClaudeSkipUsageFetch()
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
        Assert.False((bool)method!.Invoke(null, [ServiceType.Grok, false])!);
        Assert.True((bool)method.Invoke(null, [ServiceType.Grok, true])!);
        Assert.False((bool)method.Invoke(null, [ServiceType.Claude, false])!);
    }

    [Fact]
    public void MainWindow_ShowTransitionPolicyFetchesPrimaryGrok()
    {
        var method = typeof(MainWindow).GetMethod(
            "ShouldFetchWhenShown",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        Assert.True((bool)method!.Invoke(
            null,
            [true, ServiceType.Grok, false, true, false])!);
        Assert.False((bool)method.Invoke(
            null,
            [false, ServiceType.Grok, false, true, false])!);
        Assert.False((bool)method.Invoke(
            null,
            [true, ServiceType.Grok, true, true, false])!);
    }

    [Fact]
    public void SettingsAndPanel_ContainCompleteGrokControlsAndLogo()
    {
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");
        var xaml = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml");
        var window = ReadSource("ClaudeUsageWidget", "SettingsWindow.xaml.cs");
        var panel = ReadSource("ClaudeUsageWidget", "AccountPanel.xaml.cs");

        Assert.Contains("x:Name=\"ShowGrokCheck\"", xaml);
        Assert.Contains("x:Name=\"GrokWidthBox\"", xaml);
        AssertAppearsBefore(xaml, "x:Name=\"KimiWidthBox\"", "x:Name=\"GrokWidthBox\"");
        AssertAppearsBefore(xaml, "x:Name=\"GrokWidthBox\"", "x:Name=\"AntigravityWidthBox\"");

        Assert.Contains("ShowGrokCheck.IsChecked = settings.ShowGrok;", window);
        Assert.Contains("GrokWidthBox.Text = settings.GrokWidth.ToString", window);
        Assert.Contains("GrokWidthBox.TextChanged += (_, _) => SaveVisibility();", window);
        Assert.Contains("ShowGrokCheck.Checked += (_, _) => SaveVisibility();", window);
        Assert.Contains("ShowGrokCheck.Unchecked += (_, _) => SaveVisibility();", window);
        Assert.Contains("settings.ShowGrok = ShowGrokCheck.IsChecked == true;", window);
        Assert.Contains(
            "settings.GrokWidth = ParseWidthOrDefault(GrokWidthBox.Text, settings.GrokWidth);",
            window);

        Assert.Contains("ServiceType.Grok => LoadPng(\"grok-logo.png\")", panel);
        Assert.Contains("ServiceType.Grok => \"Grok\"", settings);
    }

    [Fact]
    public void SettingsStore_PersistsGrokRegistryKeys()
    {
        var source = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains(
            "key.SetValue(\"ShowGrok\", ShowGrok ? 1 : 0, RegistryValueKind.DWord);",
            source);
        Assert.Contains("key.SetValue(\"GrokWidth\", GrokWidth.ToString", source);
    }

    [Fact]
    public void SettingsRuntimeLabels_UseGrokDisplayName()
    {
        var settings = new SettingsStore((_, fallback) => fallback);

        settings.RegisterKnownLabels(
            ServiceType.Grok,
            new UsageData
            {
                Limits = [new RateLimitEntry { Label = "grok-weekly" }]
            });

        Assert.Contains(settings.GetKnownLabels(), item =>
            item.Label == "grok-weekly" &&
            item.Display == "Grok / grok-weekly");
    }

    [Fact]
    public void SettingsHistory_ReadsGrokLabelsFromHistoryFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"grok-settings-history-{Guid.NewGuid():N}");
        var currentHistory = Path.Combine(root, "common", "ClaudeUsageWidget", "history");

        try
        {
            Directory.CreateDirectory(currentHistory);
            File.WriteAllText(
                Path.Combine(currentHistory, "grok_0123456789abcdef.json"),
                """[{"Timestamp":"2026-09-19T00:00:00Z","Limits":{"grok-weekly":12}}]""");

            var labels = SettingsStore.GetKnownLabelsFromHistory(_ =>
                Path.Combine(root, "common"));

            Assert.Contains(labels, item =>
                item.Label == "grok-weekly" && item.Display == "Grok / grok-weekly");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Csproj_BundlesGrokLogoResource()
    {
        var csproj = ReadSource("ClaudeUsageWidget", "ClaudeUsageWidget.csproj");

        Assert.Contains("<Resource Include=\"Assets\\grok-logo.png\" />", csproj);
    }

    [Fact]
    public void AccountPanel_BundlesCroppedOfficialGrokWebsiteIcon()
    {
        var assetPath = RepositoryPath("ClaudeUsageWidget", "Assets", "grok-logo.png");

        Assert.True(File.Exists(assetPath));
        var bytes = File.ReadAllBytes(assetPath);
        // Oficiální ikona z grok.com ořezaná na symbol (jinak je znak ~poloviční).
        Assert.Equal(
            "21ec57d76d5c4dbcfbd5deaaefe74c74ac2fe1c32718b465a5b2c9cfb3b925f9",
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
    public void LinuxDaemon_DoesNotAssembleGrok()
    {
        var source = ReadSource("src", "ClaudeUsageWidget.LinuxDaemon", "Program.cs");

        Assert.DoesNotContain("GrokCredentialStore", source);
        Assert.DoesNotContain("GrokApiClient", source);
        Assert.DoesNotContain("ServiceType.Grok", source);
    }

    [Fact]
    public void Readme_ExplainsGrokBuildSetupWithoutSecrets()
    {
        var readme = ReadSource("README.md");
        var grokSection = Slice(readme, "**Grok Build:**", "## How it works");

        Assert.Contains("~/.grok/auth.json", grokSection);
        Assert.Contains("grok login", grokSection);
        Assert.Contains("1. **GROK_AUTH_PATH**", grokSection);
        Assert.Contains("2. **Windows**", grokSection);
        Assert.Contains("WSL is not supported", grokSection);
        Assert.DoesNotContain("access_token", grokSection, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", grokSection, StringComparison.OrdinalIgnoreCase);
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
