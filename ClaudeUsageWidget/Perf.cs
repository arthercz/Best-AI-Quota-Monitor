namespace ClaudeUsageWidgetProvider;

/// <summary>
/// Opt-in performance timing logs. Enabled by setting the CLAUDE_WIDGET_PERFLOG
/// environment variable to "1". Writes next to the crash log via Program.WriteCrashLog.
/// </summary>
internal static class Perf
{
    private static readonly bool Enabled =
        string.Equals(Environment.GetEnvironmentVariable("CLAUDE_WIDGET_PERFLOG"), "1",
            StringComparison.Ordinal);

    public static void Log(string message)
    {
        if (Enabled)
            App.WriteCrashLog("[perf] " + message);
    }
}
