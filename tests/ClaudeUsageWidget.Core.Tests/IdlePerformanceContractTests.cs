using Xunit;

namespace ClaudeUsageWidget.Core.Tests;

public sealed class IdlePerformanceContractTests
{
    [Fact]
    public void Windows_scheduler_uses_gates_and_reduces_idle_work()
    {
        var source = ReadRepositoryFile("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains("private readonly AsyncOperationGate _refreshGate = new();", source);
        Assert.Contains("_refreshGate.TryRunAsync(RefreshUsageAsync)", source);
        Assert.DoesNotContain("_trayWatchGate", source);
        Assert.DoesNotContain("WatchTrayAsync", source);
        Assert.Contains("Interval = TimeSpan.FromMinutes(1)", source);
        Assert.Contains("Interval = TimeSpan.FromSeconds(1)", source);
        Assert.DoesNotContain("CenteredAppsRefreshIntervalTicks", source);
    }

    [Fact]
    public void Linux_scheduler_uses_one_gate_per_service()
    {
        var source = ReadRepositoryFile("src", "ClaudeUsageWidget.LinuxDaemon", "Program.cs");

        Assert.Contains("private readonly AsyncOperationGate _claudeRefreshGate = new();", source);
        Assert.Contains("private readonly AsyncOperationGate _togglRefreshGate = new();", source);
        Assert.Contains("private readonly AsyncOperationGate _jiraRefreshGate = new();", source);
        Assert.Contains("_claudeRefreshGate.TryRunAsync", source);
        Assert.Contains("_togglRefreshGate.TryRunAsync", source);
        Assert.Contains("_jiraRefreshGate.TryRunAsync", source);
    }

    [Fact]
    public void Plasmoid_polling_is_throttled_and_never_overlaps()
    {
        var source = ReadRepositoryFile("plasmoid", "contents", "ui", "main.qml");

        Assert.Contains("property bool stateRequestInFlight: false", source);
        Assert.Contains("if (root.stateRequestInFlight) return", source);
        Assert.Contains("root.stateRequestInFlight = true", source);
        Assert.Contains("root.stateRequestInFlight = false", source);
        Assert.Contains("interval: 60000", source);
        Assert.Contains("interval: 5000", source);
    }

    private static string ReadRepositoryFile(params string[] path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
            directory = directory.Parent;

        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
        return File.ReadAllText(Path.Combine([root, .. path]));
    }
}
