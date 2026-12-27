namespace ClaudeUsageWidgetProvider;

// One pending signal per repository, even if a build writes thousands of files.
internal sealed class GitFolderWatch : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly Action _signal;
    private int _pending;
    private volatile bool _disposed;
    private volatile bool _failed;

    public string Folder => _watcher.Path;
    public bool Failed => _failed;
    public bool Pending => Volatile.Read(ref _pending) != 0;

    public GitFolderWatch(string folder, Action signal)
    {
        _signal = signal;
        _watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        _watcher.Changed += Changed;
        _watcher.Created += Changed;
        _watcher.Deleted += Changed;
        _watcher.Renamed += Changed;
        _watcher.Error += (_, _) => { _failed = true; Signal(); };
        try { _watcher.EnableRaisingEvents = true; }
        catch { _watcher.Dispose(); throw; }
    }

    private void Changed(object sender, FileSystemEventArgs e)
    {
        if (e.Name is { } path && (path.Equals(@".git\index.lock", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@".git\objects\", StringComparison.OrdinalIgnoreCase))) return;
        Signal();
    }

    private void Signal()
    {
        if (!_disposed && Interlocked.Exchange(ref _pending, 1) == 0) _signal();
    }

    internal bool Consume() => Interlocked.Exchange(ref _pending, 0) != 0;

    public void Dispose()
    {
        _disposed = true;
        _watcher.Dispose();
        Consume();
    }
}
