using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ClaudeUsageWidgetProvider;
using Xunit;

namespace ClaudeUsageWidget.Tests;

// Opt-in only. Run this case alone: other tests would contaminate process-wide counters.
public sealed partial class RefreshEfficiencyTests
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, [Out] ulong[] counters);

    private static long ReadBytes(Process process)
    {
        var counters = new ulong[6];
        Assert.True(GetProcessIoCounters(process.Handle, counters));
        return (long)counters[3]; // Windows process I/O, not physical disk reads.
    }

    [Fact]
    public async Task LocalPerformanceProbe()
    {
        using var process = Process.GetCurrentProcess();
        var init = new ProcessStartInfo("git.exe")
        {
            ArgumentList = { "init", "--quiet", _folder },
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var git = Process.Start(init)!)
        {
            await git.WaitForExitAsync();
            Assert.Equal(0, git.ExitCode);
        }
        File.WriteAllText(Path.Combine(_folder, "untracked.txt"), "test");
        string[] repos = [_folder];
        for (int i = 0; i < 4; i++) await GitWorkspace.ReadAsync(repos, default);
        process.Refresh();
        var handles = process.HandleCount;
        var bytes = ReadBytes(process);
        var gen0 = GC.CollectionCount(0);
        var start = Stopwatch.StartNew();
        for (int i = 0; i < 40; i++)
            Assert.Equal(1, (await GitWorkspace.ReadAsync(repos, default)).Pending);
        process.Refresh();
        Console.WriteLine($"BENCH Git x40: {start.ElapsedMilliseconds} ms, handle delta {process.HandleCount - handles}, " +
            $"process reads {ReadBytes(process) - bytes} bytes, Gen0 collections {GC.CollectionCount(0) - gen0}");

        var now = DateTimeOffset.UtcNow;
        var history = Enumerable.Range(0, 4320).Select(i => new HistoryRecord
        {
            Timestamp = now.AddMinutes((i - 4320) * 10).ToString("O"),
            Limits = new() { ["session-7d"] = 5.2, ["session-5h"] = 17.5 }
        });
        File.WriteAllText(FileName, JsonSerializer.Serialize(history));
        Measure("history load", 5, () =>
        {
            if (new UsageHistoryStore(_folder, TimeProvider.System).GetHistory("test").Count != 4320)
                throw new InvalidDataException();
        });

        var common = Path.Combine(_folder, "common");
        var legacy = Path.Combine(_folder, "legacy");
        var historyDir = Directory.CreateDirectory(Path.Combine(common, "ClaudeUsageWidget", "history"));
        string Resolve(Environment.SpecialFolder folder) => folder == Environment.SpecialFolder.CommonApplicationData ? common : legacy;
        for (var i = 0; i < 8; i++)
            File.WriteAllText(Path.Combine(historyDir.FullName, $"codex_{i}.json"), JsonSerializer.Serialize(history.Take(2400)));
        var settings = new SettingsStore((_, fallback) => fallback, Resolve);
        void CheckLabels(SettingsStore store)
        {
            if (store.GetKnownLabels().Count != 2) throw new InvalidDataException();
        }
        Measure("settings labels cold", 3, () => CheckLabels(new SettingsStore((_, fallback) => fallback, Resolve)));
        Measure("settings labels repeated", 10, () => CheckLabels(settings));

        var sessions = Directory.CreateDirectory(Path.Combine(_folder, "sessions"));
        var records = Enumerable.Range(0, 3200).Select(i => JsonSerializer.Serialize(new
        {
            timestamp = now.AddMilliseconds((i - 3199) * 75),
            payload = new
            {
                rate_limits = new
                {
                    limit_id = "codex",
                    primary = new { used_percent = i == 3199 ? 32 : 7, window_minutes = 300, resets_at = now.AddHours(2).ToUnixTimeSeconds() }
                }
            }
        }));
        File.WriteAllLines(Path.Combine(sessions.FullName, "recent.jsonl"), records);
        Measure("Codex uncached parse", 10, () =>
        {
            if (CodexSessionUsageReader.TryReadLatestSnapshot(_folder, now)?.Limits.Single().Utilization != 32)
                throw new InvalidDataException();
        });

        var active = Path.Combine(sessions.FullName, "recent.jsonl");
        var cache = new Dictionary<string, CodexSessionUsageReader.CachedFile>();
        var appended = 0;
        Measure("Codex append and read", 10, () =>
        {
            var time = now.AddSeconds(++appended);
            var line = JsonSerializer.Serialize(new
            {
                timestamp = time,
                payload = new
                {
                    rate_limits = new
                    {
                        limit_id = "codex",
                        primary = new { used_percent = appended, window_minutes = 300, resets_at = now.AddHours(2).ToUnixTimeSeconds() }
                    }
                }
            });
            File.AppendAllText(active, line + "\n");
            var data = CodexSessionUsageReader.TryReadLatestSnapshot(_folder, time, cache);
            if (data?.Limits.Single().Utilization != appended || data.ObservedAt != time) throw new InvalidDataException();
        });

        // The main rollout has a valid quota. Other active sessions can contain only
        // token events for a different bucket, never valid for the primary panel.
        var secondary = records.Take(600).Select(line => line.Replace("\"codex\"", "\"codex_bengalfox\"")).ToArray();
        for (int i = 0; i < 4; i++)
            File.WriteAllLines(Path.Combine(sessions.FullName, $"extra-{i}.jsonl"), secondary);
        var checkTime = now.AddSeconds(appended);
        Measure("Codex repeated, one primary and four other sessions", 10, () =>
        {
            var data = CodexSessionUsageReader.TryReadLatestSnapshot(_folder, checkTime, cache);
            if (data?.Limits.Single().Utilization != appended || data.ObservedAt != checkTime) throw new InvalidDataException();
        });

        RunSta(() =>
        {
            var (window, accounts, draw, _) = Taskbar(5);
            foreach (var account in accounts)
            {
                account.LastUsage!.Limits = [
                    new() { Label = "session-5h", Utilization = 22, ResetsAt = now.AddHours(3) },
                    new() { Label = "session-7d", Utilization = 70, ResetsAt = now.AddDays(1) }
                ];
            }
            draw();
            Measure("logos", 100, () => AccountPanel.CreateServiceLogo(ServiceType.Codex));
            Measure("unchanged", 100, draw);
            Measure("one account changed", 100, () =>
            {
                var limit = accounts[0].LastUsage!.Limits[0];
                limit.Utilization = limit.Utilization == 22 ? 25 : 22;
                draw();
            });
            GC.KeepAlive(window);
        });
    }

    private static void Measure(string name, int count, Action action)
    {
        for (int i = 0; i < 4; i++) action();
        var times = new double[7];
        var bytes = new long[7];
        for (int round = 0; round < times.Length; round++)
        {
            var start = Stopwatch.GetTimestamp();
            var initial = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++) action();
            bytes[round] = GC.GetAllocatedBytesForCurrentThread() - initial;
            times[round] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine($"BENCH {name} x{count}: median {times[3]:F3} ms, {bytes[3]} allocated bytes, max {times[^1]:F3} ms");
    }
}
