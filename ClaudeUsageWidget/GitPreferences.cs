using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeUsageWidgetProvider;

internal sealed record GitFolder(string Folder, string Alias = "", bool Paused = false)
{
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Path.GetFileName(Folder) : Alias.Trim();
}

internal sealed record GitPreferences(GitFolder[] Folders, bool Enabled = true, bool Reminders = false)
{
    [JsonIgnore]
    internal GitFolder[] Active => Enabled ? Folders.Where(f => !f.Paused).ToArray() : [];

    internal static GitPreferences Load(string? json, string legacy)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<GitPreferences>(json);
                if (saved?.Folders != null && saved.Folders.All(f => f != null && !string.IsNullOrWhiteSpace(f.Folder)))
                    return saved with { Folders = saved.Folders.DistinctBy(f => f.Folder, StringComparer.OrdinalIgnoreCase).ToArray() };
            }
            catch (JsonException) { }
        }
        return new(GitWorkspace.Folders(legacy).Select(path => new GitFolder(path)).ToArray());
    }

    internal string Serialize() => JsonSerializer.Serialize(this);

    internal GitPreferences Add(IEnumerable<string> paths) => this with
    {
        Folders = Folders.Concat(paths.Select(path => new GitFolder(path)))
            .DistinctBy(r => r.Folder, StringComparer.OrdinalIgnoreCase).ToArray()
    };

    internal GitPreferences Edit(int index, GitFolder item)
    {
        var next = Folders.ToArray();
        next[index] = item;
        return this with { Folders = next };
    }

    internal GitPreferences Remove(int index) => this with { Folders = Folders.Where((_, i) => i != index).ToArray() };
    internal GitPreferences Pin(int index) => this with { Folders = [Folders[index], .. Folders.Where((_, i) => i != index)] };
}

// Opt-in, per repository and per running session. Never persist file paths in notifications.
internal sealed class GitReminderTracker
{
    private DateTimeOffset? _dirtySince, _aheadSince;
    private bool _dirtySent, _aheadSent, _conflictSent, _manySent;

    internal List<string> Check(GitStatus status, DateTimeOffset now)
    {
        var messages = new List<string>();
        if (status.Pending == 0) _dirtySince = null;
        else _dirtySince ??= now;
        if (status.Ahead == 0) _aheadSince = null;
        else _aheadSince ??= now;
        void Notify(bool active, ref bool sent, string message)
        {
            if (active && !sent) messages.Add(message);
            sent = active;
        }
        Notify(status.Conflicts > 0, ref _conflictSent, Ui.Pick("存在合并冲突", "Merge conflicts detected"));
        Notify(status.Pending >= 50, ref _manySent, Ui.Pick("待提交文件已达 50 个", "50 or more pending files"));
        Notify(now - _dirtySince >= TimeSpan.FromHours(2), ref _dirtySent, Ui.Pick("已有 2 小时未清空工作区变更", "Uncommitted changes for 2 hours"));
        Notify(now - _aheadSince >= TimeSpan.FromMinutes(30), ref _aheadSent, Ui.Pick("本地分支已领先 30 分钟，请检查是否需要推送", "Local branch ahead for 30 minutes. Check whether to push."));
        return messages;
    }
}
