namespace ClaudeUsageWidgetProvider;

// Only the view may carry earlier Antigravity windows. Never write these values
// into the new sample, history or threshold notifications.
internal static class QuotaDisplay
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    internal static UsageData MergeMissing(UsageData current, UsageData? previous, DateTimeOffset now)
    {
        if (previous == null || current.Limits.Count >= 4) return current;
        UsageData? display = null;
        foreach (var old in previous.Limits)
        {
            if ((old.CachedAt ?? previous.ObservedAt) is not { } at || at > now || now - at >= MaxAge ||
                old.ResetsAt <= now || current.Limits.Any(x => x.Label == old.Label)) continue;
            display ??= new UsageData { ObservedAt = current.ObservedAt, Limits = [.. current.Limits] };
            display.Limits.Add(new RateLimitEntry
            {
                Label = old.Label,
                Utilization = old.Utilization,
                ResetsAt = old.ResetsAt,
                CachedAt = at
            });
        }
        return display ?? current;
    }

    internal static UsageData WithoutExpired(UsageData data, DateTimeOffset now)
    {
        bool Expired(RateLimitEntry limit) => limit.ResetUnknown
            ? data.ObservedAt is not { } observed || observed > now || now - observed >= MaxAge
            : limit.ResetsAt <= now || limit.CachedAt is { } at && (at > now || now - at >= MaxAge);
        if (!data.Limits.Any(Expired)) return data;
        return new UsageData { ObservedAt = data.ObservedAt, Limits = data.Limits.Where(l => !Expired(l)).ToList() };
    }
}
