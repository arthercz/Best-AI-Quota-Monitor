using System.Diagnostics;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

public sealed class GitStatusTests
{
    [Fact]
    public void CountsFilesOnceAndSkipsTheOldNameOfARename()
    {
        var status = GitStatus.Parse("## feature/ui...origin/feature/ui [ahead 1]\0MM both\0R  new\0?? old\0?? new\nfile\0UU conflict\0 D deleted\0");
        Assert.Equal("feature/ui", status.Branch);
        Assert.Equal(5, status.Pending);
        Assert.Equal(2, status.Staged);
        Assert.Equal(2, status.Modified);
        Assert.Equal(1, status.Untracked);
        Assert.Equal(1, status.Conflicts);
        Assert.DoesNotContain("deleted", status.Description);
        Assert.Equal(["M", "R", "U", "!", "D"], status.Changes.Select(c => c.Code));
        Assert.Equal("new", status.Changes[1].Path);
        Assert.Equal("new\nfile", status.Changes[2].Path);
        Assert.Equal("MM", status.Changes[0].XY);
    }

    [Theory]
    [InlineData("## No commits yet on main\0", "main")]
    [InlineData("## HEAD (no branch)\0", "HEAD")]
    public void SupportsCleanAndUnbornBranches(string text, string branch)
    {
        var status = GitStatus.Parse(text);
        Assert.Equal(0, status.Pending);
        Assert.Equal(branch, status.Branch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("## main\0R  incomplete\0")]
    [InlineData("## main\0 M partial")]
    public void TruncatedStatusIsNotClean(string text) =>
        Assert.Throws<InvalidDataException>(() => GitStatus.Parse(text));

    [Fact]
    public void WorkspaceSumsRepositoriesWithoutMergingEqualRelativePaths()
    {
        var left = GitStatus.Parse("## custom\0" + string.Concat(Enumerable.Range(0, 27).Select(i => $" M dir/{i}.cs\0")));
        var right = GitStatus.Parse("## main\0 M dir/0.cs\0?? other.md\0");
        var report = new GitWorkspace([new("one", left, null), new("two", right, null)]);
        Assert.Equal(29, report.Pending);
        Assert.Equal(28, report.Modified);
        Assert.Equal(1, report.Untracked);
        Assert.Equal("29", report.Badge);
        Assert.Equal(27, report.Repositories[0].Status!.Changes.Count);
        Assert.Equal(2, report.Repositories[1].Status!.Changes.Count);
    }

    [Fact]
    public void UnavailableRepositoriesNeverLookCleanOrHideHealthyChanges()
    {
        var failed = new GitRepositoryResult("bad", null, "不可用");
        var good = new GitRepositoryResult("ok", GitStatus.Parse("## main\0 M foo\0"), null);
        Assert.Equal("!", new GitWorkspace([failed]).Badge);
        Assert.Equal("1+", new GitWorkspace([good, failed]).Badge);
        Assert.NotEqual("0", new GitWorkspace([new("clean", GitStatus.Parse("## main\0"), null), failed]).Badge);
    }

    [Fact]
    public void MultiSelectionHonorsExistingSingleFolderAndDeduplicatesWindowsPaths()
    {
        Assert.Empty(GitWorkspace.Folders(""));
        Assert.Equal([@"C:\My Project"], GitWorkspace.Folders(@"C:\My Project"));
        Assert.Equal([@"C:\My Project", @"C:\other"], GitWorkspace.Folders("C:\\My Project\\\r\nc:\\my project\nC:\\other"));
    }

    [Fact]
    public void SameCountsButDifferentFilesRefreshThePreview()
    {
        static GitWorkspace Result(string file) => new([new("repo", GitStatus.Parse($"## main\0 M {file}\0"), null)]);
        Assert.True(Result("a.cs").SameChanges(Result("a.cs")));
        Assert.False(Result("a.cs").SameChanges(Result("b.cs")));
    }

    [Fact]
    public void DetailLimitDoesNotTruncateTheBadge()
    {
        var status = GitStatus.Parse("## main\0" + string.Concat(Enumerable.Range(0, 500).Select(i => $"?? {i}.txt\0")));
        Assert.Equal(500, status.Pending);
        Assert.Equal(100, status.Changes.Count);
    }

    [Fact]
    public async Task LocalGitReportsIndexAndWorktreeWithoutChangingTheIndex()
    {
        var dir = Directory.CreateTempSubdirectory("widget git ");
        try
        {
            void Git(params string[] args)
            {
                var start = new ProcessStartInfo("git") { WorkingDirectory = dir.FullName, UseShellExecute = false };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                Assert.True(process.WaitForExit(10000));
                Assert.Equal(0, process.ExitCode);
            }
            Git("init", "--quiet", "--initial-branch=main");
            var file = Path.Combine(dir.FullName, "文件 1.txt");
            File.WriteAllText(file, "one");
            Git("add", "--", "文件 1.txt");
            File.AppendAllText(file, "two");
            File.WriteAllText(Path.Combine(dir.FullName, "new.txt"), "untracked");
            var index = Path.Combine(dir.FullName, ".git", "index");
            var before = File.ReadAllBytes(index);
            var status = await GitStatus.ReadAsync(dir.FullName, CancellationToken.None);
            Assert.Equal(2, status.Pending);
            Assert.Equal(1, status.Staged);
            Assert.Equal(1, status.Modified);
            Assert.Equal(1, status.Untracked);
            Assert.Contains(status.Changes, c => c.Path == "文件 1.txt" && c.Code == "A");
            Assert.Contains(status.Changes, c => c.Path == "new.txt" && c.Code == "U");
            var combined = await GitWorkspace.ReadAsync([dir.FullName, Path.Combine(dir.FullName, "missing")], CancellationToken.None);
            Assert.Equal("2+", combined.Badge);
            Assert.NotNull(combined.Repositories[1].Error);
            Assert.Equal(before, File.ReadAllBytes(index));
            Assert.False(File.Exists(index + ".lock"));
        }
        finally
        {
            // Loose Git objects are read-only on Windows.
            foreach (var path in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                path.IsReadOnly = false;
            dir.Delete(true);
        }
    }
}
