using System.Diagnostics;
using System.Globalization;

namespace Aronia.Sqlite;

/// <summary>A backup made: where it is, its size, how long it took, and how many there are now.</summary>
public sealed record SqliteBackup(string Path, long Bytes, long Milliseconds, int Kept);

/// <summary>The copies in the backup folder. Their names say whose they are and when they were made (<c>aronia-20270301T024500Z.db</c>).</summary>
internal sealed class Backups(string database, string folder, int keep)
{
    private const string TimeFormat = "yyyyMMdd'T'HHmmss'Z'";
    private readonly string _prefix = System.IO.Path.GetFileNameWithoutExtension(database) + "-";

    /// <summary>The copies there are with the time each was made, newest first. Files with other names aren't ours.</summary>
    public List<(string Path, DateTimeOffset At)> List() => !Directory.Exists(folder) ? [] :
    [
        .. Directory.EnumerateFiles(folder, _prefix + "*.db")
            .Select(p => (Path: p, At: DateTimeOffset.TryParseExact(System.IO.Path.GetFileNameWithoutExtension(p)[_prefix.Length..], TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : (DateTimeOffset?)null))
            .Where(c => c.At is not null).Select(c => (c.Path, c.At!.Value)).OrderByDescending(c => c.Value),
    ];

    public SqliteBackup Make(SqliteDb db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        DatabaseFile.CreatePrivateFolder(folder);
        var path = System.IO.Path.Combine(folder, _prefix + now.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture) + ".db");
        var room = DatabaseCopy.Room(db, path);
        if (room.Needed > room.Free)
        {
            // The site needs what is left more than it needs one copy more.
            throw new IOException($"No room for a backup: it takes {room.Needed >> 20} MB and {room.Free >> 20} MB are free in the backup folder. Free some, keep fewer ({SqliteStorageOptions.Section}:Backup:Keep) or use another disk ({SqliteStorageOptions.Section}:Backup:Folder).");
        }
        DatabaseCopy.Write(db, path, cancellationToken);
        // What a killed host was writing, with its journal. Not one being written now.
        foreach (var partial in Directory.EnumerateFiles(folder, _prefix + "*.db" + DatabaseCopy.Partial + "*").Where(p => File.GetLastWriteTimeUtc(p) < now.UtcDateTime.AddDays(-1)))
        {
            File.Delete(partial);
        }
        // Copies from after now were made while the clock was wrong. They go first, or they would push out every copy made since.
        var copies = List();
        foreach (var (old, _) in copies.OrderBy(c => c.Path != path).ThenBy(c => c.At > now).Skip(keep))
        {
            File.Delete(old);
        }
        return new SqliteBackup(path, new FileInfo(path).Length, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, Math.Min(copies.Count, keep));
    }
}
