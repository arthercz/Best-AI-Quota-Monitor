using System.Diagnostics;
using System.Text;

namespace ClaudeUsageWidgetProvider;

internal sealed record GitChange(string Path, string XY)
{
    private string DisplayPath => Path.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
    public string FileName => System.IO.Path.GetFileName(DisplayPath);
    public string DirectoryName
    {
        get
        {
            var path = DisplayPath;
            int slash = path.LastIndexOf('/');
            return slash < 0 ? Ui.Pick("根目录", "Root") : path[..slash];
        }
    }
    public string Detail => $"{DisplayPath}\n{Ui.Pick("Git 状态：", "Git status: ")}{XY}";
    public bool Matches(string query, string filter) =>
        DisplayPath.Contains(query, StringComparison.OrdinalIgnoreCase) && filter switch
        {
            "已暂存" => Code is not ("U" or "!") && XY[0] != ' ',
            "未暂存" => Code is not ("U" or "!") && XY[1] != ' ',
            "未跟踪" => Code == "U",
            "冲突" => Code == "!",
            _ => true
        };
    public string Caption => Code switch
    {
        "M" => Ui.Pick("M 修改", "M Edited"),
        "U" => Ui.Pick("U 未跟踪", "U New"),
        "A" => Ui.Pick("A 新增", "A Added"),
        "D" => Ui.Pick("D 删除", "D Deleted"),
        "R" => Ui.Pick("R 重命名", "R Moved"),
        "C" => Ui.Pick("C 复制", "C Copied"),
        "T" => Ui.Pick("T 类型", "T Type"),
        "!" => Ui.Pick("! 冲突", "! Conflict"),
        _ => Code
    };

    public string Code => XY switch
    {
        "??" => "U",
        "AA" or "DD" => "!",
        _ when XY.Contains('U') => "!",
        _ => (XY[0] == ' ' ? XY[1] : XY[0]).ToString()
    };
}

internal sealed record GitRepositoryResult(string Folder, GitStatus? Status, string? Error, string Alias = "")
{
    internal string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Path.GetFileName(Folder) : Alias.Trim();
}

internal sealed class GitWorkspace(IReadOnlyList<GitRepositoryResult> repositories)
{
    internal IReadOnlyList<GitRepositoryResult> Repositories { get; } = repositories;
    internal int Pending { get; } = repositories.Sum(r => r.Status?.Pending ?? 0);
    internal int Staged { get; } = repositories.Sum(r => r.Status?.Staged ?? 0);
    internal int Modified { get; } = repositories.Sum(r => r.Status?.Modified ?? 0);
    internal int Untracked { get; } = repositories.Sum(r => r.Status?.Untracked ?? 0);
    internal int Conflicts { get; } = repositories.Sum(r => r.Status?.Conflicts ?? 0);
    internal int Ahead { get; } = repositories.Sum(r => r.Status?.Ahead ?? 0);
    internal int Behind { get; } = repositories.Sum(r => r.Status?.Behind ?? 0);
    internal bool Incomplete { get; } = repositories.Any(r => r.Status == null);
    internal string Badge => Incomplete ? (Pending == 0 ? "!" : $"{Pending}+") : Pending.ToString();
    internal string Summary => Ui.English
        ? Incomplete ? (Pending == 0 ? "Unavailable" : $"{Pending}+ pending") : Pending == 0 ? "Clean tree" : $"{Pending} pending"
        : Incomplete ? (Pending == 0 ? "状态不可用" : $"至少 {Pending} 个待提交") : Pending == 0 ? "工作区干净" : $"{Pending} 个待提交";
    internal string Description => GitStatus.Describe(Staged, Modified, Untracked, Conflicts);

    // Keep scroll position and collapsed groups when a refresh returns the same file list.
    internal bool SameChanges(GitWorkspace other) =>
        Repositories.Count == other.Repositories.Count && Repositories.Zip(other.Repositories).All(pair =>
            pair.First.Folder == pair.Second.Folder && pair.First.Error == pair.Second.Error &&
            pair.First.Alias == pair.Second.Alias && pair.First.Status?.SyncText == pair.Second.Status?.SyncText &&
            pair.First.Status?.Branch == pair.Second.Status?.Branch &&
            pair.First.Status?.Pending == pair.Second.Status?.Pending &&
            pair.First.Status?.Description == pair.Second.Status?.Description &&
            (pair.First.Status == null || pair.First.Status.Changes.SequenceEqual(pair.Second.Status!.Changes)));

    // Windows paths cannot contain newlines. This also reads the original one-folder setting.
    internal static string[] Folders(string selection) => selection
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static async Task<GitWorkspace> ReadAsync(string[] folders, CancellationToken token)
    {
        var results = new GitRepositoryResult[folders.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token };
        await Parallel.ForEachAsync(Enumerable.Range(0, folders.Length), options, async (index, ct) =>
        {
            var folder = folders[index];
            try
            {
                var status = await GitStatus.ReadAsync(folder, ct).ConfigureAwait(false);
                results[index] = new(folder, status, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                results[index] = new(folder, null, ex switch
                {
                    OperationCanceledException => "检查超时",
                    InvalidDataException => "请检查仓库根目录或大小",
                    System.ComponentModel.Win32Exception => "请检查 Git 安装",
                    _ => "请检查仓库与权限"
                });
            }
        }).ConfigureAwait(false);
        return new GitWorkspace(results);
    }
}

internal sealed record GitStatus(string Branch, int Pending, int Staged, int Modified, int Untracked, int Conflicts)
{
    internal IReadOnlyList<GitChange> Changes { get; init; } = [];
    internal int Ahead { get; init; }
    internal int Behind { get; init; }
    internal string SyncText { get; init; } = "未跟踪上游";
    internal bool Unborn { get; init; }
    public string Description => Describe(Staged, Modified, Untracked, Conflicts);
    internal static string Describe(int staged, int modified, int untracked, int conflicts) =>
        Ui.English ? $"Staged {staged}  ·  Unstaged {modified}\nUntracked {untracked}  ·  Conflicts {conflicts}" :
        $"已暂存 {staged}  ·  未暂存 {modified}\n未跟踪 {untracked}  ·  冲突 {conflicts}";

