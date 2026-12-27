using System.Windows.Input;
using System.Windows.Threading;

namespace ClaudeUsageWidgetProvider;

public partial class MainWindow
{
    private GitPreferences? _gitPreferences;
    private GitFolder[] _gitFolders = [];
    private CancellationTokenSource? _gitScan;
    private GitWorkspace? _gitWorkspace;
    private readonly List<GitFolderWatch> _gitWatchers = [];
    private readonly Dictionary<string, GitReminderTracker> _gitReminders = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _gitBatch;
    private long _nextGitFullScan;

    private void StopGit()
    {
        _gitScan?.Cancel();
        _gitScan = null;
        _gitBatch?.Stop();
        foreach (var watcher in _gitWatchers) watcher.Dispose();
        _gitWatchers.Clear();
    }

    private void ConfigureGit(GitPreferences preferences)
    {
        if (ReferenceEquals(_gitPreferences, preferences)) return;
        StopGit();
        _gitPreferences = preferences;
        _gitFolders = preferences.Active;
        _gitWorkspace = null;
        _nextGitFullScan = 0;
        _lastFloatingSummarySignature = null;
        if (!preferences.Reminders) _gitReminders.Clear();
        foreach (var path in _gitReminders.Keys.Where(k => !_gitFolders.Any(f => f.Folder == k)).ToList())
            _gitReminders.Remove(path);
        foreach (var folder in _gitFolders) Watch(folder.Folder);
        RenderGit();
        if (IsLoaded) _ = RefreshGitAsync();
    }

    private void Watch(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)) return;
        try
        {
            _gitWatchers.Add(new GitFolderWatch(folder, () =>
                Dispatcher.BeginInvoke(DispatcherPriority.Background, ScheduleGit)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Unwatchable repositories use the minute fallback.
        }
    }

    private void ScheduleGit()
    {
        if (_closed || _fullscreenMode || _gitScan != null || _gitFolders.Length == 0) return;
        if (_gitBatch == null)
        {
            _gitBatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _gitBatch.Tick += (_, _) => { _gitBatch.Stop(); _ = RefreshGitAsync(); };
        }
        if (!_gitBatch.IsEnabled) _gitBatch.Start();
    }

    private void RenderGit()
    {
        bool hideNames = SettingsStore.Instance.IncognitoMode;
        GitExpanded.Render(_gitFolders.Length, _gitWorkspace, hideNames, false);
        GitCompact.Render(_gitFolders.Length, _gitWorkspace, hideNames, true);
    }

    private void OnGitClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not GitTile tile || !tile.IsMouseCaptured) return;
        e.Handled = true;
        tile.ReleaseMouseCapture();
        if (!tile.IsMouseOver) return;
        tile.OpenDetails();
        _ = RefreshGitAsync(force: true);
    }

    private async Task RefreshGitAsync(bool force = false)
    {
        if (_gitFolders.Length == 0 || _fullscreenMode || _closed) return;
        if (force) _nextGitFullScan = 0;
        if (_gitScan != null) return;
        var full = _gitWorkspace == null || Environment.TickCount64 >= _nextGitFullScan ||
            _gitWatchers.Count != _gitFolders.Length || _gitWatchers.Any(w => w.Failed) || _gitWorkspace.Incomplete;
        var dirty = _gitWatchers.Where(w => w.Consume()).Select(w => w.Folder).ToArray();
        if (!full && dirty.Length == 0)
        {
            CheckGitReminders();
            return;
        }
        var folders = _gitFolders;
        var pending = full ? folders.Select(f => f.Folder).ToArray() : dirty;
        if (full) _nextGitFullScan = Environment.TickCount64 + 300_000;
        using var scan = new CancellationTokenSource();
        _gitScan = scan;
        try
        {
            var changes = await GitWorkspace.ReadAsync(pending, scan.Token);
            if (_gitScan != scan || scan.IsCancellationRequested || _closed) return;
            var updated = changes.Repositories.ToDictionary(r => r.Folder, StringComparer.OrdinalIgnoreCase);
            var workspace = new GitWorkspace(folders.Select((f, i) => updated.TryGetValue(f.Folder, out var repo)
                ? repo with { Alias = f.Alias } : _gitWorkspace!.Repositories[i]).ToArray());
            if (_gitWorkspace == null || !_gitWorkspace.SameChanges(workspace))
            {
                _gitWorkspace = workspace;
                RenderGit();
            }
            else if (!force)
            {
                GitExpanded.RefreshOpenDetails(pending);
                GitCompact.RefreshOpenDetails(pending);
            }
            CheckGitReminders();
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        finally
        {
            if (_gitScan == scan)
            {
                _gitScan = null;
                if (_gitWatchers.Any(w => w.Pending) || _nextGitFullScan == 0) ScheduleGit();
            }
        }
    }

    private void CheckGitReminders()
    {
        if (_gitWorkspace == null || _gitPreferences?.Reminders != true) return;
        foreach (var repo in _gitWorkspace.Repositories)
        {
            if (repo.Status == null) continue;
            if (!_gitReminders.TryGetValue(repo.Folder, out var tracker))
                _gitReminders[repo.Folder] = tracker = new GitReminderTracker();
            NotificationService.ShowGitReminder(SettingsStore.Instance.IncognitoMode ? Ui.Pick("仓库", "Repository") : repo.DisplayName,
                tracker.Check(repo.Status, DateTimeOffset.UtcNow));
        }
    }
}
