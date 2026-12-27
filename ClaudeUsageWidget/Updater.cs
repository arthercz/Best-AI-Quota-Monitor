using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ClaudeUsageWidgetProvider;

internal sealed class UpdateInfo
{
    public string Version { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string ChecksumUrl { get; init; } = "";
    public bool CanAutoInstall =>
        !string.IsNullOrWhiteSpace(DownloadUrl) && !string.IsNullOrWhiteSpace(ChecksumUrl);
}

internal static class Updater
{
    private static Task<UpdateInfo?>? _checkTask;

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    // Deduplicates concurrent callers; FreshCheckAsync bypasses cache
    public static Task<UpdateInfo?> CheckAsync() =>
        _checkTask ??= DoCheckAsync();

    public static Task<UpdateInfo?> FreshCheckAsync() =>
        _checkTask = DoCheckAsync();

    private static async Task<UpdateInfo?> DoCheckAsync()
    {
        try
        {
            if (!File.Exists(UpdateSecurity.GitHubCli)) return null;
            var start = new ProcessStartInfo(UpdateSecurity.GitHubCli)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                ArgumentList = { "api", "--hostname", "github.com", $"repos/{UpdateSecurity.Repo}/releases/latest" }
            };
            start.Environment["GH_PROMPT_DISABLED"] = "1";
            using var process = Process.Start(start);
            if (process == null) return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancel = timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            });
            using var output = process.StandardOutput;
            var json = await output.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) return null;
            var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            return UpdateSecurity.ParseRelease(json, arch);
        }
        catch { }
        return null;
    }

    public static void LaunchUpdaterTerminal(UpdateInfo update)
    {
        if (!update.CanAutoInstall)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = $"https://github.com/{UpdateSecurity.Repo}/releases/latest",
                UseShellExecute = true
            });
            return;
        }

        var currentExe = Environment.ProcessPath!;
        var currentPid = Environment.ProcessId;
        var workDir = Path.Combine(Path.GetTempPath(), "ClaudeUsageWidget", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var scriptPath = Path.Combine(workDir, "install-update.ps1");
        var tempExe = Path.Combine(workDir, "update.exe");
        var checksumFile = Path.Combine(workDir, "update.exe.sha256");
        var backupExe = Path.Combine(workDir, "backup.exe");
        var script = UpdateSecurity.BuildInstallerScript(
            update, currentExe, currentPid, tempExe, checksumFile, backupExe, scriptPath);

        File.WriteAllText(scriptPath, script);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            UseShellExecute = true
        });

    }
}
