using Microsoft.Data.Sqlite;
using Aronia.Problems;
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
/// <para>
/// <b>Threads.</b> A session is used by one flow at a time, but may be ended by another while that one goes on: a worker gives up
/// on an event handler past its timeout, and the handler still runs. So whatever touches a connection, and whatever ends a session,
/// does it holding the gate of the session the connection belongs to, and looks whether the session is still alive once it has the gate.
/// Nothing can then run on a connection that has gone back to the pool or on to the next transaction.
/// A session that joined another takes its own gate and then those of the sessions around it, never the other way, and nobody waits for the
/// right to write, or for anything else but a statement to finish, while holding one: so gates can't deadlock, with each other or with the writer's
/// turn. Ending a session asks its statement to stop first, so that it isn't waited for long.
/// </para>
/// </summary>
internal sealed class SqliteSession : IStorageSession
{
    private readonly SqliteConnections _connections;
    private readonly AsyncLocal<SqliteSession?> _ambient;
    private readonly SqliteSession? _outer;
    private readonly bool _readOnly;
    private readonly bool _committedOnly;
    private readonly TimeSpan? _timeLimit;
    private readonly Lock _gate = new();
    private readonly SqliteDb.Stop _stop = new();
    private readonly HashSet<string> _claims = new(StringComparer.Ordinal);
    private readonly HashSet<string> _handed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _signals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _reliesOn = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private SqliteDb? _own;
    private SemaphoreSlim? _limit;
    /// <summary>How long this session waits to be the writer: without limit unless it is an operation's (<see cref="LimitLockWaits"/>).</summary>
    private int _writerWaitMs = Timeout.Infinite;
    private SqliteSession? _joined;
    private readonly List<SqliteSession> _inner = [];
    private string? _savepoint;
    private int _savepoints;
    private volatile bool _writing;
    private volatile bool _completed;
    private bool _disposed;
    private bool _broken;

    /// <param name="timeLimit">For a read session: how long each of its statements may run.</param>
    /// <param name="committedOnly">For a read session of the Query API: it sees what is committed, as the rest of the Query API does, wherever it is begun.</param>
    public SqliteSession(SqliteConnections connections, AsyncLocal<SqliteSession?> ambient, bool readOnly, TimeSpan? timeLimit = null, bool committedOnly = false,
        IStackReads? stackReads = null)
    {
        (_connections, _ambient, _readOnly, _timeLimit, _committedOnly) = (connections, ambient, readOnly, timeLimit, committedOnly);
        _stackReads = stackReads;
        _outer = ambient.Value;
        ambient.Value = this;
        _content = new(() => new SqliteContentStore(this));
        _schema = new(() => new SqliteSchemaStore(this, _content.Value));
        _events = new(() => new SqliteEventStore(this));
        _operations = new(() => new SqliteOperationStore(this));
        _platform = new(() => new SqlitePlatformStore(this));
        _identity = new(() => new SqliteIdentityStore(this));
        _statistics = new(() => new SqliteStatisticsStore(this));
        _forms = new(() => new SqliteFormsStore(this));
    }

    private readonly Lazy<SqliteContentStore> _content;
    private readonly Lazy<SqliteSchemaStore> _schema;
    private readonly Lazy<SqliteEventStore> _events;
    private readonly Lazy<SqliteOperationStore> _operations;
    private readonly Lazy<SqlitePlatformStore> _platform;
    private readonly Lazy<SqliteIdentityStore> _identity;
    private readonly Lazy<SqliteStatisticsStore> _statistics;
    private readonly Lazy<SqliteFormsStore> _forms;

    public IContentStore Content => _content.Value;

    public ISchemaStore Schema => _schema.Value;

    public IEventStore Events => _events.Value;

    public IOperationStore Operations => _operations.Value;

    public IPlatformStore Platform => _platform.Value;

    public IIdentityStore Identity => _identity.Value;

    IStatisticsStore IStorageSession.Statistics => _statistics.Value;

