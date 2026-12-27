namespace ClaudeUsageWidgetProvider;

internal sealed record QuotaCardSlot(string Title, RateLimitEntry? Limit)
{
    internal bool IsWeekly => Limit != null
        ? UsageFormat.IsWeekly(Limit.Label)
        : Title is "每周" or "Weekly";
}

internal sealed record QuotaCardLayout(
    QuotaCardSlot FiveHour,
    QuotaCardSlot Weekly,
    bool ShowFiveHour = true,
    IReadOnlyList<QuotaCardSlot>? CustomSlots = null)
{
    internal IReadOnlyList<QuotaCardSlot> DisplaySlots => CustomSlots ??
        (ShowFiveHour ? [FiveHour, Weekly] : [Weekly]);
    internal QuotaCardLayout ForDisplay(IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0) return this;
        var slots = DisplaySlots;
        if (!slots.Any(slot => slot.Limit != null && hidden.Contains(slot.Limit.Label))) return this;
        return this with { CustomSlots = slots.Where(s => s.Limit != null && !hidden.Contains(s.Limit.Label)).ToArray() };
    }

    internal static QuotaCardLayout Create(
        IEnumerable<RateLimitEntry> limits,
        ServiceType service = ServiceType.Claude,
        bool hasUsage = true)
    {
        var primary = limits
            .Where(limit => UsageFormat.IsPrimaryWindow(limit.Label))
            .ToArray();
        var fiveHour = SelectLimit(
            primary.Where(limit => !UsageFormat.IsWeekly(limit.Label)), service);
        var weekly = SelectLimit(
            primary.Where(limit => UsageFormat.IsWeekly(limit.Label)), service);

        // Hide an absent short window only after a successful response.
        var alwaysExpectsFiveHour = service is not ServiceType.Claude and not ServiceType.Codex and
            not ServiceType.Grok and not ServiceType.Antigravity;
        IReadOnlyList<QuotaCardSlot>? customSlots = null;
        if (service == ServiceType.Antigravity)
        {
            string[] orderedLabels =
            [
                "antigravity-gemini-5h",
                "antigravity-gemini-weekly",
                "antigravity-claude-gpt-5h",
                "antigravity-claude-gpt-weekly"
            ];
            customSlots = orderedLabels
                .Select(label => primary.FirstOrDefault(limit => limit.Label == label))
                .Where(limit => limit is not null)
                .Select(limit => new QuotaCardSlot(UsageFormat.WindowLabelZh(limit!.Label), limit))
                .ToArray();
            if (customSlots.Count == 0)
                customSlots = null;
        }
        return new QuotaCardLayout(
            new QuotaCardSlot(
                service == ServiceType.Antigravity && fiveHour is not null
                    ? UsageFormat.WindowLabelZh(fiveHour.Label)
                    : Ui.Pick("5小时", "5h"),
                fiveHour),
            new QuotaCardSlot(
                weekly is null ? Ui.Pick("每周", "Weekly") : UsageFormat.WindowLabelZh(weekly.Label),
                weekly),
            alwaysExpectsFiveHour || !hasUsage ||
                fiveHour is not null,
            customSlots);
    }

    private static RateLimitEntry? SelectLimit(
        IEnumerable<RateLimitEntry> limits,
        ServiceType service) =>
        service == ServiceType.Antigravity
            ? limits.OrderByDescending(limit => limit.Utilization).FirstOrDefault()
            : limits.FirstOrDefault();
}
