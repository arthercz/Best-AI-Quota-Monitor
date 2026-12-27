using Xunit;

namespace ClaudeUsageWidget.Core.Tests;

public sealed class QmlSaveContractTests
{
    [Fact]
    public void ConfigSave_RunsSuccessCallbackOnlyAfterSuccessfulResponse()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            root, "plasmoid", "contents", "ui", "ConfigPageBase.qml"));

        Assert.Contains("if (data && !error)", source);
        Assert.Contains("if (onError)", source);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
