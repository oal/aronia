using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Aronia.Events;
using Aronia.Storage;

namespace Aronia.Postgres;

/// <summary>Options for the PostgreSQL storage provider.</summary>
public sealed partial class PostgresStorageOptions
{
    /// <summary>The Npgsql connection string.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>The schema Aronia's tables live in, so a host app can keep its own tables beside them.</summary>
    public string Schema { get; set; } = "aronia";

    /// <summary>
    /// The most pooled connections this process opens, split between the Query API's reads (most) and operations
    /// (<see cref="ConnectionSplit"/>). Null: the connection string's <c>Maximum Pool Size</c> when it sets one, else
    /// <see cref="DefaultBudget"/> for the processors the host has.
    /// </summary>
    public int? MaxConnections { get; set; }

    /// <summary>The most a default budget takes: 50 connections for reads and 15 for operations, which leaves room under Postgres's default <c>max_connections</c> (100).</summary>
    public const int DefaultMaxConnections = 65;

    /// <summary>
    /// The budget when none is set: 6 connections a processor, at least 10 and at most <see cref="DefaultMaxConnections"/> (12 on two
    /// processors, 48 on eight). Each busy connection keeps 10 to 20 MB of Postgres' memory until it closes, and more connections than
    /// the processors can serve make nothing faster (#184): on a small server the database ran out of memory long before reads ran out
    /// of connections. Inside a container .NET counts the processors its CPU limit allows.
    /// </summary>
    public static int DefaultBudget(int processors) => Math.Clamp(processors * 6, 10, DefaultMaxConnections);

    /// <summary>
    /// How long a pooled connection may stay idle before it is closed, when the connection string doesn't say (Npgsql's own default is
    /// 5 minutes): a closed connection gives back the memory its server process kept, so a burst's connections don't hold it for long.
    /// </summary>
    public const int DefaultIdleLifetimeSeconds = 60;

    /// <summary>
    /// Connections beside the budget for event consumers' claims (<see cref="IEventLog.ClaimAsync"/>): one each for the loops
    /// that claim batches (the search indexer, the webhook dispatcher, vector search). A claim holds its connection while its
    /// consumer works through the batch and writes on an operations connection; from one pool, two loops holding a claim each
    /// could take every operations connection and wait on each other, and on an editor's save, until the pool timed out.
    /// </summary>
    public const int ClaimConnections = 3;

    /// <summary>A budget split for a read-heavy CMS: operations get about a quarter (at least 2), reads the rest (at least 1).</summary>
    public static (int Operations, int Reads) ConnectionSplit(int total)
    {
        var operations = Math.Max(2, (int)Math.Round(total * 3 / 13.0, MidpointRounding.AwayFromZero));
        return (operations, Math.Max(1, total - operations));
    }

