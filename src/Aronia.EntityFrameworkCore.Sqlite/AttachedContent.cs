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

    private static readonly ConditionalWeakTable<SqliteConnection, object> Functions = [];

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
        var options = new SqliteConnectionStringBuilder(sqlite.ConnectionString);
        if (SqlitePaths.MainFile(options) is { } main)
        {
            RefuseOwnFile(main);
        }
        if (SqlitePaths.HasUriName(options))
        {
            return;
        }
        if (options.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            // Microsoft.Data.Sqlite opens a memory database by its file: name, and EF Core still sees it as one.
            options.Mode = SqliteOpenMode.Memory;
        }
        else
        {
            options.DataSource = options.DataSource.Length == 0 ? "file:" : SqlitePaths.Uri(SqlitePaths.Absolute(options.DataSource));
        }
        sqlite.ConnectionString = options.ToString();
    }

    private void Opened(DbConnection connection)
    {
        var sqlite = (SqliteConnection)connection;
        // On every open: a connection from the pool has lost its functions, though it keeps the attached file.
        Register(sqlite);
        Attach(sqlite);
    }

    private static void Register(SqliteConnection connection)
    {
        SqliteDb.RegisterVisibility(connection);
        Functions.AddOrUpdate(connection, connection);
    }

    /// <summary>A statement that reads published content runs only with Aronia's file attached.</summary>
    private void Require(DbCommand command)
    {
        if (!command.CommandText.Contains(Reads, StringComparison.Ordinal) || command.Connection is not SqliteConnection connection
            || connection.State != ConnectionState.Open)
        {
            return;
        }
        if (!Functions.TryGetValue(connection, out _))
        {
            Register(connection);
        }
        if (Attach(connection))
        {
            return;
        }
        throw new InvalidOperationException(SqlitePaths.HasUriName(new SqliteConnectionStringBuilder(connection.ConnectionString))
            ? $"Aronia: there is no published content to read in '{file}' yet. The host makes the file at its first start: start it once, then try again."
            : "Aronia: this DbContext was given a SqliteConnection that was already open, and Aronia's file can only be attached read-only to a connection opened with a file: name. Give UseSqlite a connection string or a closed connection, or open it with Data Source=file:….");
    }

    /// <summary>Whether Aronia's file is attached now, read-only; false where it can't be yet.</summary>
    private bool Attach(SqliteConnection connection)
    {
        var handle = connection.Handle!;
        var main = SQLitePCL.raw.sqlite3_db_filename(handle, "main").utf8_to_string();
        if (!string.IsNullOrEmpty(main))
        {
            RefuseOwnFile(main);
        }
        var attached = SQLitePCL.raw.sqlite3_db_readonly(handle, SqliteBridge.Schema);
        if (attached >= 0)
        {
            if (attached != 1)
            {
                throw new InvalidOperationException($"Aronia: a database is attached to this connection as '{SqliteBridge.Schema}' for writing. The bridge attaches Aronia's file under that name, read-only; give yours another.");
            }
            if (SqlitePaths.Same(SQLitePCL.raw.sqlite3_db_filename(handle, SqliteBridge.Schema).utf8_to_string(), file))
            {
                return true;
            }
            // A pooled connection that another host's context used.
            Execute(connection, $"DETACH {SqliteBridge.Schema}");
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
