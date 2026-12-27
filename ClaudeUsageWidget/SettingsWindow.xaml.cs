using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeUsageWidgetProvider;

public partial class SettingsWindow : Window
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegistryValue = "ClaudeUsageWidget";
    private readonly Dictionary<string, TextBox> _chartWindowBoxes = new();
    private readonly Dictionary<string, CheckBox> _limitShowChecks = new();
    private readonly SettingsStore _settings;
    private bool _historyDirty = true;
    private bool _closing;
    private CancellationTokenSource? _discovery;
    private string[] _candidates = [];
    private int _skippedFolders;

    public SettingsWindow() : this(SettingsStore.Instance) { }

    internal SettingsWindow(SettingsStore settings)
    {
        _settings = settings;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 16);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 16);
        Icon = AccountPanel.CreateServiceLogo(ServiceType.Claude);
        ShowClaudeCheck.Tag = Icon;
        ShowCodexCheck.Tag = AccountPanel.CreateServiceLogo(ServiceType.Codex);
        ShowKimiCheck.Tag = AccountPanel.CreateServiceLogo(ServiceType.Kimi);
        ShowGrokCheck.Tag = AccountPanel.CreateServiceLogo(ServiceType.Grok);
        ShowAntigravityCheck.Tag = AccountPanel.CreateServiceLogo(ServiceType.Antigravity);
        VersionText.Text = $"v{Updater.CurrentVersion}";
        ShowClaudeCheck.IsChecked = settings.ShowClaude;
        ShowCodexCheck.IsChecked = settings.ShowCodex;
        ShowKimiCheck.IsChecked = settings.ShowKimi;
        ShowGrokCheck.IsChecked = settings.ShowGrok;
        ShowAntigravityCheck.IsChecked = settings.ShowAntigravity;
        ClaudeWidthBox.Text = settings.ClaudeWidth.ToString("0", CultureInfo.InvariantCulture);
        CodexWidthBox.Text = settings.CodexWidth.ToString("0", CultureInfo.InvariantCulture);
        KimiWidthBox.Text = settings.KimiWidth.ToString("0", CultureInfo.InvariantCulture);
        GrokWidthBox.Text = settings.GrokWidth.ToString("0", CultureInfo.InvariantCulture);
        AntigravityWidthBox.Text = settings.AntigravityWidth.ToString("0", CultureInfo.InvariantCulture);
        NotificationsCheck.IsChecked = settings.NotificationsEnabled;
        NotifyResetCheck.IsChecked = settings.NotifyOnReset;
        StartupCheck.IsChecked = IsStartupEnabled();
        DesktopShortcutCheck.IsChecked = MainWindow.DesktopShortcutExists();
#if DEBUG
        StartupCheck.IsEnabled = false;
        DesktopShortcutCheck.IsEnabled = false;