    /// <summary>The total budget: <see cref="MaxConnections"/>, the connection string's explicit <c>Maximum Pool Size</c>, or the default.</summary>
    internal int Budget()
    {
        if (MaxConnections is { } max)
        {
            return max;
        }
        var raw = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = ConnectionString };
        foreach (var keyword in new[] { "Maximum Pool Size", "Max Pool Size", "MaxPoolSize" })
        {
            if (raw.TryGetValue(keyword, out var value) && int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var size))
            {
                return size;
            }
        }
        return DefaultBudget(Environment.ProcessorCount);
    }

    /// <summary>Whether the connection string sets <c>Connection Idle Lifetime</c> itself.</summary>
    internal bool SetsIdleLifetime()
    {
        var raw = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = ConnectionString };
        return raw.ContainsKey("Connection Idle Lifetime") || raw.ContainsKey("ConnectionIdleLifetime");
    }

    /// <summary>
    /// Sets a pool's idle lifetime to <see cref="DefaultIdleLifetimeSeconds"/> unless the connection string sets one. Every
    /// pool Aronia opens over this connection string goes through it. Npgsql refuses a lifetime shorter than the pruning
    /// interval, so a longer interval the connection string sets is the lifetime then.
    /// </summary>
    public void CloseIdleConnections(NpgsqlConnectionStringBuilder pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (!SetsIdleLifetime())
        {
            pool.ConnectionIdleLifetime = Math.Max(DefaultIdleLifetimeSeconds, pool.ConnectionPruningInterval);
        }
    }

    /// <summary>
    /// Whether the Query API's lookups and the tree's walk are prepared, so the server plans the lookups once per connection
    /// (docs/spec/02-architecture.md#kept-plans). Null: yes, unless the connection string says <c>Max Auto Prepare=0</c> or the connection goes
    /// through a pooler. True prepares behind a pooler too, which must then follow prepared statements and needs <c>No Reset On Close=true</c>
    /// in the connection string, for the operations' pool: without them reads fail, or answer with another statement's rows.
    /// </summary>
    public bool? PrepareStatements { get; set; }

    /// <summary>What a pool over <paramref name="pool"/> prepares; a <c>plan_cache_mode</c> among its <c>Options</c> is kept.</summary>
    internal KeptPlans PlansOf(NpgsqlDataSourceBuilder pool)
    {
        var settings = pool.ConnectionStringBuilder;
        var raw = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = ConnectionString };
        var off = settings.MaxAutoPrepare == 0 && (raw.ContainsKey("Max Auto Prepare") || raw.ContainsKey("MaxAutoPrepare"));
        // Postgres takes -c plan_cache_mode=… and --plan-cache-mode=….
        var mode = settings.Options?.Replace('-', '_').Contains("plan_cache_mode", StringComparison.OrdinalIgnoreCase) == true;
        // Npgsql can't prepare a statement on a multiplexed connection.
        var plans = new KeptPlans((PrepareStatements ?? !off) && !settings.Multiplexing, choosesMode: !mode);
        if (plans.Enabled && PrepareStatements is null)
        {
            plans.StopBehindPooler(pool);
        }
        return plans;
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException("Aronia: the PostgreSQL connection string is empty. Set ConnectionStrings:aronia (or pass it to UsePostgres).");
        }
        int budget;
        try
        {
            budget = Budget();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw Hosting.ConnectionStringFailure.Mark(ex);
        }
        if (budget < 3)
        {
            var source = MaxConnections is null ? "the connection string's Maximum Pool Size" : "MaxConnections";
            throw new InvalidOperationException($"Aronia: {source} is {budget}; the connection budget needs at least 3 (2 for operations, 1 for reads).");
        }
        if (!SchemaPattern().IsMatch(Schema))
        {
            throw new InvalidOperationException($"Aronia: '{Schema}' isn't a valid schema name (lowercase letters, digits and underscores, starting with a letter or underscore).");
        }
    }

    [GeneratedRegex(@"^[a-z_][a-z0-9_]{0,62}\z")]
    private static partial Regex SchemaPattern();
}