    // Porcelain v1 -z: paths are opaque. Renames and copies consume a second NUL field.
    internal static GitStatus Parse(string text, int previewLimit = 100)
    {
        var end = text.IndexOf('\0');
        if (end < 4 || !text.StartsWith("## ", StringComparison.Ordinal))
            throw new InvalidDataException();
        var header = text[3..end].Split("...", 2);
        var branch = header[0];
        bool unborn = branch.StartsWith("No commits yet on ", StringComparison.Ordinal) ||
            branch.StartsWith("Initial commit on ", StringComparison.Ordinal);
        int ahead = 0, behind = 0;
        var sync = "未跟踪上游";
        if (unborn) { branch = branch[18..]; sync = "尚无提交"; }
        else if (branch == "HEAD (no branch)") { branch = "HEAD"; sync = "分离 HEAD"; }
        else if (header.Length == 2)
        {
            var bracket = header[1].IndexOf(" [", StringComparison.Ordinal);
            var tracking = bracket < 0 ? "" : header[1][(bracket + 2)..].TrimEnd(']');
            sync = tracking switch { "" => "远端未核对", "gone" => "上游已移除", _ => "状态未知" };
            foreach (var field in tracking.Split(", "))
            {
                var parts = field.Split(' ');
                if (parts.Length != 2 || !int.TryParse(parts[1], out int n) || n < 1) continue;
                if (parts[0] == "ahead") ahead = n;
                if (parts[0] == "behind") behind = n;
            }
            if (ahead + behind > 0) sync = GitRevision.Arrows(ahead, behind);
        }

        var changes = new List<GitChange>();
        int pending = 0, staged = 0, modified = 0, untracked = 0, conflicts = 0;
        var rest = text.AsSpan(end + 1);
        while (!rest.IsEmpty)
        {
            end = rest.IndexOf('\0');
            if (end < 4 || rest[2] != ' ') throw new InvalidDataException();
            var x = rest[0];
            var y = rest[1];
            var entry = rest[..end];
            rest = rest[(end + 1)..];
            if (x == '!' && y == '!') continue;
            // Keep the preview bounded while counting every record, even for large repos.
            if (changes.Count < previewLimit) changes.Add(new GitChange(entry[3..].ToString(), entry[..2].ToString()));
            pending++;
            if (x == '?' && y == '?') untracked++;
            else if (x == 'U' || y == 'U' || (x == y && x is 'A' or 'D')) conflicts++;
            else
            {
                if (x != ' ') staged++;
                if (y != ' ') modified++;
                if (x is 'R' or 'C' || y is 'R' or 'C')
                {
                    end = rest.IndexOf('\0');
                    if (end < 1) throw new InvalidDataException();
                    rest = rest[(end + 1)..];
                }
            }
        }
        return new GitStatus(branch, pending, staged, modified, untracked, conflicts)
        {
            Changes = changes,
            Ahead = ahead,
            Behind = behind,
            SyncText = sync,
            Unborn = unborn
        };
    }

    internal static async Task<GitStatus> ReadAsync(string folder, CancellationToken cancellationToken, int previewLimit = 100)
    {
        var text = await RunAsync(folder, cancellationToken, "status", "--porcelain=v1", "--branch", "--ahead-behind", "-z", "--untracked-files=all").ConfigureAwait(false);
        return Parse(text, previewLimit);
    }

    internal static async Task<string> RunAsync(string folder, CancellationToken cancellationToken, params string[] args)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Path.Exists(Path.Combine(folder, ".git")))
            throw new InvalidDataException("请选择本地仓库根目录");

        var start = new ProcessStartInfo("git.exe")
        {
            ArgumentList = { "--no-optional-locks", "--no-pager", "-c", "core.fsmonitor=false", "-C", folder }
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // Do not inherit a different checkout/index from the shell that launched the widget.
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            start.Environment.Remove(key);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return await RunProcessAsync(start, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> RunProcessAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.RedirectStandardError = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Git");
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var cancel = timeout.Token.Register(Stop);
        // Process.Dispose does not own readers accessed directly through StandardOutput/Error.
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var errors = error.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            var text = new StringBuilder();
            var buffer = new char[8192];
            int count;
            while ((count = await output.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (text.Length + count > 4 * 1024 * 1024) throw new InvalidDataException("Git 状态过大");
                text.Append(buffer, 0, count);
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("Git 状态不可用");
            return text.ToString();
        }
        finally
        {
            Stop();
            await errors.ConfigureAwait(false);
        }
    }
}
