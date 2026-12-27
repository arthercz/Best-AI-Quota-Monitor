using System.Diagnostics;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GitMonitorTests
{
    [Fact]
    public void SavedAliasesSurvivePausingAndOldSelectionsRemainReadable()
    {
        var old = GitPreferences.Load(null, "C:\\Projects\\one\nC:\\Projects\\two");
        var next = old.Add([@"c:\projects\One", @"C:\Projects\third"]);
        Assert.Equal(3, next.Folders.Length);
        next = next.Edit(1, next.Folders[1] with { Alias = "前端" }).Pin(1);
        Assert.Equal("前端", next.Active[0].DisplayName);
        var off = GitPreferences.Load((next with { Enabled = false }).Serialize(), "");
        Assert.Empty(off.Active);
        Assert.Equal(3, off.Folders.Length);
        Assert.Equal("前端", off.Folders[0].DisplayName);
        var paused = next.Edit(0, next.Folders[0] with { Paused = true });
        Assert.Equal("one", paused.Active[0].DisplayName);
        Assert.Equal(2, paused.Remove(0).Folders.Length);
        Assert.Equal(2, old.Folders.Length);
    }

    [Theory]
    [InlineData("main...origin/main [ahead 2, behind 3]", 2, 3, "↑2 ↓3")]
    [InlineData("feature/ui...origin/feature/ui [ahead 1]", 1, 0, "↑1")]
    [InlineData("main...remote/main [behind 3]", 0, 3, "↓3")]
    [InlineData("main...origin/main", 0, 0, "远端未核对")]
    [InlineData("main...origin/main [gone]", 0, 0, "上游已移除")]
    [InlineData("main", 0, 0, "未跟踪上游")]
    [InlineData("HEAD (no branch)", 0, 0, "分离 HEAD")]
    public void ParsesLocalTrackingStateWithoutNetwork(string header, int ahead, int behind, string label)
    {
        var status = GitStatus.Parse("## " + header + "\0");
        Assert.Equal(ahead, status.Ahead);
        Assert.Equal(behind, status.Behind);
        Assert.Equal(label, status.SyncText);
    }

    [Fact]
    public void AQuietWorkingTreeIsNotProofOfRemoteSync()
    {
        var local = GitStatus.Parse("## main...origin/main\0");
        Assert.Equal(0, local.Pending);
        Assert.DoesNotContain("已同步", local.SyncText);
        Assert.Equal("↓22", GitRemoteCheck.FromComparison(22, 0));
        Assert.Equal("↑3 ↓2", GitRemoteCheck.FromComparison(2, 3));
        Assert.Equal("↑5", GitRemoteCheck.FromComparison(0, 5));
        Assert.Equal("已同步", GitRemoteCheck.FromComparison(0, 0));
        Assert.Throws<InvalidDataException>(() => GitRemoteCheck.FromComparison(-1, 0));
    }

    [Theory]
    [InlineData("https://github.com/team/widget.git", "team/widget")]
    [InlineData("git@github.com:team/widget.git", "team/widget")]
    [InlineData("ssh://git@github.com/team/ui-tools", "team/ui-tools")]
    [InlineData("https://other.example/team/widget", null)]
    [InlineData("https://github.com/team/..", null)]
    [InlineData("https://github.com/team/widget?x=y", null)]
    public void CheckUsesOnlyExplicitGithubRepoNames(string remote, string? expected) =>
        Assert.Equal(expected, GitRemoteCheck.RepositoryName(remote));

    [Fact]
    public void MixedFilesCanBeFoundByPathAndEitherStatus()
    {
        var status = GitStatus.Parse("## main\0MM src/One.cs\0?? src/new.txt\0UU merge.cs\0A  added.md\0");
        Assert.Equal(2, status.Changes.Count(c => c.Matches("", "已暂存")));
        Assert.Equal("One.cs", Assert.Single(status.Changes, c => c.Matches("SRC/one", "未暂存")).FileName);
        Assert.Single(status.Changes, c => c.Matches("", "未跟踪"));
        Assert.Single(status.Changes, c => c.Matches("", "冲突"));
        Assert.DoesNotContain(status.Changes, c => c.Matches(".md", "未暂存"));
    }

    [Fact]
    public void NumstatHandlesBinaryTabsAndRenamedPaths()
    {
        var lines = GitRevision.ParseNumstat("3\t2\tsrc/one.cs\0-\t-\timage.png\01\t0\t\0old.cs\0new.cs\0" + "4\t1\twith\ttab\0");
        Assert.Equal(8L, lines.Added);
        Assert.Equal(3L, lines.Removed);
        Assert.Equal(1, lines.Binary);
        Assert.Throws<InvalidDataException>(() => GitRevision.ParseNumstat("5\t2\t\0old\0"));
    }

    [Fact]
    public async Task PickerFindsDirectChildrenDespiteEmptyGitMarkerAndNormalizesNestedSelections()
    {
        var workspace = Directory.CreateTempSubdirectory("widget picker ");
        try
        {
            workspace.CreateSubdirectory(".git"); // The real workspace has an empty .git, not a repository.
            var first = workspace.CreateSubdirectory("项目 A");
            var second = workspace.CreateSubdirectory("repo two");
            var nested = first.CreateSubdirectory("src/ui");
            var plain = workspace.CreateSubdirectory("docs");
            foreach (var repo in new[] { first, second })
            {
                var start = new ProcessStartInfo("git.exe")
                {
                    ArgumentList = { "init", "--template=", "--quiet", repo.FullName },
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                    start.Environment.Remove(key);
                using var git = Process.Start(start)!;
                Assert.True(git.WaitForExit(10000));
                Assert.Equal(0, git.ExitCode);
            }
            var roots = await GitDiscovery.FindAsync([workspace.FullName], default);
            Assert.Equal(2, roots.Folders.Count);
            Assert.Contains(first.FullName, roots.Folders);
            Assert.Contains(second.FullName, roots.Folders);
            Assert.DoesNotContain(workspace.FullName, roots.Folders);
            Assert.True(roots.NeedsConfirmation);
            var exact = await GitDiscovery.FindAsync([first.FullName, second.FullName], default);
            Assert.False(exact.NeedsConfirmation);
            Assert.Equal([first.FullName, second.FullName], exact.Folders);
            var mixed = await GitDiscovery.FindAsync([nested.FullName, first.FullName, plain.FullName, Path.Combine(second.FullName, ".git")], default);
            Assert.Equal([first.FullName, second.FullName], mixed.Folders);
            Assert.Equal(1, mixed.Skipped);
            Assert.True(mixed.NeedsConfirmation);
            Assert.Empty((await GitDiscovery.FindAsync([plain.FullName, @"\\server\share"], default)).Folders);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GitDiscovery.FindAsync([workspace.FullName], new CancellationToken(true)));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task FileWatcherCoalescesEventsAndStopsWhenDisposed()
    {
        var dir = Directory.CreateTempSubdirectory("widget-watch-");
        try
        {
            using var signals = new SemaphoreSlim(0);
            using var watch = new GitFolderWatch(dir.FullName, () => signals.Release());
            for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(dir.FullName, $"f{i}.txt"), "test");
            Assert.True(await signals.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(watch.Pending);
            Assert.Equal(0, signals.CurrentCount);
            Assert.True(watch.Consume());
            File.AppendAllText(Path.Combine(dir.FullName, "f0.txt"), "more");
            Assert.True(await signals.WaitAsync(TimeSpan.FromSeconds(5)));
            watch.Dispose();
            File.WriteAllText(Path.Combine(dir.FullName, "paused.txt"), "test");
            Assert.False(watch.Pending);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RealRepositoryReportsCommitAndNetTrackedLinesOnly()
    {
        var dir = Directory.CreateTempSubdirectory("widget-git-summary-");
        try
        {
            void Git(params string[] args)
            {
                var start = new ProcessStartInfo("git.exe") { WorkingDirectory = dir.FullName, UseShellExecute = false };
                foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                    start.Environment.Remove(key);
                start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var git = Process.Start(start)!;
                Assert.True(git.WaitForExit(10000));
                Assert.Equal(0, git.ExitCode);
            }
            Git("init", "-q", "--template=", "--initial-branch=main");
            var path = Path.Combine(dir.FullName, "文件.txt");
            File.WriteAllText(path, "1\n2\n");
            Git("add", "--", "文件.txt");
            Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "first sample");
            File.WriteAllText(path, "1\n3\n4\n");
            File.WriteAllText(Path.Combine(dir.FullName, "untracked.md"), "ignored by numstat\n");
            var revision = await GitRevision.ReadAsync(dir.FullName, CancellationToken.None);
            Assert.Equal("first sample", revision.Subject);
            Assert.Equal(2, revision.Added);
            Assert.Equal(1, revision.Removed);
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
            dir.Delete(true);
        }
    }

    [Fact]
    public void RemindersAreDeduplicatedUntilResolvedAndOnlyForEnabledRules()
    {
        var tracker = new GitReminderTracker();
        var start = DateTimeOffset.UnixEpoch;
        var dirty = GitStatus.Parse("## main...up/main [ahead 2]\0 M pending.cs\0");
        Assert.Empty(tracker.Check(dirty, start));
        Assert.Single(tracker.Check(dirty, start.AddMinutes(30)));
        Assert.Empty(tracker.Check(dirty, start.AddMinutes(45)));
        Assert.Single(tracker.Check(dirty, start.AddHours(2)));
        Assert.Empty(tracker.Check(dirty, start.AddHours(4)));
        Assert.Empty(tracker.Check(GitStatus.Parse("## main...up/main\0"), start.AddHours(5)));
        var conflict = GitStatus.Parse("## main\0UU a\0");
        Assert.Single(tracker.Check(conflict, start.AddHours(6)));
        Assert.Empty(tracker.Check(conflict, start.AddHours(7)));
    }
}
