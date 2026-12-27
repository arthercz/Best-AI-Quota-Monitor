using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUsageWidgetProvider;

internal static class GrokUsageParser
{
    public static UsageData Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("config", out var config) ||
            config.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Grok usage payload must contain a config object.");
        }

        var label = ReadPeriodType(config).Contains("WEEKLY", StringComparison.OrdinalIgnoreCase)
            ? "grok-weekly"
            : "grok-monthly";

        if (!TryReadResetTime(config, out var resetsAt))
            throw new FormatException("Grok usage payload contains no usable reset time.");

        // proto3 JSON vynechává nulová pole — config bez jakýchkoliv čítačů využití
        // (typicky čerstvě resetované období) znamená 0 %, nikoliv chybu.
        TryReadUtilization(config, out var utilization);

        return new UsageData
        {
            Limits =
            [
                new RateLimitEntry
                {
                    Label = label,
                    Utilization = utilization,
                    ResetsAt = resetsAt.ToUniversalTime()
                }
            ]
        };
    }

    private static string ReadPeriodType(JsonElement config) =>
        config.TryGetProperty("currentPeriod", out var period) &&
        period.ValueKind == JsonValueKind.Object &&
        period.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String
            ? type.GetString() ?? string.Empty
            : string.Empty;

    private static bool TryReadUtilization(JsonElement config, out double utilization)
    {
        utilization = 0;
        if (config.TryGetProperty("creditUsagePercent", out var percentElement) &&
            TryNumber(percentElement, out var percent))
        {
            utilization = Math.Clamp(percent, 0d, 100d);
            return true;
        }

        if (!TryReadVal(config, "monthlyLimit", out var limit) || limit <= 0)
            return false;

        // proto3 JSON vynechává nulová pole — chybějící "used" znamená 0 % využití.
        TryReadVal(config, "used", out var used);
        utilization = Math.Clamp(100d * used / limit, 0d, 100d);
        return true;
    }

    private static bool TryReadVal(JsonElement config, string name, out double value)
    {
        value = 0;
        return config.TryGetProperty(name, out var wrapper) &&
               wrapper.ValueKind == JsonValueKind.Object &&
               wrapper.TryGetProperty("val", out var element) &&
               TryNumber(element, out value);
    }

    private static bool TryReadResetTime(JsonElement config, out DateTimeOffset resetsAt)
    {
        resetsAt = default;
        if (config.TryGetProperty("currentPeriod", out var period) &&
            period.ValueKind == JsonValueKind.Object &&
            period.TryGetProperty("end", out var endElement) &&
            TryParseRfc3339(endElement, out resetsAt))
        {
            return true;
        }

        return config.TryGetProperty("billingPeriodEnd", out var billingEnd) &&
               TryParseRfc3339(billingEnd, out resetsAt);
    }

    private static bool TryParseRfc3339(JsonElement element, out DateTimeOffset resetTime)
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