/// <summary>The PostgreSQL storage provider: Npgsql with explicit SQL, no ORM (ADR 0009).</summary>
public sealed class PostgresStorage : IStorage, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly NpgsqlDataSource _queryDataSource;
    private readonly NpgsqlDataSource _claimDataSource;
    private readonly int _operationConnections;

    private readonly EntryQueue _entryQueue;
    private readonly int _readConnections;
    private readonly Migrator _migrator;
    private readonly int _lockWaitMs;

    /// <summary>
    /// Opens the data sources: one for operations, and one for Query API reads whose sessions carry the Query API's
    /// <c>statement_timeout</c> (<see cref="Aronia.Query.QueryOptions.StatementTimeout"/>), so one slow read can't hold a
    /// pooled connection for long.
    /// </summary>
    public PostgresStorage(PostgresStorageOptions options, Aronia.Query.QueryOptions? query = null, NewerDatabase? newer = null, ILogger<PostgresStorage>? logger = null,
        StorageOptions? storage = null)
    {
        options.Validate();
        Options = options;
        try
        {
            // One budget for both pools, most of it for reads: a burst of reads waits for a pooled connection rather than
            // making the server refuse connections to everyone, operations and the worker included (02).
            (_operationConnections, _readConnections) = PostgresStorageOptions.ConnectionSplit(options.Budget());
            _entryQueue = new EntryQueue(_operationConnections);
            var builder = new NpgsqlDataSourceBuilder(options.ConnectionString);
            // Unqualified table names in every statement resolve to the Aronia schema.
            builder.ConnectionStringBuilder.SearchPath = options.Schema;
            builder.ConnectionStringBuilder.MaxPoolSize = _operationConnections;
            options.CloseIdleConnections(builder.ConnectionStringBuilder);
            builder.ConnectionStringBuilder.MinPoolSize = Math.Min(builder.ConnectionStringBuilder.MinPoolSize, _operationConnections);
            _lockWaitMs = AdvisoryLocks.WaitMs((storage ?? new StorageOptions()).EntriesWait, builder.ConnectionStringBuilder.CommandTimeout);
            _dataSource = builder.Build();
            _migrator = new Migrator(_dataSource, options.Schema, newer ?? new NewerDatabase(), logger ?? NullLogger<PostgresStorage>.Instance);
            var reads = new NpgsqlDataSourceBuilder(options.ConnectionString);
            reads.ConnectionStringBuilder.SearchPath = options.Schema;
            reads.ConnectionStringBuilder.MaxPoolSize = _readConnections;
            options.CloseIdleConnections(reads.ConnectionStringBuilder);
            // Reads set nothing that outlives their transaction, so Npgsql's reset between two of them would find nothing to put back
            // (ReadConnectionTests). Without it, closing a connection still rolls back a transaction left open.
            reads.ConnectionStringBuilder.NoResetOnClose = true;
            reads.ConnectionStringBuilder.MinPoolSize = Math.Min(reads.ConnectionStringBuilder.MinPoolSize, _readConnections);
            var statementTimeout = query?.StatementTimeout ?? Aronia.Query.QueryOptions.DefaultStatementTimeout;
            var timeout = (int)statementTimeout.TotalMilliseconds;
            if (timeout > 0)
            {
                var existing = reads.ConnectionStringBuilder.Options;
                reads.ConnectionStringBuilder.Options = (string.IsNullOrWhiteSpace(existing) ? "" : existing + " ") +
                    "-c statement_timeout=" + timeout.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var plans = options.PlansOf(reads);
            _queryDataSource = reads.Build();
            Query = new PostgresQueryStore(_queryDataSource, _dataSource, plans, statementTimeout, query?.ExactSearchTimeout ?? Aronia.Query.QueryOptions.DefaultExactSearchTimeout);
            var claims = new NpgsqlDataSourceBuilder(options.ConnectionString);
            claims.ConnectionStringBuilder.SearchPath = options.Schema;
            claims.ConnectionStringBuilder.MaxPoolSize = PostgresStorageOptions.ClaimConnections;
            claims.ConnectionStringBuilder.MinPoolSize = 0;
            options.CloseIdleConnections(claims.ConnectionStringBuilder);
            _claimDataSource = claims.Build();
            EventLog = new PostgresEventLog(_dataSource, _claimDataSource, options.Schema);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw Hosting.ConnectionStringFailure.Mark(ex);
        }
    }

    public PostgresStorageOptions Options { get; }

    public IQueryStore Query { get; }

    public IEventLog EventLog { get; }

    public async ValueTask<ConnectionBudget?> GetConnectionBudgetAsync(IStorageSession session, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT current_setting('max_connections')::int, current_setting('superuser_reserved_connections')::int + coalesce(nullif(current_setting('reserved_connections', true), '')::int, 0)",
            ((PostgresSession)session).Connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        // Outside the budget's pools: the wake-up listener, and the event consumers' claims.
        return new ConnectionBudget(_operationConnections, _readConnections, 1 + PostgresStorageOptions.ClaimConnections, reader.GetInt32(0), reader.GetInt32(1));
    }

    public bool IsStatementTimeout(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled };

    public bool IsDataError(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            // Class 22 (data exception) and 23 (integrity constraint violation).
            if (ex is PostgresException { SqlState: [ '2', '2' or '3', ..] })
            {
                return true;
            }
        }
        return false;
    }

    public bool IsTransient(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is EntriesBusyException)
            {
                // Its 55P03 is the queue's own two seconds: IsEntriesBusy.
                return false;
            }
            if (ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
            {
                return true;
            }
        }
        return false;
    }

    public bool IsUnavailable(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                // Class 08 (connection exception), 57P01-57P03 (admin or crash shutdown, can't connect now) and 53300 (too many connections).
                case PostgresException postgres when postgres.SqlState.StartsWith("08", StringComparison.Ordinal)
                    || postgres.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow
                        or PostgresErrorCodes.TooManyConnections:
                    return true;
                case PostgresException:
                    // Any other error the server sent means it answered.
                    return false;
                // Npgsql's own failures to connect, read or write (a socket refused or closed, a timeout opening a connection).
                case NpgsqlException { IsTransient: true }:
                    return true;
            }
        }
        return false;
    }

    public bool IsLockTimeout(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is EntriesBusyException)
            {
                return false;
            }
            // A lock_timeout ran out where nothing names what was held: a row lock's under the database's or role's own.
            if (ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                return true;
            }
        }
        return false;
    }

    public bool IsEntriesBusy(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is EntriesBusyException)
            {
                return true;
            }
        }
        return false;
    }

    public async ValueTask<EntriesTurn?> WaitForEntriesAsync(Exception busy, TimeSpan wait, CancellationToken cancellationToken)
    {
        for (var ex = busy; ex is not null; ex = ex.InnerException)
        {
            if (ex is EntriesBusyException { Queue: true })
            {
                return await _entryQueue.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
        }
        return null;
    }

    public bool IsOutOfLocks(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            // 53200 is also a backend out of memory; the lock table's hint names the setting, whatever the server's language.
            if (ex is PostgresException { SqlState: PostgresErrorCodes.OutOfMemory } postgres)
            {
                return postgres.Hint?.Contains("max_locks_per_transaction", StringComparison.Ordinal) == true;
            }
        }
        return false;
    }

    public ValueTask MigrateAsync(CancellationToken cancellationToken) =>
        new(_migrator.MigrateAsync(cancellationToken));

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) =>
        new(_migrator.IsMigratedAsync(cancellationToken));

    public async ValueTask<StorageInspection> InspectAsync(CancellationToken cancellationToken) =>
        new(await _migrator.InspectAsync(cancellationToken).ConfigureAwait(false));

    public bool IsSignInRefused(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is PostgresException { SqlState: "28P01" or "28000" })
            {
                return true;
            }
        }
        return false;
    }

    public async ValueTask<StorageStatus?> GetStatusAsync(IStorageSession session, CancellationToken cancellationToken) =>
        await _migrator.FindNewerAsync(((PostgresSession)session).Connection, cancellationToken).ConfigureAwait(false) is { } newer ? new StorageStatus("postgres", [newer]) : null;

    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) =>
        BeginAsync(System.Data.IsolationLevel.ReadCommitted, readOnly: false, cancellationToken);

    public async ValueTask<IStorageSession> BeginAsync(EntriesTurn? turn, CancellationToken cancellationToken)
    {
        try
        {
            return await BeginAsync(System.Data.IsolationLevel.ReadCommitted, readOnly: false, cancellationToken, turn: turn).ConfigureAwait(false);
        }
        catch
        {
            turn?.Dispose();
            throw;
        }
    }

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) =>
        BeginAsync(System.Data.IsolationLevel.RepeatableRead, readOnly: true, cancellationToken);

    public ValueTask<IStorageSession> BeginQueryReadAsync(CancellationToken cancellationToken) =>
        BeginAsync(System.Data.IsolationLevel.RepeatableRead, readOnly: true, cancellationToken, _queryDataSource);

    private async ValueTask<IStorageSession> BeginAsync(System.Data.IsolationLevel isolation, bool readOnly, CancellationToken cancellationToken, NpgsqlDataSource? source = null,
        EntriesTurn? turn = null)
    {
        var connection = await (source ?? _dataSource).OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(isolation, cancellationToken).ConfigureAwait(false);
            if (readOnly)
            {
                await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            return new PostgresSession(connection, transaction, Options.Schema, source ?? _dataSource, turn,
                source == _queryDataSource ? ((PostgresQueryStore)Query).On(connection) : null, _lockWaitMs);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _queryDataSource.DisposeAsync().ConfigureAwait(false);
        await _claimDataSource.DisposeAsync().ConfigureAwait(false);
        await _dataSource.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class PostgresSession(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, NpgsqlDataSource? dataSource = null, EntriesTurn? turn = null,
    IStackReads? stackReads = null, int lockWaitMs = 27_000) : IStorageSession
{
    private bool _completed;

    private bool _aborted;

    public NpgsqlConnection Connection => connection;

    public async ValueTask LimitStatementsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var ms = (long)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        await using var command = new NpgsqlCommand($"SET LOCAL statement_timeout = {ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void LimitLockWaits(TimeSpan? wait = null)
    {
        if (wait is { } own)
        {
            _writes.LockWaitMs = AdvisoryLocks.WaitMs(own, connection.CommandTimeout);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Ending a connection that is already gone is the outcome wanted.")]
    public async ValueTask AbortAsync()
    {
        _completed = true;
        if (_released)
        {
            return;
        }
        _aborted = true;
        if (dataSource is null)
        {
            return;
        }
        try
        {
            // From a connection of its own: this one is busy. The backend's end releases its transaction and locks; the call
            // waits (up to 5 s) until it has ended, so whoever comes next (a handler's failure record under its claim) finds
            // the locks free instead of racing the dying backend.
            var pid = connection.ProcessID;
            await using var other = await dataSource.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT pg_terminate_backend($1, 5000)", other) { Parameters = { new() { Value = pid } } };
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection is gone already.
        }
    }

    private readonly PendingWrites _writes = new(connection, transaction) { LockWaitMs = lockWaitMs };

    public IStackReads StackReads => stackReads ?? throw new NotSupportedException("Only a session of BeginQueryReadAsync reads preview stacks.");

    public IContentStore Content => _content ??= new PostgresContentStore(connection, transaction, schema, _writes, turn);

    private PostgresContentStore? _content;

    public ISchemaStore Schema => _schema ??= new PostgresSchemaStore(connection, transaction, schema, _writes, () => (PostgresContentStore)Content);

    private PostgresSchemaStore? _schema;

    public IEventStore Events => _events ??= new PostgresEventStore(connection, transaction, _writes);

    private PostgresEventStore? _events;

    public IOperationStore Operations => _operations ??= new PostgresOperationStore(connection, transaction, schema, _writes);

    private PostgresOperationStore? _operations;

    public IPlatformStore Platform => _platform ??= new PostgresPlatformStore(connection, transaction, _writes);

    private PostgresPlatformStore? _platform;

    public IIdentityStore Identity => _identity ??= new PostgresIdentityStore(connection, transaction, schema, _writes);

    private PostgresIdentityStore? _identity;

    public IStatisticsStore Statistics => _statistics ??= new PostgresStatisticsStore(connection, transaction, _writes);

    private PostgresStatisticsStore? _statistics;

    public IFormsStore Forms => _forms ??= new PostgresFormsStore(connection, transaction, _writes);

    private PostgresFormsStore? _forms;

    public async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        // Released by a rollback: the transaction object may be another request's now.
        ObjectDisposedException.ThrowIf(_released, this);
        try
        {
            if (_operations is not null)
            {
                await _operations.EnsureTokensStandAsync(cancellationToken).ConfigureAwait(false);
            }
            if (_content is not null)
            {
                // The find keys of what the transaction wrote go with its last held-back writes (one batch, then commit).
                var deferring = _writes.Deferring;
                _writes.Deferring = true;
                await _content.RefreshFindKeysAsync(cancellationToken).ConfigureAwait(false);
                _writes.Deferring = deferring;
            }
            await _writes.FlushAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.ExclusionViolation or PostgresErrorCodes.UniqueViolation)
        {
            // Route uniqueness is checked at commit (a publish may swap whole subtrees row by row).
            _completed = true;
            throw UniqueViolations.ToProblem(ex);
        }
        _completed = true;
    }

    public async ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        if (_completed)
        {
            return;
        }
        _completed = true;
        if (transaction.Connection is not null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        // The connection goes back to the pool now, not at disposal: what comes after a rollback (a dry run's confirm token, a
        // refusal's record) opens a connection of its own, and with a small pool two calls holding theirs would wait on each
        // other until it timed out (#182). Npgsql hands the same transaction object to the connection's next user, so this
        // session never touches either again.
        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _released = true;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private bool _released;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "An aborted connection's disposal may fail; it is broken either way.")]
    public async ValueTask DisposeAsync()
    {
        turn?.Dispose();
        if (_released)
        {
            return;
        }
        if (_aborted)
        {
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Terminated under a running statement: the pool drops the broken connection.
            }
            return;
        }
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