    IFormsStore IStorageSession.Forms => _forms.Value;

    private readonly IStackReads? _stackReads;

    /// <summary>On connections of their own, which a session never keeps from them (<see cref="SqliteConnections.Sessions"/> has a limit of its own).</summary>
    public IStackReads StackReads => _stackReads ?? throw new NotSupportedException("Only a session of BeginQueryReadAsync reads preview stacks.");

    public void LimitLockWaits(TimeSpan? wait = null) =>
        _writerWaitMs = wait is { } own ? (int)Math.Clamp(own.TotalMilliseconds, 1, int.MaxValue) : _connections.WriterWaitMs;

    /// <summary>The connection this session's statements run on. The stores reach it through <see cref="Read"/> and <see cref="Write"/>, which hold the gate.</summary>
    public SqliteDb Db => Root._own ?? throw new ObjectDisposedException(nameof(SqliteSession));

    /// <summary>Whether this session changed a row. Entry locks come before that (ADR 0022).</summary>
    public bool Wrote { get; set; }

    /// <summary>The session whose transaction this one is in.</summary>
    private SqliteSession Root => _joined?.Root ?? this;

    private bool HoldsWriter => _writing && !_completed;

    /// <summary>
    /// Runs a read of this session, which ends when its request does. Not once the session writes: a stopped statement could undo
    /// the transaction.
    /// <para>
    /// Inside a session that has the right to write it reads that one's transaction: what the sessions before it in there wrote is committed with that
    /// one, and can't be seen from anywhere else. An event handler would otherwise not find the entry it has just created.
    /// </para>
    /// </summary>
    public T Read<T>(Func<SqliteDb, T> read, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_joined is not null)
            {
                lock (Root._gate)
                {
                    return read(Db);
                }
            }
            if (_writing)
            {
                return read(Db);
            }
            for (var outer = _committedOnly ? null : _outer; outer is not null; outer = outer._outer)
            {
                if (!outer.HoldsWriter)
                {
                    continue;
                }
                var root = outer.Root;
                lock (root._gate)
                {
                    if (outer.HoldsWriter)
                    {
                        ObjectDisposedException.ThrowIf(_completed, this);
                        return read(root.Db);
                    }
                }
            }
            var db = Db;
            using (db.Limit(_timeLimit, ct))
            {
                return read(db);
            }
        }
    }

    /// <summary>Runs a write of this session, which has the right to (<see cref="BecomeWriterAsync"/>) and may have lost it since.</summary>
    public T Write<T>(Func<SqliteDb, T> write)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_completed || !_writing, this);
            lock (Root._gate)
            {
                EnsureJoined();
                EnsureInTransaction();
                return write(Db);
            }
        }
    }

    public async ValueTask OpenAsync(CancellationToken ct)
    {
        _limit = _outer is { _own: not null } ? null : _connections.Sessions;
        var own = await _connections.RentAsync(_limit, ct).ConfigureAwait(false);
        try
        {
            if (_readOnly)
            {
                // The first read fixes the snapshot; a writer's commits go to the log and leave it alone.
                own.Run("BEGIN");
            }
        }
        catch
        {
            _connections.Return(own, _limit, broken: true);
            throw;
        }
        own.StopsWith = _stop;
        _own = own;
    }

    /// <summary>Takes the right to write (waiting for whoever has it) and begins the transaction, unless this session has it.</summary>
    public async ValueTask BecomeWriterAsync(CancellationToken ct) => await BecomeWriterAsync(wait: true, ct).ConfigureAwait(false);

    /// <summary>The same unless someone else has the right to write now: for what can be left out, such as noting when something was last used.</summary>
    public ValueTask<bool> TryBecomeWriterAsync(CancellationToken ct) => BecomeWriterAsync(wait: false, ct);

    private async ValueTask<bool> BecomeWriterAsync(bool wait, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_completed, this);
            if (_writing)
            {
                lock (Root._gate)
                {
                    EnsureJoined();
                    EnsureInTransaction();
                }
                return true;
            }
            if (_readOnly)
            {
                throw new InvalidOperationException("A read session can't lock or write.");
            }
            if (Join())
            {
                return true;
            }
        }
        if (!await _connections.Writer.WaitAsync(wait ? _writerWaitMs : 0, ct).ConfigureAwait(false))
        {
            return wait ? throw Fail.WriteBusy("the database's one right to write (SQLite has one writer at a time)") : false;
        }
        var begun = false;
        try
        {
            lock (_gate)
            {
                // It may have been ended while it waited.
                ObjectDisposedException.ThrowIf(_completed, this);
                _own!.Run("BEGIN IMMEDIATE");
                _writing = begun = true;
                EnsureUnchanged();
            }
        }
        finally
        {
            if (!begun)
            {
                _connections.Writer.Release();
            }
        }
        return true;
    }

    /// <summary>Joins the transaction of the session around this one that has the right to write, if one has.</summary>
    private bool Join()
    {
        for (var outer = _outer; outer is not null; outer = outer._outer)
        {
            if (!outer.HoldsWriter)
            {
                continue;
            }
            var root = outer.Root;
            lock (root._gate)
            {
                if (!outer.HoldsWriter)
                {
                    // It ended meanwhile.
                    continue;
                }
                // Once SQLite has undone the transaction by itself, a savepoint would begin one of its own, which its release commits.
                root.EnsureInTransaction();
                var savepoint = $"nested_{++root._savepoints}";
                root.Db.Run("SAVEPOINT " + savepoint);
                (_savepoint, _joined) = (savepoint, outer);
                root._inner.Add(this);
                _writing = true;
                EnsureUnchanged();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// A shared lock that keeps nobody waiting: what this session reads from here on counts on nobody having changed the
    /// name (<see cref="ChangeAsync"/>). When someone has by the time it comes to write, it fails as a deadlock does on
    /// Postgres, and its operation runs again from the start.
    /// </summary>
    public void RelyOn(string name)
    {
        lock (_gate)
        {
            _reliesOn.TryAdd(name, _connections.Changes(name));
        }
    }

    /// <summary>The exclusive lock to <see cref="RelyOn"/>'s shared one: the right to write, noted as a change once committed.</summary>
    public async ValueTask ChangeAsync(string name, CancellationToken ct)
    {
        await BecomeWriterAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            _changed.Add(name);
        }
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
    public bool TryClaim(string name)
    {
        lock (_gate)
        {
            // Nobody would give up a claim made after that.
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _claims.Contains(name) || IsHanded(name) || (_connections.TryClaim(name) && _claims.Add(name));
        }
    }

    /// <summary>
    /// Whether a session that was inside one of those around this, and has ended, left them the claim: it would be free again if it had
    /// committed on its own.
    /// </summary>
    private bool IsHanded(string name)
    {
        for (var outer = _outer; outer is not null; outer = outer._outer)
        {
            lock (outer._gate)
            {
                if (outer._handed.Contains(name))
                {
                    return true;
                }
            }
        }
        return false;
    }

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
    public void Signal(string channel)
    {
        lock (_gate)
        {
            _signals.Add(channel);
        }
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        // Nothing here waits, so nothing else would notice: a host that is stopping doesn't commit what it was told to give up.
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_completed, this);
            if (_joined is { } outer)
            {
                lock (outer._gate)
                {
                    lock (Root._gate)
                    {
                        CommitInto(outer);
                    }
                }
                return ValueTask.CompletedTask;
            }
            if (_writing)
            {
                BeforeCommit();
                // A foreign key broken at this point fails the commit and leaves the transaction open: the dispose rolls it back.
                _own!.Run("COMMIT");
                foreach (var name in _changed)
                {
                    _connections.Changed(name);
                }
            }
            _completed = true;
            EndTransaction();
        }
        foreach (var channel in _signals)
        {
            _connections.Signals.Signal(channel);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Ends a joined session: what it wrote, and what follows from that once others see it, is the outer one's from here on. So are its claims,
    /// which would otherwise be free while what they guard can't be seen yet.
    /// </summary>
    private void CommitInto(SqliteSession outer)
    {
        BeforeCommit();
        Db.Run("RELEASE " + _savepoint);
        outer._signals.UnionWith(_signals);
        outer._changed.UnionWith(_changed);
        outer._claims.UnionWith(_claims);
        outer._handed.UnionWith(_claims);
        _claims.Clear();
        Root._inner.Remove(this);
        _completed = true;
    }

    private void BeforeCommit()
    {
        EnsureJoined();
        EnsureInTransaction();
        var inner = Root._inner;
        if (inner.Count > 0 && inner[^1] != this)
        {
            throw new InvalidOperationException("A session begun inside this one is still open. Await the work a session starts, one piece at a time, before ending it.");
        }
        if (_content.IsValueCreated)
        {
            _content.Value.RefreshFindKeys();
        }
        CheckDeferred();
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
        // Whatever runs for this session on its own connection now is undone anyway, and the connection then closed: what stopped isn't known to be whole.
        _stop.Asked = true;
        var waited = !_gate.TryEnter();
        if (waited)
        {
            _gate.Enter();
        }
        try
        {
            if (_completed)
            {
                return;
            }
            _completed = true;
            _broken |= waited;
            if (_joined is not null)
            {
                lock (Root._gate)
                {
                    RollbackJoined();
                }
                return;
            }
            _own!.StopsWith = null;
            _inner.Clear();
            EndTransaction();
        }
        finally
        {
            _gate.Exit();
        }
    }

    private void RollbackJoined()
    {
        // Going back to this savepoint undoes the ones after it too.
        var root = Root;
        if (root._inner.IndexOf(this) is not (>= 0 and var at))
        {
            return;
        }
        root._inner.RemoveRange(at, root._inner.Count - at);
        if (!root.Db.InTransaction)
        {
            return;
        }
        try
        {
            root.Db.Run("ROLLBACK TO " + _savepoint);
            root.Db.Run("RELEASE " + _savepoint);
        }
        catch
        {
            // Nothing of it may be committed with the outer session, which then finds no transaction either.
            root.Db.RollBack();
            throw;
        }
    }

    /// <summary>Ends what transaction there still is, and gives up the right to write whatever happens: without it nobody would write until a restart.</summary>
    private void EndTransaction()
    {
        var undone = false;
        try
        {
            if (_readOnly || _writing)
            {
                _own!.RollBack();
            }
            undone = true;
        }
        catch (SqliteException)
        {
            // Closing the connection rolls back what is left.
        }
        finally
        {
            DatabaseFile.MakeSidecarsPrivate(_connections.Path);
            _broken |= !undone;
            if (_broken)
            {
                // Before anyone else may write: its transaction has the file's lock.
                GiveBack();
            }
            if (_writing)
            {
                _writing = false;
                _connections.EndWrite();
            }
        }
    }

    private void GiveBack()
    {
        if (_own is { } own)
        {
            _own = null;
            own.StopsWith = null;
            _connections.Return(own, _limit, _broken);
        }
    }

    public ValueTask AbortAsync()
    {
        try
        {
            Rollback();
        }
        finally
        {
            lock (_gate)
            {
                _broken = true;
                GiveBack();
            }
        }
        return ValueTask.CompletedTask;
    }

    // Not async, so that the caller's ambient session is the outer one again when this returns.
    public ValueTask DisposeAsync()
    {
        try
        {
            Rollback();
        }
        finally
        {
            lock (_gate)
            {
                _disposed = true;
                GiveBack();
                foreach (var claim in _claims)
                {
                    _connections.Release(claim);
                }
                _claims.Clear();
            }
            if (_ambient.Value == this)
            {
                _ambient.Value = _outer;
            }
        }
        return ValueTask.CompletedTask;
    }
}
