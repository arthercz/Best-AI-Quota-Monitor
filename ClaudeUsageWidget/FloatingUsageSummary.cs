namespace ClaudeUsageWidgetProvider;

internal enum FloatingUsageState
{
    Loading,
    Ready,
    Error,
    Empty
}

internal sealed record FloatingUsageSummary(
    FloatingUsageState State,
    int? Percent,
    string Color)
{
    internal static FloatingUsageSummary Calculate(
        double? utilization,
        bool isLoading,
        bool failed)
    {
        if (failed)
            return new FloatingUsageSummary(FloatingUsageState.Error, null, "#FF5C5C");
        if (utilization is { } value && double.IsFinite(value))
        {
            var clamped = Math.Clamp(value, 0, 100);
            var color = clamped >= 90
                ? "#FF5C5C"
                : clamped >= 75
                    ? "#FFC65C"
                    : "#57D38A";
            return new FloatingUsageSummary(
                FloatingUsageState.Ready,
                (int)Math.Round(clamped, MidpointRounding.AwayFromZero),
                color);
        }

        if (isLoading)
            return new FloatingUsageSummary(FloatingUsageState.Loading, null, "#607D8B");
        return new FloatingUsageSummary(FloatingUsageState.Empty, null, "#607D8B");
    }

    internal static FloatingAccountUsageSummary CalculateAccount(
        IEnumerable<RateLimitEntry> limits,
        bool isLoading,
        bool failed,
        ServiceType service = ServiceType.Claude)
    {
        var layout = QuotaCardLayout.Create(limits, service);
        var fiveHour = layout.FiveHour.Limit;
        var weekly = layout.Weekly.Limit;

        return new FloatingAccountUsageSummary(
            Calculate(fiveHour?.Utilization, isLoading, failed),
            Calculate(weekly?.Utilization, isLoading, failed));
    }
}

internal sealed record FloatingAccountUsageSummary(
    FloatingUsageSummary FiveHour,
    FloatingUsageSummary Weekly);