#endif
        UpdatePlatformHint();
        GitEnabledCheck.IsChecked = settings.Git.Enabled;
        GitRemindersCheck.IsChecked = settings.Git.Reminders;
        UpdateGitFolderLabel();
        GitPickButton.Click += async (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog
            {
                Title = Ui.Pick("选择仓库、项目子目录或工作区（按住 Ctrl 多选）", "Choose repositories, subfolders or workspaces (Ctrl for multiple)"),
                Multiselect = true
            };
            if (picker.ShowDialog(this) == true) await DiscoverAsync(picker.FolderNames);
        };
        GitScanButton.Click += async (_, _) => await DiscoverAsync([AppContext.BaseDirectory], confirm: true);
        GitCancelButton.Click += (_, _) => ClearDiscovery();
        GitConfirmButton.Click += (_, _) => AddRepositories(GitChoices.Children.OfType<CheckBox>()
            .Select((choice, i) => choice.IsChecked == true ? _candidates[i] : null).OfType<string>().ToArray());
        GitEnabledCheck.Click += (_, _) => SaveGit(settings.Git with { Enabled = GitEnabledCheck.IsChecked == true });
        GitRemindersCheck.Click += (_, _) => SaveGit(settings.Git with { Reminders = GitRemindersCheck.IsChecked == true });
        Pages.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource == Pages && HistoryTab.IsSelected && _historyDirty) RebuildChartWindowsUI();
        };
        LanguageButton.Click += (_, _) => Ui.Toggle();
        Ui.Changed += OnLanguageChanged;
        SettingsStore.KnownLabelsChanged += OnKnownLabelsChanged;
        SettingsStore.IncognitoChanged += OnIncognitoChangedFromOutside;
        Closed += (_, _) =>
        {
            _closing = true;
            _discovery?.Cancel();
            Ui.Changed -= OnLanguageChanged;
            SettingsStore.KnownLabelsChanged -= OnKnownLabelsChanged;
            SettingsStore.IncognitoChanged -= OnIncognitoChangedFromOutside;
        };
        ClaudeWidthBox.TextChanged += (_, _) => SaveVisibility();
        CodexWidthBox.TextChanged += (_, _) => SaveVisibility();
        KimiWidthBox.TextChanged += (_, _) => SaveVisibility();
        GrokWidthBox.TextChanged += (_, _) => SaveVisibility();
        AntigravityWidthBox.TextChanged += (_, _) => SaveVisibility();
        ShowClaudeCheck.Checked += (_, _) => SaveVisibility();
        ShowClaudeCheck.Unchecked += (_, _) => SaveVisibility();
        ShowCodexCheck.Checked += (_, _) => SaveVisibility();
        ShowCodexCheck.Unchecked += (_, _) => SaveVisibility();
        ShowKimiCheck.Checked += (_, _) => SaveVisibility();
        ShowKimiCheck.Unchecked += (_, _) => SaveVisibility();
        ShowGrokCheck.Checked += (_, _) => SaveVisibility();
        ShowGrokCheck.Unchecked += (_, _) => SaveVisibility();
        ShowAntigravityCheck.Checked += (_, _) => SaveVisibility();
        ShowAntigravityCheck.Unchecked += (_, _) => SaveVisibility();
        NotificationsCheck.Checked += (_, _) => SaveSettings();
        NotificationsCheck.Unchecked += (_, _) => SaveSettings();
        NotifyResetCheck.Checked += (_, _) => SaveSettings();
        NotifyResetCheck.Unchecked += (_, _) => SaveSettings();
        StartupCheck.Checked += (_, _) => SetStartup(true);
        StartupCheck.Unchecked += (_, _) => SetStartup(false);
        DesktopShortcutCheck.Checked += (_, _) => MainWindow.CreateDesktopShortcut();
        DesktopShortcutCheck.Unchecked += (_, _) => MainWindow.RemoveDesktopShortcut();
        CloseButton.Click += (_, _) => SafeClose();
        DismissButton.Click += (_, _) => SafeClose();
    }

    private void OnLanguageChanged()
    {
        UpdatePlatformHint();
        UpdateGitFolderLabel();
        if (_discovery != null) GitPickStatus.Text = Scanning;
        else if (_candidates.Length > 0)
        {
            UpdateDiscoveryHint();
            if (_settings.IncognitoMode)
                for (int i = 0; i < GitChoices.Children.Count; i++)
                {
                    var choice = (CheckBox)GitChoices.Children[i];
                    var name = $"{Ui.Pick("仓库", "Repo")} {i + 1}";
                    ((TextBlock)choice.Content).Text = name;
                    AutomationProperties.SetName(choice, name);
                }
        }
        else GitPickStatus.Visibility = Visibility.Collapsed;
        _historyDirty = true;
        if (HistoryTab.IsSelected) RebuildChartWindowsUI();
    }

    private void UpdatePlatformHint()
    {
        var services = new[] { ShowClaudeCheck, ShowCodexCheck, ShowKimiCheck, ShowGrokCheck, ShowAntigravityCheck };
        var enabled = services.Count(c => c.IsChecked == true);
        AutomationProperties.SetHelpText(PlatformTab, Ui.English
            ? $"{enabled} / {services.Length} enabled. Card widths apply to the expanded window only."
            : $"已开启 {enabled} / {services.Length} 个服务。卡片宽度仅用于展开的悬浮窗。");
    }

    private void SaveVisibility()
    {
        var settings = _settings;
        UpdatePlatformHint();
        settings.ShowClaude = ShowClaudeCheck.IsChecked == true;
        settings.ShowCodex = ShowCodexCheck.IsChecked == true;
        settings.ShowKimi = ShowKimiCheck.IsChecked == true;
        settings.ShowGrok = ShowGrokCheck.IsChecked == true;
        settings.ShowAntigravity = ShowAntigravityCheck.IsChecked == true;
        settings.ClaudeWidth = ParseWidthOrDefault(ClaudeWidthBox.Text, settings.ClaudeWidth);
        settings.CodexWidth = ParseWidthOrDefault(CodexWidthBox.Text, settings.CodexWidth);
        settings.KimiWidth = ParseWidthOrDefault(KimiWidthBox.Text, settings.KimiWidth);
        settings.GrokWidth = ParseWidthOrDefault(GrokWidthBox.Text, settings.GrokWidth);
        settings.AntigravityWidth = ParseWidthOrDefault(AntigravityWidthBox.Text, settings.AntigravityWidth);
        settings.Save();
        SettingsStore.RaiseVisibilityChanged();
    }

    private void NormalizeWidth(object sender, KeyboardFocusChangedEventArgs e)
    {
        var box = (TextBox)sender;
        var saved = box == ClaudeWidthBox ? _settings.ClaudeWidth : box == CodexWidthBox ? _settings.CodexWidth :
            box == KimiWidthBox ? _settings.KimiWidth : box == GrokWidthBox ? _settings.GrokWidth : _settings.AntigravityWidth;
        box.Text = saved.ToString(CultureInfo.InvariantCulture);
    }

    private static double ParseWidthOrDefault(string raw, double fallback) =>
        double.TryParse(raw.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var width) && width is >= 50 and <= 600
            ? width : fallback;

    private void OnKnownLabelsChanged() => Dispatcher.Invoke(() =>
    {
        _historyDirty = true;
        if (HistoryTab.IsSelected && !ChartWindowsPanel.IsKeyboardFocusWithin) RebuildChartWindowsUI();
    });

    internal static string DisplayLabel(string label, string display)
    {
        if (!UsageFormat.IsPrimaryWindow(label)) return display;
        var provider = label.Split('-')[0] switch
        {
            "antigravity" => "Antigravity",
            "session" => "Codex",
            "unified" => "Claude",
            "grok" => "Grok Build",
            "kimi" => "Kimi Code",
            _ => display
        };
        return $"{provider} · {UsageFormat.WindowLabelZh(label)}";
    }

    private void RebuildChartWindowsUI()
    {
        ChartWindowsPanel.Children.Clear();
        _chartWindowBoxes.Clear();
        _limitShowChecks.Clear();
        _historyDirty = false;
        var labels = _settings.GetKnownLabels();
        if (labels.Count == 0)
        {
            ChartWindowsPanel.Children.Add(new TextBlock
            {
                Text = Ui.Pick("暂无额度记录。首次成功刷新后，这里会显示可配置的周期。", "Available windows will appear after the first successful refresh."),
                Style = (Style)FindResource("Hint"),
                Margin = new Thickness(0, 12, 0, 12)
            });
            return;
        }

        var sorted = labels.Select(l => (l.Label, l.Display, Caption: DisplayLabel(l.Label, l.Display)))
            .OrderBy(l => l.Caption);
        foreach (var (label, display, caption) in sorted)
        {
            var currentHours = _settings.ChartWindowHours.TryGetValue(label, out var h)
                ? h : HistoryChart.GetDefaultHours(label);
            var grid = new Grid { MinHeight = 42 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            var showCheck = new CheckBox
            {
                IsChecked = !_settings.IsLimitHidden(label),
                Style = (Style)FindResource("Switch"),
                HorizontalAlignment = HorizontalAlignment.Right,
                ToolTip = Ui.Pick("显示此额度周期", "Show this quota window")
            };
            showCheck.Checked += (_, _) => SaveSettings();
            showCheck.Unchecked += (_, _) => SaveSettings();
            Grid.SetColumn(showCheck, 2);
            AutomationProperties.SetName(showCheck, Ui.Pick("显示 ", "Show ") + caption);
            var labelBlock = new TextBlock
            {
                Text = caption,
                ToolTip = display,
                Foreground = Brushes.WhiteSmoke,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var box = new TextBox
            {
                Text = currentHours.ToString("0.##", CultureInfo.InvariantCulture),
                Style = (Style)FindResource("SettingsInput"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetName(box, caption + Ui.Pick(" 小时", " hours"));
            box.LostFocus += (_, _) => SaveSettings();
            Grid.SetColumn(box, 1);
            grid.Children.Add(showCheck);
            grid.Children.Add(labelBlock);
            grid.Children.Add(box);
            ChartWindowsPanel.Children.Add(grid);
            _chartWindowBoxes[label] = box;
            _limitShowChecks[label] = showCheck;
        }
    }

    private static string Scanning => Ui.Pick("正在识别本地 Git 仓库…", "Looking for Git repositories…");

    private void UpdateDiscoveryHint()
    {
        var skipped = _skippedFolders == 0 ? "" : Ui.English ? $", skipped {_skippedFolders}" : $"，跳过 {_skippedFolders} 个无效目录";
        GitPickStatus.Text = Ui.English
            ? $"Found {_candidates.Length}{skipped}. Select repositories and click Add selected to monitor them."
            : $"发现 {_candidates.Length} 个新仓库{skipped}。勾选后请点击“添加选中仓库”。";
    }

    private async Task DiscoverAsync(string[] selection, bool confirm = false)
    {
        if (_discovery != null) return;
        ClearDiscovery();
        GitScanButton.IsEnabled = GitPickButton.IsEnabled = false;
        GitPickStatus.Visibility = Visibility.Visible;
        GitPickStatus.Text = Scanning;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _discovery = timeout;
        try
        {
            var result = await Task.Run(() => GitDiscovery.FindAsync(selection, timeout.Token), timeout.Token);
            if (_closing) return;
            ShowDiscovery(result, confirm);
        }
        catch (OperationCanceledException) { GitPickStatus.Text = Ui.Pick("扫描超时，请直接选择仓库目录。", "Scan timed out. Select the repository directly."); }
        catch (System.ComponentModel.Win32Exception) { GitPickStatus.Text = Ui.Pick("无法启动 Git，请检查 Git for Windows 安装。", "Cannot start Git. Check Git for Windows."); }
        catch (Exception) { GitPickStatus.Text = Ui.Pick("无法检查所选目录，请确认路径和访问权限。", "Check the folder path and access permissions."); }
        finally
        {
            _discovery = null;
            GitScanButton.IsEnabled = GitPickButton.IsEnabled = true;
        }
    }

    internal void ShowDiscovery(GitDiscovery result, bool confirm)
    {
        ClearDiscovery();
        GitPickStatus.Visibility = Visibility.Visible;
        _candidates = result.Folders.Except(_settings.Git.Folders.Select(f => f.Folder), StringComparer.OrdinalIgnoreCase).ToArray();
        if (_candidates.Length == 0)
        {
            GitPickStatus.Text = result.Folders.Count > 0
                ? Ui.Pick("所选仓库已在列表中，可在下方恢复监控。", "Already listed. Resume monitoring below.")
                : Ui.Pick("未找到可用仓库。请确认所选本地目录或其直接子目录是可访问的 Git 仓库。", "No accessible Git repositories in this folder or its immediate subfolders.");
            return;
        }
        if (!confirm && !result.NeedsConfirmation)
        {
            AddRepositories(_candidates);
            return;
        }
        _skippedFolders = result.Skipped;
        UpdateDiscoveryHint();
        GitCandidates.Visibility = Visibility.Visible;
        if (_settings.Git.Folders.Length == 0) GitSavedFolders.Visibility = Visibility.Collapsed;
        for (int i = 0; i < _candidates.Length; i++)
        {
            var path = _candidates[i];
            var hide = _settings.IncognitoMode;
            var name = hide ? $"{Ui.Pick("仓库", "Repo")} {i + 1}" : Path.GetFileName(path);
            var choice = new CheckBox
            {
                Style = (Style)FindResource("Switch"),
                IsChecked = true,
                ToolTip = hide ? null : path,
                Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
                Margin = new Thickness(0, 8, 0, 8)
            };
            AutomationProperties.SetName(choice, name);
            GitChoices.Children.Add(choice);
        }
    }

    private void AddRepositories(string[] paths)
    {
        if (paths.Length == 0)
        {
            GitPickStatus.Text = Ui.Pick("请至少选择一个仓库，或点击取消。", "Choose at least one repository or click Cancel.");
            return;
        }
        ClearDiscovery();
        SaveGit(_settings.Git.Add(paths));
        GitPickStatus.Visibility = Visibility.Visible;
        GitPickStatus.Text = _settings.Git.Enabled
            ? Ui.English ? $"Repositories added: {paths.Length}." : $"已添加 {paths.Length} 个仓库。"
            : Ui.Pick("已保存仓库，请打开上方的 Git 监控开关。", "Saved. Turn on monitoring above.");
    }

    private void ClearDiscovery()
    {
        _candidates = [];
        GitChoices.Children.Clear();
        GitCandidates.Visibility = Visibility.Collapsed;
        GitPickStatus.Visibility = Visibility.Collapsed;
        GitSavedFolders.Visibility = Visibility.Visible;
    }

    private void SaveGit(GitPreferences next, bool rebuild = true)
    {
        _settings.Git = next;
        _settings.Save();
        if (rebuild) UpdateGitFolderLabel();
        SettingsStore.RaiseVisibilityChanged();
    }

    private void UpdateGitFolderLabel()
    {
        var preferences = _settings.Git;
        var folders = preferences.Folders;
        GitFolderText.Text = Ui.English ? $"Active: {preferences.Active.Length} / {folders.Length}" : $"监控中 {preferences.Active.Length} / {folders.Length} 个仓库";
        GitFoldersPanel.Children.Clear();
        if (folders.Length == 0)
            GitFoldersPanel.Children.Add(new TextBlock { Text = Ui.Pick("尚未选择仓库", "No repositories selected"), Margin = new Thickness(0, 14, 0, 14) });
        for (int i = 0; i < folders.Length; i++) GitFoldersPanel.Children.Add(RepositoryRow(i));
    }

    private StackPanel RepositoryRow(int index)
    {
        var repo = _settings.Git.Folders[index];
        var hide = _settings.IncognitoMode;
        var row = new StackPanel { Margin = new Thickness(0, 10, 0, 10) };
        var header = new DockPanel();
        row.Children.Add(header);
        var enabled = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            ToolTip = Ui.Pick("单独启用或暂停此仓库", "Monitor or pause this repository"),
            IsChecked = !repo.Paused,
            Margin = new Thickness(10, 0, 0, 0)
        };
        AutomationProperties.SetName(enabled, $"{Ui.Pick("监控仓库", "Monitor repository")} {index + 1}");
        enabled.Click += (_, _) => SaveGit(_settings.Git.Edit(index,
            _settings.Git.Folders[index] with { Paused = enabled.IsChecked != true }));
        DockPanel.SetDock(enabled, Dock.Right);
        header.Children.Add(enabled);
        void AddAction(string text, Action action, bool available = true)
        {
            var button = new Button
            {
                Content = text,
                Style = (Style)FindResource("SecondaryActionButton"),
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(9, 5, 9, 5),
                IsEnabled = available
            };
            button.Click += (_, _) => action();
            DockPanel.SetDock(button, Dock.Right);
            header.Children.Add(button);
        }
        AddAction(Ui.Pick("移除", "Remove"), () => SaveGit(_settings.Git.Remove(index)));
        AddAction(Ui.Pick("置顶", "Pin"), () => SaveGit(_settings.Git.Pin(index)), index > 0);
        if (hide)
        {
            header.Children.Add(new TextBlock { Text = $"{Ui.Pick("仓库", "Repo")} {index + 1}", VerticalAlignment = VerticalAlignment.Center });
            return row;
        }
        var alias = new TextBox
        {
            Text = repo.Alias,
            MaxLength = 32,
            Style = (Style)FindResource("SettingsInput"),
            ToolTip = Ui.Pick("任务栏显示名，留空使用目录名", "Taskbar alias. Leave blank to use the folder name.")
        };
        AutomationProperties.SetName(alias, Ui.Pick("仓库简称 ", "Alias for ") + repo.DisplayName);
        alias.LostKeyboardFocus += (_, _) =>
        {
            var current = _settings.Git;
            if (index >= current.Folders.Length || current.Folders[index].Folder != repo.Folder) return;
            var name = alias.Text.Trim();
            if (name == current.Folders[index].Alias) return;
            SaveGit(current.Edit(index, current.Folders[index] with { Alias = name }), rebuild: false);
        };
        header.Children.Add(new TextBlock
        {
            Text = Ui.Pick("简称", "Alias"),
            Foreground = (Brush)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        header.Children.Add(alias);
        row.Children.Add(new TextBlock
        {
            Text = repo.Folder,
            ToolTip = repo.Folder,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = (Brush)FindResource("Muted"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return row;
    }

    private void OnIncognitoChangedFromOutside() => Dispatcher.Invoke(() =>
    {
        ClearDiscovery();
        UpdateGitFolderLabel();
    });

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SafeClose();
        else if (e.Key == Key.Enter && e.OriginalSource is TextBox) CloseButton.Focus();
        else return;
        e.Handled = true;
    }

    private void SafeClose()
    {
        if (_closing) return;
        CloseButton.Focus();
        _closing = true;
        Close();
    }

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void SaveSettings()
    {
        _settings.NotificationsEnabled = NotificationsCheck.IsChecked == true;
        _settings.NotifyOnReset = NotifyResetCheck.IsChecked == true;
        foreach (var (label, box) in _chartWindowBoxes)
        {
            if (double.TryParse(box.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var hours) &&
                hours > 0 && hours <= TimeSpan.MaxValue.TotalHours - 1)
                _settings.ChartWindowHours[label] = hours;
        }
        foreach (var (label, check) in _limitShowChecks)
        {
            if (check.IsChecked == true) _settings.HiddenLimits.Remove(label);
            else _settings.HiddenLimits.Add(label);
        }
        _settings.Save();
        SettingsStore.RaiseVisibilityChanged();
    }

    private static bool IsStartupEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKey);
        return key?.GetValue(RunRegistryValue) != null;
    }

    private static void SetStartup(bool enable)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
        if (key == null) return;
        if (enable)
            key.SetValue(RunRegistryValue, $"\"{System.Environment.ProcessPath}\"");
        else
            key.DeleteValue(RunRegistryValue, throwOnMissingValue: false);
    }
}
