using Microsoft.Data.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>
/// One unit of work. Until it locks or writes something it has no transaction: its reads see what is committed, statement
/// by statement, as Postgres's READ COMMITTED does. Its first lock or write makes it the process's one writer (and begins
/// the transaction), so every lock the core takes is that one lock, and what is read after it can't change underneath.
/// <para>
/// A session begun inside another one's work (an event handler that runs an operation) that comes to write while the outer
/// one is the writer can't wait for it: the outer one is waiting for this one. It joins the outer transaction as a
/// savepoint instead, and is committed with it. Savepoints nest, so sessions that joined must end innermost first, before
/// the outer one commits: work started in a session and not awaited, or sessions side by side in one, are refused rather
/// than left to write outside a transaction.
/// </para>
/// </summary>
internal sealed class SqliteSession : IStorageSession
{
    private readonly SqliteConnections _connections;
    private readonly AsyncLocal<SqliteSession?> _ambient;
    private readonly SqliteSession? _outer;
    private readonly bool _readOnly;
    private readonly TimeSpan? _timeLimit;
    private readonly HashSet<string> _claims = new(StringComparer.Ordinal);
    private readonly HashSet<string> _signals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _reliesOn = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private SqliteDb? _own;
    private SemaphoreSlim? _limit;
    private SqliteSession? _joined;
    private readonly List<SqliteSession> _inner = [];
    private string? _savepoint;
    private int _savepoints;
    private bool _writing;
    private bool _completed;
    private bool _broken;

    /// <param name="timeLimit">For a read session: how long each of its statements may run.</param>
    public SqliteSession(SqliteConnections connections, AsyncLocal<SqliteSession?> ambient, bool readOnly, TimeSpan? timeLimit = null)
    {
        (_connections, _ambient, _readOnly, _timeLimit) = (connections, ambient, readOnly, timeLimit);
        _outer = ambient.Value;
        ambient.Value = this;
        _content = new(() => new SqliteContentStore(this));
        _schema = new(() => new SqliteSchemaStore(this, _content.Value));
        _events = new(() => new SqliteEventStore(this));
        _operations = new(() => new SqliteOperationStore(this));
        _platform = new(() => new SqlitePlatformStore(this));
        _identity = new(() => new SqliteIdentityStore(this));
    }

    private readonly Lazy<SqliteContentStore> _content;
    private readonly Lazy<SqliteSchemaStore> _schema;
    private readonly Lazy<SqliteEventStore> _events;
    private readonly Lazy<SqliteOperationStore> _operations;
    private readonly Lazy<SqlitePlatformStore> _platform;
    private readonly Lazy<SqliteIdentityStore> _identity;

    public IContentStore Content => _content.Value;

    public ISchemaStore Schema => _schema.Value;

    public IEventStore Events => _events.Value;

    public IOperationStore Operations => _operations.Value;

    public IPlatformStore Platform => _platform.Value;

    public IIdentityStore Identity => _identity.Value;

    public SqliteDb Db => _joined?.Db ?? _own ?? throw new ObjectDisposedException(nameof(SqliteSession));

    /// <summary>Whether this session changed a row. Entry locks come before that (ADR 0022).</summary>
    public bool Wrote { get; set; }

    /// <summary>The session whose transaction this one is in.</summary>
    private SqliteSession Root => _joined?.Root ?? this;

    private bool HoldsWriter => _writing && !_completed;

    /// <summary>
    /// Runs a read of this session, which ends when its request does. Not once the session writes: a stopped statement could undo
    /// the transaction.
    /// </summary>
    public List<T> Read<T>(Func<SqliteDb, List<T>> read, CancellationToken ct)
    {
        if (_writing)
        {
            return read(Db);
        }
        using (Db.Limit(_timeLimit, ct))
        {
            return read(Db);
        }
    }

    public async ValueTask OpenAsync(CancellationToken ct)
    {
        _limit = _outer is { _own: not null } ? null : _connections.Sessions;
        _own = await _connections.RentAsync(_limit, ct).ConfigureAwait(false);
        if (_readOnly)
        {
            // The first read fixes the snapshot; a writer's commits go to the log and leave it alone.
            _own.Run("BEGIN");
        }
    }

