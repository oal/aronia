using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Aronia.Sqlite;

/// <summary>
/// One open connection and the statements prepared on it. Everything here is synchronous: SQLite runs in the process, and
/// its driver's async methods do too.
/// </summary>
internal sealed class SqliteDb : IDisposable
{
    private const int MaxStatements = 200;
    private readonly SqliteConnection _connection;
    private readonly Dictionary<string, SqliteCommand> _statements = new(StringComparer.Ordinal);

    /// <summary>Whether this connection has the temporary tables a preview stack is read through (<see cref="PreviewStack"/>).</summary>
    public bool HasStackTables { get; set; }

    public SqliteDb(string connectionString)
    {
        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        Register(_connection);
        Run("PRAGMA foreign_keys = ON");
        Run("PRAGMA synchronous = FULL");
    }

    /// <summary>Adds the functions the schema and the statements use to a connection.</summary>
    public static void Register(SqliteConnection connection)
    {
        connection.CreateFunction("uuidv7", () => Sql.Id(Guid.CreateVersion7()));
        connection.CreateFunction("visibility_admits", (string? v, string? seen) => Admits(v, seen), isDeterministic: true);
        connection.CreateFunction("etag", (string doc) => "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(doc)))[..32] + "\"", isDeterministic: true);
        // SQLite's own lower() knows ASCII only.
        connection.CreateFunction("fold", (string? text) => text?.ToLowerInvariant(), isDeterministic: true);
        connection.CreateFunction("stored_path_exists", (string? json, string path) => json is not null && StoredPath.Parse(path).Exists(JsonNode.Parse(json)), isDeterministic: true);
        connection.CreateFunction("text_matches", (string? text, string? config, string query) => SearchSql.Matches(text ?? "", config, query), isDeterministic: true);
        connection.CreateFunction("time_text", (string? text) => text is null ? null : Sql.TimeText(Sql.ReadTime(text)), isDeterministic: true);
    }

    /// <summary>The rule of the Postgres function of the same name: one of the names, or every requirement joined by &amp; met by one of its names.</summary>
    private static bool? Admits(string? visibility, string? seen)
    {
        if (visibility is null || seen is null)
        {
            return null;
        }
        return Admits(visibility, JsonNode.Parse(seen)!.AsArray().Select(n => (string)n!).ToHashSet(StringComparer.Ordinal));
    }

    public static bool Admits(string visibility, HashSet<string> names) =>
        names.Contains(visibility) || visibility.Split('&').All(requirement => requirement.Split('|').Any(names.Contains));

    /// <summary>Runs a statement without keeping it prepared (transaction control, DDL).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Statements are the provider's own; values are parameters.")]
    public void Run(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public int Execute(string sql, params SqliteParameter[] parameters)
    {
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
        var command = Take(sql, parameters);
        try
        {
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                rows.Add(map(reader));
            }
            return rows;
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

    /// <summary>Stops the statement running on another thread, if any.</summary>
    public void Interrupt() => SQLitePCL.raw.sqlite3_interrupt(_connection.Handle);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Statements are the provider's own; values are parameters.")]
    private SqliteCommand Take(string sql, SqliteParameter[] parameters)
    {
        if (!_statements.Remove(sql, out var command))
        {
            command = _connection.CreateCommand();
            command.CommandText = sql;
        }
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i].ParameterName = "$" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            command.Parameters.Add(parameters[i]);
        }
        return command;
    }

    private void Keep(string sql, SqliteCommand command)
    {
        command.Parameters.Clear();
        if (_statements.Count >= MaxStatements)
        {
            foreach (var old in _statements.Values)
            {
                old.Dispose();
            }
            _statements.Clear();
        }
        if (!_statements.TryAdd(sql, command))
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
internal sealed class SqliteConnections(string connectionString, int maxConnections) : IDisposable
{
    private readonly ConcurrentBag<SqliteDb> _free = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _claims = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, long> _changes = new(StringComparer.Ordinal);

    public SemaphoreSlim Writer { get; } = new(1, 1);

    /// <summary>The limit on sessions that aren't inside another.</summary>
    public SemaphoreSlim Sessions { get; } = new(maxConnections, maxConnections);

    private readonly SemaphoreSlim _direct = new(maxConnections, maxConnections);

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
            Writer.Release();
        }
    }

    /// <summary>A connection for a session; <paramref name="limit"/> is null for one inside another.</summary>
    public async ValueTask<SqliteDb> RentAsync(SemaphoreSlim? limit, CancellationToken ct)
    {
        if (limit is not null)
        {
            await limit.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            return _free.TryTake(out var db) ? db : new SqliteDb(connectionString);
        }
        catch
        {
            limit?.Release();
            throw;
        }
    }

    public void Return(SqliteDb db, SemaphoreSlim? limit, bool broken)
    {
        if (broken)
        {
            db.Dispose();
        }
        else
        {
            _free.Add(db);
        }
        limit?.Release();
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

    public void Dispose()
    {
        while (_free.TryTake(out var db))
        {
            db.Dispose();
        }
        Writer.Dispose();
        Sessions.Dispose();
        _direct.Dispose();
    }
}
