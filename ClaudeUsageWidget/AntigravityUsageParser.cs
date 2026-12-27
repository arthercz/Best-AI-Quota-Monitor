using System.Globalization;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

internal static class AntigravityUsageParser
{
    public static UsageData Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("response", out var response) &&
            response.ValueKind == JsonValueKind.Object)
        {
            root = response;
        }

        return ParseGroups(root, cli: false);
    }

    internal static UsageData ParseCli(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || ReadString(root, "status") != "SUCCESS" ||
            (root.TryGetProperty("num_turns", out var turns) && (turns.ValueKind != JsonValueKind.Number ||
                !turns.TryGetInt32(out var count) || count != 0)) ||
            !root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object ||
            ReadString(command, "name") != "usage" || !command.TryGetProperty("data", out var data))
            throw new FormatException("Unexpected Antigravity CLI response.");

        var usage = ParseGroups(data, cli: true);
        usage.Limits.RemoveAll(limit => !limit.ResetUnknown && limit.ResetsAt <= now);
        if (usage.Limits.Count == 0) throw new FormatException("No current quota windows.");
        usage.ObservedAt = now;
        return usage;
    }

    private static UsageData ParseGroups(JsonElement root, bool cli)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("groups", out var groups) ||
            groups.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("Antigravity quota response contains no groups.");
        }

        var limits = new List<RateLimitEntry>();
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object ||
                !group.TryGetProperty("buckets", out var buckets) ||
                buckets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var groupName = ReadString(group, cli ? "name" : "displayName");
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object)
                    continue;

                var bucketId = ReadString(bucket, cli ? "id" : "bucketId");
                var pool = ResolvePool(groupName, bucketId);
                var window = ReadString(bucket, "window");
                if (!cli && string.IsNullOrEmpty(window))
                    window = bucketId.EndsWith("weekly", StringComparison.OrdinalIgnoreCase)
                        ? "weekly"
                        : "5h";
                if (pool is null || window is not ("5h" or "weekly") ||
                    !TryReadRemainingFraction(bucket, out var remaining, cli) ||
                    !TryReadResetTime(bucket, out var resetsAt, cli) ||
                    (cli && resetsAt == DateTimeOffset.UnixEpoch && remaining != 1))
                {
                    continue;
                }

                limits.Add(new RateLimitEntry
                {
                    Label = $"antigravity-{pool}-{window}",
                    Utilization = Math.Clamp((1d - remaining) * 100d, 0d, 100d),
                    ResetsAt = resetsAt
                });
            }
        }

        if (limits.Count == 0)
            throw new FormatException("Antigravity quota response contains no measured buckets.");

        return new UsageData { Limits = limits };
    }

    public static UsageData ParseModels(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Antigravity model response contains no models.");
        }

        var limits = new Dictionary<string, RateLimitEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models.EnumerateObject())
        {
            if (model.Value.ValueKind != JsonValueKind.Object)
                continue;
            var displayName = ReadString(model.Value, "displayName");
            var pool = ResolveModelPool(model.Name, displayName);
            if (pool is null || string.IsNullOrWhiteSpace(displayName) ||
                (model.Value.TryGetProperty("isInternal", out var internalElement) &&
                 internalElement.ValueKind == JsonValueKind.True) ||
                !model.Value.TryGetProperty("quotaInfo", out var quotaInfo) ||
                quotaInfo.ValueKind != JsonValueKind.Object ||
                !TryReadRemainingFraction(quotaInfo, out var remaining) ||
                !TryReadResetTime(quotaInfo, out var resetTime))
            {
                continue;
            }

            var label = $"antigravity-{pool}-5h";
            var candidate = new RateLimitEntry
            {
                Label = label,
                Utilization = Math.Clamp((1d - remaining) * 100d, 0d, 100d),
                ResetsAt = resetTime
            };
            if (!limits.TryGetValue(label, out var current) ||
                candidate.Utilization > current.Utilization)
            {
                limits[label] = candidate;
            }
        }

        if (limits.Count == 0)
            throw new FormatException("Antigravity model response contains no measured quota.");
        return new UsageData { Limits = limits.Values.ToList() };
    }

    private static string? ResolveModelPool(string modelId, string displayName)
    {
        if (modelId.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return "gemini";
        }
        if (modelId.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
            modelId.Contains("gpt", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("gpt", StringComparison.OrdinalIgnoreCase))
        {
            return "claude-gpt";
        }
        return null;
    }

    private static string? ResolvePool(string groupName, string bucketId)
    {
        if (bucketId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) ||
            groupName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return "gemini";
        }

        if (bucketId.StartsWith("3p-", StringComparison.OrdinalIgnoreCase) ||
            (groupName.Contains("claude", StringComparison.OrdinalIgnoreCase) &&
             groupName.Contains("gpt", StringComparison.OrdinalIgnoreCase)))
        {
            return "claude-gpt";
        }

        return null;
    }

    private static bool TryReadRemainingFraction(JsonElement bucket, out double remaining, bool cli = false)
    {
        if (cli) return TryReadNumber(bucket, "remaining_fraction", out remaining) && IsFraction(remaining);
        remaining = 0;
        if (TryReadNumber(bucket, "remainingFraction", out remaining))
            return IsFraction(remaining);

        return bucket.TryGetProperty("remaining", out var wrapper) &&
               wrapper.ValueKind == JsonValueKind.Object &&
               TryReadNumber(wrapper, "remainingFraction", out remaining) &&
               IsFraction(remaining);
    }

    private static bool TryReadResetTime(JsonElement bucket, out DateTimeOffset resetTime, bool cli = false)
    {
        resetTime = default;
        if (!bucket.TryGetProperty(cli ? "reset_time" : "resetTime", out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            // The CLI can omit this field instead of emitting 1970. ParseGroups accepts
            // that sentinel only alongside an explicit 100% remaining measurement.
            if (!cli) return false;
            resetTime = DateTimeOffset.UnixEpoch;
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return DateTimeOffset.TryParse(
                element.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out resetTime);
        }

        if (TryNumber(element, out var unixSeconds) && unixSeconds > 0)
        {
            try
            {
                resetTime = DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        return false;
    }

    private static bool TryReadNumber(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && TryNumber(property, out value);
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

    private static bool IsFraction(double value) => double.IsFinite(value) && value is >= 0 and <= 1;

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;
}
