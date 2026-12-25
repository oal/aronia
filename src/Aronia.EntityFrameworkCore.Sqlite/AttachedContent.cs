using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Aronia.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Aronia.EntityFrameworkCore;

/// <summary>
/// Attaches Aronia's file to the app's connections as <c>aronia</c>, <b>read-only</b>: SQLite takes the write lock of every
/// writable attached file in a <c>BEGIN IMMEDIATE</c>, which would stop the CMS while the app writes. SQLite honours
/// <c>mode=ro</c> only on a connection opened with a <c>file:</c> name, so a connection is given one before it opens. There is
/// no other way of attaching: where the read-only one can't be had, this fails.
/// </summary>
internal sealed class AttachedContent(string file) : IDbConnectionInterceptor, IDbCommandInterceptor
{
    /// <summary>How a statement says it reads published content.</summary>
    private const string Reads = SqliteBridge.Schema + ".published_documents";

    /// <summary>
    /// What is known of each of SQLite's own connections, which the pool keeps: the file it opened never changes, its
    /// functions stay, and what was attached stays until it is detached.
    /// </summary>
    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, Known> Connections = [];

    /// <summary>
    /// A connection string, with Aronia's file it is held against and the directories a relative path in it is read from,
    /// to what it is opened with.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Aronia, string ConnectionString, string Directory, object? Data), string> Prepared = new();

    private sealed class Known
    {
        /// <summary>The file of Aronia's that the connection's own was last found not to be.</summary>
        public string? MainCheckedAgainst;
        public string? File;
        public string? Attached;
        public long Generation;
    }

