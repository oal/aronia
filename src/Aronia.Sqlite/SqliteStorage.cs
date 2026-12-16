using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>Options for the SQLite storage provider.</summary>
public sealed class SqliteStorageOptions
{
    /// <summary>The database file.</summary>
    public string Path { get; set; } = "";

    /// <summary>The most sessions at once, and the most reads outside one; each has a connection, with a page cache of up to 2 MB.</summary>
    public int MaxConnections { get; set; } = 16;
}

public static class AroniaBuilderExtensions
{
    /// <summary>Stores content in a SQLite file. A spike: most of the platform isn't written for it (docs/plans/sqlite.md).</summary>
    public static AroniaBuilder UseSqlite(this AroniaBuilder builder, string path, Action<SqliteStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new SqliteStorageOptions { Path = path };
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<SqliteStorage>();
        builder.Services.AddSingleton<IStorage>(sp => sp.GetRequiredService<SqliteStorage>());
        builder.Services.AddSingleton<IWakeSignals>(sp => sp.GetRequiredService<SqliteStorage>().Signals);
        builder.Services.AddSingleton<IAssistantUsageStore>(sp => new SqliteAssistantUsageStore(sp.GetRequiredService<SqliteStorage>().Connections));
        return builder;
    }
}

/// <summary>The SQLite storage provider: one file in WAL mode, one process, its own SQL.</summary>
public sealed class SqliteStorage : IStorage, IDisposable
{
    private readonly SqliteConnections _connections;
    private readonly AsyncLocal<SqliteSession?> _ambient = new();

    public SqliteStorage(SqliteStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Path) || options.Path.Contains(":memory:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Aronia: SQLite storage needs a file. For a database in memory, put the file on a file system in memory (/dev/shm).");
        }
        if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(options.Path)) is { } folder)
        {
            Directory.CreateDirectory(folder);
        }
        Configure();
        _connections = new SqliteConnections(new SqliteConnectionStringBuilder { DataSource = options.Path, Pooling = false }.ConnectionString, options.MaxConnections);
        Query = new SqliteQueryStore(_connections);
        EventLog = new SqliteEventLog(_connections);
    }

    private const int ConfigMemStatus = 9;

    /// <summary>
    /// Turns off the native library's allocation statistics: they take one lock for the whole process on every allocation,
    /// which kept sixteen readers at the speed of one or two (docs/plans/sqlite.md). It works only before the library's
    /// first use; later, in a process that already has a storage, it is refused and changes nothing.
    /// </summary>
    private static void Configure()
    {
        SQLitePCL.Batteries_V2.Init();
        _ = SQLitePCL.raw.sqlite3_config(ConfigMemStatus, 0);
    }

    internal SqliteConnections Connections => _connections;

    public IWakeSignals Signals => _connections.Signals;

    public IQueryStore Query { get; }

    public IEventLog EventLog { get; }

    public async ValueTask MigrateAsync(CancellationToken cancellationToken)
    {
        await _connections.Writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        var db = await _connections.RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            db.Run("PRAGMA journal_mode = WAL");
            db.Run("BEGIN IMMEDIATE");
            if (Version(db) == 0)
            {
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Aronia.Sqlite.Schema.sql")!;
                using var text = new StreamReader(stream);
                db.Run(await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
                db.Run("PRAGMA user_version = 1");
            }
            db.Run("COMMIT");
            _connections.Return(db);
        }
        catch
        {
            _connections.Return(db, broken: true);
            throw;
        }
        finally
        {
            _connections.Writer.Release();
        }
    }

    public async ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken)
    {
        var db = await _connections.RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Version(db) == 1;
        }
        finally
        {
            _connections.Return(db);
        }
    }

    private static long Version(SqliteDb db) => db.List("PRAGMA user_version", r => r.GetInt64(0))[0];

    // Not async, so that the session set here is the caller's ambient session when this returns.
    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => Begin(readOnly: false, cancellationToken);

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => Begin(readOnly: true, cancellationToken);

    private ValueTask<IStorageSession> Begin(bool readOnly, CancellationToken cancellationToken)
    {
        var session = new SqliteSession(_connections, _ambient, readOnly);
        return OpenAsync(session, cancellationToken);
    }

    private static async ValueTask<IStorageSession> OpenAsync(SqliteSession session, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public bool IsDataError(Exception exception) => Any(exception, code => code is 19 or 20 or 25);

    // Writers queue in the process, so only another process's lock on the file (a backup tool's) is transient.
    public bool IsTransient(Exception exception) => Any(exception, code => code is 5 or 6);

    public bool IsUnavailable(Exception exception) => Any(exception, code => code is 10 or 13 or 14);

    private static bool Any(Exception? exception, Func<int, bool> matches)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is SqliteException sqlite && matches(sqlite.SqliteErrorCode))
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose() => _connections.Dispose();
}
