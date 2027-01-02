using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite;

public static class AroniaBuilderExtensions
{
    /// <summary>
    /// Stores content in a SQLite file: for small sites in one process. One host has the file at a time (the <c>web</c> and
    /// <c>worker</c> roles together, no replicas, no site-only host); vector search needs Postgres (the EF Core bridge attaches the file read-only, <c>Aronia.EntityFrameworkCore.Sqlite</c>).
    /// </summary>
    /// <param name="path">The database file, made at the first start. Keep it on a local disk, in a folder of its own that outlives a deploy and isn't served.</param>
    /// <param name="configure">Changes the options after <c>Aronia:Storage:Sqlite</c> in configuration.</param>
    /// <example><code>builder.AddAronia(cms => cms.UseSqlite("/data/aronia.db").AddContentModel&lt;SiteModel&gt;().AddSite&lt;MainSite&gt;());</code></example>
    public static AroniaBuilder UseSqlite(this AroniaBuilder builder, string path, Action<SqliteStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        if (services.Any(d => d.ServiceType == typeof(IStorage)))
        {
            throw new InvalidOperationException("Aronia: a host has one storage, and UseSqlite was called after another provider (or twice). Call one of them.");
        }
        services.AddOptions<SqliteStorageOptions>().Configure<IServiceProvider>((options, sp) =>
        {
            sp.GetService<IConfiguration>()?.GetSection(SqliteStorageOptions.Section).Bind(options);
            options.Path = path;
            configure?.Invoke(options);
        });
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<SqliteStorageOptions>>().Value;
            var host = sp.GetService<HostInfo>();
            HostRules.Check(options, host, sp.GetService<IConfiguration>());
            return new SqliteStorage(options, sp.GetService<QueryOptions>(), host, sp.GetService<TimeProvider>(), sp.GetService<ILogger<SqliteStorage>>(), sp.GetService<NewerDatabase>(),
                sp.GetService<StorageOptions>());
        });
        services.AddSingleton<IStorage>(sp => sp.GetRequiredService<SqliteStorage>());
        services.AddSingleton<IWakeSignals>(sp => sp.GetRequiredService<SqliteStorage>().Signals);
        services.AddSingleton<IAssistantUsageStore>(sp => new SqliteAssistantUsageStore(sp.GetRequiredService<SqliteStorage>().Connections));
        services.AddTransient<StorageBackupJob>();
        services.AddSingleton(sp => new JobRegistration(
            StorageBackupJob.Definition with { Schedule = sp.GetRequiredService<IOptions<SqliteStorageOptions>>().Value.Backup.ScheduleIn(sp.GetService<HostInfo>()?.Environment) },
            typeof(StorageBackupJob)));
        return builder;
    }
}

/// <summary>The SQLite storage provider: one file in WAL mode, one process, its own SQL.</summary>
public sealed class SqliteStorage : IStorage, IDisposable
{
    private readonly SqliteStorageOptions _options;
    private readonly string _path;
    private readonly string? _environment;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SqliteConnections _connections;
    private readonly Migrator _migrator;
    private readonly Backups _backups;
    private readonly TimeSpan? _readLimit;
    private readonly AsyncLocal<SqliteSession?> _ambient = new();
    private (long Length, DateTime LastWriteTimeUtc)? _immutableStart;

    public SqliteStorage(SqliteStorageOptions options, QueryOptions? query = null, HostInfo? host = null, TimeProvider? clock = null, ILogger<SqliteStorage>? logger = null,
        NewerDatabase? newer = null, StorageOptions? storage = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Configure();
        _options = options;
        _path = DatabaseFile.Resolve(options.Path);
        _environment = host?.Environment;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<SqliteStorage>.Instance;
        _readLimit = (query?.StatementTimeout ?? QueryOptions.DefaultStatementTimeout) is { Ticks: > 0 } limit ? limit : null;
        var wait = (storage ?? new StorageOptions()).EntriesWait;
        _connections = new SqliteConnections(_path, options, _logger)
        {
            WriterWaitMs = wait < TimeSpan.Zero ? Timeout.Infinite : (int)Math.Min(wait.TotalMilliseconds, int.MaxValue),
        };
        _migrator = new Migrator(_path, options.Migrations, newer ?? new NewerDatabase(), _logger);
        _backups = new Backups(_path, Path.GetFullPath(options.Backup.Folder ?? Path.Combine(Path.GetDirectoryName(_path)!, "backups")), options.Backup.Keep);
        Query = new SqliteQueryStore(_connections, BeginAsync, _readLimit);
        EventLog = new SqliteEventLog(_connections);
    }

