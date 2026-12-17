using System.Globalization;
using Aronia.Jobs;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>What <c>aronia doctor</c> says of a SQLite database.</summary>
internal static class StorageFindings
{
    /// <summary>Copies, by when the newest was made: a day past when the next was due is late.</summary>
    /// <param name="made">When the database file was: a site without a copy yet may be new.</param>
    public static StorageFinding Backup(IReadOnlyList<(string Path, DateTimeOffset At)> copies, string? schedule, string? environment, DateTimeOffset made, DateTimeOffset now)
    {
        const string check = "backup";
        // One from after now was made while the clock was wrong, and says nothing of how old the newest is.
        copies = [.. copies.Where(c => c.At <= now)];
        var newest = copies.Count > 0 ? $"The newest of {copies.Count} backup(s) is from {copies[0].At.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture)}." : "There is no backup of the database.";
        if (schedule is null)
        {
            return environment == "development" ? new(check, "info", "Backups are off in development. " + newest, null)
                : new(check, "warning", "Backups are off. " + newest, $"set {SqliteStorageOptions.Section}:Backup:Schedule (such as '45 2 * * *'), or back the file up another way while the host is stopped");
        }
        var since = copies.Count > 0 ? copies[0].At : made;
        return JobSchedule.Parse(schedule).Next(since) + TimeSpan.FromDays(1) < now
            ? new(check, "warning", newest + " One was due since.", "read why storage.backup failed (aronia jobs show storage.backup), then run it: aronia jobs run storage.backup")
            : new(check, "ok", copies.Count > 0 ? newest : "No backup yet: the first is due soon.", null);
    }

    public static StorageFinding File(long size, long log, long? free, long logLimit)
    {
        const string check = "databaseFile";
        var message = $"The database is {Megabytes(size)}, its write-ahead log {Megabytes(log)}" + (free is { } f ? $", with {Megabytes(f)} free on the disk." : ".");
        return free < size + (64 << 20) ? new(check, "warning", message + " That is too little for a copy of it, which a backup and an upgrade make.", "free space on the disk, or move the database to a larger one")
            : log > 8 * logLimit ? new(check, "warning", message + " The log is cut back when nobody reads from it, so something has kept a read open.", "find the process that has the database open beside the host (a backup tool, a sqlite3 shell), or restart the host")
            : new(check, "ok", message, null);
    }

    public static StorageFinding Network { get; } = new("databaseDisk", "warning",
        "The database is on a network file system, which SQLite storage doesn't support: locks that don't hold there can damage the file.", "move the file to a local disk while the host is stopped, or use Postgres");

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString(bytes < 10_000_000 ? "0.0" : "0", CultureInfo.InvariantCulture) + " MB";
}
