using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ClaudeUsageWidgetProvider;

// Manual GitHub-only check. Never fetch objects, update refs or send a local-only SHA to GitHub.
internal static class GitRemoteCheck
{
    internal static string? RepositoryName(string remote)
    {
        var match = Regex.Match(remote,
            @"\A(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([a-z0-9_-]+/[a-z0-9_.-]+?)(?:\.git)?/?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && match.Groups[1].Value.Split('/')[1] is not ("." or "..") ? match.Groups[1].Value : null;
    }

    // GitHub compares base=local tracking commit to head=live remote. Invert for the local UI.
    internal static string FromComparison(int remoteAhead, int remoteBehind)
    {
        if (remoteAhead < 0 || remoteBehind < 0) throw new InvalidDataException();
        return remoteAhead == 0 && remoteBehind == 0 ? "已同步" : GitRevision.Arrows(remoteBehind, remoteAhead);
    }

    private static string DifferentTips(string counts, bool remoteFirst)
    {
        var parts = counts.Split('\t');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var first) || !int.TryParse(parts[1], out var second) ||
            first < 0 || second < 0 || (first == 0 && second == 0)) return "远端不同";
        return remoteFirst ? FromComparison(first, second) : FromComparison(second, first);
    }

    private static bool IsSha(string value) => value.Length == 40 && value.All(char.IsAsciiHexDigit);

    private static async Task<string> GitHubAsync(string endpoint, string filter, CancellationToken token)
    {
        var start = new ProcessStartInfo(UpdateSecurity.GitHubCli)
        {
            ArgumentList = { "api", "--hostname", "github.com", "--method", "GET", endpoint, "--jq", filter }
        };
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        return (await GitStatus.RunProcessAsync(start, token).ConfigureAwait(false)).Trim();
    }

    internal static async Task<string> CheckAsync(GitRepositoryResult repo, CancellationToken token)
    {
        if (repo.Status == null) return "本地不可用";
        if (repo.Status.Unborn) return "尚无提交";
        if (!File.Exists(UpdateSecurity.GitHubCli)) return "缺少 gh";
        async Task<string> Git(params string[] args) =>
            (await GitStatus.RunAsync(repo.Folder, token, args).ConfigureAwait(false)).TrimEnd('\n', '\r');
        Task<string> ReadHead() => Git("for-each-ref", "--format=%(HEAD)%00%(objectname)%00%(upstream:remotename)%00%(upstream:remoteref)%00%(upstream)",
            "refs/heads/" + repo.Status.Branch);
        try
        {
            var signature = await ReadHead().ConfigureAwait(false);
            var fields = signature.Split('\0');
            if (fields.Length != 5 || fields[0] != "*" || !IsSha(fields[1])) return "分支已变化";
            if (fields[2].Length == 0 || fields[2] == "." || !fields[3].StartsWith("refs/heads/", StringComparison.Ordinal))
                return "未跟踪上游";
            var slug = RepositoryName(await Git("remote", "get-url", "--", fields[2]).ConfigureAwait(false));
            if (slug == null) return "非 GitHub 源";
            var branch = Uri.EscapeDataString(fields[3]["refs/heads/".Length..]);
            var live = await GitHubAsync($"repos/{slug}/git/ref/heads/{branch}", ".object.sha", token).ConfigureAwait(false);
            if (!IsSha(live)) return "核对失败";
            var head = fields[1];
            string result = "已同步";
            if (live != head)
            {
                try
                {
                    var tracking = await Git("rev-parse", "--verify", fields[4]).ConfigureAwait(false);
                    // Only use GitHub Compare for a known tracking SHA. If HEAD has local
                    // commits, count locally instead; missing objects never trigger a fetch.
                    var counts = tracking == head
                        ? await GitHubAsync($"repos/{slug}/compare/{tracking}...{live}?per_page=1",
                            "[.ahead_by,.behind_by] | @tsv", token).ConfigureAwait(false)
                        : await Git("rev-list", "--left-right", "--count", $"{head}...{live}").ConfigureAwait(false);
                    result = DifferentTips(counts, remoteFirst: tracking == head);
                }
                catch (IOException) { result = "远端不同"; }
            }
            return signature == await ReadHead().ConfigureAwait(false) ? result : "分支已变化";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "核对超时"; }
        catch (Exception) when (!token.IsCancellationRequested) { return "核对失败"; }
    }
}
