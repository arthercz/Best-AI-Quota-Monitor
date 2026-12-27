using Microsoft.Win32;
using System.Security;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal sealed class SettingsStore
{
    public static readonly SettingsStore Instance = new();

    private const string RegistryPath = @"Software\ClaudeUsageWidget";
    private const string ChartWindowsSubKey = @"Software\ClaudeUsageWidget\ChartWindows";
    private const string TogglRatesSubKey = @"Software\ClaudeUsageWidget\TogglRates";
    private const string HiddenLimitsValueName = "HiddenLimits"; // comma-separated label list

    internal string? UiLanguage { get; private set; }

    internal void SaveLanguage()
    {
        UiLanguage = Ui.English ? "en" : "zh";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue(nameof(UiLanguage), UiLanguage, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            App.WriteCrashLog("Could not save the display language.");
        }
    }

    public bool NotificationsEnabled { get; set; }
    public bool NotifyOnReset { get; set; }
    public bool IncognitoMode { get; set; }

    public bool ShowClaude { get; set; } = true;
    public bool ShowCodex { get; set; } = true;
    public bool ShowKimi { get; set; } = true;
    public bool ShowToggl { get; set; } = true;
    public bool ShowJira { get; set; } = true;
    public bool ShowGrok { get; set; } = true;
    public bool ShowAntigravity { get; set; } = true;
    internal GitPreferences Git { get; set; } = new([]);

    public const double DefaultTileWidth = 170;
    // Claude/Codex dlaždice ukazují čínský popisek + odpočet + absolutní čas → potřebují víc místa.
    // 185 = právě tak, aby se vešlo nejdelší "X天Y时 (周三 18:07)" bez prázdného místa vpravo.
    public const double DefaultUsageTileWidth = 185;
    public double ClaudeWidth { get; set; } = DefaultUsageTileWidth;
    public double CodexWidth { get; set; } = DefaultUsageTileWidth;
    public double KimiWidth { get; set; } = DefaultUsageTileWidth;
    public double TogglWidth { get; set; } = DefaultTileWidth;
    public double JiraWidth { get; set; } = DefaultTileWidth;
    public double GrokWidth { get; set; } = DefaultUsageTileWidth;
    public double AntigravityWidth { get; set; } = DefaultUsageTileWidth;

    public double? FloatingLeft { get; set; }
    public double? FloatingTop { get; set; }
    public bool FloatingCollapsed { get; set; }
    public const int DefaultFloatingScalePercent = 100;
    public int FloatingScalePercent { get; set; } = DefaultFloatingScalePercent;
    public bool TaskbarMode { get; set; }
    public double TaskbarOffsetX { get; set; }
    public double TaskbarOffsetY { get; set; }
    public bool TaskbarPositionLocked { get; set; }

    public static event Action? VisibilityChanged;
    public static void RaiseVisibilityChanged() => VisibilityChanged?.Invoke();

    public static event Action? IncognitoChanged;
    public static void RaiseIncognitoChanged() => IncognitoChanged?.Invoke();

    public static event Action? KnownLabelsChanged;

    // label → hours override (e.g. "unified-5h" → 48)
    public Dictionary<string, double> ChartWindowHours { get; private set; } = new();

    // Labely jednotlivých rate-limit barů, které uživatel skryl (e.g. "GPT-5.3-Codex-Spark-7d")
    public HashSet<string> HiddenLimits { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    // Runtime-discovered labels from the currently rendered widget. History is only
    // written after a successful fetch; without this, newly visible Codex bars could
    // be present in the widget but absent from Settings until a later restart/reopen.
    private readonly Dictionary<string, string> _runtimeKnownLabels = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLimitHidden(string label) => HiddenLimits.Contains(label);

    public void RegisterKnownLabels(ServiceType service, UsageData usage)
    {
        var prefix = ServiceDisplayName(service);
        var changed = false;
        foreach (var limit in usage.Limits)
        {
            var display = $"{prefix} / {limit.Label}";
            if (_runtimeKnownLabels.TryGetValue(limit.Label, out var current) && current == display)
                continue;

            _runtimeKnownLabels[limit.Label] = display;
            changed = true;
        }

        if (changed)
            KnownLabelsChanged?.Invoke();
    }

    internal static string ServiceDisplayName(ServiceType service) => service switch
    {
        ServiceType.Claude => "Claude",
        ServiceType.Codex => "Codex",
        ServiceType.Kimi => "Kimi",
        ServiceType.Toggl => "Toggl",
        ServiceType.Jira => "Jira",
        ServiceType.Grok => "Grok",
        ServiceType.Antigravity => "Antigravity",
        _ => service.ToString()
    };

    public string TogglApiKey { get; set; } = "";
    public double TogglMonthlyTargetCzk { get; set; }
    // project_id → CZK/hour
    public Dictionary<long, double> TogglProjectRates { get; private set; } = new();

    // Workday window for fractional "today remaining" calc (24h decimal hours)
    public double WorkdayStartHour { get; set; } = 9.0;
    public double WorkdayEndHour { get; set; } = 17.0;

    // JIRA integration
    public string JiraUrl { get; set; } = "";
    public string JiraEmail { get; set; } = "";
    public string JiraApiToken { get; set; } = "";
    public string JiraProjectKey { get; set; } = "";
    // accountId → include in comparison ("developers")
    public HashSet<string> JiraDeveloperAccountIds { get; private set; } = new();

    private SettingsStore()
    {
        Load();
    }

    private readonly Func<Environment.SpecialFolder, string> _getFolderPath = Environment.GetFolderPath;

    internal SettingsStore(Func<string, object?, object?> getValue, Func<Environment.SpecialFolder, string>? getFolderPath = null)
    {
        ArgumentNullException.ThrowIfNull(getValue);
        _getFolderPath = getFolderPath ?? Environment.GetFolderPath;
        LoadValues(getValue);
    }

    private void Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            if (key == null) return;
            LoadValues((name, fallback) => key.GetValue(name, fallback));
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ChartWindowsSubKey);
            if (key != null)
            {
                foreach (var name in key.GetValueNames())
                {
                    var raw = key.GetValue(name);
                    double hours = 0;
                    if (raw is int intVal) hours = intVal; // legacy: days stored as DWord
                    else if (raw is string str) double.TryParse(str, System.Globalization.CultureInfo.InvariantCulture, out hours);
                    if (hours > 0) ChartWindowHours[name] = hours;
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TogglRatesSubKey);
            if (key != null)
            {
                foreach (var name in key.GetValueNames())
                {
                    if (!long.TryParse(name, out var projectId)) continue;
                    var raw = key.GetValue(name) as string;
                    if (raw != null && double.TryParse(raw, System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out var rate) && rate > 0)
                        TogglProjectRates[projectId] = rate;
                }
            }
        }
        catch { }
    }

    private void LoadValues(Func<string, object?, object?> getValue)
    {
        UiLanguage = getValue(nameof(UiLanguage), null) as string;
        NotificationsEnabled = (int)(getValue("NotificationsEnabled", 0) ?? 0) != 0;
        NotifyOnReset = (int)(getValue("NotifyOnReset", 0) ?? 0) != 0;
        IncognitoMode = (int)(getValue("IncognitoMode", 0) ?? 0) != 0;
        ShowClaude = (int)(getValue("ShowClaude", 1) ?? 1) != 0;
        ShowCodex = (int)(getValue("ShowCodex", 1) ?? 1) != 0;
        ShowKimi = ParseRegistryBool(getValue("ShowKimi", 1), fallback: true);
        ShowToggl = (int)(getValue("ShowToggl", 1) ?? 1) != 0;
        ShowJira = (int)(getValue("ShowJira", 1) ?? 1) != 0;
        ShowGrok = ParseRegistryBool(getValue("ShowGrok", 1), fallback: true);
        ShowAntigravity = ParseRegistryBool(getValue("ShowAntigravity", 1), fallback: true);
        Git = GitPreferences.Load(getValue("GitMonitorV2", null) as string, getValue("GitRepository", null) as string ?? "");
        ClaudeWidth = ParseWidth(getValue("ClaudeWidth", null), DefaultUsageTileWidth);
        CodexWidth = ParseWidth(getValue("CodexWidth", null), DefaultUsageTileWidth);
        KimiWidth = ParseWidth(getValue("KimiWidth", null), DefaultUsageTileWidth);
        FloatingLeft = ParseFiniteDouble(getValue("FloatingLeft", null));
        FloatingTop = ParseFiniteDouble(getValue("FloatingTop", null));
        FloatingCollapsed = ParseRegistryBool(getValue("FloatingCollapsed", 0), fallback: false);
        FloatingScalePercent = NormalizeFloatingScalePercent(getValue("FloatingScalePercent", DefaultFloatingScalePercent));
        TaskbarMode = ParseRegistryBool(getValue("TaskbarMode", 0), fallback: false);
        TaskbarOffsetX = ParseFiniteDouble(getValue("TaskbarOffsetX", null)) ?? 0;
        TaskbarOffsetY = ParseFiniteDouble(getValue("TaskbarOffsetY", null)) ?? 0;
        TaskbarPositionLocked = ParseRegistryBool(getValue("TaskbarPositionLocked", 0), fallback: false);
        TogglWidth = ParseWidth(getValue("TogglWidth", null), DefaultTileWidth);
        JiraWidth = ParseWidth(getValue("JiraWidth", null), DefaultTileWidth);
        GrokWidth = ParseWidth(getValue("GrokWidth", null), DefaultUsageTileWidth);
        AntigravityWidth = ParseWidth(getValue("AntigravityWidth", null), DefaultUsageTileWidth);
        TogglApiKey = getValue("TogglApiKey", null) as string ?? "";
        var targetRaw = getValue("TogglMonthlyTargetCzk", null) as string;
        if (!string.IsNullOrEmpty(targetRaw) &&
            double.TryParse(targetRaw, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var target))
            TogglMonthlyTargetCzk = target;
        var workdayStartRaw = getValue("WorkdayStartHour", null) as string;
        if (!string.IsNullOrEmpty(workdayStartRaw) &&
            double.TryParse(workdayStartRaw, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var ws) && ws is >= 0 and <= 24)
            WorkdayStartHour = ws;
        var workdayEndRaw = getValue("WorkdayEndHour", null) as string;
        if (!string.IsNullOrEmpty(workdayEndRaw) &&
            double.TryParse(workdayEndRaw, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var we) && we is >= 0 and <= 24)
            WorkdayEndHour = we;
        JiraUrl = getValue("JiraUrl", null) as string ?? "";
        JiraEmail = getValue("JiraEmail", null) as string ?? "";
        JiraApiToken = getValue("JiraApiToken", null) as string ?? "";
        JiraProjectKey = getValue("JiraProjectKey", null) as string ?? "";
        var devsRaw = getValue("JiraDeveloperAccountIds", null) as string;
        if (!string.IsNullOrEmpty(devsRaw))
            foreach (var id in devsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                JiraDeveloperAccountIds.Add(id.Trim());
        var hiddenRaw = getValue(HiddenLimitsValueName, null) as string;
        if (!string.IsNullOrEmpty(hiddenRaw))
            foreach (var label in hiddenRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                HiddenLimits.Add(label.Trim());
    }

    public void Save()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("NotificationsEnabled", NotificationsEnabled ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("NotifyOnReset", NotifyOnReset ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("IncognitoMode", IncognitoMode ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("ShowClaude", ShowClaude ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("ShowCodex", ShowCodex ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("ShowKimi", ShowKimi ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("ShowGrok", ShowGrok ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("ShowAntigravity", ShowAntigravity ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("GitMonitorV2", Git.Serialize(), RegistryValueKind.String);
            // Keep older builds aware of only the currently active folders on rollback.
            key.SetValue("GitRepository", string.Join("\n", Git.Active.Select(f => f.Folder)), RegistryValueKind.String);
            key.SetValue("ClaudeWidth", ClaudeWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("CodexWidth", CodexWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("KimiWidth", KimiWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            if (FloatingLeft is { } left && double.IsFinite(left))
                key.SetValue("FloatingLeft", left.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            else
                key.DeleteValue("FloatingLeft", throwOnMissingValue: false);
            if (FloatingTop is { } top && double.IsFinite(top))
                key.SetValue("FloatingTop", top.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            else
                key.DeleteValue("FloatingTop", throwOnMissingValue: false);
            key.SetValue("FloatingCollapsed", FloatingCollapsed ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("FloatingScalePercent", NormalizeFloatingScalePercent(FloatingScalePercent), RegistryValueKind.DWord);
            key.SetValue("TaskbarMode", TaskbarMode ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("TaskbarOffsetX", TaskbarOffsetX.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("TaskbarOffsetY", TaskbarOffsetY.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("TaskbarPositionLocked", TaskbarPositionLocked ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("GrokWidth", GrokWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("AntigravityWidth", AntigravityWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue(HiddenLimitsValueName, string.Join(",", HiddenLimits), RegistryValueKind.String);
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ChartWindowsSubKey);
            foreach (var (label, hours) in ChartWindowHours)
                key.SetValue(label, hours.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
        }
        catch { }
    }

    /// <summary>
    /// Returns known labels with display prefix, e.g. ("unified-5h", "Claude / unified-5h")
    /// </summary>
    private static double ParseWidth(object? raw, double fallback)
    {
        if (raw is string s &&
            double.TryParse(s, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var w) && w >= 50 && w <= 600)
            return w;
        return fallback;
    }

    private static double? ParseFiniteDouble(object? raw)
    {
        if (raw is not string text ||
            !double.TryParse(text, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value))
            return null;
        return value;
    }

    internal static int NormalizeFloatingScalePercent(object? raw)
    {
        var value = raw switch
        {
            int intValue => intValue,
            string text when int.TryParse(text, out var parsed) => parsed,
            _ => DefaultFloatingScalePercent
        };
        return value is 80 or 100 or 120 ? value : DefaultFloatingScalePercent;
    }

    private static bool ParseRegistryBool(object? raw, bool fallback) =>
        raw is int value ? value != 0 : fallback;

    // Keep only the last row's label names, never whole history documents. Re-enumerate on
    // each visit so added, removed and atomically replaced account files are reflected.
    private sealed record LabelSnapshot(long Size, DateTime Modified, DateTime Created, string[] Labels);
    private Dictionary<string, LabelSnapshot> _historyLabels = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<(string Label, string Display)> GetKnownLabels()
    {
        var result = new Dictionary<string, string>();

        // From labels already rendered in this process (covers fresh Codex bars before history reload)
        foreach (var (label, display) in _runtimeKnownLabels)
            result.TryAdd(label, display);

        // From registry overrides
        foreach (var label in ChartWindowHours.Keys)
            result.TryAdd(label, label);

        // From current machine-wide history and the legacy per-user directory.
        var current = new Dictionary<string, LabelSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, display) in ReadHistoryLabels(_getFolderPath, _historyLabels, current))
            result.TryAdd(label, display);
        _historyLabels = current;

        return result.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Value).ToList();
    }

    internal static IReadOnlyList<(string Label, string Display)> GetKnownLabelsFromHistory(
        Func<Environment.SpecialFolder, string> getFolderPath) => ReadHistoryLabels(getFolderPath, null, null);

    private static IReadOnlyList<(string Label, string Display)> ReadHistoryLabels(
        Func<Environment.SpecialFolder, string> getFolderPath,
        Dictionary<string, LabelSnapshot>? previous, Dictionary<string, LabelSnapshot>? current)
    {
        ArgumentNullException.ThrowIfNull(getFolderPath);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new[]
        {
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData
        };

        foreach (var folder in folders)
        {
            string historyDirectory;
            try
            {
                historyDirectory = Path.Combine(
                    getFolderPath(folder), "ClaudeUsageWidget", "history");
                historyDirectory = Path.GetFullPath(historyDirectory);
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException or
                    SecurityException)
            {
                continue;
            }

            if (!seenDirectories.Add(historyDirectory) || !Directory.Exists(historyDirectory))
                continue;

            FileInfo[] files;
            try
            {
                files = new DirectoryInfo(historyDirectory).GetFiles("*.json");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    if (previous == null || !previous.TryGetValue(file.FullName, out var snapshot) ||
                        snapshot.Size != file.Length || snapshot.Modified != file.LastWriteTimeUtc ||
                        snapshot.Created != file.CreationTimeUtc)
                    {
                        using var stream = file.OpenRead();
                        using var document = JsonDocument.Parse(stream);
                        var history = document.RootElement;
                        if (history.ValueKind != JsonValueKind.Array || history.GetArrayLength() == 0) continue;
                        var latest = history[history.GetArrayLength() - 1].Deserialize<HistoryRecord>();
                        if (latest?.Limits == null) continue;
                        snapshot = new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, [.. latest.Limits.Keys]);
                    }
                    if (current is { Count: < 128 }) current[file.FullName] = snapshot;
                    var fileName = Path.GetFileNameWithoutExtension(file.Name);
                    var service = fileName.StartsWith("antigravity", StringComparison.OrdinalIgnoreCase)
                        ? ServiceType.Antigravity
                        : fileName.StartsWith("codex", StringComparison.OrdinalIgnoreCase)
                        ? ServiceType.Codex
                        : fileName.StartsWith("kimi", StringComparison.OrdinalIgnoreCase)
                            ? ServiceType.Kimi
                            : fileName.StartsWith("grok", StringComparison.OrdinalIgnoreCase)
                                ? ServiceType.Grok
                                : ServiceType.Claude;
                    var prefix = ServiceDisplayName(service);
                    foreach (var label in snapshot.Labels)
                        result.TryAdd(label, $"{prefix} / {label}");
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or JsonException or
                        NotSupportedException or SecurityException)
                {
                    // A damaged history file must not hide labels from other accounts.
                }
            }
        }

        return result.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Value).ToList();
    }
}
