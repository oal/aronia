using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Query;

namespace Aronia.Sqlite;

/// <summary>
/// One open connection and the statements prepared on it. Everything here is synchronous: SQLite runs in the process, and
/// its driver's async methods do too.
/// </summary>
internal sealed class SqliteDb : IDisposable
{
    /// <summary>
    /// How much SQL a connection keeps prepared, and the longest statement it keeps. A prepared statement takes ten times its text and more, and every shape of
    /// a filter is a statement of its own: without a limit on the text, anyone who may ask a question could fill the host's memory.
    /// </summary>
    public const int MaxKept = 128 * 1024, MaxKeptEach = 16 * 1024;

    private const int MaxStatements = 200;
    private readonly SqliteConnection _connection;
    private readonly Dictionary<string, SqliteCommand> _statements = new(StringComparer.Ordinal);
    private readonly Action? _counted;

    /// <summary>The length of the SQL kept prepared.</summary>
    public int Kept { get; private set; }

    /// <summary>Whether this connection has the temporary tables a preview stack is read through (<see cref="PreviewStack"/>).</summary>
    public bool HasStackTables { get; set; }

    /// <summary>The preview stack those tables hold, if one is left in them.</summary>
    public WeakReference<StackSource>? Stack { get; set; }

    /// <summary>How long a connection waits for another process's lock on the file (a backup tool's, the sqlite3 shell's): writers of this one queue before it.</summary>
    public const int BusySeconds = 5;

    /// <summary>How many steps of a statement pass between two looks at whether it should stop: some tens of microseconds.</summary>
    private const int StepsPerLook = 2000;

    private Limits? _limits;

