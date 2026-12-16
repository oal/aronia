using Microsoft.Extensions.Configuration;
using Aronia.Operations;

namespace Aronia.Sqlite;

/// <summary>What a host with SQLite storage can't be, said before it opens the file.</summary>
internal static class HostRules
{
    public static void Check(SqliteStorageOptions options, HostInfo? host, IConfiguration? configuration)
    {
        options.Validate();
        if (host is not null && !options.AnyRoles)
        {
            CheckRoles(host);
        }
        var served = ServedFolder(configuration);
        foreach (var (what, path, fix) in new[]
        {
            ("the database", options.Path, "the path given to UseSqlite"),
            ("the backup folder", options.Backup.Folder, SqliteStorageOptions.Section + ":Backup:Folder"),
        })
        {
            if (path is not null && IsBelow(Path.GetFullPath(path), served))
            {
                throw new InvalidOperationException($"Aronia: {what} '{path}' is in the folder of static files ('{served}'), where anyone could download it. Change {fix} to a folder that isn't served.");
            }
        }
    }

    private static void CheckRoles(HostInfo host)
    {
        if (host.SiteOnly)
        {
            throw new InvalidOperationException("Aronia:Roles is 'site', but a site-only host reads a database that another process manages, and SQLite storage is for one process. Run one host with 'web,worker', or use Postgres.");
        }
        // Where people develop and test, a host without one of them is a choice: tests call the worker's loops themselves.
        if (!(host.Roles.Contains("web", StringComparer.Ordinal) && host.Roles.Contains("worker", StringComparer.Ordinal))
            && host.Environment is not ("development" or "test"))
        {
            throw new InvalidOperationException($"Aronia:Roles is '{string.Join(',', host.Roles)}', but SQLite storage is for one process, so no other can do the rest: scheduled publishing, search, webhooks, jobs and backups would never run, or nothing would answer. Set it to 'web,worker' (the default), or use Postgres.");
        }
    }

    /// <summary>The web root, as ASP.NET Core finds it in configuration.</summary>
    private static string ServedFolder(IConfiguration? configuration) =>
        Path.GetFullPath(Path.Combine(configuration?["contentRoot"] ?? Directory.GetCurrentDirectory(), configuration?["webroot"] ?? "wwwroot"));

    private static bool IsBelow(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
        || path == folder;
}
