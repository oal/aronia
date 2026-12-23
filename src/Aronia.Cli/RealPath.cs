namespace Aronia.Cli;

/// <summary>Where a path really leads: what a check that a file stays inside a folder has to compare.</summary>
internal static class RealPath
{
    /// <summary>The most links one path may go through, as Linux has it; more is a loop.</summary>
    private const int MaxLinks = 40;

    /// <summary>
    /// The path with every symbolic link resolved: the links along it, and those along each link's own target. A part
    /// that doesn't exist is kept as written.
    /// </summary>
    /// <exception cref="IOException">The links go round in a loop.</exception>
    public static string Of(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) is { Length: > 0 } start ? start : Path.DirectorySeparatorChar.ToString();
        var current = root;
        var left = new Stack<string>();
        Push(left, full[root.Length..]);
        var links = 0;
        while (left.TryPop(out var part))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                // Only a link's target has one here, and what comes before it is resolved already.
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            var candidate = Path.Combine(current, part);
            if ((new FileInfo(candidate).LinkTarget ?? new DirectoryInfo(candidate).LinkTarget) is not { } target)
            {
                current = candidate;
                continue;
            }
            if (++links > MaxLinks)
            {
                throw new IOException($"Too many symbolic links along {path}.");
            }
            var targetRoot = Path.GetPathRoot(target) ?? "";
            if (targetRoot.Length > 0)
            {
                current = Path.GetFullPath(targetRoot, current);
            }
            Push(left, target[targetRoot.Length..]);
        }
        return current;
    }

    private static void Push(Stack<string> left, string relative)
    {
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            left.Push(part);
        }
    }
}
