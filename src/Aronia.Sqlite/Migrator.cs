using Microsoft.Extensions.Logging;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// Brings a database file to this version at startup: the scripts it lacks, each in a transaction with its number, and the planner's
/// statistics (<see cref="Statistics"/>). A script is one it lacks by its own number, not by the highest: two that were made side by side
/// run in whichever order they came, as on Postgres. What is in the file before a script runs is copied beside it first, as there is no
/// going back to an older version otherwise.
/// </summary>
internal sealed partial class Migrator(string path, IReadOnlyList<Migration> migrations, NewerDatabase newer, ILogger logger)
{
    /// <summary>What says that a SQLite file is Aronia's (<c>application_id</c>: "Arna").</summary>
    public const int ApplicationId = 0x41726E61;

    private readonly UpgradeCopies _copies = new(path);

    public int Latest => migrations[^1].Version;

    public static long Version(SqliteDb db) => db.Number("PRAGMA user_version");

    /// <summary>Refuses a file that isn't Aronia's, or that a newer version has upgraded or is from before the baseline (<see cref="NewerDatabase"/>), before anything in it is changed.</summary>
    public void Check(SqliteDb db)
    {
        if (!IsEmpty(db) && db.Number("PRAGMA application_id") != ApplicationId)
        {
            throw new AroniaStartupException($"Aronia: '{path}' is a SQLite database, but not one of Aronia's. Give SQLite storage a file of its own.");
        }
        if (Version(db) is var version && version > Latest)
        {
            var copy = _copies.Before(version, Latest) is { } before ? $"the copy from before the upgrade ('{before.Path}') or a backup" : "a backup from before the upgrade";
            newer.Check(path, [Number(version)], Number(Latest), copy);
        }
        if (Version(db) is > 0 and var old && old < migrations[0].Version)
        {
            throw NewerDatabase.TooOld(path, Number(old), Number(migrations[0].Version));
        }
    }

    /// <summary>The scripts of this version the file lacks.</summary>
    public List<Migration> Pending(SqliteDb db)
    {
        var applied = Applied(db);
        return [.. migrations.Where(m => !applied.Contains(m.Version))];
    }

    /// <summary>The scripts that have run. A file from before they were listed has every one up to its version.</summary>
    private HashSet<long> Applied(SqliteDb db) => db.Number("SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'system_migrations'") > 0
        ? [.. db.List("SELECT version FROM system_migrations", r => r.GetInt64(0))]
        : [.. migrations.Select(m => (long)m.Version).Where(v => v <= Version(db))];

    /// <summary>What <c>aronia doctor</c> says when a newer version has upgraded the file.</summary>
    public StorageFinding? FindNewer(SqliteDb db) =>
        Version(db) is var version && version > Latest ? NewerDatabase.Finding([Number(version)], Number(Latest)) : null;

    private static string Number(long version) => "version " + version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsEmpty(SqliteDb db) => Version(db) == 0 && db.Number("SELECT count(*) FROM sqlite_schema") == 0;

    /// <param name="db">A connection of its own, outside a transaction: foreign keys are off on it meanwhile.</param>
    public void Run(SqliteDb db, CancellationToken cancellationToken)
    {
        Check(db);
        var version = Version(db);
        var pending = Pending(db);
        var unfinished = _copies.OfUnfinished(version);
        if (pending.Count > 0 && !IsEmpty(db) && unfinished is null)
        {
            CopyBefore(db, version, cancellationToken);
        }
        if (pending.Count > 0)
        {
            // A script that makes a table anew must not delete what refers to it. A pragma that a transaction would ignore.
            db.Run("PRAGMA foreign_keys = OFF");
            try
            {
                foreach (var migration in pending)
                {
                    Apply(db, migration);
                }
            }
            finally
            {
                db.Run("PRAGMA foreign_keys = ON");
            }
            LogMigrated(logger, version, Latest);
        }
        if (version <= Latest)
        {
            // Past it, the copies are of the newer version's upgrades, which may need them still.
            _copies.Finish(unfinished, Latest);
        }
        Statistics.Refresh(db);
    }

    private void Apply(SqliteDb db, Migration migration)
    {
        db.Run("BEGIN IMMEDIATE");
        try
        {
            var applied = Applied(db);
            db.Run("CREATE TABLE IF NOT EXISTS system_migrations (version INTEGER NOT NULL PRIMARY KEY) STRICT");
            foreach (var number in applied.Append(migration.Version))
            {
                db.Run($"INSERT OR IGNORE INTO system_migrations (version) VALUES ({number.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
            }
            // The content model's field indexes, which a script that makes published_documents anew drops with the table.
            var fields = FieldIndexes(db);
            db.Run(migration.Sql);
            foreach (var (_, create) in fields.ExceptBy(FieldIndexes(db).Select(i => i.Name), i => i.Name))
            {
                db.Run(create);
            }
            if (db.List("PRAGMA foreign_key_check", r => r.GetString(0)) is [var table, ..])
            {
                throw new InvalidOperationException($"Rows of '{table}' refer to rows that aren't there.");
            }
            db.Run($"PRAGMA user_version = {Math.Max(migration.Version, Version(db)).ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            db.Run("COMMIT");
        }
        catch (Exception ex)
        {
            db.RollBack();
            throw new AroniaStartupException($"Aronia: the upgrade of '{path}' failed at {migration.Name}, which was rolled back: {ex.Message}", ex);
        }
    }

    private static List<(string Name, string Create)> FieldIndexes(SqliteDb db) =>
        db.List("SELECT name, sql FROM sqlite_schema WHERE type = 'index' AND (name LIKE 'aronia\\_f\\_%' ESCAPE '\\' OR name LIKE 'aronia\\_s\\_%' ESCAPE '\\')", r => (r.GetString(0), r.GetString(1)));

    private void CopyBefore(SqliteDb db, long version, CancellationToken cancellationToken)
    {
        var copy = _copies.PathOf(version, Latest);
        var room = DatabaseCopy.Room(db, copy);
        if (room.Needed > room.Free)
        {
            // Not a reason to stay down: a script that fails, on a full disk too, leaves the file as it was.
            LogNoCopy(logger, room.Needed >> 20, room.Free >> 20);
            return;
        }
        DatabaseCopy.Write(db, copy, cancellationToken);
        LogCopied(logger, version, copy);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The database's schema went from {From} to {To}")]
    private static partial void LogMigrated(ILogger logger, long from, int to);

    [LoggerMessage(Level = LogLevel.Information, Message = "Copied the database as it was before the upgrade (schema {Version}) to {Copy}")]
    private static partial void LogCopied(ILogger logger, long version, string copy);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No room for a copy of the database before its upgrade: it takes {Needed} MB and {Free} MB are free. Upgrading without one")]
    private static partial void LogNoCopy(ILogger logger, long needed, long free);
}
