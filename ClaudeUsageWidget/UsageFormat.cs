using System.Windows.Media;

namespace ClaudeUsageWidgetProvider;

/// <summary>
/// Sdílené čínské formátování reset časů + barvy podle vytížení.
/// Používá AccountPanel (lišta) i PopupWindow (detail), aby zůstaly konzistentní.
/// </summary>
internal static class UsageFormat
{
    private static readonly string[] WeekdayZh = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
    private static readonly string[] WeekdayEn = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static string Weekday(DateTimeOffset local) => (Ui.English ? WeekdayEn : WeekdayZh)[(int)local.DayOfWeek];
    internal static string UnknownReset => Ui.Pick("重置时间未提供", "Reset time unavailable");

    /// <summary>Primární okna: Claude "unified-5h/7d", Codex "session-5h/7d". Vyřadí review a per-model.</summary>
    public static bool IsPrimaryWindow(string label) =>
        label.Equals("unified-5h", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("unified-7d", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("session-5h", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("session-7d", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("kimi-5h", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("kimi-weekly", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("grok-weekly", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("grok-monthly", StringComparison.OrdinalIgnoreCase) ||
        label.StartsWith("antigravity-gemini-", StringComparison.OrdinalIgnoreCase) ||
        label.StartsWith("antigravity-claude-gpt-", StringComparison.OrdinalIgnoreCase);

    public static bool IsWeekly(string label) =>
        label.Equals("kimi-weekly", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("grok-weekly", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("grok-monthly", StringComparison.OrdinalIgnoreCase) ||
        label.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase) ||
        label.Split('-')[^1].EndsWith("d", StringComparison.OrdinalIgnoreCase);

    public static bool IsMonthly(string label) =>
        label.Split('-')[^1].Equals("monthly", StringComparison.OrdinalIgnoreCase);

    /// <summary>Jednoznaková zkratka okna do úzkého gauge (周/月).</summary>
    public static string ShortWindowLabelZh(string label) =>
        IsMonthly(label) ? Ui.Pick("月", "M") : Ui.Pick("周", "W");

    public static string WindowLabelZh(string label)
    {
        if (label.StartsWith("antigravity-gemini-", StringComparison.OrdinalIgnoreCase))
            return "Gemini " + WindowLabelZh("antigravity-" + label["antigravity-gemini-".Length..]);
        if (label.StartsWith("antigravity-claude-gpt-", StringComparison.OrdinalIgnoreCase))
            return "Claude/GPT " + WindowLabelZh("antigravity-" + label["antigravity-claude-gpt-".Length..]);

        var suffix = label.Split('-')[^1];
        if (Ui.English)
        {
            if (suffix.Equals("weekly", StringComparison.OrdinalIgnoreCase) || suffix.Equals("7d", StringComparison.OrdinalIgnoreCase)) return "Weekly";
            if (suffix.Equals("monthly", StringComparison.OrdinalIgnoreCase)) return "Monthly";
            return suffix;
        }
        if (suffix.Equals("5h", StringComparison.OrdinalIgnoreCase)) return "5小时";
        if (suffix.Equals("weekly", StringComparison.OrdinalIgnoreCase)) return "每周";
        if (suffix.Equals("monthly", StringComparison.OrdinalIgnoreCase)) return "每月";
        if (suffix.Equals("7d", StringComparison.OrdinalIgnoreCase)) return "每周";
        if (suffix.EndsWith("h", StringComparison.OrdinalIgnoreCase)) return suffix[..^1] + "小时";
        if (suffix.EndsWith("d", StringComparison.OrdinalIgnoreCase)) return suffix[..^1] + "天";
        return suffix;
    }

    public static string FormatCountdownZh(DateTimeOffset reset) =>
        FormatCountdownZh(reset, DateTimeOffset.UtcNow);

    internal static string FormatCountdownZh(DateTimeOffset reset, DateTimeOffset now)
    {
        var remaining = reset - now;
        if (remaining <= TimeSpan.Zero) return Ui.Pick("已重置", "Reset");
        if (Ui.English)
        {
            if (remaining.TotalDays >= 1) return $"{remaining.Days}d {remaining.Hours}h";
            if (remaining.TotalHours >= 1) return $"{remaining.Hours}h {remaining.Minutes}m";
            return $"{remaining.Minutes}m";
        }
        if (remaining.TotalDays >= 1) return $"{(int)remaining.TotalDays}天{remaining.Hours}时";
        if (remaining.TotalHours >= 1) return $"{(int)remaining.TotalHours}时{remaining.Minutes}分";
        return $"{remaining.Minutes}分";
    }

    internal static string FormatQuotaTooltip(
        string period,
        RateLimitEntry limit,
        DateTimeOffset? now = null) =>
        $"{period}{Ui.Pick("额度", " quota")}\n" +
        $"{FormatUsedPercentZh(limit.Utilization, includeSpace: true)}\n" +
        (limit.ResetUnknown ? UnknownReset :
            $"{Ui.Pick("距离重置", "Resets in")} {FormatCountdownZh(limit.ResetsAt, now ?? DateTimeOffset.UtcNow)}\n" +
            $"{Ui.Pick("重置时间", "Reset time")} {FormatAbsoluteFullZh(limit.ResetsAt)}");

    public static string FormatAbsoluteZh(DateTimeOffset reset, bool weekly)
    {
        var local = reset.ToLocalTime();
        return weekly
            ? $"{Weekday(local)} {local:HH:mm}"
            : local.ToString("HH:mm");
    }

    internal static string AntigravityGaugeLabel(string label)
    {
        if (label.StartsWith("antigravity-gemini-", StringComparison.OrdinalIgnoreCase))
            return IsWeekly(label) ? Ui.Pick("G周", "GW") : "G5h";
        if (label.StartsWith("antigravity-claude-gpt-", StringComparison.OrdinalIgnoreCase))
            return IsWeekly(label) ? Ui.Pick("C周", "CW") : "C5h";
        return ShortWindowLabelZh(label);
    }

    /// <summary>Plné datum+čas pro detail (popup).</summary>
    public static string FormatAbsoluteFullZh(DateTimeOffset reset)
    {
        var local = reset.ToLocalTime();
        return $"{Weekday(local)} {local:MM-dd HH:mm}";
    }

    public static string FormatUsedPercentZh(double utilization, bool includeSpace = false)
    {
        var clamped = Math.Clamp(utilization, 0, 100);
        if (Ui.English) return $"{clamped:0}% used";
        return includeSpace ? $"已用 {clamped:0}%" : $"已用{clamped:0}%";
    }

    public static string FormatCompactPercent(double utilization)
    {
        var clamped = Math.Clamp(utilization, 0, 100);
        return $"{clamped:0}%";
    }

    public static Color UtilizationColor(double utilization)
    {
        // Plynulý stavový přechod zelená → jantarová → oranžová → červená (bez rušivé fialové).
        var hex = utilization >= 100 ? "#FF5C5C"   // červená — vyčerpáno
            : utilization >= 90 ? "#FF8A4C"          // oranžová
            : utilization >= 75 ? "#FFC65C"          // jantarová
            : "#57D38A";                             // zelená
        return (Color)ColorConverter.ConvertFromString(hex);
    }
}
