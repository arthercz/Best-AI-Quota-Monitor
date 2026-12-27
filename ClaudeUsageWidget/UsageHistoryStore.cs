using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeUsageWidgetProvider;

internal sealed class HistoryRecord
{
    public string Timestamp { get; set; } = "";
    public Dictionary<string, double> Limits { get; set; } = new();
}

// A pooled UTF-8 buffer keeps typical 4,320-point files on the generated writer's fast path.
[JsonSourceGenerationOptions(DefaultBufferSize = 1024 * 1024)]
[JsonSerializable(typeof(List<HistoryRecord>))]
internal partial class HistoryJsonContext : JsonSerializerContext { }

internal sealed class UsageHistoryStore
{
    public static readonly UsageHistoryStore Instance = new(GetHistoryDir(), TimeProvider.System);

    private const int MaxRecords = 30 * 24 * 6; // 30 days of 10-minute buckets

    private readonly Dictionary<string, List<HistoryRecord>> _cache = new();
    private readonly HashSet<string> _pendingWrites = new();
    private readonly string _directory;
    private readonly TimeProvider _clock;

    internal UsageHistoryStore(string directory, TimeProvider clock)
    {
        _directory = directory;
        _clock = clock;
    }

    public void Append(string? accountKey, UsageData usage)
    {
        if (string.IsNullOrEmpty(accountKey)) return;
        try
        {
            var records = GetOrLoad(accountKey);
            if (records == null) return; // Unreadable is not empty. Retry on the next sample.

            var ts = _clock.GetUtcNow();
            var bucket = new DateTimeOffset(ts.Year, ts.Month, ts.Day, ts.Hour, ts.Minute / 10 * 10, 0, TimeSpan.Zero)
                .ToString("yyyy-MM-ddTHH:mm:ssZ");

            var record = new HistoryRecord
            {
                Timestamp = bucket,
                Limits = usage.Limits.ToDictionary(l => l.Label, l => l.Utilization)
            };

            // Most refreshes hit the tail. Keep the search for clock changes and imported data.
            var idx = records.FindLastIndex(r => r.Timestamp == bucket);
            var path = GetHistoryPath(accountKey);
            if (idx >= 0)
            {
                var previous = records[idx].Limits;
                if (records.Count <= MaxRecords && !_pendingWrites.Contains(accountKey) &&
                    previous != null && previous.Count == record.Limits.Count &&
                    record.Limits.All(pair => previous.TryGetValue(pair.Key, out var value) && value == pair.Value) &&
                    File.Exists(path))
                    return;
                records[idx] = record;
            }
            else
                records.Add(record);

            TrimToRetention(records);
            AtomicWrite(accountKey, path, records);
        }
        catch
        {
            // Failure-silent — widget pokračuje bez persistence
        }
    }

    public IReadOnlyList<HistoryRecord> GetHistory(string accountKey)
    {
        return (GetOrLoad(accountKey) ?? []).AsReadOnly();
    }

    private static void TrimToRetention(List<HistoryRecord> records)
    {
        if (records.Count <= MaxRecords)
            return;
        // Records are appended in time order (bucket timestamps); drop the oldest.
        records.RemoveRange(0, records.Count - MaxRecords);
    }

    public IReadOnlyList<double> GetUtilizationHistory(string accountKey, string label)
    {
        return (GetOrLoad(accountKey) ?? [])
            .Where(r => r.Limits.ContainsKey(label))
            .Select(r => r.Limits[label])
            .ToList()
            .AsReadOnly();
    }

    private List<HistoryRecord>? GetOrLoad(string accountKey)
    {
        if (_cache.TryGetValue(accountKey, out var cached))
            return cached;

        var path = GetHistoryPath(accountKey);
        var loaded = TryReadFromDisk(path);
        if (loaded != null) _cache[accountKey] = loaded;
        return loaded;
    }

