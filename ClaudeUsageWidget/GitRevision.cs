namespace ClaudeUsageWidgetProvider;

// Requested only for a visible repository in the details popup. No remote calls.
internal sealed record GitRevision(DateTimeOffset Committed, string Subject, long Added, long Removed, int Binary)
{
    internal static string Arrows(int ahead, int behind) =>
        $"{(ahead > 0 ? $"↑{ahead}" : "")} {(behind > 0 ? $"↓{behind}" : "")}".Trim();

    internal static async Task<GitRevision> ReadAsync(string folder, CancellationToken token)
    {
        var log = await GitStatus.RunAsync(folder, token, "log", "-1", "--no-show-signature", "--format=%ct%x00%s", "HEAD", "--").ConfigureAwait(false);
        var fields = log.Split('\0', 2);
        if (fields.Length != 2 || !long.TryParse(fields[0], out var seconds)) throw new InvalidDataException();
        var committed = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var stat = await GitStatus.RunAsync(folder, token, "diff", "--no-ext-diff", "--no-textconv", "--numstat", "-z", "HEAD", "--").ConfigureAwait(false);
        var lines = ParseNumstat(stat);
        return new GitRevision(committed, fields[1].Trim(), lines.Added, lines.Removed, lines.Binary);
    }

    internal static (long Added, long Removed, int Binary) ParseNumstat(string text)
    {
        long added = 0, removed = 0;
        int binary = 0;
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            var row = TakeField(ref rest);
            int first = row.IndexOf('\t');
            if (first <= 0) throw new InvalidDataException();
            var plus = row[..first];
            row = row[(first + 1)..];
            int second = row.IndexOf('\t');
            if (second <= 0) throw new InvalidDataException();
            var minus = row[..second];
            if (plus.SequenceEqual("-") && minus.SequenceEqual("-")) binary++;
            else if (int.TryParse(plus, out int a) && int.TryParse(minus, out int d) && a >= 0 && d >= 0)
            {
                added += a;
                removed += d;
            }
            else throw new InvalidDataException();
            // With -z a rename/copy uses two extra NUL-separated paths.
            if (second == row.Length - 1 && (TakeField(ref rest).IsEmpty || TakeField(ref rest).IsEmpty))
                throw new InvalidDataException();
        }
        return (added, removed, binary);
    }

    private static ReadOnlySpan<char> TakeField(ref ReadOnlySpan<char> rest)
    {
        int end = rest.IndexOf('\0');
        if (end < 0) throw new InvalidDataException();
        var part = rest[..end];
        rest = rest[(end + 1)..];
        return part;
    }
}
