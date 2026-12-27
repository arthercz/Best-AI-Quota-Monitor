namespace ClaudeUsageWidgetProvider;

internal sealed record GitDiscovery(IReadOnlyList<string> Folders, int Skipped, bool NeedsConfirmation)
{
    internal static async Task<GitDiscovery> FindAsync(IEnumerable<string> selection, CancellationToken token)
    {
        var roots = new List<string>();
        var checkedPaths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var inferred = false;
        foreach (var path in selection)
        {
            token.ThrowIfCancellationRequested();
            var found = false;
            try
            {
                if (Path.IsPathFullyQualified(path) && !Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal) &&
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Network && Directory.Exists(path))
                {
                    var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
                    // Prefer the closest enclosing worktree, including when .git itself was picked.
                    for (var candidate = folder; candidate != null; candidate = candidate.Parent)
                    {
                        if (!await IsRootAsync(candidate.FullName).ConfigureAwait(false)) continue;
                        inferred |= candidate != folder;
                        roots.Add(candidate.FullName);
                        found = true;
                        break;
                    }
                    if (!found && folder.Parent != null && !folder.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        // Workspace selection: never recurse through a disk or follow directory links.
                        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                        foreach (var child in folder.EnumerateDirectories("*", options))
                        {
                            token.ThrowIfCancellationRequested();
                            if (child.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                                !await IsRootAsync(child.FullName).ConfigureAwait(false)) continue;
                            roots.Add(child.FullName);
                            inferred = found = true;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A bad selection must not undo other valid selections.
            }
            if (!found) skipped++;
        }
        return new(roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), skipped, inferred || skipped > 0);

        async Task<bool> IsRootAsync(string path)
        {
            token.ThrowIfCancellationRequested();
            var marker = Path.Combine(path, ".git");
            if (!File.Exists(marker) && !File.Exists(Path.Combine(marker, "HEAD"))) return false;
            if (checkedPaths.TryGetValue(path, out bool valid)) return valid;
            try
            {
                // Git handles both regular .git directories and linked worktree files.
                var root = await GitStatus.RunAsync(path, token, "rev-parse", "--show-toplevel").ConfigureAwait(false);
                valid = string.Equals(Path.GetFullPath(root.TrimEnd('\r', '\n')), path, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                valid = false;
            }
            checkedPaths[path] = valid;
            return valid;
        }
    }
}