    /// <summary>Takes the right to write (waiting for whoever has it) and begins the transaction, unless this session has it.</summary>
    public async ValueTask BecomeWriterAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        if (_writing)
        {
            EnsureJoined();
            EnsureInTransaction();
            return;
        }
        if (_readOnly)
        {
            throw new InvalidOperationException("A read session can't lock or write.");
        }
        for (var outer = _outer; outer is not null; outer = outer._outer)
        {
            if (outer.HoldsWriter)
            {
                _savepoint = $"nested_{outer.NextSavepoint()}";
                outer.Db.Run("SAVEPOINT " + _savepoint);
                _joined = outer;
                Root._inner.Add(this);
                _writing = true;
                EnsureUnchanged();
                return;
            }
        }
        await _connections.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _own!.Run("BEGIN IMMEDIATE");
            _writing = true;
        }
        catch
        {
            _connections.Writer.Release();
            throw;
        }
        EnsureUnchanged();
    }

    /// <summary>
    /// A shared lock that keeps nobody waiting: what this session reads from here on counts on nobody having changed the
    /// name (<see cref="ChangeAsync"/>). When someone has by the time it comes to write, it fails as a deadlock does on
    /// Postgres, and its operation runs again from the start.
    /// </summary>
    public void RelyOn(string name) => _reliesOn.TryAdd(name, _connections.Changes(name));

    /// <summary>The exclusive lock to <see cref="RelyOn"/>'s shared one: the right to write, noted as a change once committed.</summary>
    public async ValueTask ChangeAsync(string name, CancellationToken ct)
    {
        await BecomeWriterAsync(ct).ConfigureAwait(false);
        _changed.Add(name);
    }

    private void EnsureUnchanged()
    {
        foreach (var (name, changes) in _reliesOn)
        {
            if (_connections.Changes(name) != changes)
            {
                throw new SqliteException($"'{name}' changed before this session became the writer.", 5);
            }
        }
    }

    private int NextSavepoint() => _joined?.NextSavepoint() ?? ++_savepoints;

    /// <summary>Refuses a session whose outer transaction went on without it: its savepoint is gone.</summary>
    private void EnsureJoined()
    {
        if (_joined is not null && !Root._inner.Contains(this))
        {
            throw new InvalidOperationException("The session this one was begun inside has ended, or rolled back to before it. Await the work a session starts before ending it.");
        }
    }

    /// <summary>
    /// Refuses to go on once SQLite has undone the transaction by itself (a full disk, a failed write): what came next would be committed
    /// alone, statement by statement.
    /// </summary>
    private void EnsureInTransaction()
    {
        if (!Db.InTransaction)
        {
            throw new SqliteException("The transaction was undone after an error in it.", SQLitePCL.raw.SQLITE_ABORT);
        }
    }

    /// <summary>Claims a name until the session ends.</summary>
    public bool TryClaim(string name) => _claims.Contains(name) || (_connections.TryClaim(name) && _claims.Add(name));

    /// <summary>
    /// Claims a name, waiting for whoever has it. A handler that has the claim comes to write, so the right to write isn't
    /// kept meanwhile: a session that has it already is rolled back, waits, and fails as a deadlock does on Postgres, so the
    /// operation runs again from the start and reads what it decides on again.
    /// </summary>
    public async ValueTask ClaimAsync(string name, CancellationToken ct)
    {
        while (!TryClaim(name))
        {
            for (var outer = _outer; outer is not null; outer = outer._outer)
            {
                if (outer.HoldsWriter)
                {
                    // Inside another session's transaction there is no waiting: that one keeps the right to write.
                    throw ClaimedElsewhere(name);
                }
            }
            var gaveUp = HoldsWriter;
            if (gaveUp)
            {
                Rollback();
            }
            await _connections.ReleasedAsync(name, ct).ConfigureAwait(false);
            if (gaveUp)
            {
                throw ClaimedElsewhere(name);
            }
        }
    }

    private static SqliteException ClaimedElsewhere(string name) => new($"'{name}' was claimed elsewhere while this session was the writer.", 5);

    /// <summary>Wakes the loops of a channel once what the session wrote is committed.</summary>
    public void Signal(string channel) => _signals.Add(channel);

    public async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        if (_writing)
        {
            EnsureJoined();
            EnsureInTransaction();
            var root = Root;
            if (root._inner.Count > 0 && root._inner[^1] != this)
            {
                throw new InvalidOperationException("A session begun inside this one is still open. Await the work a session starts, one piece at a time, before ending it.");
            }
            if (_content.IsValueCreated)
            {
                await _content.Value.RefreshFindKeysAsync(cancellationToken).ConfigureAwait(false);
            }
            CheckDeferred();
            if (_joined is { } outer)
            {
                outer.Db.Run("RELEASE " + _savepoint);
                outer._signals.UnionWith(_signals);
                outer._changed.UnionWith(_changed);
                root._inner.Remove(this);
                _completed = true;
                return;
            }
            // A foreign key broken at this point fails the commit and leaves the transaction open: the dispose rolls it back.
            _own!.Run("COMMIT");
            foreach (var name in _changed)
            {
                _connections.Changed(name);
            }
        }
        _completed = true;
        EndTransaction();
        foreach (var channel in _signals)
        {
            _connections.Signals.Signal(channel);
        }
    }

    /// <summary>The unique rules Postgres checks at commit, for the rows written since the transaction began (the triggers on routes and placements).</summary>
    private void CheckDeferred()
    {
        if (Db.List("SELECT 1 FROM deferred_checks LIMIT 1", r => r.GetInt32(0)).Count == 0)
        {
            return;
        }
        var routes = Db.List(
            """
            SELECT 1 FROM deferred_checks c JOIN routes r ON r.id = c.id
            WHERE c.kind = 'route' AND (
                (r.kind = 'canonical' AND r.anchor_route_id IS NULL AND EXISTS (
                    SELECT 1 FROM routes o WHERE o.site_id = r.site_id AND o.locale = r.locale AND o.path = r.path AND o.kind = 'canonical' AND o.anchor_route_id IS NULL AND o.id <> r.id))
                OR (r.kind = 'canonical' AND r.anchor_route_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM routes o WHERE o.anchor_route_id = r.anchor_route_id AND o.path = r.path AND o.kind = 'canonical' AND o.id <> r.id))
                OR (r.kind = 'anchor' AND EXISTS (
                    SELECT 1 FROM routes o WHERE o.site_id = r.site_id AND o.locale = r.locale AND o.anchor_key = r.anchor_key AND o.path = r.path AND o.kind = 'anchor' AND o.id <> r.id)))
            LIMIT 1
            """, r => r.GetInt32(0));
        if (routes.Count > 0)
        {
            throw UniqueViolations.RouteTaken();
        }
        var siblings = Db.List(
            """
            SELECT 1 FROM deferred_checks c JOIN placements p ON p.entry_id = c.id
            WHERE c.kind = 'sibling' AND EXISTS (
                SELECT 1 FROM placements o WHERE o.site_id = p.site_id AND o.parent_id IS p.parent_id AND o.sort_key = p.sort_key AND o.entry_id <> p.entry_id)
            LIMIT 1
            """, r => r.GetInt32(0));
        if (siblings.Count > 0)
        {
            throw UniqueViolations.ConcurrentChange("placements_sibling_key");
        }
        Db.Execute("DELETE FROM deferred_checks");
    }

    public ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        Rollback();
        return ValueTask.CompletedTask;
    }

    private void Rollback()
    {
        if (_completed)
        {
            return;
        }
        _completed = true;
        _inner.Clear();
        if (_joined is { } outer)
        {
            // Going back to this savepoint undoes the ones after it too.
            var inner = Root._inner;
            if (inner.IndexOf(this) is >= 0 and var at)
            {
                inner.RemoveRange(at, inner.Count - at);
                if (outer.Db.InTransaction)
                {
                    outer.Db.Run("ROLLBACK TO " + _savepoint);
                    outer.Db.Run("RELEASE " + _savepoint);
                }
            }
            return;
        }
        if (_writing)
        {
            try
            {
                _own!.RollBack();
            }
            catch (SqliteException)
            {
                // Closing the connection rolls back what is left.
                _broken = true;
            }
        }
        EndTransaction();
    }

    /// <summary>Ends a read session's transaction and gives up the right to write.</summary>
    private void EndTransaction()
    {
        if (_readOnly && _own is not null)
        {
            _own.RollBack();
        }
        else if (_writing)
        {
            _writing = false;
            _connections.EndWrite();
        }
    }

    public ValueTask AbortAsync()
    {
        Db.Interrupt();
        Rollback();
        return ValueTask.CompletedTask;
    }

    // Not async, so that the caller's ambient session is the outer one again when this returns.
    public ValueTask DisposeAsync()
    {
        if (_own is { } own)
        {
            try
            {
                Rollback();
            }
            finally
            {
                _own = null;
                _connections.Return(own, _limit, _broken);
                foreach (var claim in _claims)
                {
                    _connections.Release(claim);
                }
                _claims.Clear();
            }
        }
        if (_ambient.Value == this)
        {
            _ambient.Value = _outer;
        }
        return ValueTask.CompletedTask;
    }
}
