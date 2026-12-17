namespace Aronia.Sqlite;

/// <summary>How surely a commit is on the disk when the host says it is done (SQLite's <c>synchronous</c>).</summary>
public enum SqliteDurability
{
    /// <summary>Every commit waits for the disk: what was confirmed survives a power cut.</summary>
    Full,

    /// <summary>
    /// Commits wait for the disk only when the log is moved into the file: a power cut can undo the last seconds' writes. The
    /// file stays sound, and a killed process loses nothing.
    /// </summary>
    Normal,
}

/// <summary>
/// Options for the SQLite storage provider: <c>Aronia:Storage:Sqlite</c> in configuration, then what the host's code sets.
/// SQLite storage is for small sites in one process.
/// </summary>
public sealed class SqliteStorageOptions
{
    /// <summary>The configuration section the options bind from.</summary>
    public const string Section = "Aronia:Storage:Sqlite";

    /// <summary>
    /// The database file, as <c>UseSqlite</c> was given it. A relative path is below the working directory. Its folder needs room for the files
    /// SQLite keeps beside it (<c>-wal</c>, <c>-shm</c>), the lock (<c>-lock</c>) and a copy made before an upgrade.
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>The most sessions at once, and the most reads outside one (default 16). Each has a connection, with a page cache of its own.</summary>
    public int MaxConnections { get; set; } = 16;

    /// <summary>Whether a commit waits for the disk (default <see cref="SqliteDurability.Full"/>).</summary>
    public SqliteDurability Durability { get; set; } = SqliteDurability.Full;

    /// <summary>
    /// How long startup waits for another process to let go of the file before it gives up (default 45 seconds): a host being
    /// replaced has up to 30 to finish its requests.
    /// </summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>The <c>storage.backup</c> job.</summary>
    public SqliteBackupOptions Backup { get; set; } = new();

    /// <summary>Where the write-ahead log is cut back (<see cref="SqliteConnections"/>); smaller in a test.</summary>
    internal long LogLimit { get; set; } = 16 << 20;

    /// <summary>The schema's scripts; others in a test.</summary>
    internal IReadOnlyList<Migration> Migrations { get; set; } = Migration.All;

    /// <summary>Lets a test's host have any roles in any environment: it calls the worker's loops itself, or has other hosts beside it in its process.</summary>
    internal bool AnyRoles { get; set; }

    /// <summary>The most pages the file may have, for a test of a full disk.</summary>
    internal long? MaxPages { get; set; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Path) || Path.Contains(":memory:", StringComparison.Ordinal) || Path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || Path.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Aronia: SQLite storage needs the path of a file, not '{Path}'. For a database in memory, put the file on a file system in memory (/dev/shm).");
        }
        if (MaxConnections < 2)
        {
            throw new InvalidOperationException($"Aronia: {Section}:MaxConnections is {MaxConnections}; it must be at least 2.");
        }
        if (LockTimeout < TimeSpan.Zero)
        {
            throw new InvalidOperationException($"Aronia: {Section}:LockTimeout is {LockTimeout}; it can't be negative.");
        }
        if (Backup.Keep < 1)
        {
            throw new InvalidOperationException($"Aronia: {Section}:Backup:Keep is {Backup.Keep}; it must be at least 1. To make no backups, set {Section}:Backup:Schedule to off.");
        }
    }
}

/// <summary>
/// How <c>storage.backup</c> keeps copies of the database (<c>Aronia:Storage:Sqlite:Backup</c>). A copy on the same disk helps against mistakes, not
/// against losing the disk: copy the folder elsewhere too.
/// </summary>
public sealed class SqliteBackupOptions
{
    /// <summary>When the job runs, in UTC: a cron expression or an interval such as <c>12h</c>, or <c>off</c>. Unset: nightly at 02:45, and off in development.</summary>
    public string? Schedule { get; set; }

    /// <summary>The folder the copies go to (default <c>backups</c> beside the database). Give each site its own.</summary>
    public string? Folder { get; set; }

    /// <summary>How many copies are kept, the newest ones (default 7).</summary>
    public int Keep { get; set; } = 7;

    /// <summary>The job's schedule in an environment; null when it runs by hand only.</summary>
    internal string? ScheduleIn(string? environment) =>
        string.Equals(Schedule, "off", StringComparison.OrdinalIgnoreCase) ? null
            : !string.IsNullOrWhiteSpace(Schedule) ? Schedule
            : environment == "development" ? null : "45 2 * * *";
}
