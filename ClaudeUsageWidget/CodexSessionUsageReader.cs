using System.Buffers;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;

namespace ClaudeUsageWidgetProvider;

/// <summary>
/// Čte poslední rate_limits, které Codex CLI samo dostalo v odpovědích
/// (ukládá je do ~/.codex/sessions/** rollout JSONL). Webový endpoint
/// wham/usage pro některé účty hlásí odlišná čísla — pro uživatele je
/// referenční hodnota ta, kterou ukazuje samotné CLI.
/// </summary>
internal static class CodexSessionUsageReader
{
    private const string Marker = "\"rate_limits\":";
    private const int TailBytes = 512 * 1024;
    internal static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromMinutes(5);

    internal static IReadOnlyList<RateLimitEntry>? TryReadLatestUsage(string codexHome)
        => TryReadLatestSnapshot(codexHome)?.Limits;

    // A successful scan with no Codex measurement is also useful: other active
    // sessions often contain only different quota buckets. Never cache an I/O failure.
    internal sealed record CachedFile(long Length, DateTime Modified, DateTimeOffset CheckedAt, UsageData? Snapshot);

    internal static UsageData? TryReadLatestSnapshot(string codexHome, DateTimeOffset? utcNow = null,
        Dictionary<string, CachedFile>? cache = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        try
        {
            var sessionsDir = Path.Combine(codexHome, "sessions");
            // Modification time only bounds the files to inspect. Quota event time
            // determines freshness and ordering, including resumed old conversations.
            var cutoff = now - MaxSnapshotAge;
            // Filter directly on directory entries. Old files need no path allocation or stat call.
            var files = new FileSystemEnumerable<(string FullName, long Length, DateTime LastWriteTimeUtc)>(
                sessionsDir,
                (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcDateTime),
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory &&
                    entry.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                    entry.Length > 0 && entry.LastWriteTimeUtc >= cutoff
            };
            UsageData? newest = null;
            foreach (var file in files)
            {
                UsageData? snapshot;
                if (cache != null && cache.TryGetValue(file.FullName, out var hit) &&
                    hit.Length == file.Length && hit.Modified == file.LastWriteTimeUtc &&
                    hit.CheckedAt <= now && (hit.Snapshot == null || hit.Snapshot.ObservedAt >= cutoff))
                {
                    snapshot = hit.Snapshot;
                }
                else
                {
                    snapshot = TryReadFromFile(file.FullName, now, out var cacheable);
                    if (cache != null)
                    {
                        cache.Remove(file.FullName);
                        if (cacheable)
                        {
                            if (cache.Count >= 64) cache.Clear();
                            cache[file.FullName] = new(file.Length, file.LastWriteTimeUtc, now, snapshot);
                        }
                    }
                }
                if (snapshot != null && (newest == null || snapshot.ObservedAt > newest.ObservedAt))
                    newest = snapshot;
            }
            // Do not resurrect an older event if the newest event crossed a reset.
            return newest != null && newest.Limits.All(limit => limit.ResetsAt > now) ? newest : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static UsageData? TryReadFromFile(string path, DateTimeOffset now, out bool cacheable)
    {
        cacheable = false;
        byte[]? buffer = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            var length = (int)Math.Min(size, TailBytes);
            if (length == 0) return null;
            stream.Seek(size - length, SeekOrigin.Begin);
            buffer = ArrayPool<byte>.Shared.Rent(length);
            var read = stream.ReadAtLeast(buffer.AsSpan(0, length), length, throwOnEndOfStream: false);
            ReadOnlyMemory<byte> remaining = buffer.AsMemory(0, read);
            if (remaining.Span.StartsWith(Encoding.UTF8.Preamble)) remaining = remaining[Encoding.UTF8.Preamble.Length..];

            // Scan UTF-8 JSONL backwards. Validate event times even in resumed/out-of-order sessions;
            // when timestamps tie, the last valid line wins. Only materialize improving samples.
            UsageData? newest = null;
            var cutoff = now - MaxSnapshotAge;
            var latest = now.AddMinutes(1);
            var hasFutureEvents = false;
            while (!remaining.IsEmpty)
            {
                var separator = remaining.Span.LastIndexOf((byte)'\n');
                var line = remaining[(separator + 1)..];
                remaining = separator < 0 ? default : remaining[..separator];
                if (line.Span.IndexOf("\"rate_limits\""u8) < 0) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (!root.TryGetProperty("timestamp", out var timestamp) ||
                        !timestamp.TryGetDateTimeOffset(out var observed) ||
                        observed < cutoff || newest?.ObservedAt >= observed ||
                        !root.TryGetProperty("payload", out var payload) ||
                        !payload.TryGetProperty("rate_limits", out var rateLimits) || rateLimits.ValueKind != JsonValueKind.Object) continue;
                    // A timestamp outside the tolerated skew may become eligible on the next poll.
                    if (observed > latest)
                    {
                        hasFutureEvents = true;
                        continue;
                    }
                    var limits = ParseRateLimits(rateLimits);
                    if (limits is { Count: > 0 })
                        newest = new UsageData { Limits = [.. limits], ObservedAt = observed };
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
                {
                    // Skip partial writes and truncated first/last lines independently.
                }
            }
            cacheable = read == length && !hasFutureEvents;
            return newest;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>Projde výskyty rate_limits od konce a vrátí první parsovatelný záznam hlavního bucketu "codex".</summary>
    internal static IReadOnlyList<RateLimitEntry>? ParseLatestCodexRateLimits(string text)
    {
        var index = text.LastIndexOf(Marker, StringComparison.Ordinal);
        while (index >= 0)
        {
            var objectStart = text.IndexOf('{', index + Marker.Length);
            if (objectStart < 0)
                return null;
            var json = ExtractJsonObject(text, objectStart);
            if (json is not null)
            {
                var limits = TryParseRateLimitsObject(json);
                if (limits is { Count: > 0 })
                    return limits;
            }
            index = text.LastIndexOf(Marker, index - 1, StringComparison.Ordinal);
        }
        return null;
    }

    private static string? ExtractJsonObject(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '{': depth++; break;
                case '}':
                    depth--;
                    if (depth == 0)
                        return text.Substring(start, i - start + 1);
                    break;
            }
        }
        return null;
    }

    private static IReadOnlyList<RateLimitEntry>? TryParseRateLimitsObject(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseRateLimits(document.RootElement);
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static IReadOnlyList<RateLimitEntry>? ParseRateLimits(JsonElement root)
    {
        if (!root.TryGetProperty("limit_id", out var id) || !id.ValueEquals("codex")) return null;
        var limits = new List<RateLimitEntry>(2);
        AddWindow(limits, root, "primary");
        AddWindow(limits, root, "secondary");
        return limits.Count > 0 ? limits : null;
    }

    private static void AddWindow(List<RateLimitEntry> limits, JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
            return;
        if (!window.TryGetProperty("window_minutes", out var minutesElement) ||
            !minutesElement.TryGetInt64(out var minutes) || minutes <= 0)
        {
            return;
        }

        if (!window.TryGetProperty("used_percent", out var usedElement) ||
            !usedElement.TryGetDouble(out var usedPercent) || !double.IsFinite(usedPercent) ||
            !window.TryGetProperty("resets_at", out var resetElement) || !resetElement.TryGetInt64(out var unix))
            return;
        var used = Math.Clamp(usedPercent, 0d, 100d);
        var resetsAt = DateTimeOffset.FromUnixTimeSeconds(unix);

        limits.Add(new RateLimitEntry
        {
            Label = "session-" + WindowSuffix(minutes),
            Utilization = used,
            ResetsAt = resetsAt
        });
    }

    private static string WindowSuffix(long minutes) =>
        minutes % 1440 == 0 ? $"{minutes / 1440}d"
        : minutes % 60 == 0 ? $"{minutes / 60}h"
        : $"{minutes}m";
}