    public InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Prepare(connection);
        return result;
    }

    public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        Prepare(connection);
        return ValueTask.FromResult(result);
    }

    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Opened(connection);

    public Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Opened(connection);
        return Task.CompletedTask;
    }

    public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Require(command);
        return result;
    }

    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Require(command);
        return result;
    }

    public ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Require(command);
        return result;
    }

    public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Require(command);
        return ValueTask.FromResult(result);
    }

    /// <summary>Gives a closed connection a <c>file:</c> name, after refusing Aronia's own file as the app's.</summary>
    private void Prepare(DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite)
        {
            throw new InvalidOperationException($"Aronia: the EF Core bridge needs Microsoft.Data.Sqlite's connection, not {connection.GetType().Name}.");
        }
        var given = sqlite.ConnectionString;
        // Worked out once for each string: a connection is opened often, and the paths in it don't move. What a connection
        // really opened is checked again when it is new (Opened).
        var key = (file, given, Environment.CurrentDirectory, AppDomain.CurrentDomain.GetData("DataDirectory"));
        if (!Prepared.TryGetValue(key, out var prepared))
        {
            var options = new SqliteConnectionStringBuilder(given);
            if (SqlitePaths.MainFile(options) is { } main)
            {
                RefuseOwnFile(main);
            }
            if (SqlitePaths.HasUriName(options))
            {
                prepared = given;
            }
            else
            {
                if (options.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
                {
                    // Microsoft.Data.Sqlite opens a memory database by its file: name, and EF Core still sees it as one.
                    options.Mode = SqliteOpenMode.Memory;
                }
                else
                {
                    options.DataSource = options.DataSource.Length == 0 ? "file:" : SqlitePaths.Uri(SqlitePaths.Absolute(options.DataSource));
                }
                prepared = options.ToString();
            }
            // Strings made per request (a file per tenant) don't fill the memory.
            if (Prepared.Count >= 1000)
            {
                Prepared.Clear();
            }
            Prepared[key] = prepared;
        }
        if (prepared != given)
        {
            sqlite.ConnectionString = prepared;
        }
    }

    private void Opened(DbConnection connection)
    {
        var sqlite = (SqliteConnection)connection;
        Attach(sqlite, Register(sqlite));
    }

    /// <summary>The visibility rule, once on each of SQLite's connections: registered on the handle, it stays with it in the pool.</summary>
    private static Known Register(SqliteConnection connection)
    {
        var handle = connection.Handle!;
        if (!Connections.TryGetValue(handle, out var known))
        {
            SqliteDb.RegisterVisibility(handle);
            known = Connections.GetValue(handle, _ => new Known());
        }
        return known;
    }

    /// <summary>A statement that reads published content runs only with Aronia's file attached.</summary>
    private void Require(DbCommand command)
    {
        if (!command.CommandText.Contains(Reads, StringComparison.Ordinal) || command.Connection is not SqliteConnection connection
            || connection.State != ConnectionState.Open)
        {
            return;
        }
        if (Attach(connection, Register(connection)))
        {
            return;
        }
        throw new InvalidOperationException(SqlitePaths.HasUriName(new SqliteConnectionStringBuilder(connection.ConnectionString))
            ? $"Aronia: there is no published content to read in '{file}' yet. The host makes the file at its first start: start it once, then try again."
            : "Aronia: Aronia's file can only be attached read-only to a connection opened with a file: name, and this one wasn't: it was already open when given to "
                + "UseSqlite, or something of the app's (an interceptor) changed its connection string before it opened. Give UseSqlite a connection string or a closed "
                + "connection and leave its connection string as it is, or open it with Data Source=file:….");
    }

    /// <summary>Whether Aronia's file is attached now, read-only; false where it can't be yet.</summary>
    private bool Attach(SqliteConnection connection, Known known)
    {
        var handle = connection.Handle!;
        if (known.MainCheckedAgainst != file)
        {
            var main = SQLitePCL.raw.sqlite3_db_filename(handle, "main").utf8_to_string();
            if (!string.IsNullOrEmpty(main))
            {
                RefuseOwnFile(main);
            }
            known.MainCheckedAgainst = file;
        }
        var generation = ProcessLock.Generation(file);
        var attached = SQLitePCL.raw.sqlite3_db_readonly(handle, SqliteBridge.Schema);
        if (attached >= 0)
        {
            if (attached != 1)
            {
                throw new InvalidOperationException($"Aronia: a database is attached to this connection as '{SqliteBridge.Schema}' for writing. The bridge attaches Aronia's file under that name, read-only; give yours another.");
            }
            var name = SQLitePCL.raw.sqlite3_db_filename(handle, SqliteBridge.Schema).utf8_to_string();
            // As this bridge attached it, and no host has taken the file since: the common case, without a look at the disk.
            var mine = known.File == file && known.Attached == name;
            if (mine && known.Generation == generation)
            {
                return true;
            }
            // Inside a transaction nothing can be detached; the next open looks again.
            if (SQLitePCL.raw.sqlite3_get_autocommit(handle) == 0 && (mine || SqlitePaths.Same(name, file)))
            {
                return true;
            }
            // Another host's context attached it, or the file may have been replaced while no host had it.
            try
            {
                Execute(connection, $"DETACH {SqliteBridge.Schema}");
            }
            // A reader of this connection's is still on it. Our own file stays for now, and the next open tries again.
            catch (SqliteException ex) when (ex.Message.Contains("is locked", StringComparison.Ordinal) && (mine || SqlitePaths.Same(name, file)))
            {
                return true;
            }
        }
        if (!File.Exists(file) || !SqlitePaths.HasUriName(new SqliteConnectionStringBuilder(connection.ConnectionString)))
        {
            return false;
        }
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = $"ATTACH $file AS {SqliteBridge.Schema}";
            // A private cache: with a shared one, another connection's writable attachment of the file could be shared.
            attach.Parameters.AddWithValue("$file", SqlitePaths.Uri(SqlitePaths.RealPath(file)) + "?mode=ro&cache=private");
            attach.ExecuteNonQuery();
        }
        if (SQLitePCL.raw.sqlite3_db_readonly(handle, SqliteBridge.Schema) != 1)
        {
            Execute(connection, $"DETACH {SqliteBridge.Schema}");
            throw new InvalidOperationException($"Aronia: SQLite didn't attach '{file}' read-only, and the bridge attaches it no other way.");
        }
        using var tables = connection.CreateCommand();
        tables.CommandText = $"SELECT count(*) FROM {SqliteBridge.Schema}.sqlite_schema WHERE type = 'table' AND name = 'published_documents'";
        if ((long)tables.ExecuteScalar()! > 0)
        {
            known.File = file;
            known.Attached = SQLitePCL.raw.sqlite3_db_filename(handle, SqliteBridge.Schema).utf8_to_string();
            known.Generation = generation;
            return true;
        }
        // Made, not yet migrated: left out, so a later open or statement looks again.
        Execute(connection, $"DETACH {SqliteBridge.Schema}");
        return false;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The bridge's own statements.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.ExecuteNonQuery();
    }

    private void RefuseOwnFile(string main)
    {
        if (SqlitePaths.Same(main, file))
        {
            throw new InvalidOperationException($"Aronia: this DbContext's database is Aronia's own file ('{file}'). Give the app's tables a file of their own: the bridge attaches Aronia's beside it, read-only.");
        }
    }
}