    private const int ConfigMemStatus = 9;

    /// <summary>
    /// Turns off the native library's allocation statistics: they take one lock for the whole process on every allocation,
    /// which kept sixteen readers at the speed of one or two. It works only before the library's
    /// first use; later, in a process that already has a storage, it is refused and changes nothing.
    /// </summary>
    private static void Configure()
    {
        SQLitePCL.Batteries_V2.Init();
        _ = SQLitePCL.raw.sqlite3_config(ConfigMemStatus, 0);
    }

    internal SqliteConnections Connections => _connections;

    /// <summary>How many SQL statements the host's connections have run (tests count them).</summary>
    internal long StatementCount => _connections.StatementCount;

    public IWakeSignals Signals => _connections.Signals;

    public IQueryStore Query { get; }

    public IEventLog EventLog { get; }

    /// <summary>Takes the file for this process and brings it to this version.</summary>
    public async ValueTask MigrateAsync(CancellationToken cancellationToken)
    {
        try
        {
            DatabaseFile.CreatePrivateFolder(Path.GetDirectoryName(_path)!);
            DatabaseFile.RefuseMountedFile(_path);
            await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
            await _connections.Writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var db = _connections.Connect();
                _migrator.Check(db);
                // Before the scripts, so that an upgrade cut off in the middle leaves no rollback journal, which would ruin a copy put back over the file.
                if (db.List("PRAGMA journal_mode = WAL", r => r.GetString(0))[0] != "wal")
                {
                    throw new AroniaStartupException($"Aronia: SQLite can't keep a write-ahead log for '{_path}': its file system lacks the shared memory that takes. Put the file on a local disk.");
                }
                _migrator.Run(db, cancellationToken);
            }
            finally
            {
                DatabaseFile.MakeSidecarsPrivate(_path);
                _connections.EndWrite();
            }
        }
        catch (SqliteException ex) when (Any(ex, code => code is 11 or 26))
        {
            throw new AroniaStartupException($"Aronia: the database '{_path}' is damaged ({ex.Message}). Stop the host and put back a backup; keep the damaged file and the ones beside it, as much of it may still be read.", ex);
        }
        catch (SqliteException ex) when (Any(ex, code => code is 8 or 14))
        {
            throw DatabaseFile.NotWritable(_path, ex.Message);
        }
        catch (SqliteException ex) when (Any(ex, code => code is 13))
        {
            throw DatabaseFile.Full(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw DatabaseFile.NotWritable(_path, ex.Message);
        }
        if (DatabaseFile.IsOnNetwork(_path))
        {
            StorageLog.Network(_logger, _path);
        }
    }

