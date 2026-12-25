using Microsoft.Data.Sqlite;

namespace Aronia.EntityFrameworkCore;

/// <summary>Which file a SQLite connection string names, and a file as the <c>file:</c> URI SQLite reads.</summary>
internal static class SqlitePaths
{
    private const string DataDirectory = "|DataDirectory|";

    /// <summary>Whether Microsoft.Data.Sqlite opens it with SQLite's URI names on, which <c>mode=ro</c> needs.</summary>
    public static bool HasUriName(SqliteConnectionStringBuilder options) =>
        options.Mode == SqliteOpenMode.Memory || options.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    /// <summary>A plain path as Microsoft.Data.Sqlite takes it: <c>|DataDirectory|</c> and relative paths, which it no longer applies to a URI.</summary>
    public static string Absolute(string path)
    {
        if (AppDomain.CurrentDomain.GetData("DataDirectory") is string { Length: > 0 } data)
        {
            if (path.StartsWith(DataDirectory, StringComparison.InvariantCultureIgnoreCase))
            {
                path = Path.Combine(data, path[DataDirectory.Length..]);
            }
            else if (!Path.IsPathRooted(path))
            {
                path = Path.Combine(data, path);
            }
        }
        return Path.GetFullPath(path);
    }

    /// <summary>The file the app's connection string names, or null for a database in memory or a temporary one.</summary>
    public static string? MainFile(SqliteConnectionStringBuilder options)
    {
        var source = options.DataSource;
        if (options.Mode == SqliteOpenMode.Memory || source.Length == 0 || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return Absolute(source);
        }
        var name = source["file:".Length..];
        var query = name.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            if (name[query..].Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            name = name[..query];
        }
        var fragment = name.IndexOf('#', StringComparison.Ordinal);
        if (fragment >= 0)
        {
            name = name[..fragment];
        }
        // An authority (empty or localhost) goes before the path.
        if (name.StartsWith("//", StringComparison.Ordinal))
        {
            var path = name.IndexOf('/', 2);
            name = path < 0 ? "" : name[path..];
        }
        name = System.Uri.UnescapeDataString(name);
        if (OperatingSystem.IsWindows() && name.Length > 2 && name[0] == '/' && name[2] == ':')
        {
            name = name[1..];
        }
        return name.Length == 0 || name == ":memory:" ? null : Path.GetFullPath(name);
    }

    /// <summary>A full path as a <c>file:</c> URI: what would end the path (<c>?</c>, <c>#</c>) or escape (<c>%</c>) is escaped.</summary>
    public static string Uri(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('\\', '/');
        }
        path = path.Replace("%", "%25", StringComparison.Ordinal).Replace("?", "%3f", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal);
        // An empty authority, so a path that starts with two slashes (a UNC path) isn't read as one.
        return "file://" + (path.StartsWith('/') ? path : "/" + path);
    }

    /// <summary>The path with every symbolic link on the way followed, whether or not the file is there yet.</summary>
    public static string RealPath(string path) => RealPath(Path.GetFullPath(path), 0);

    private static string RealPath(string path, int followed)
    {
        var root = Path.GetPathRoot(path)!;
        var at = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            // A link of a link of itself ends here, as the system would refuse it.
            if (followed < 40 && new FileInfo(at).LinkTarget is { } target)
            {
                at = RealPath(Path.GetFullPath(target, Path.GetDirectoryName(at)!), ++followed);
            }
        }
        return at;
    }

    public static bool Same(string one, string other) =>
        string.Equals(RealPath(one), RealPath(other), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
