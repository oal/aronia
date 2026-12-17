using Microsoft.Data.Sqlite;

namespace Aronia.Sqlite;

/// <summary>
/// A copy of the database as it is at one moment, made while others read and write. <c>VACUUM INTO</c> reads one snapshot, so a
/// writer never waits for it; it reads every row, so it also notices a file that isn't sound; and the copy is one file without a
/// write-ahead log. SQLite's online backup does neither, and starts over each time another connection writes.
/// </summary>
internal static class DatabaseCopy
{
    /// <summary>What a copy's name ends with until it is whole.</summary>
    public const string Partial = ".partial";

    /// <summary>The space a copy takes, with some to spare for what the site writes meanwhile, and what is free where it goes.</summary>
    public static (long Needed, long Free) Room(SqliteDb db, string path)
    {
        var size = (db.Number("PRAGMA page_count") - db.Number("PRAGMA freelist_count")) * db.Number("PRAGMA page_size");
        return (size + size / 10 + (16 << 20), DatabaseFile.FreeSpace(path) ?? long.MaxValue);
    }

    /// <summary>Writes the copy under another name, checks it and puts it on the disk before it takes its name: what has that name is whole.</summary>
    public static void Write(SqliteDb db, string path, CancellationToken cancellationToken)
    {
        var partial = path + Partial;
        File.Delete(partial);
        try
        {
            // SQLite takes an empty file as it is, with its permissions.
            DatabaseFile.CreatePrivate(partial);
            using (db.Limit(null, cancellationToken))
            {
                db.Execute("VACUUM INTO $1", Sql.Text(partial));
            }
            Check(partial, cancellationToken);
            using (var file = File.OpenHandle(partial, FileMode.Open, FileAccess.ReadWrite))
            {
                RandomAccess.FlushToDisk(file);
            }
            File.Move(partial, path, overwrite: true);
            DatabaseFile.Flush(Path.GetDirectoryName(path)!);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    private static void Check(string path, CancellationToken cancellationToken)
    {
        using var copy = new SqliteDb(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ConnectionString);
        using (copy.Limit(null, cancellationToken))
        {
            if (copy.List("PRAGMA quick_check(1)", r => r.GetString(0)) is [not "ok" and var problem, ..])
            {
                throw new InvalidDataException($"The copy of the database isn't sound: {problem}");
            }
        }
    }
}