    /// <summary>
    /// Refuses a database that a running host has, as a host would, and opens it read-only otherwise. Without a write-ahead log
    /// holding anything it reads the file as immutable, writing nothing beside it; with one it reads it as SQLite needs, which may
    /// write the shared-memory file SQLite rebuilds. A copy whose header says rollback journal mode ignores a write-ahead log beside it,
    /// as startup moves that log aside. A rollback journal with content, or a folder the check can't enter, is unchecked.
    /// <see cref="ConfirmInspectionAsync"/> verifies an immutable read afterwards.
    /// </summary>
    public async ValueTask<StorageInspection> InspectAsync(CancellationToken cancellationToken)
    {
        DatabaseFile.RefuseMountedFile(_path);
        var journal = _path + "-journal";
        if (File.Exists(journal) && new FileInfo(journal).Length > 0)
        {
            throw new StorageUncheckedException(
                $"A rollback journal with content lies beside '{_path}': another tool may be writing the database, or a transaction was cut off before " +
                "SQLite rolled it back. Stop that tool and let SQLite finish the transaction (start the host or open the file with sqlite3), then run the check " +
                "again, or run it on a copy made after that.");
        }
        if (!DatabasePresent(_path))
        {
            return new StorageInspection(null);
        }
        if (ProcessLock.HeldByAnother(_path) is { } holder)
        {
            throw new StorageHeldException(
                $"Another process has the database '{_path}' open: {holder}. SQLite storage is for one process at a time: run the check on a copy of the " +
                "database (the storage.backup job's copy, or the file copied while the host is stopped), or stop the host first.");
        }
        DatabaseFile.DatabaseHeader header;
        try
        {
            header = DatabaseFile.ReadHeader(_path, writable: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageUncheckedException(
                $"The database file '{_path}' can't be read ({ex.Message.TrimEnd('.')}). Check its permissions, or run the check as a user who can read it.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StorageInspection(null);
        }
        var warnings = new List<string>();
        var wal = _path + "-wal";
        var hasWal = false;
        if (header.ReplacedLog)
        {
            if (File.Exists(wal))
            {
                warnings.Add(
                    $"The database '{_path}' looks like a copy (its header says rollback journal mode), and a write-ahead log lies beside it: startup moves " +
                    $"that log aside to '{DatabaseFile.ReplacedLog(_path)}' and opens the copy without it.");
            }
        }
        else
        {
            hasWal = File.Exists(wal) && new FileInfo(wal).Length > 0;
        }
        if (!header.HasContent)
        {
            var before = new FileInfo(_path);
            _immutableStart = (before.Length, before.LastWriteTimeUtc);
            return new StorageInspection(SystemSchemaState.Empty) { Warnings = warnings };
        }
        if (hasWal)
        {
            _immutableStart = null;
            _connections.OpenToRead(immutable: false);
        }
        else
        {
            var before = new FileInfo(_path);
            _immutableStart = (before.Length, before.LastWriteTimeUtc);
            _connections.OpenToRead(immutable: true);
        }
        try
        {
            var db = await _connections.RentAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _migrator.Check(db);
                var state = Migrator.IsEmpty(db) ? SystemSchemaState.Empty
                    : _migrator.FindNewer(db) is not null ? SystemSchemaState.Newer
                    : _migrator.Pending(db).Count == 0 ? SystemSchemaState.Current
                    : SystemSchemaState.Older;
                return new StorageInspection(state) { Warnings = warnings };
            }
            finally
            {
                _connections.Return(db);
            }
        }
        catch (SqliteException ex) when (hasWal && ex.SqliteErrorCode is 8 or 14)
        {
            throw new StorageUncheckedException(
                $"SQLite has a write-ahead log with content beside '{_path}', and its folder can't be written for the shared-memory file " +
                $"SQLite needs to read it. Copy '{_path}' and '{wal}' to a folder that can be written, then run the check on the copy.");
        }
    }

    /// <summary>Whether a database file is there; a folder this user can't enter is unchecked, not a missing database.</summary>
    private static bool DatabasePresent(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new AroniaStartupException($"Aronia: '{path}' isn't a SQLite database. Give SQLite storage a file of its own.");
            }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageUncheckedException(
                $"The check can't enter the folder of '{path}' ({ex.Message.TrimEnd('.')}). Fix the folder's permissions, or run the check as a user who can enter it.");
        }
    }

    /// <summary>The database file and its lock stay as they were while an immutable read ran; otherwise the database changed under it.</summary>
    public ValueTask ConfirmInspectionAsync(CancellationToken cancellationToken)
    {
        if (_immutableStart is not { } before)
        {
            return default;
        }
        if (ProcessLock.HeldByAnother(_path) is { } holder)
        {
            throw new StorageUncheckedException(
                $"Another process took the database '{_path}' while the check was reading it: {holder}. Run the check on a copy made while the host " +
                "is stopped, or stop the host first.");
        }
        var after = new FileInfo(_path);
        if (!after.Exists || after.Length != before.Length || after.LastWriteTimeUtc != before.LastWriteTimeUtc)
        {
            throw new StorageUncheckedException(
                $"The database file '{_path}' changed while the check was reading it, so what it read may not be one state. Stop the host, or copy " +
                "the database while it is stopped, and run the check again.");
        }
        return default;
    }

    public async ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken)
    {
        var db = await _connections.RentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _migrator.Check(db);
            return _migrator.Pending(db).Count == 0;
        }
        finally
        {
            _connections.Return(db);
        }
    }

    /// <summary>How long what an upgrade or a restore left beside the database is kept. A person deleted since is still in it.</summary>
    private static readonly TimeSpan KeepLeftovers = TimeSpan.FromDays(30);

    private void RemoveLeftovers(DateTimeOffset olderThan)
    {
        new UpgradeCopies(_path).RemoveOlder(olderThan);
        var log = DatabaseFile.ReplacedLog(_path);
        if (File.Exists(log) && File.GetLastWriteTimeUtc(log) < olderThan.UtcDateTime)
        {
            File.Delete(log);
        }
    }

    /// <summary>Copies the database to the backup folder while others read and write, and removes the oldest copies (the <c>storage.backup</c> job).</summary>
    public async Task<SqliteBackup> BackupAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        // It reads the whole file: on a thread of its own, and on a connection whose memory goes with it.
        return await Task.Factory.StartNew(() =>
        {
            try
            {
                using var db = _connections.Connect();
                var made = _backups.Make(db, now, cancellationToken);
                RemoveLeftovers(now - KeepLeftovers);
                return made;
            }
            finally
            {
                DatabaseFile.MakeSidecarsPrivate(_path);
            }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
    }

    public async ValueTask<StorageStatus?> GetStatusAsync(IStorageSession session, CancellationToken cancellationToken)
    {
        await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var db = await _connections.RentAsync(cancellationToken).ConfigureAwait(false);
        StorageFinding? newer;
        try
        {
            newer = _migrator.FindNewer(db);
        }
        finally
        {
            _connections.Return(db);
        }
        return new StorageStatus("sqlite",
        [
            StorageFindings.Backup(_backups.List(), _options.Backup.ScheduleIn(_environment), _environment, File.GetCreationTimeUtc(_path), _clock.GetUtcNow()),
            StorageFindings.File(new FileInfo(_path).Length, _connections.LogSize, DatabaseFile.FreeSpace(_path), _options.LogLimit),
            .. DatabaseFile.IsOnNetwork(_path) ? (StorageFinding[])[StorageFindings.Network] : [],
            .. newer is null ? (StorageFinding[])[] : [newer],
        ]);
    }

    public bool KeepsCallersThread => true;

    /// <summary>One process has the database at a time.</summary>
    public bool IsShared => false;

    // Not async, so that the session set here is the caller's ambient session when this returns.
    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => Begin(readOnly: false, null, cancellationToken);

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => Begin(readOnly: true, null, cancellationToken);

    public ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken) => Begin(readOnly: true, _readLimit, cancellationToken, committedOnly: true);

    private ValueTask<IStorageSession> Begin(bool readOnly, TimeSpan? timeLimit, CancellationToken cancellationToken, bool committedOnly = false)
    {
        var session = new SqliteSession(_connections, _ambient, readOnly, timeLimit, committedOnly, committedOnly ? Query : null);
        return OpenAsync(session, cancellationToken);
    }

    private static async ValueTask<IStorageSession> OpenAsync(SqliteSession session, CancellationToken cancellationToken)
    {
        await session.OpenAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public bool IsStatementTimeout(Exception exception) => Any(exception, code => code is 9);

    public bool IsDataError(Exception exception) => Any(exception, code => code is 19 or 20 or 25);

    // Writers queue in the process, so only another process's lock on the file (a backup tool's) is transient.
    public bool IsTransient(Exception exception) => Any(exception, code => code is 5 or 6);

    // Made read-only, an I/O error, the disk full, or the file can't be opened.
    public bool IsUnavailable(Exception exception) => Any(exception, code => code is 8 or 10 or 13 or 14);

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

internal static partial class StorageLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The database '{Path}' is on a network file system, which SQLite storage doesn't support: locks that don't hold there can damage the file. Move it to a local disk")]
    public static partial void Network(ILogger logger, string path);
}
