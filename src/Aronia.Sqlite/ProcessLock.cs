using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SQLitePCL;
using Aronia.Hosting;

namespace Aronia.Sqlite;

/// <summary>
/// Keeps a second process off the database. Everything that makes one process enough (the queue of writers, claims, caches, wake-ups) lives in
/// its memory, so two would each think they are alone, though SQLite keeps the file itself sound.
/// <para>
/// The lock is a write transaction held open on a small database beside the file (<c>aronia.db-lock</c>), so it is the same kind of lock the
/// database relies on, on every system and file system. The system drops it when the process ends, however it ends. It is never on the database
/// itself, which backup tools and the <c>sqlite3</c> shell can go on reading. Others read there who has it.
/// </para>
/// <para>Hosts in one process share it (a host restarted, as tests do): the database's own lock queues their writes.</para>
/// </summary>
internal sealed partial class ProcessLock : IDisposable
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (sqlite3 Connection, int Holders)> Held = new(StringComparer.Ordinal);
    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(250);

    // Read on every open of the EF Core bridge's connections, so never behind the gate, which a stopping host holds while it waits for readers.
    private static readonly ConcurrentDictionary<string, long> Generations = new(StringComparer.Ordinal);
    private static long _taken;

    private readonly string _path;
    private bool _released;

    /// <summary>
    /// Which taking of this database is the last, by the name a host was configured with or the file it resolved to: it
    /// changes when a host of this process takes the database and no other has it, since its file may have been replaced in
    /// between, or the link that names it pointed elsewhere. What was attached to another connection before is then attached
    /// again (the EF Core bridge).
    /// </summary>
    public static long Generation(string path) => Generations.GetValueOrDefault(path);

    private ProcessLock(string path) => _path = path;

    /// <summary>
    /// Takes the lock, waiting for another process to end. <paramref name="first"/> runs when no other host of this process has it, with the lock
    /// held, before anyone opens the database.
    /// </summary>
    /// <param name="path">The database file.</param>
    /// <param name="named">The same file by the name the host was configured with, in full: a link, it may be.</param>
    public static async Task<ProcessLock> TakeAsync(string path, string named, TimeSpan timeout, Action first, ILogger logger, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        for (var waiting = false; ; waiting = true)
        {
            if (TryTake(path, named, first) is { } taken)
            {
                return taken;
            }
            if (Environment.TickCount64 >= deadline)
            {
                throw new AroniaStartupException(
                    $"Aronia: another process has the database '{path}' open: {Holder(path)}. SQLite storage is for one process at a time, so this one can't start beside it. Stop the other one (a deploy must stop the old host before it starts the new one), or give this one a file of its own. Waited {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s ({SqliteStorageOptions.Section}:LockTimeout).");
            }
            if (!waiting)
            {
                LogWaiting(logger, Holder(path), timeout);
            }
            await Task.Delay(Retry, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Who has the database when another process does, else null. It takes nothing: the lock is asked for and given back, and nothing is written, not
    /// even the lock file when there is none (a copy of a database has none).
    /// </summary>
    public static string? HeldByAnother(string path)
    {
        lock (Gate)
        {
            if (Held.ContainsKey(path) || !File.Exists(path + "-lock"))
            {
                return null;
            }
            var opened = raw.sqlite3_open_v2(path + "-lock", out var connection, raw.SQLITE_OPEN_READWRITE, null);
            using (connection)
            {
                var taken = opened == raw.SQLITE_OK ? raw.sqlite3_exec(connection, "BEGIN IMMEDIATE") : opened;
                if (taken == raw.SQLITE_OK)
                {
                    raw.sqlite3_exec(connection, "ROLLBACK");
                }
                return taken is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? Holder(path) : null;
            }
        }
    }

    private static ProcessLock? TryTake(string path, string named, Action first)
    {
        lock (Gate)
        {
            if (Held.TryGetValue(path, out var held))
            {
                Held[path] = (held.Connection, held.Holders + 1);
                Generations[named] = Generations[path];
                return new ProcessLock(path);
            }
            if (Open(path + "-lock") is not { } connection)
            {
                return null;
            }
            try
            {
                first();
            }
            catch
            {
                connection.Dispose();
                throw;
            }
            Held[path] = (connection, 1);
            Generations[path] = Generations[named] = ++_taken;
            return new ProcessLock(path);
        }
    }

    /// <summary>A connection that has the lock file's write lock; null when another process has it.</summary>
    private static sqlite3? Open(string file)
    {
        if (!File.Exists(file))
        {
            try
            {
                DatabaseFile.CreatePrivate(file);
            }
            catch (IOException) when (File.Exists(file))
            {
                // Another process made it just now.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw DatabaseFile.NotWritable(file, ex.Message);
            }
        }
        var opened = raw.sqlite3_open_v2(file, out var connection, raw.SQLITE_OPEN_READWRITE, null);
        try
        {
            var taken = opened == raw.SQLITE_OK ? raw.sqlite3_exec(connection, "BEGIN IMMEDIATE") : opened;
            if (taken == raw.SQLITE_OK)
            {
                // Written and committed, so that others can read it, and then the lock is taken again: whoever has it last, has it. Someone may be
                // reading just now.
                raw.sqlite3_busy_timeout(connection, 1000);
                taken = Sign(connection);
            }
            if (taken == raw.SQLITE_OK)
            {
                var mine = connection;
                connection = null!;
                return mine;
            }
            if (taken is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                return null;
            }
            throw taken is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB
                ? new AroniaStartupException($"Aronia: the lock file '{file}' is damaged. It holds nothing but who runs the host: make sure no host is running, delete it and start again.")
                : taken is raw.SQLITE_FULL ? DatabaseFile.Full(file)
                : DatabaseFile.NotWritable(file, raw.sqlite3_errstr(taken).utf8_to_string());
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private static int Sign(sqlite3 connection)
    {
        var result = raw.sqlite3_exec(connection, "CREATE TABLE IF NOT EXISTS holder (process INTEGER NOT NULL, host TEXT NOT NULL, since TEXT NOT NULL); DELETE FROM holder");
        if (result != raw.SQLITE_OK)
        {
            return result;
        }
        result = raw.sqlite3_prepare_v2(connection, "INSERT INTO holder VALUES ($1, $2, $3)", out var insert);
        if (result == raw.SQLITE_OK)
        {
            using (insert)
            {
                raw.sqlite3_bind_int(insert, 1, Environment.ProcessId);
                raw.sqlite3_bind_text(insert, 2, Environment.MachineName);
                raw.sqlite3_bind_text(insert, 3, DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                result = raw.sqlite3_step(insert);
            }
        }
        return result is raw.SQLITE_OK or raw.SQLITE_DONE ? raw.sqlite3_exec(connection, "COMMIT; BEGIN IMMEDIATE") : result;
    }

    /// <summary>Who has the lock, as far as they said.</summary>
    private static string Holder(string path)
    {
        var holder = "a process that didn't say which";
        if (raw.sqlite3_open_v2(path + "-lock", out var connection, raw.SQLITE_OPEN_READONLY, null) == raw.SQLITE_OK
            && raw.sqlite3_prepare_v2(connection, "SELECT process, host, since FROM holder", out var statement) == raw.SQLITE_OK)
        {
            if (raw.sqlite3_step(statement) == raw.SQLITE_ROW)
            {
                holder = $"process {raw.sqlite3_column_text(statement, 0).utf8_to_string()} on {raw.sqlite3_column_text(statement, 1).utf8_to_string()}, since {raw.sqlite3_column_text(statement, 2).utf8_to_string()}";
            }
            statement.Dispose();
        }
        connection?.Dispose();
        return holder;
    }

    /// <summary>Gives the lock up once the last host of this process is done with the database. Its file stays.</summary>
    public void Dispose() => Dispose(null);

    /// <param name="last">Runs when no other host of this process has the database, with the lock still held. It must not throw.</param>
    public void Dispose(Action? last)
    {
        lock (Gate)
        {
            if (_released)
            {
                return;
            }
            _released = true;
            var (connection, holders) = Held[_path];
            if (holders > 1)
            {
                Held[_path] = (connection, holders - 1);
                return;
            }
            last?.Invoke();
            Held.Remove(_path);
            connection.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Another process has the database open ({Holder}): waiting up to {Timeout} for it to stop")]
    private static partial void LogWaiting(ILogger logger, string holder, TimeSpan timeout);
}