    public SqliteDb(string connectionString, Action? counted = null)
    {
        _connection = new SqliteConnection(connectionString);
        _counted = counted;
        try
        {
            _connection.Open();
            Register(_connection, InterruptIfOver);
            Run("""
                PRAGMA foreign_keys = ON;
                PRAGMA trusted_schema = OFF;
                PRAGMA cell_size_check = ON;
                """);
            SQLitePCL.raw.sqlite3_busy_timeout(_connection.Handle, BusySeconds * 1000);
            SQLitePCL.raw.sqlite3_progress_handler(_connection.Handle, StepsPerLook, static state => ((SqliteDb)state).IsOver ? 1 : 0, this);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>Lets another thread stop what one session runs. It belongs to the session, so it never reaches the connection's next one, as <c>sqlite3_interrupt</c> might.</summary>
    public sealed class Stop
    {
        private volatile bool _asked;

        public bool Asked
        {
            get => _asked;
            set => _asked = value;
        }
    }

    /// <summary>What stops the statements of the session that has this connection.</summary>
    public Stop? StopsWith { get; set; }

    private bool IsOver => _limits is { Over: true } || StopsWith is { Asked: true };

    /// <summary>What the statements run on this connection now may not go past.</summary>
    private sealed record Limits(long? Deadline, CancellationToken Cancelled)
    {
        public bool Over => Cancelled.IsCancellationRequested || (Deadline is { } deadline && Environment.TickCount64 >= deadline);
    }

    /// <summary>
    /// Stops what this connection runs from here until the result is disposed, once the time is up or the caller gives up. The statement itself
    /// looks, on its own thread: so nothing can reach one that runs later on the same connection. For reads only, as stopping a write undoes its
    /// whole transaction.
    /// </summary>
    public Limitation Limit(TimeSpan? time, CancellationToken cancelled)
    {
        var before = _limits;
        _limits = time is null && !cancelled.CanBeCanceled ? null : new Limits(time is { } t ? Environment.TickCount64 + (long)t.TotalMilliseconds : null, cancelled);
        return new Limitation(this, before);
    }

    public readonly struct Limitation : IDisposable
    {
        private readonly SqliteDb _db;
        private readonly Limits? _before;

        internal Limitation(SqliteDb db, object? before) => (_db, _before) = (db, (Limits?)before);

        public void Dispose() => _db._limits = _before;
    }

    private void ThrowIfOver()
    {
        if (_limits is { Over: true } limits)
        {
            limits.Cancelled.ThrowIfCancellationRequested();
            InterruptIfOver();
        }
    }

    /// <summary>The same inside a function SQLite calls, which hands on only its own exceptions with their code: <c>List</c> tells the caller who left.</summary>
    private void InterruptIfOver()
    {
        if (_limits is { Over: true })
        {
            throw new SqliteException("The read took longer than it may, or nobody waits for it.", SQLitePCL.raw.SQLITE_INTERRUPT);
        }
    }

    /// <summary>Whether a transaction is open. SQLite ends one by itself when the disk is full or fails, or a write in it is stopped.</summary>
    public bool InTransaction => SQLitePCL.raw.sqlite3_get_autocommit(_connection.Handle) == 0;

    /// <summary>Undoes the transaction, if SQLite hasn't.</summary>
    public void RollBack()
    {
        if (InTransaction)
        {
            Run("ROLLBACK");
        }
    }

    public long Number(string sql) => List(sql, r => r.GetInt64(0))[0];

    /// <summary>Adds the functions the schema and the statements use to a connection.</summary>
    /// <param name="throwIfOver">Throws when the statement should stop: a few long texts take longer than the steps between two looks.</param>
    public static void Register(SqliteConnection connection, Action? throwIfOver = null)
    {
        // The schema's defaults name it, so it has to be marked harmless (SQLITE_INNOCUOUS) for a connection that doesn't trust the schema.
        SQLitePCL.raw.sqlite3_create_function(connection.Handle, "uuidv7", 0, SQLitePCL.raw.SQLITE_UTF8 | 0x200000, null,
            static (context, _, _) => SQLitePCL.raw.sqlite3_result_text(context, Sql.Id(Guid.CreateVersion7())));
        RegisterVisibility(connection);
        RegisterEtag(connection);
        // SQLite's own lower() knows ASCII only.
        connection.CreateFunction("fold", (string? text) => text?.ToLowerInvariant(), isDeterministic: true);
        connection.CreateFunction("stored_path_exists", (string? json, string path) => json is not null && StoredPath.Parse(path).Exists(Aronia.Json.StoredJson.Parse(json)), isDeterministic: true);
        connection.CreateFunction("text_matches", (string? text, string? config, string query) =>
        {
            throwIfOver?.Invoke();
            return SearchSql.Matches(text ?? "", config, query);
        }, isDeterministic: true);
        // The asked text arrives folded; the stored text is folded here, ordinally (SQLite's own comparisons
        // on text are byte order too, but length() and lower() count characters and ASCII alone).
        connection.CreateFunction("text_starts", (string? text, string? folded) =>
        {
            throwIfOver?.Invoke();
            return text is null || folded is null ? (bool?)null : TextFold.Of(text).StartsWith(folded, StringComparison.Ordinal);
        }, isDeterministic: true);
        connection.CreateFunction("text_contains", (string? text, string? folded) =>
        {
            throwIfOver?.Invoke();
            return text is null || folded is null ? (bool?)null : TextFold.Of(text).Contains(folded, StringComparison.Ordinal);
        }, isDeterministic: true);
        connection.CreateFunction("time_text", (string? text) => text is null ? null : Sql.TimeText(Sql.ReadTime(text)), isDeterministic: true);
    }

    /// <summary>
    /// The visibility rule as SQL calls it, on any connection that reads published documents (the EF Core bridge's too).
    /// </summary>
    public static void RegisterVisibility(SqliteConnection connection) =>
        connection.CreateFunction("visibility_admits", (string? v, string? seen) => Admits(v, seen), isDeterministic: true);

    /// <summary>The same on SQLite's own handle, where it stays when the connection goes back to a pool.</summary>
    public static void RegisterVisibility(sqlite3 handle) =>
        SQLitePCL.raw.sqlite3_create_function(handle, "visibility_admits", 2, SQLitePCL.raw.SQLITE_UTF8 | SQLitePCL.raw.SQLITE_DETERMINISTIC, null,
            static (context, _, values) =>
            {
                string? Text(SQLitePCL.sqlite3_value value) =>
                    SQLitePCL.raw.sqlite3_value_type(value) == SQLitePCL.raw.SQLITE_NULL ? null : SQLitePCL.raw.sqlite3_value_text(value).utf8_to_string();
                if (Admits(Text(values[0]), Text(values[1])) is { } admits)
                {
                    SQLitePCL.raw.sqlite3_result_int(context, admits ? 1 : 0);
                }
                else
                {
                    SQLitePCL.raw.sqlite3_result_null(context);
                }
            });

    /// <summary>How many parsed <c>seen</c> arrays are kept before the cache is cleared; a query repeats one, varied input can't grow it.</summary>
    private const int SeenCacheLimit = 256;

    private static readonly ConcurrentDictionary<string, HashSet<string>> SeenCache = new(StringComparer.Ordinal);

    /// <summary>The rule of the Postgres function of the same name: one of the names, or every requirement joined by &amp; met by one of its names.</summary>
    internal static bool? Admits(string? visibility, string? seen)
    {
        if (visibility is null || seen is null)
        {
            return null;
        }
        return Admits(visibility, ParseSeen(seen));
    }

    private static HashSet<string> ParseSeen(string seen)
    {
        if (SeenCache.TryGetValue(seen, out var names))
        {
            return names;
        }
        using var document = JsonDocument.Parse(seen, Aronia.Json.StoredJson.Options);
        names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            names.Add(item.GetString()!);
        }
        if (SeenCache.Count >= SeenCacheLimit)
        {
            SeenCache.Clear();
        }
        SeenCache[seen] = names;
        return names;
    }

    public static bool Admits(string visibility, HashSet<string> names)
    {
        if (names.TryGetAlternateLookup<ReadOnlySpan<char>>(out var alternate))
        {
            return Admits(visibility, alternate);
        }
        if (names.Contains(visibility))
        {
            return true;
        }
        foreach (var requirement in visibility.Split('&'))
        {
            var met = false;
            foreach (var name in requirement.Split('|'))
            {
                if (names.Contains(name))
                {
                    met = true;
                    break;
                }
            }
            if (!met)
            {
                return false;
            }
        }
        return true;
    }

    private static bool Admits(string visibility, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup)
    {
        if (lookup.Contains(visibility.AsSpan()))
        {
            return true;
        }
        var requirements = visibility.AsSpan();
        if (requirements.IndexOfAny('&', '|') < 0)
        {
            return false;
        }
        while (true)
        {
            var amp = requirements.IndexOf('&');
            var requirement = amp < 0 ? requirements : requirements[..amp];
            if (!AnyIn(lookup, requirement))
            {
                return false;
            }
            if (amp < 0)
            {
                return true;
            }
            requirements = requirements[(amp + 1)..];
        }
    }

    private static bool AnyIn(HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup, ReadOnlySpan<char> requirement)
    {
        while (true)
        {
            var bar = requirement.IndexOf('|');
            var name = bar < 0 ? requirement : requirement[..bar];
            if (lookup.Contains(name))
            {
                return true;
            }
            if (bar < 0)
            {
                return false;
            }
            requirement = requirement[(bar + 1)..];
        }
    }

    /// <summary>
    /// The ETag function: a quoted, lowercase 32-character SHA-256 prefix of the document's UTF-8 bytes. It reads
    /// SQLite's own text bytes, so a document isn't turned into a string and back.
    /// </summary>
    private static void RegisterEtag(SqliteConnection connection)
    {
        var result = SQLitePCL.raw.sqlite3_create_function(connection.Handle, "etag", 1, SQLitePCL.raw.SQLITE_UTF8 | SQLitePCL.raw.SQLITE_DETERMINISTIC, null,
            static (context, _, values) =>
            {
                if (SQLitePCL.raw.sqlite3_value_type(values[0]) == SQLitePCL.raw.SQLITE_NULL)
                {
                    SQLitePCL.raw.sqlite3_result_null(context);
                    return;
                }
                var bytes = SQLitePCL.raw.sqlite3_value_blob(values[0]);
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(bytes, hash);
                Span<byte> result = stackalloc byte[34];
                result[0] = (byte)'"';
                result[33] = (byte)'"';
                for (var i = 0; i < 16; i++)
                {
                    var b = hash[i];
                    result[1 + i * 2] = Hex(b >> 4);
                    result[2 + i * 2] = Hex(b & 0xF);
                }
                SQLitePCL.raw.sqlite3_result_text(context, result);
            });
        if (result != SQLitePCL.raw.SQLITE_OK)
        {
            throw new SqliteException($"Couldn't register etag ({result}).", result);
        }
    }

    private static byte Hex(int value) => (byte)(value < 10 ? '0' + value : 'a' + value - 10);

    /// <summary>Runs a statement without keeping it prepared (transaction control, DDL).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Statements are the provider's own; values are parameters.")]
    public void Run(string sql)
    {
        _counted?.Invoke();
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public int Execute(string sql, params SqliteParameter[] parameters)
    {
        _counted?.Invoke();
        var command = Take(sql, parameters);
        try
        {
            return command.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (UniqueViolations.Is(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
        finally
        {
            Keep(sql, command);
        }
    }

    public List<T> List<T>(string sql, Func<SqliteDataReader, T> map, params SqliteParameter[] parameters)
    {
        _counted?.Invoke();
        ThrowIfOver();
        var command = Take(sql, parameters);
        try
        {
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                // What is made of a row may take longer than finding it.
                ThrowIfOver();
                rows.Add(map(reader));
            }
            return rows;
        }
        catch (SqliteException ex) when (UniqueViolations.Is(ex))
        {
            throw UniqueViolations.ToProblem(ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && _limits is { Cancelled.IsCancellationRequested: true } limits)
        {
            throw new OperationCanceledException(ex.Message, ex, limits.Cancelled);
        }
        finally
        {
            Keep(sql, command);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Statements are the provider's own; values are parameters.")]
    private SqliteCommand Take(string sql, SqliteParameter[] parameters)
    {
        if (_statements.Remove(sql, out var command))
        {
            Kept -= sql.Length;
        }
        else
        {
            command = _connection.CreateCommand();
            command.CommandText = sql;
        }
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i].ParameterName = Sql.ParameterName(i + 1);
            command.Parameters.Add(parameters[i]);
        }
        return command;
    }

    private void Keep(string sql, SqliteCommand command)
    {
        command.Parameters.Clear();
        if (sql.Length > MaxKeptEach)
        {
            command.Dispose();
            return;
        }
        if (_statements.Count >= MaxStatements || Kept + sql.Length > MaxKept)
        {
            foreach (var old in _statements.Values)
            {
                old.Dispose();
            }
            _statements.Clear();
            Kept = 0;
        }
        if (_statements.TryAdd(sql, command))
        {
            Kept += sql.Length;
        }
        else
        {
            command.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var command in _statements.Values)
        {
            command.Dispose();
        }
        _connection.Dispose();
    }
}

/// <summary>
/// The process's connections to the database file, and the one right to write to it. SQLite has one writer at a time:
/// instead of letting writers meet in the file's lock (where the loser polls and then fails), they queue here.
/// <para>
/// The writer must never wait for a connection: the sessions that have them may all be waiting for the writer. So sessions
/// have a limit of their own, a session begun inside another doesn't count against it, and what runs outside a session (a
/// read, one write that already has the right to it) has another limit, whose holders wait for nothing.
/// </para>
/// </summary>
internal sealed partial class SqliteConnections(string path, SqliteStorageOptions options, ILogger logger) : IDisposable
{
    /// <summary>How long an operation waits to be the writer, in milliseconds (<see cref="Storage.StorageOptions.EntriesWait"/>).</summary>
    public int WriterWaitMs { get; init; } = 30_000;

    /// <summary>The database file.</summary>
    public string Path => path;

    private string _connectionString = DatabaseFile.ConnectionString(path);

    private readonly string _settings = string.Create(CultureInfo.InvariantCulture, $"""
        PRAGMA synchronous = {(options.Durability == SqliteDurability.Full ? "FULL" : "NORMAL")};
        PRAGMA journal_size_limit = {options.LogLimit};
        PRAGMA cache_size = -{CacheKilobytes};
        PRAGMA mmap_size = {MappedBytes};
        {(options.MaxPages is { } pages ? $"PRAGMA max_page_count = {pages};" : "")}
        """);

    /// <summary>Each connection's own pages in memory. Others come from the system's cache of the file, which it can take back.</summary>
    private const int CacheKilobytes = 2000;

    /// <summary>
    /// How much of the file a connection reads straight from the system's cache, not through a copy in its own pages. The system can take
    /// these pages back too. What sorts and temporary tables spill still goes to files (<c>temp_store</c>), as it has no limit in memory.
    /// A disk read error, or a file another process truncated, can end the process rather than return a SQLite error.
    /// </summary>
    internal const int MappedBytes = 256 << 20;

    private readonly SemaphoreSlim _opening = new(1, 1);
    private ProcessLock? _process;
    private volatile bool _open;
    private volatile bool _disposed;

    /// <summary>Takes the file for this process, the first time anything needs it.</summary>
    public async ValueTask OpenAsync(CancellationToken ct)
    {
        if (_open)
        {
            return;
        }
        await _opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_open)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _process = await ProcessLock.TakeAsync(path, System.IO.Path.GetFullPath(options.Path), options.LockTimeout, () => DatabaseFile.Prepare(path), logger, ct).ConfigureAwait(false);
                _open = true;
            }
        }
        finally
        {
            _opening.Release();
        }
    }

    /// <summary>
    /// Opens the database to read it only, without taking the file for this process or preparing it: for a check run beside no host
    /// (<see cref="SqliteStorage.InspectAsync"/>). Nothing opened before. <paramref name="immutable"/> reads an unchanged file without
    /// SQLite writing a shared-memory or log file beside it, so the caller must verify afterwards that no host took the file meanwhile.
    /// </summary>
    public void OpenToRead(bool immutable)
    {
        if (_open)
        {
            // A host of this process has the database already (tests).
            return;
        }
        _connectionString = DatabaseFile.ConnectionString(path, readOnly: true, immutable: immutable);
        _open = true;
    }

    /// <summary>A connection outside the pool, which the caller closes.</summary>
    public SqliteDb Connect()
    {
        var db = new SqliteDb(_connectionString, () => Interlocked.Increment(ref _statements));
        try
        {
            db.Run(_settings);
            DatabaseFile.MakeSidecarsPrivate(path);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private readonly ConcurrentBag<SqliteDb> _free = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _claims = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, long> _changes = new(StringComparer.Ordinal);
    private long _statements;

    /// <summary>How many SQL statements this process ran on the database's connections.</summary>
    internal long StatementCount => Interlocked.Read(ref _statements);

    public SemaphoreSlim Writer { get; } = new(1, 1);

    /// <summary>The limit on sessions that aren't inside another.</summary>
    public SemaphoreSlim Sessions { get; } = new(options.MaxConnections, options.MaxConnections);

    private readonly SemaphoreSlim _direct = new(options.MaxConnections, options.MaxConnections);

    public SqliteWakeSignals Signals { get; } = new();

    /// <summary>A connection for work outside a session, which must give it back without waiting for anything.</summary>
    public ValueTask<SqliteDb> RentAsync(CancellationToken ct) => RentAsync(_direct, ct);

    public void Return(SqliteDb db, bool broken = false) => Return(db, _direct, broken);

    /// <summary>A transaction of its own, outside a session. Never inside a session that has the right to write: it waits for that.</summary>
    public async ValueTask<T> WriteAsync<T>(Func<SqliteDb, T> write, CancellationToken ct)
    {
        await Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var db = await RentAsync(ct).ConfigureAwait(false);
            var done = false;
            try
            {
                db.Run("BEGIN IMMEDIATE");
                var result = write(db);
                db.Run("COMMIT");
                done = true;
                return result;
            }
            finally
            {
                // Closing the connection rolls back what a failure left.
                Return(db, broken: !done);
            }
        }
        finally
        {
            DatabaseFile.MakeSidecarsPrivate(path);
            EndWrite();
        }
    }

    /// <summary>A connection for a session; <paramref name="limit"/> is null for one inside another.</summary>
    public async ValueTask<SqliteDb> RentAsync(SemaphoreSlim? limit, CancellationToken ct)
    {
        await OpenAsync(ct).ConfigureAwait(false);
        if (_newReads is { IsCompleted: false } cutting)
        {
            await cutting.WaitAsync(ct).ConfigureAwait(false);
        }
        if (limit is not null)
        {
            await limit.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            return _free.TryTake(out var db) ? db : Connect();
        }
        catch
        {
            limit?.Release();
            throw;
        }
    }

    public void Return(SqliteDb db, SemaphoreSlim? limit, bool broken)
    {
        try
        {
            DatabaseFile.MakeSidecarsPrivate(path);
            if (broken || _disposed)
            {
                db.Dispose();
            }
            else
            {
                _free.Add(db);
            }
        }
        finally
        {
            limit?.Release();
        }
    }

    /// <summary>
    /// Claims a name in this process (an event consumer), without holding a transaction open. Postgres uses advisory locks,
    /// which hold across processes; a SQLite site has one.
    /// </summary>
    public bool TryClaim(string name) => _claims.TryAdd(name, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public void Release(string name)
    {
        if (_claims.TryRemove(name, out var claim))
        {
            claim.SetResult();
        }
    }

    private int _waiting;

    /// <summary>How many sessions wait for a claim now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Waits until whoever has the claim now gives it up.</summary>
    public async Task ReleasedAsync(string name, CancellationToken ct)
    {
        if (!_claims.TryGetValue(name, out var claim))
        {
            return;
        }
        Interlocked.Increment(ref _waiting);
        try
        {
            await claim.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>How many times a name was changed (<see cref="Changed"/>) since the process started.</summary>
    public long Changes(string name) => _changes.GetValueOrDefault(name);

    /// <summary>Counts a change. The writer does, between its commit and giving up the right to write.</summary>
    public void Changed(string name) => _changes.AddOrUpdate(name, 1, (_, n) => n + 1);

    private Task _cutting = Task.CompletedTask;
    private int _isCutting;
    private long _cutAt = options.LogLimit;
    private long _cutAgain = long.MaxValue;
    private volatile Task _newReads = Task.CompletedTask;

    /// <summary>How long writers may wait for readers to leave the log, and how long until it is tried again at the latest when they didn't.</summary>
    private static readonly TimeSpan CutWait = TimeSpan.FromMilliseconds(250), CutAgain = TimeSpan.FromSeconds(5);

    /// <summary>From how many times its limit on new reads wait too while the log is cut back.</summary>
    private const int HoldReadsFrom = 4;

    /// <summary>
    /// Gives up the right to write. SQLite moves what is in the write-ahead log into the file as it grows, but begins the log again only when
    /// nobody reads from it, which on a site with constant readers may be never. So once the log is past its limit, readers get
    /// a moment to leave it, in which nobody writes. When some stayed, it is tried again once the log has grown by as much again.
    /// </summary>
    public void EndWrite()
    {
        Writer.Release();
        if (!_disposed && LogSize is var size && size > options.LogLimit && (size > Volatile.Read(ref _cutAt) || Environment.TickCount64 >= Volatile.Read(ref _cutAgain))
            && Interlocked.Exchange(ref _isCutting, 1) == 0)
        {
            _cutting = Task.Run(CutLogAsync);
        }
    }

    /// <summary>The size of the write-ahead log now.</summary>
    public long LogSize => new FileInfo(path + "-wal") is { Exists: true } log ? log.Length : 0;

    private async Task CutLogAsync()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = false;
        try
        {
            await Writer.WaitAsync().ConfigureAwait(false);
            try
            {
                using var db = Connect();
                db.Run($"PRAGMA busy_timeout = {(int)CutWait.TotalMilliseconds}");
                if (LogSize > HoldReadsFrom * options.LogLimit)
                {
                    // Reads that go on taking over from each other share a place in the log, which then is never free.
                    _newReads = held.Task;
                }
                left = db.Number("PRAGMA wal_checkpoint(TRUNCATE)") == 0;
            }
            finally
            {
                DatabaseFile.MakeSidecarsPrivate(path);
                held.SetResult();
                Writer.Release();
            }
        }
        catch (SqliteException ex)
        {
            LogNotCut(logger, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _cutAt, left ? options.LogLimit : LogSize + options.LogLimit);
            Volatile.Write(ref _cutAgain, left ? long.MaxValue : Environment.TickCount64 + (long)CutAgain.TotalMilliseconds);
            Volatile.Write(ref _isCutting, 0);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database's write-ahead log couldn't be cut back: {Error}")]
    private static partial void LogNotCut(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The write-ahead log couldn't be moved into '{Path}' as the host stopped ({Error}): a copy of the file alone lacks the newest commits, so copy the -wal file with it")]
    private static partial void LogNotMoved(ILogger logger, string path, string error);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cutting.Wait(TimeSpan.FromSeconds(5));
        while (_free.TryTake(out var db))
        {
            db.Dispose();
        }
        // Last: another process may open the file from here on.
        _process?.Dispose(MoveLogIntoFile);
    }

    /// <summary>How long a stopping host waits for readers to leave the log.</summary>
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Moves the write-ahead log into the file. SQLite does so itself when the last connection closes, but the EF Core
    /// bridge's pooled connections go on holding the file attached after this host has closed its own, and a copy of the
    /// file alone would then lack the newest commits.
    /// </summary>
    private void MoveLogIntoFile()
    {
        try
        {
            if (LogSize == 0)
            {
                return;
            }
            using var db = Connect();
            db.Run($"PRAGMA busy_timeout = {(int)StopWait.TotalMilliseconds}");
            if (db.Number("PRAGMA wal_checkpoint(TRUNCATE)") != 0)
            {
                LogNotMoved(logger, path, "someone was reading or writing");
            }
        }
#pragma warning disable CA1031 // Stopping goes on whatever fails; the log stays beside the file, where SQLite reads it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogNotMoved(logger, path, ex.Message);
        }
        finally
        {
            DatabaseFile.MakeSidecarsPrivate(path);
        }
    }
}
