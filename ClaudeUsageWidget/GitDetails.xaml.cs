using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ClaudeUsageWidgetProvider;

public partial class GitDetails : UserControl
{
    private GitWorkspace? _workspace;
    private bool _private;
    private int _selected = -1;
    private CancellationTokenSource? _detailsRequest;
    private CancellationTokenSource? _remoteRequest;
    private readonly List<TextBlock> _syncLabels = [];
    private IReadOnlyList<GitChange> _changes = [];
    private GitRepositoryResult? Selected => _selected >= 0 && _workspace != null && _selected < _workspace.Repositories.Count
        ? _workspace.Repositories[_selected] : null;

    public GitDetails()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 20);
        FileScroll.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 395, 60, 300);
        Search.TextChanged += (_, _) => ApplyFilter();
        foreach (RadioButton filter in Filters.Children) filter.Checked += (_, _) => ApplyFilter();
        OpenFolder.Click += (_, _) => Launch(false);
        OpenCode.Click += (_, _) => Launch(true);
        Loaded += (_, _) => RefreshDetails();
        Unloaded += (_, _) => { CancelRequest(); CancelRemote(); };
        CheckRemote.Click += async (_, _) => await CheckRemoteAsync(GitRemoteCheck.CheckAsync);
    }

    internal void Render(GitWorkspace? workspace, bool privateMode)
    {
        CancelRemote();
        _syncLabels.Clear();
        CheckRemote.IsEnabled = !privateMode && workspace is { Repositories.Count: > 0 };
        CheckRemote.Visibility = privateMode ? Visibility.Collapsed : Visibility.Visible;
        SyncHint.Text = Ui.Pick("仅本地记录", "Local refs only");
        var previous = _workspace;
        var previousOffset = FileScroll.VerticalOffset;
        var sameSelection = previous != null && workspace != null && _private == privateMode &&
            previous.Repositories.Select(r => r.Folder).SequenceEqual(workspace.Repositories.Select(r => r.Folder));
        _workspace = workspace;
        _private = privateMode;
        Total.Text = workspace?.Badge ?? "…";
        Repositories.Children.Clear();
        if (workspace == null || workspace.Repositories.Count == 0)
        {
            SelectRepository(-1);
            return;
        }

        for (int i = 0; i < workspace.Repositories.Count; i++)
        {
            var repo = workspace.Repositories[i];
            var name = privateMode ? $"{Ui.Pick("仓库", "Repo")} {i + 1}" : repo.DisplayName;
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            row.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            var branch = new TextBlock
            {
                Text = privateMode ? "" : repo.Status?.Branch,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brushes.LightSteelBlue,
                FontSize = 11,
                Margin = new Thickness(7, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(branch, 1);
            row.Children.Add(branch);
            var sync = new TextBlock
            {
                Text = Ui.Status(repo.Status?.SyncText),
                ToolTip = Ui.Pick("相对本地上游跟踪分支：↑ 领先，↓ 落后。未联网拉取。", "Local refs only: ↑ ahead, ↓ behind. No fetch."),
                FontSize = 11,
                Foreground = repo.Status?.Ahead > 0 ? Brushes.Orange : Brushes.LightSteelBlue,
                VerticalAlignment = VerticalAlignment.Center
            };
            _syncLabels.Add(sync);
            Grid.SetColumn(sync, 2);
            row.Children.Add(sync);
            var count = new TextBlock
            {
                Text = repo.Status?.Pending.ToString() ?? "!",
                HorizontalAlignment = HorizontalAlignment.Right,
                FontWeight = FontWeights.Bold,
                Foreground = repo.Error == null ? Brushes.White : Brushes.Salmon
            };
            Grid.SetColumn(count, 3);
            row.Children.Add(count);
            var button = new ToggleButton
            {
                Content = row,
                ToolTip = privateMode ? null : $"{repo.Folder}\n{repo.Status?.Branch ?? Ui.Status(repo.Error)}",
                Style = (Style)FindResource("Repository")
            };
            AutomationProperties.SetName(button, name);
            int index = i;
            button.Click += (_, _) => SelectRepository(_selected == index ? -1 : index);
            Repositories.Children.Add(button);
        }
        SelectRepository(sameSelection ? _selected : 0, sameSelection);
        if (sameSelection) FileScroll.ScrollToVerticalOffset(previousOffset);
    }

    private void CancelRemote()
    {
        _remoteRequest?.Cancel();
        _remoteRequest = null;
    }

    internal async Task CheckRemoteAsync(Func<GitRepositoryResult, CancellationToken, Task<string>> check)
    {
        if (_private || _workspace == null || _remoteRequest != null) return;
        var repos = _workspace.Repositories;
        using var request = new CancellationTokenSource();
        _remoteRequest = request;
        CheckRemote.IsEnabled = false;
        SyncHint.Text = Ui.Pick("核对中…", "Checking…");
        foreach (var label in _syncLabels)
        {
            label.Text = "…";
            label.ToolTip = null;
        }
        try
        {
            var results = new string[repos.Count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = request.Token };
            await Parallel.ForEachAsync(Enumerable.Range(0, repos.Count), options, async (i, ct) =>
            {
                results[i] = await check(repos[i], ct).ConfigureAwait(false);
            });
            if (request.IsCancellationRequested || _remoteRequest != request) return;
            var time = DateTime.Now.ToString("HH:mm");
            for (int i = 0; i < results.Length; i++)
            {
                var label = _syncLabels[i];
                var matches = results[i] == "已同步";
                var dirty = repos[i].Status?.Pending > 0;
                label.Text = matches && dirty ? Ui.Pick("提交一致", "Same commit") : Ui.Status(results[i]);
                label.Foreground = matches ? Brushes.MediumAquamarine : Brushes.Orange;
                label.ToolTip = matches && dirty
                    ? time + Ui.Pick(" 已提交版本与 GitHub 一致，仍有本地文件未提交。", " Same commit as GitHub, with uncommitted local changes.")
                    : time + Ui.Pick(" GitHub 核对结果 · ↑ 本地领先，↓ 本地落后。失败时请检查网络和 gh 登录状态。", " GitHub · ↑ ahead, ↓ behind. If unavailable, check your network and gh login.");
            }
            SyncHint.Text = $"GitHub · {time}";
        }
        catch (Exception)
        {
            if (request.IsCancellationRequested) return;
            SyncHint.Text = Ui.Status("核对失败");
            foreach (var label in _syncLabels) label.Text = Ui.Status("远端未核对");
        }
        finally
        {
            if (_remoteRequest == request)
            {
                _remoteRequest = null;
                CheckRemote.IsEnabled = true;
            }
        }
    }

    private void SelectRepository(int index, bool preserveFilter = false)
    {
        CancelRequest();
        _selected = index;
        for (int i = 0; i < Repositories.Children.Count; i++)
            ((ToggleButton)Repositories.Children[i]).IsChecked = i == index;
        var selected = Selected;
        var status = selected?.Status;
        _changes = !_private && status != null ? status.Changes : [];
        if (!preserveFilter)
        {
            Search.Clear();
            AllFiles.IsChecked = true;
        }
        Counts.Text = status?.Description.Replace("\n", "  ·  ");
        SummaryArea.Visibility = status != null ? Visibility.Visible : Visibility.Collapsed;
        RepoInfo.Visibility = !_private && status != null ? Visibility.Visible : Visibility.Collapsed;
        Notice.Text = _workspace == null ? Ui.Pick("正在读取本地更改…", "Reading local changes…") :
            selected == null ? Ui.Pick("选择仓库查看明细", "Choose a repository for details") :
            Ui.Status(selected.Error) ?? (_private ? Ui.Pick("隐身模式 · 已隐藏仓库名、分支和文件", "Incognito · Repository names, branches and files are hidden") :
                status?.Pending == 0 ? Ui.Pick("本地没有待提交文件。远端提交差异请看上方分支状态。", "No pending files. See branch status above for commit differences.") : "");
        Notice.Visibility = Notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ListArea.Visibility = _changes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenError.Visibility = Visibility.Collapsed;
        CommitText.Text = _private ? "" : status?.Unborn == true ? Ui.Status("尚无提交") : Ui.Pick("正在读取最近提交…", "Reading latest commit…");
        CommitText.ToolTip = null;
        Added.Text = Removed.Text = "";
        ApplyFilter();
        if (IsLoaded) RefreshDetails();
    }

    private void ApplyFilter(bool resetScroll = true)
    {
        var filter = Filters.Children.OfType<RadioButton>().FirstOrDefault(b => b.IsChecked == true)?.Tag as string ?? "全部";
        var query = Search.Text.Trim();
        var filtered = _changes.Where(c => c.Matches(query, filter)).Take(101).ToList();
        Files.ItemsSource = filtered.Take(100).ToArray();
        if (resetScroll) FileScroll.ScrollToTop();
        LimitText.Text = _changes.Count < Selected?.Status?.Pending ? Ui.Pick("仅载入前 100 个文件", "First 100 files loaded") :
            filtered.Count > 100 ? Ui.Pick("仅预览前 100 个匹配文件，可继续搜索或筛选", "First 100 matches. Search or filter to narrow the list.") :
            filtered.Count == 0 ? Ui.Pick("没有匹配的文件", "No matching files") : "";
        LimitText.Visibility = LimitText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void RefreshIfSelected(string[] folders)
    {
        if (Selected != null && folders.Contains(Selected.Folder, StringComparer.OrdinalIgnoreCase)) RefreshDetails();
    }

    private void CancelRequest()
    {
        _detailsRequest?.Cancel();
        _detailsRequest = null;
    }

    private void RefreshDetails()
    {
        CancelRequest();
        if (_private || Selected is not { Status: not null } repo) return;
        _detailsRequest = new CancellationTokenSource();
        _ = LoadDetailsAsync(repo, _detailsRequest);
    }

    private async Task LoadDetailsAsync(GitRepositoryResult repo, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            if (repo.Status!.Pending > 100)
            {
                var all = await Task.Run(() => GitStatus.ReadAsync(repo.Folder, token, int.MaxValue), token);
                if (token.IsCancellationRequested) return;
                _changes = all.Changes;
                ApplyFilter(false);
            }
            if (repo.Status.Unborn) return;
            var revision = await Task.Run(() => GitRevision.ReadAsync(repo.Folder, token), token);
            if (token.IsCancellationRequested) return;
            ShowRevision(revision);
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            CommitText.Text = Ui.Pick("提交或行数暂不可用", "Commit or line counts unavailable");
            CommitText.ToolTip = null;
            Added.Text = Removed.Text = "";
        }
        finally
        {
            if (_detailsRequest == request) _detailsRequest = null;
            request.Dispose();
        }
    }

    internal void ShowRevision(GitRevision revision)
    {
        if (_private) return;
        CommitText.Text = $"{revision.Committed.ToLocalTime():MM-dd HH:mm}  ·  {revision.Subject}";
        CommitText.ToolTip = $"{Ui.Pick("最近提交：", "Last commit: ")}{revision.Committed.ToLocalTime():yyyy-MM-dd HH:mm}\n{revision.Subject}";
        Added.Text = $"+{revision.Added}";
        Removed.Text = $"−{revision.Removed}";
        LineCounts.ToolTip = Ui.English ? $"Tracked text vs HEAD. Untracked files excluded. Binary files: {revision.Binary}." :
            $"已跟踪文本相对 HEAD 的净变化，不含未跟踪文件。二进制文件 {revision.Binary} 个。";
    }

    private void Launch(bool editor)
    {
        if (_private || Selected is not { } repo) return;
        try
        {
            if (!Directory.Exists(repo.Folder)) throw new DirectoryNotFoundException();
            if (editor)
            {
                var path = EditorPath() ?? throw new FileNotFoundException();
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--new-window", repo.Folder } })?.Dispose();
            }
            else Process.Start(new ProcessStartInfo(repo.Folder) { UseShellExecute = true })?.Dispose();
            OpenError.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            OpenError.Text = editor ? Ui.Pick("无法启动 VS Code，请检查编辑器安装和项目路径。", "Cannot open VS Code. Check the editor and path.") : Ui.Pick("无法打开仓库目录。", "Cannot open this folder.");
            OpenError.Visibility = Visibility.Visible;
        }
    }

    private static string? EditorPath()
    {
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") };
        var bins = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(p => Path.IsPathFullyQualified(p) && Path.GetFileName(p).Equals("bin", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetDirectoryName).OfType<string>();
        foreach (var (folder, exe) in new[] { ("Microsoft VS Code", "Code.exe"), ("VSCodium", "VSCodium.exe") })
        {
            var path = roots.Select(root => Path.Combine(root, folder)).Concat(bins)
                .Where(p => Path.GetFileName(p).Equals(folder, StringComparison.OrdinalIgnoreCase))
                .Select(p => Path.Combine(p, exe)).FirstOrDefault(File.Exists);
            if (path != null) return path;
        }
        return null;
    }
}
