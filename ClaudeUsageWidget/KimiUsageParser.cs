using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUsageWidgetProvider;

internal static class KimiUsageParser
{
    public static UsageData Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Kimi usage payload must be an object.");

        var limits = new List<RateLimitEntry>();
        if (root.TryGetProperty("limits", out var windows) && windows.ValueKind == JsonValueKind.Array)
        {
            foreach (var window in windows.EnumerateArray())
            {
                if (!IsFiveHour(window) ||
                    !window.TryGetProperty("detail", out var detail) ||
                    !TryParseRow(detail, "kimi-5h", out var limit))
                    continue;

                limits.Add(limit);
                break;
            }
        }

        if (root.TryGetProperty("usage", out var weekly) &&
            TryParseRow(weekly, "kimi-weekly", out var weeklyLimit))
        {
            limits.Add(weeklyLimit);
        }

        if (limits.Count == 0)
            throw new FormatException("Kimi usage payload contains no usable limits.");

        return new UsageData { Limits = limits };
    }

    private static bool IsFiveHour(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("window", out var window) ||
            window.ValueKind != JsonValueKind.Object ||
            !window.TryGetProperty("duration", out var duration) ||
            duration.ValueKind != JsonValueKind.Number ||
            !duration.TryGetInt32(out var minutes) ||
            minutes != 300 ||
            !window.TryGetProperty("timeUnit", out var timeUnit))
            return false;

        return timeUnit.ValueKind == JsonValueKind.String &&
               timeUnit.GetString() == "TIME_UNIT_MINUTE";
    }

    private static bool TryParseRow(JsonElement row, string label, out RateLimitEntry limit)
    {
        limit = null!;
        if (row.ValueKind != JsonValueKind.Object ||
            !row.TryGetProperty("limit", out var limitElement) ||
            !TryNumber(limitElement, out var maximum) ||
            maximum <= 0 ||
            !row.TryGetProperty("resetTime", out var resetElement) ||
            !TryParseResetTime(resetElement, out var resetsAt))
            return false;

        double used;
        if (row.TryGetProperty("used", out var usedElement))
        {
            if (!TryNumber(usedElement, out used))
                return false;
        }
        else
        {
            if (!row.TryGetProperty("remaining", out var remainingElement) ||
                !TryNumber(remainingElement, out var remaining) ||
                remaining < 0 ||
                remaining > maximum)
                return false;

            used = maximum - remaining;
        }

        limit = new RateLimitEntry
        {
            Label = label,
            Utilization = Math.Clamp(used / maximum * 100d, 0d, 100d),
            ResetsAt = resetsAt.ToUniversalTime()
        };
        return true;
    }

    private static bool TryParseResetTime(JsonElement element, out DateTimeOffset resetTime)
    {
        resetTime = default;
        if (element.ValueKind != JsonValueKind.String)
            return false;

        var text = element.GetString();
        if (text is null || !Regex.IsMatch(
                text,
                @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$"))
            return false;

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal,
            out resetTime);
    }

    private static bool TryNumber(JsonElement element, out double value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDouble(out value) && double.IsFinite(value);

        return element.ValueKind == JsonValueKind.String &&
               double.TryParse(
                   element.GetString(),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out value) &&
               double.IsFinite(value);
    }
}