    private static List<HistoryRecord>? TryReadFromDisk(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var records = JsonSerializer.Deserialize(stream, HistoryJsonContext.Default.ListHistoryRecord);
            return records?.Exists(r => r?.Limits == null || string.IsNullOrEmpty(r.Timestamp)) == true ? null : records;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private void AtomicWrite(string accountKey, string targetPath, List<HistoryRecord> records)
    {
        // A failed save must still be retried when the next sample has the same values.
        _pendingWrites.Add(accountKey);
        var dir = Path.GetDirectoryName(targetPath)!;
        var tmp = Path.Combine(dir, Path.GetFileNameWithoutExtension(targetPath) + ".tmp");
        try
        {
            Directory.CreateDirectory(dir);
            using (var stream = File.Create(tmp))
                JsonSerializer.Serialize(stream, records, HistoryJsonContext.Default.ListHistoryRecord);
            File.Move(tmp, targetPath, overwrite: true);
            _pendingWrites.Remove(accountKey);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    private string GetHistoryPath(string accountKey)
    {
        // Sanitizace: nahradí všechny znaky neplatné v Windows filename (`<>:"/\|?*`)
        // plus všechny non-printable. Codex JWT `sub` má tvar "google-oauth2|<id>" — pipe by jinak hodil IOException.
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(accountKey.Length);
        foreach (var c in accountKey)
            sb.Append(invalid.Contains(c) ? '_' : c);
        return Path.Combine(_directory, sb + ".json");
    }

    private static string GetHistoryDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ClaudeUsageWidget", "history");

    private static string GetLegacyHistoryDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ClaudeUsageWidget", "history");

    public void MigrateFromAppData()
    {
        try
        {
            var oldDir = GetLegacyHistoryDir();
            if (!Directory.Exists(oldDir)) return;

            foreach (var oldPath in Directory.GetFiles(oldDir, "*.json"))
            {
                if (oldPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var filename = Path.GetFileName(oldPath);
                var newPath = Path.Combine(_directory, filename);

                var oldRecords = TryReadFromDisk(oldPath);
                var newRecords = TryReadFromDisk(newPath);
                if (oldRecords == null || newRecords == null) continue;

                var merged = oldRecords
                    .Concat(newRecords)
                    .GroupBy(r => r.Timestamp)
                    .Select(g => g.Last())
                    .OrderBy(r => r.Timestamp)
                    .ToList();

                var accountKey = Path.GetFileNameWithoutExtension(filename);
                AtomicWrite(accountKey, newPath, merged);
                _cache[accountKey] = merged;
            }
        }
        catch { }
    }

    // When the account key changes (e.g. token format changed from JWT to opaque),
    // copy data from the single orphaned history file to the new key's file.
    // The original file is intentionally kept — data is never deleted.
    public void MigrateOrphanedHistory(string targetKey, IReadOnlyList<string> allActiveKeys)
    {
        try
        {
            // This legacy migration is only for a single Claude login changing from a
            // named key to its opaque fallback. A new named account must start separately.
            if (targetKey is not ("claude:win" or "claude:wsl") ||
                allActiveKeys.Count(k => k.StartsWith("claude:", StringComparison.Ordinal)) != 1)
                return;
            var targetPath = GetHistoryPath(targetKey);
            if (File.Exists(targetPath)) return;

            var dir = _directory;
            if (!Directory.Exists(dir)) return;

            var activeFiles = allActiveKeys
                .Select(k => Path.GetFullPath(GetHistoryPath(k)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var orphans = Directory.GetFiles(dir, "claude_*.json")
                .Where(f => Path.GetFileName(f) is not ("claude_win.json" or "claude_wsl.json"))
                .Where(f => !activeFiles.Contains(Path.GetFullPath(f)))
                .ToList();

            if (orphans.Count != 1) return;

            var orphanData = TryReadFromDisk(orphans[0]);
            if (orphanData == null || orphanData.Count == 0) return;

            AtomicWrite(targetKey, targetPath, orphanData);
            _cache[targetKey] = orphanData;
        }
        catch { }
    }
}
