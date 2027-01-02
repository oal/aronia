using Npgsql;
using NpgsqlTypes;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Postgres;

internal sealed partial class PostgresContentStore(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, PendingWrites writes, Aronia.Storage.EntriesTurn? turn = null)
    : PostgresStoreBase(connection, transaction, writes), IContentStore
{
    private readonly long _publishLockKey = Migrator.LockKey("aronia:publish:" + schema);
    private readonly string _lockPrefix = "aronia:" + schema + ":";

    private bool _holdsPublish;

    public async ValueTask AcquirePublishLockAsync(CancellationToken ct)
    {
        if (_holdsPublish)
        {
            return;
        }
        if (_heldEntries.Count > 0)
        {
            // An entry's holder waiting for the publish lock while a publish waits for the entry, or for every entry (the
            // covering lock), is a deadlock (ADR 0022's order).
            throw new InvalidOperationException("The publish lock was asked for after entry locks; take it before them (ADR 0022).");
        }
        _holdsPublish = true;
        await LockAsync($"pg_advisory_xact_lock({_publishLockKey})", () => Fail.WriteBusy("the publish lock (another publish or schema plan)"), ct).ConfigureAwait(false);
    }

    public void DeferWrites(bool defer = true) => Writes.Deferring = defer;

    public async ValueTask FlushWritesAsync(CancellationToken ct)
    {
        Writes.Deferring = false;
        await Writes.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes a transaction-scoped advisory lock. Unlike a row lock it assigns no transaction id, so a transaction that
    /// waits for it gets its id only at its first write, after every transaction it waited for has finished. With
    /// <paramref name="beforeWrites"/>, a lock taken after the transaction's first write is a bug: the transaction's id
    /// would be older than that of a writer it waited for, and consumers would read their events out of order
    /// (ADR 0022).
    /// </summary>
    private async ValueTask AdvisoryLockAsync(string name, bool exclusive, bool beforeWrites, Func<ProblemException> busy, CancellationToken ct)
    {
        await FlushAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = await CommandAsync(ct,
                Bounded($"pg_current_xact_id_if_assigned() IS NOT NULL, {(exclusive ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared")}($1)"),
                Sql.Long(Migrator.LockKey(_lockPrefix + name)));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (beforeWrites && reader.GetBoolean(1))
            {
                throw new InvalidOperationException(
                    $"The lock on {name} was taken after the transaction's first write. Every entry lock must be taken before anything is written (ADR 0022).");
            }
        }
        catch (NpgsqlException ex) when (GaveUpWaiting(ex))
        {
            throw busy();
        }
    }

    private const string EntryColumns = "id, type, site_id, lifecycle, created_at, created_by, revision, created_in, singleton_key, visibility, effective_visibility, original_published_at";

    private static EntryRow MapEntry(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetString(3), r.GetTime(4), r.GetActor(5), r.GetInt64(6))
        {
            CreatedIn = r.GetUuid(7),
            SingletonKey = r.GetText(8),
            Visibility = r.GetString(9),
            EffectiveVisibility = r.GetString(10),
            OriginalPublishedAt = r.GetTimeOrNull(11),
        };

    public ValueTask<EntryRow?> GetEntryAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {EntryColumns} FROM entries WHERE id = $1", MapEntry, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyList<EntryRow>> GetEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {EntryColumns} FROM entries WHERE id = ANY($1)", MapEntry, ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, string?>> GetEntrySitesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string?>();
        }
        var rows = await ListAsync("SELECT id, site_id FROM entries WHERE id = ANY($1)", r => (Id: r.GetGuid(0), Site: r.GetText(1)), ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.Site);
    }

    /// <summary>
    /// An object with only the values under some keys (a <c>text[]</c>) of a <c>jsonb</c> column. Joining the empty object to it reads a large value out
    /// of its TOAST table once, and not again for each key.
    /// </summary>
    private static string OnlyKeys(string column, string keys) =>
        $"(SELECT coalesce(jsonb_object_agg(k, o.data -> k), '{{}}') FROM (SELECT {column} || '{{}}'::jsonb AS data OFFSET 0) o, unnest({keys}::text[]) k WHERE o.data ? k)";

    public async ValueTask<IReadOnlyDictionary<Guid, long>> GetEntrySizesAsync(IReadOnlyCollection<Guid> ids, Guid? changeset, CancellationToken ct, IReadOnlyCollection<string>? onlyKeys = null)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, long>();
        }
        string Data(string row) => onlyKeys is null ? $"{row}.data" : OnlyKeys($"{row}.data", "$3");
        var rows = await ListAsync(
            $"""
            SELECT e.id,
                   COALESCE((SELECT sum(char_length({Data("d")}::text) + char_length(d.bases::text) + char_length(d.conflicts::text))::bigint FROM drafts d
                             WHERE d.entry_id = e.id AND (d.changeset_id IS NULL OR d.changeset_id = $2)), 0)
                 + COALESCE((SELECT sum(char_length({Data("v")}::text))::bigint FROM versions v
                             WHERE v.id IN (SELECT p.published_version_id FROM parts p WHERE p.entry_id = e.id AND p.published_version_id IS NOT NULL)), 0)
                 + COALESCE((SELECT sum(char_length({Data("v")}::text))::bigint FROM (
                       SELECT DISTINCT ON (v.entry_id, v.locale) v.id, v.data
                       FROM versions v JOIN parts p ON p.entry_id = v.entry_id AND p.locale = v.locale
                       WHERE p.entry_id = e.id AND p.published_version_id IS NULL AND p.first_published_at IS NOT NULL AND v.kind = 'published'
                       ORDER BY v.entry_id, v.locale, v.number DESC) v), 0)
            FROM entries e WHERE e.id = ANY($1)
            """,
            r => (Id: r.GetGuid(0), Size: r.GetInt64(1)), ct, [Sql.UuidArray(ids), Sql.Uuid(changeset), .. onlyKeys is null ? Array.Empty<NpgsqlParameter>() : [Sql.TextArray(onlyKeys)]]).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.Size);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> GetEntryInputsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct, IReadOnlyCollection<string>? onlyKeys = null, DraftsOf? only = null)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EntryInputs>();
        }
        var idValues = ids.ToArray();
        NpgsqlParameter Ids() => Sql.UuidArray(idValues);
        string Columns(string columns, string row) =>
            string.Join(", ", columns.Split(", ").Select(c => c == "data" && onlyKeys is not null ? OnlyKeys($"{row}.data", "$2") : $"{row}.{c}"));
        NpgsqlParameter[] Values() => onlyKeys is null ? [Ids()] : [Ids(), Sql.TextArray(onlyKeys)];
        var layers = only is null ? "" : $" AND (d.changeset_id IS NULL OR d.changeset_id = ${(onlyKeys is null ? 2 : 3)})";
        var entries = new List<EntryRow>();
        var partRows = new List<PartRow>();
        var draftRows = new List<DraftRow>();
        var versionRows = new List<VersionRow>();
        var lastRows = new List<VersionRow>();
        var placements = new Dictionary<Guid, PlacementRow>();
        var drafted = new Dictionary<Guid, DraftPlaceRow>();
        var changeRows = new List<ChangeRow>();
        // One round trip for all of them: every list, tree and search page in the admin reads its entries here.
        await ReadBatchAsync(ct,
        [
            ($"SELECT {EntryColumns} FROM entries WHERE id = ANY($1)", [Ids()]),
            ($"SELECT {PartColumns} FROM parts WHERE entry_id = ANY($1) ORDER BY entry_id, locale COLLATE \"C\"", [Ids()]),
            ($"SELECT {Columns(DraftColumns, "d")} FROM drafts d WHERE entry_id = ANY($1){layers} ORDER BY entry_id, changeset_id NULLS FIRST, locale COLLATE \"C\"",
                only is { } read ? [.. Values(), Sql.Uuid(read.Changeset)] : Values()),
            ($"SELECT {Columns(VersionColumns, "v")} FROM versions v WHERE id IN (SELECT published_version_id FROM parts WHERE entry_id = ANY($1) AND published_version_id IS NOT NULL)",
                Values()),
            // Chosen first, so that only the last version's data is read and cut, however long the history is.
            ($"SELECT {Columns(VersionColumns, "v")} FROM (SELECT DISTINCT ON (v.entry_id, v.locale) v.* FROM versions v " +
                "JOIN parts p ON p.entry_id = v.entry_id AND p.locale = v.locale " +
                "WHERE p.entry_id = ANY($1) AND p.published_version_id IS NULL AND p.first_published_at IS NOT NULL AND v.kind = 'published' " +
                "ORDER BY v.entry_id, v.locale, v.number DESC) v", Values()),
            // Placements and drafted places in one read: a tree page has one or the other.
            ($"SELECT {PlacementColumns}, false FROM placements WHERE entry_id = ANY($1) " +
                "UNION ALL SELECT entry_id, parent_id, sort_key, NULL, NULL, NULL, true FROM draft_places WHERE entry_id = ANY($1)", [Ids()]),
            ($"SELECT {string.Join(", ", ChangeColumns.Split(", ").Select(c => "c." + c))} FROM changes c JOIN changesets s ON s.id = c.changeset_id " +
                "WHERE c.entry_id = ANY($1) AND s.state NOT IN ('published', 'abandoned') ORDER BY c.entry_id, c.changeset_id, c.kind, c.locale COLLATE \"C\" NULLS FIRST", [Ids()]),
        ],
        async (r, statement) =>
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                switch (statement)
                {
                    case 0: entries.Add(MapEntry(r)); break;
                    case 1: partRows.Add(MapPart(r)); break;
                    case 2: draftRows.Add(MapDraft(r)); break;
                    case 3: versionRows.Add(MapVersion(r)); break;
                    case 4: lastRows.Add(MapVersion(r)); break;
                    case 5 when r.GetBoolean(6): drafted.Add(r.GetGuid(0), new DraftPlaceRow(r.GetGuid(0), r.GetUuid(1), r.GetText(2))); break;
                    case 5: placements.Add(r.GetGuid(0), MapPlacement(r)); break;
                    case 6: changeRows.Add(MapChange(r)); break;
                }
            }
        }).ConfigureAwait(false);
        var parts = partRows.ToLookup(p => p.EntryId);
        var drafts = draftRows.ToLookup(d => d.EntryId);
        var versions = versionRows.ToLookup(v => v.EntryId);
        var last = lastRows.ToLookup(v => v.EntryId);
        var changes = changeRows.ToLookup(c => c.EntryId);
        return entries.ToDictionary(e => e.Id, e => new EntryInputs(e, Rows(parts, e.Id), Rows(drafts, e.Id), Rows(versions, e.Id), Rows(last, e.Id),
            placements.GetValueOrDefault(e.Id), Rows(changes, e.Id)) { Place = drafted.GetValueOrDefault(e.Id) });
    }

    private static IReadOnlyList<T> Rows<T>(ILookup<Guid, T> lookup, Guid id) =>
        lookup.Contains(id) ? lookup[id].ToArray() : Array.Empty<T>();

    /// <summary>Entry locks this transaction holds: taking one again is a no-op (it never waits), so it may come after writes.</summary>
    private readonly HashSet<Guid> _heldEntries = [];

    // entries.find's sort keys (entry_find_keys; as the shared drafts have an entry and as published) are
    // derived from the entries, parts, versions, shared drafts and the shared layer's and published documents. Every writer of those goes through this store, which notes the entries a transaction
    // wrote and refreshes their keys once, at commit (or before the transaction reads them), in one statement: no read
    // per write, and nothing for a caller to forget.

    /// <summary>The shared layer's id in draft_documents (ChangesetRules.SharedLayer).</summary>
    private static readonly Guid SharedLayer = Guid.Empty;

    /// <summary>Entries whose identity, parts or shared drafts this transaction wrote.</summary>
    private readonly HashSet<Guid> _findKeysTouched = [];

    /// <summary>
    /// Entries whose published or shared draft documents this transaction wrote. Only an entry's own writers change its
    /// title, and they hold its lock (ADR 0022); a projection that rewrites another entry's documents (its URL under a
    /// moved parent, its expanded references) leaves the title as it was, so those entries are refreshed only when this
    /// transaction holds their lock or created them: a writer without the lock never races the lock holder's refresh.
    /// </summary>
    private readonly HashSet<Guid> _findKeyTitlesTouched = [];

    /// <summary>Content types whose every entry a schema action rewrote.</summary>
    private readonly HashSet<string> _findKeyTypesTouched = new(StringComparer.Ordinal);

    private readonly HashSet<Guid> _createdEntries = [];

    /// <summary>
    /// Sites whose default locale or place a schema apply changed ("" for sites no longer declared): their entries' keys,
    /// and the shared entries', are written again at commit, under the find-keys lock held exclusively.
    /// </summary>
    private readonly HashSet<string> _findKeySitesTouched = new(StringComparer.Ordinal);

    /// <summary>Content types that joined or left the site tree (tree_types): every entry's keys, exclusively, at commit.</summary>
    private readonly HashSet<string> _findKeyTreeTypesTouched = new(StringComparer.Ordinal);

    private void TouchFindKeys(Guid entryId) => _findKeysTouched.Add(entryId);

    private void TouchFindKeyTitles(Guid entryId) => _findKeyTitlesTouched.Add(entryId);

    private void TouchFindKeyType(string type) => _findKeyTypesTouched.Add(type);

    /// <summary>A schema apply changed these sites' default locale or place (PostgresSchemaStore.UpsertSitesAsync).</summary>
    internal void TouchFindKeySites(IEnumerable<string> sites) => _findKeySitesTouched.UnionWith(sites);

    /// <summary>A schema apply changed which types sit in the site tree (PostgresSchemaStore.SyncTreeTypesAsync).</summary>
    internal void TouchFindKeyTreeTypes(IEnumerable<string> types) => _findKeyTreeTypesTouched.UnionWith(types);

    /// <summary>Writes the find keys of what this transaction touched (held back with its other writes when it defers them).</summary>
    internal async ValueTask RefreshFindKeysAsync(CancellationToken ct)
    {
        var ids = _findKeysTouched.Concat(_findKeyTitlesTouched.Where(id => _heldEntries.Contains(id) || _createdEntries.Contains(id))).Distinct().ToArray();
        var exclusive = _findKeySitesTouched.Count > 0 || _findKeyTreeTypesTouched.Count > 0;
        if (ids.Length == 0 && _findKeyTypesTouched.Count == 0 && !exclusive)
        {
            return;
        }
        var types = _findKeyTypesTouched.Concat(_findKeyTreeTypesTouched).Distinct(StringComparer.Ordinal).ToArray();
        var sites = _findKeySitesTouched.ToArray();
        _findKeysTouched.Clear();
        _findKeyTitlesTouched.Clear();
        _findKeyTypesTouched.Clear();
        _findKeySitesTouched.Clear();
        _findKeyTreeTypesTouched.Clear();
        // The last lock a transaction takes (ADR 0022's lock order): shared by every writer's refresh of its own entries,
        // exclusive for a schema apply's refresh of a site's entries or a tree type's, which may cover entries it holds no
        // lock on. Taken at commit, after every entry, changeset and row lock, so its holder never waits for another lock
        // (it can't close a cycle): an exclusive refresh waits for writers' refreshes to commit, and makes later ones
        // wait for its commit, so each reads what the other committed (finding 9 of M11-B, 05-storage.md).
        await WriteAsync(Bounded($"{(exclusive ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared")}({FindKeysLockKey(_lockPrefix)})"), ct).ConfigureAwait(false);
        if (sites.Length > 0)
        {
            await WriteAsync("SELECT refresh_entry_find_keys(ARRAY(SELECT id FROM entries WHERE site_id = ANY ($1) OR site_id IS NULL), '{}')",
                ct, Sql.TextArray(sites)).ConfigureAwait(false);
        }
        await WriteAsync("SELECT refresh_entry_find_keys($1, $2)", ct, Sql.UuidArray(ids), Sql.TextArray(types)).ConfigureAwait(false);
    }

    /// <summary>The advisory lock between entry writers' find-key refreshes (shared) and a refresh of a site's or tree type's entries (exclusive).</summary>
    internal static long FindKeysLockKey(string lockPrefix) => Migrator.LockKey(lockPrefix + "find-keys");

    /// <summary>
    /// Whether this transaction holds the covering lock exclusively, and with it every entry's lock (ADR 0022's <i>Many
    /// entries</i>): no entry lock it takes after that can wait, so none is asked for.
    /// </summary>
    private bool _coversEntries;

    /// <summary>Whether this transaction holds a share of the covering lock, which it then never asks for again.</summary>
    private bool _sharesEntries;

    /// <summary>
    /// A transaction that holds no more entry locks than this takes them without asking what the server's lock table
    /// holds: no server's is so small.
    /// </summary>
    internal const int AlwaysOneByOne = 64;

    /// <summary>
    /// How many entries one transaction locks one by one before it takes the covering lock instead: a quarter of the locks
    /// the server makes room for (max_locks_per_transaction for each connection and prepared transaction). The table is the
    /// server's, not the transaction's: Postgres takes about twice that room before it runs out, so even several such
    /// transactions at once leave most of it to everyone else.
    /// </summary>
    internal const string EntriesOneByOne =
        "current_setting('max_locks_per_transaction')::bigint * (current_setting('max_connections')::bigint + current_setting('max_prepared_transactions')::bigint) / 4";

    /// <summary>The advisory lock every writer of entries shares, and a transaction over very many entries takes exclusively.</summary>
    internal static long EntriesLockKey(string lockPrefix) => Migrator.LockKey(lockPrefix + "entries");

    private long EntryLockKey(Guid id) => EntryLockKey(_lockPrefix, id);

    /// <summary>An entry's advisory lock (a test holds one to stop a writer at its entry locks).</summary>
    internal static long EntryLockKey(string lockPrefix, Guid id) => Migrator.LockKey(lockPrefix + "entry:" + id.ToString());

    public async ValueTask<EntryRow?> LockEntryAsync(Guid id, CancellationToken ct)
    {
        await LockEntriesAsync([id], ct).ConfigureAwait(false);
        return await GetEntryAsync(id, ct).ConfigureAwait(false);
    }

    public async ValueTask LockEntriesAsync(IReadOnlyList<Guid> sortedIds, CancellationToken ct)
    {
        var held = _heldEntries.Count;
        var wanted = sortedIds.Where(_heldEntries.Add).ToList();
        if (wanted.Count == 0 || _coversEntries)
        {
            return;
        }
        // An operation that found no share before waits for it first, in its turn, holding no entry's lock (EntriesInTurnAsync).
        var queued = false;
        if (!_sharesEntries && turn is not null && wanted.Count <= AlwaysOneByOne)
        {
            await EntriesInTurnAsync(wanted, ct).ConfigureAwait(false);
            _sharesEntries = true;
            return;
        }
        if (!_sharesEntries && turn is not null)
        {
            // Very many: then it only tries for its entries.
            await QueueForShareAsync(ct).ConfigureAwait(false);
            _sharesEntries = queued = true;
        }
        // Otherwise the covering lock comes after the entries' own, in the same statement: a writer that waits for an entry's
        // lock then doesn't hold the covering one, which the entry's holder may be about to take exclusively (a page's move locks
        // the page, then its subtree). A share is only tried for: while a transaction over very many entries has the covering
        // lock, or waits for it, a writer doesn't wait on a pooled connection but gives it back (EntriesBusyException), and the
        // executor runs the operation again in its turn.
        var each = queued
            ? "(SELECT bool_and(pg_try_advisory_xact_lock(k)) FROM unnest($1::bigint[]) AS t(k))"
            : "(SELECT count(pg_advisory_xact_lock(k)) FROM (SELECT k FROM unnest($1::bigint[]) WITH ORDINALITY AS t(k, n) ORDER BY n) s)";
        var one = queued ? "pg_try_advisory_xact_lock($1[1])" : "pg_advisory_xact_lock($1[1])";
        var share = _sharesEntries ? "true" : "pg_try_advisory_xact_lock_shared($2)";
        var sql = (held + wanted.Count, wanted.Count) switch
        {
            // Most writes: the plain call, which Postgres plans in a third of the time.
            ( <= AlwaysOneByOne, 1) => Bounded($"pg_current_xact_id_if_assigned() IS NOT NULL, false, {one}, {share}"),
            ( <= AlwaysOneByOne, _) => Bounded($"pg_current_xact_id_if_assigned() IS NOT NULL, false, {each}, {share}"),
            _ => $"""
                SELECT {AdvisoryLocks.Set(Writes.LockWaitMs)}, pg_current_xact_id_if_assigned() IS NOT NULL, c.covers, CASE WHEN NOT c.covers THEN {each} END,
                       CASE WHEN c.covers THEN (SELECT true FROM (SELECT pg_advisory_xact_lock($2)) x) ELSE {share} END,
                       {AdvisoryLocks.Restore}
                FROM (SELECT {held + wanted.Count} > {EntriesOneByOne} AS covers) c, {AdvisoryLocks.Previous}
                """,
        };
        bool locked, shared;
        await FlushAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = await CommandAsync(ct, sql,
                new NpgsqlParameter { Value = wanted.Select(EntryLockKey).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint },
                Sql.Long(EntriesLockKey(_lockPrefix)));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (reader.GetBoolean(1))
            {
                throw new InvalidOperationException("Entry locks were taken after the transaction's first write; take them before any write (ADR 0022).");
            }
            _coversEntries = reader.GetBoolean(2);
            // Only tried for when queued; otherwise taken, or covered.
            locked = !queued || reader.IsDBNull(3) || reader.GetBoolean(3);
            shared = _coversEntries || reader.GetBoolean(4);
        }
        catch (NpgsqlException ex) when (GaveUpWaiting(ex))
        {
            throw Fail.WriteBusy("an entry this write changes");
        }
        if (!shared)
        {
            throw new EntriesBusyException(queue: true);
        }
        if (!locked)
        {
            // Another writer holds one of them: this one gives its share back and runs again as usual.
            throw new EntriesBusyException(queue: false);
        }
        _sharesEntries = true;
    }

    /// <summary>
    /// In a turn, one statement waits in Postgres' queue for a share of the covering lock (<see cref="EntryQueue.Wait"/>), then
    /// for the entries, each for at most <c>deadlock_timeout</c> / (2 × entries). Holding the share, it could wait for a
    /// transaction that holds one of them and waits for the covering lock exclusively. That one began to wait after this one
    /// had its share (before, the share would have queued behind it), and so after this statement began; this statement's
    /// waits for entries end within half of <c>deadlock_timeout</c> of that, before that transaction looks for a deadlock, and
    /// with no round trip between, whatever the network. Running out of either time gives the turn up
    /// (<see cref="EntriesBusyException"/>), and the operation waits for another.
    /// </summary>
    private async ValueTask EntriesInTurnAsync(List<Guid> wanted, CancellationToken ct)
    {
        try
        {
            // lock_timeout set with is_local = true, and back to what it was in the same statement. OFFSET 0 keeps the old value
            // read before the first set_config: Postgres would otherwise pull the subquery up and read it after.
            await using var command = await CommandAsync(ct, $$"""
                SELECT pg_current_xact_id_if_assigned() IS NOT NULL,
                       set_config('lock_timeout', $3, true), pg_advisory_xact_lock_shared($2),
                       set_config('lock_timeout', greatest(1, (extract(epoch FROM current_setting('deadlock_timeout')::interval) * 1000 / (2 * {{wanted.Count}}))::bigint) || 'ms', true),
                       (SELECT count(pg_advisory_xact_lock(k)) FROM (SELECT k FROM unnest($1::bigint[]) WITH ORDINALITY AS t(k, n) ORDER BY n) s),
                       set_config('lock_timeout', p.v, true)
                FROM (SELECT current_setting('lock_timeout') AS v OFFSET 0) p
                """,
                new NpgsqlParameter { Value = wanted.Select(EntryLockKey).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint },
                Sql.Long(EntriesLockKey(_lockPrefix)),
                new NpgsqlParameter { Value = ((long)EntryQueue.Wait.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + "ms" });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            if (reader.GetBoolean(0))
            {
                throw new InvalidOperationException("Entry locks were taken after the transaction's first write; take them before any write (ADR 0022).");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new EntriesBusyException(queue: true, ex);
        }
        finally
        {
            turn!.Dispose();
        }
    }

    /// <summary>
    /// Waits in Postgres' queue for a share of the covering lock, which another transaction holds or waits for exclusively, so
    /// that this writer goes before a transaction over very many entries that asks after it, and not only when a retry lands
    /// between two of them. Only in a turn (<see cref="EntryQueue"/>), which it gives back once it has its share or has waited
    /// <see cref="EntryQueue.Wait"/>; then it gives up its transaction (<see cref="EntriesBusyException"/>) and waits for
    /// another turn without a connection.
    /// </summary>
    private async ValueTask QueueForShareAsync(CancellationToken ct)
    {
        try
        {
            // lock_timeout for this one lock: set_config with is_local = true, and back to what it was in the same statement.
            // OFFSET 0 keeps the old value read before the first set_config: Postgres would otherwise pull the subquery up and
            // read it after.
            await using var command = await CommandAsync(ct, """
                SELECT set_config('lock_timeout', $2, true), pg_advisory_xact_lock_shared($1), set_config('lock_timeout', p.v, true)
                FROM (SELECT current_setting('lock_timeout') AS v OFFSET 0) p
                """,
                Sql.Long(EntriesLockKey(_lockPrefix)),
                new NpgsqlParameter { Value = ((long)EntryQueue.Wait.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + "ms" });
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new EntriesBusyException(queue: true, ex);
        }
        finally
        {
            turn!.Dispose();
        }
    }

    private static ProblemException PlacesBusy() => Fail.WriteBusy("the places under a page in the tree");

    private readonly HashSet<string> _heldPlacements = new(StringComparer.Ordinal);

    public async ValueTask LockPlacementAsync(string siteId, Guid? layer, Guid? parentId, bool beforeWrites, CancellationToken ct)
    {
        var name = $"place:{siteId}:{layer?.ToString() ?? "shared"}:{parentId?.ToString() ?? "root"}";
        if (_heldPlacements.Add(name))
        {
            await AdvisoryLockAsync(name, exclusive: true, beforeWrites, PlacesBusy, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<long> NextRevisionAsync(Guid id, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "UPDATE entries SET revision = revision + 1 WHERE id = $1 RETURNING revision", Sql.Uuid(id));
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyDictionary<Guid, EntryHead>> GetEntryHeadsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (await ListAsync(
            "SELECT id, type, site_id, lifecycle, created_in FROM entries WHERE id = ANY($1)",
            r => new EntryHead(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetString(3), r.GetUuid(4)),
            ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToDictionary(h => h.Id);

    public async ValueTask<IReadOnlyDictionary<Guid, EntryVariantsRow>> GetEntryVariantsAsync(IReadOnlyCollection<Guid> ids, Guid? layer, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EntryVariantsRow>();
        }
        var rows = await ListAsync(
            """
            SELECT e.id, e.type, e.site_id, e.created_in,
                   coalesce(array_agg(DISTINCT v.locale ORDER BY v.locale) FILTER (WHERE v.locale IS NOT NULL), '{}')
            FROM entries e
            LEFT JOIN (
                SELECT p.entry_id, p.locale FROM parts p
                WHERE p.entry_id = ANY($1) AND p.locale <> '' AND p.published_version_id IS NOT NULL
                UNION
                SELECT d.entry_id, d.locale FROM drafts d
                WHERE d.entry_id = ANY($1) AND d.locale <> '' AND (d.changeset_id IS NULL OR d.changeset_id = $2)
            ) v ON v.entry_id = e.id
            WHERE e.id = ANY($1) AND e.lifecycle = 'active'
            GROUP BY e.id, e.type, e.site_id, e.created_in
            """,
            r => new EntryVariantsRow(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetUuid(3), r.GetFieldValue<string[]>(4)), ct, Sql.UuidArray(ids), Sql.Uuid(layer)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.EntryId);
    }

    public async ValueTask InsertEntryAsync(EntryRow entry, CancellationToken ct)
    {
        _createdEntries.Add(entry.Id);
        TouchFindKeys(entry.Id);
        await WriteAsync(
            "INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision, created_in, singleton_key, visibility, effective_visibility, original_published_at) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)",
            ct, Sql.Uuid(entry.Id), Sql.Text(entry.Type), Sql.Text(entry.SiteId), Sql.Text(entry.Lifecycle), Sql.Time(entry.CreatedAt), Sql.Actor(entry.CreatedBy),
            Sql.Long(entry.Revision), Sql.Uuid(entry.CreatedIn), Sql.Text(entry.SingletonKey), Sql.Text(entry.Visibility), Sql.Text(entry.EffectiveVisibility),
            Sql.Time(entry.OriginalPublishedAt)).ConfigureAwait(false);
    }

    public async ValueTask SetOriginalPublishedAtAsync(Guid id, DateTimeOffset? at, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET original_published_at = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask SetEntryVisibilityAsync(Guid id, string visibility, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET visibility = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(visibility)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, string>> GetEffectiveVisibilitiesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? new Dictionary<Guid, string>() :
        (await ListAsync("SELECT id, effective_visibility FROM entries WHERE id = ANY($1)", r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(ids)).ConfigureAwait(false))
            .ToDictionary(x => x.Item1, x => x.Item2);

    public async ValueTask SetEffectiveVisibilityAsync(IReadOnlyCollection<(Guid Entry, string Visibility)> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }
        // The entries, then what the read model holds of them: documents and search documents follow the entry's.
        var ids = Sql.UuidArray([.. entries.Select(e => e.Entry)]);
        await WriteAsync(
            "UPDATE entries e SET effective_visibility = v.visibility FROM unnest($1::uuid[], $2::text[]) AS v(id, visibility) WHERE e.id = v.id",
            ct, ids, Sql.TextArray([.. entries.Select(e => e.Visibility)])).ConfigureAwait(false);
        await WriteAsync(
            "UPDATE published_documents d SET visibility = e.effective_visibility FROM entries e WHERE e.id = d.entry_id AND d.entry_id = ANY($1) AND d.visibility <> e.effective_visibility",
            ct, Sql.UuidArray([.. entries.Select(e => e.Entry)])).ConfigureAwait(false);
        await WriteAsync(
            "UPDATE search_documents d SET visibility = e.effective_visibility FROM entries e WHERE e.id = d.entry_id AND d.entry_id = ANY($1) AND d.visibility <> e.effective_visibility",
            ct, Sql.UuidArray([.. entries.Select(e => e.Entry)])).ConfigureAwait(false);
    }

    public async ValueTask SetSingletonKeyAsync(Guid id, string? key, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET singleton_key = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(key)).ConfigureAwait(false);

    public async ValueTask SetLifecycleAsync(Guid id, string lifecycle, CancellationToken ct)
    {
        TouchFindKeys(id);
        await WriteAsync("UPDATE entries SET lifecycle = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(lifecycle)).ConfigureAwait(false);
    }

    private const string PartColumns =
        "entry_id, locale, published_version_id, published_at, first_published_at, revision, field_revisions, created_at, updated_at, published_revision, published_field_revisions, " +
        "publish_until, publish_until_failure, publish_until_retry_at, publish_until_attempts, created_revision";

    private static PartRow MapPart(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4), r.GetInt64(5), r.GetObject(6), r.GetTime(7), r.GetTime(8))
        {
            PublishedRevision = r.GetInt64(9),
            PublishedFieldRevisions = r.GetObject(10),
            PublishUntil = r.GetTimeOrNull(11),
            PublishUntilFailure = r.IsDBNull(12) ? null : r.GetObject(12),
            PublishUntilRetryAt = r.GetTimeOrNull(13),
            PublishUntilAttempts = r.GetInt32(14),
            CreatedRevision = r.GetInt64(15),
        };

    public async ValueTask<IReadOnlyList<PartRow>> GetPartsAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"SELECT {PartColumns} FROM parts WHERE entry_id = $1 ORDER BY locale COLLATE \"C\"", MapPart, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PartUntilRow>> GetPublishUntilAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            "SELECT entry_id, locale, published_version_id IS NOT NULL, publish_until, publish_until_retry_at, publish_until_attempts, publish_until_failure " +
            "FROM parts WHERE entry_id = ANY($1) AND publish_until IS NOT NULL",
            r => new PartUntilRow(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetObject(6)),
            ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PartUntilRow>> GetDuePublishUntilAsync(DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id, locale, published_version_id IS NOT NULL, publish_until, publish_until_retry_at, publish_until_attempts, publish_until_failure " +
            "FROM parts WHERE published_version_id IS NOT NULL AND publish_until IS NOT NULL AND publish_until <= $1 " +
            "AND (publish_until_retry_at IS NULL OR publish_until_retry_at <= $1) ORDER BY publish_until, entry_id, locale COLLATE \"C\"",
            r => new PartUntilRow(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetObject(6)),
            ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<bool> HasDuePublishUntilAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct,
            "SELECT EXISTS (SELECT 1 FROM parts WHERE published_version_id IS NOT NULL AND publish_until IS NOT NULL AND publish_until <= $1 " +
            "AND (publish_until_retry_at IS NULL OR publish_until_retry_at <= $1))", Sql.Time(now));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private const string DraftColumns = "entry_id, locale, changeset_id, revision, data, parent_id, changed_fields, bases, conflicts, updated_by, updated_at, field_revisions, beside, carried_only";

    private static DraftRow MapDraft(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetInt64(3), r.GetObject(4), r.GetUuid(5),
            r.GetFieldValue<string[]>(6), r.GetObject(7), r.GetArray(8), r.GetActor(9), r.GetTime(10))
        {
            FieldRevisions = r.IsDBNull(11) ? null : r.GetObject(11),
            Beside = r.IsDBNull(12) ? null : r.GetObject(12),
            CarriedOnly = r.GetBoolean(13),
        };

    public async ValueTask<IReadOnlyList<DraftRow>> GetSharedDraftsAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"SELECT {DraftColumns} FROM drafts WHERE entry_id = $1 AND changeset_id IS NULL ORDER BY locale COLLATE \"C\"", MapDraft, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRow>> GetDraftsAsync(Guid entryId, CancellationToken ct, bool forUpdate = false) =>
        await ListAsync($"SELECT {DraftColumns} FROM drafts WHERE entry_id = $1 ORDER BY changeset_id NULLS FIRST, locale COLLATE \"C\"{(forUpdate ? " FOR UPDATE" : "")}", MapDraft, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    /// <summary>A changeset's drafts are read with only the fields they change, for its content hash; the entry inputs have them whole.</summary>
    private static readonly string ChangedDraftColumns = DraftColumns.Replace("data", OnlyKeys("data", "changed_fields"), StringComparison.Ordinal);

    public async ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangedDraftColumns} FROM drafts WHERE changeset_id = $1 ORDER BY entry_id, locale COLLATE \"C\"", MapDraft, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid EntryId, string Locale)>> GetChangesetDraftPartsAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0
            ? []
            : await ListAsync("SELECT entry_id, locale FROM drafts WHERE changeset_id = $1 AND entry_id = ANY($2) ORDER BY entry_id, locale COLLATE \"C\"",
                r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Uuid(changesetId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangedDraftColumns} FROM drafts WHERE changeset_id = ANY($1) ORDER BY changeset_id, entry_id, locale COLLATE \"C\"", MapDraft, ct,
            Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    private const string VersionColumns = "id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at, reason, note, visibility, draft_revision, beside";

    private static VersionRow MapVersion(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetObject(5), r.GetUuid(6), r.GetString(7),
            r.GetFieldValue<Guid[]>(8), r.GetUuid(9), r.GetActor(10), r.GetTime(11))
        {
            Reason = r.GetText(12),
            Note = r.GetText(13),
            Visibility = r.GetText(14),
            DraftRevision = r.IsDBNull(15) ? null : r.GetInt64(15),
            Beside = r.IsDBNull(16) ? null : r.GetObject(16),
        };

    public async ValueTask<IReadOnlyList<VersionRow>> ListVersionsAsync(Guid entryId, string? locale, string? kind, Guid? layer, (DateTimeOffset CreatedAt, int Number, Guid Id)? after, int limit,
        CancellationToken ct, ChangesetAudience? audience = null)
    {
        // The list carries no data: '{}' in its place keeps the row shape.
        var columns = VersionColumns.Replace("data", "'{}'::jsonb", StringComparison.Ordinal);
        var parameters = new List<NpgsqlParameter> { Sql.Uuid(entryId), Sql.Int(limit) };
        var prefix = "";
        if (audience is not null)
        {
            parameters.Add(Sql.TextArray(audience.Sites));
            parameters.Add(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            parameters.Add(Sql.Text(audience.Id));
            var p = parameters.Count;
            // Each distinct changeset of the entry's history is decided once, in a materialized CTE, before the outer filter.
            prefix = $"WITH candidate_changesets(id) AS MATERIALIZED (SELECT DISTINCT changeset_id FROM versions WHERE entry_id = $1 AND changeset_id IS NOT NULL AND kind <> 'published'), " +
                $"seen(id) AS MATERIALIZED (SELECT c.id FROM changesets c WHERE c.id IN (SELECT id FROM candidate_changesets) AND {SeenBy(Sql.ParameterName(p - 2), Sql.ParameterName(p - 1), Sql.ParameterName(p))}) ";
        }
        var sql = new System.Text.StringBuilder(prefix + $"SELECT {columns} FROM versions WHERE entry_id = $1");
        if (locale is not null)
        {
            parameters.Add(Sql.Text(locale));
            sql.Append($" AND locale = {Sql.ParameterName(parameters.Count)}");
        }
        if (kind is not null)
        {
            parameters.Add(Sql.Text(kind));
            sql.Append($" AND versions.kind = {Sql.ParameterName(parameters.Count)}");
        }
        if (layer is { } l)
        {
            parameters.Add(Sql.Uuid(l == Guid.Empty ? null : l));
            sql.Append($" AND versions.kind = 'checkpoint' AND changeset_id IS NOT DISTINCT FROM {Sql.ParameterName(parameters.Count)}");
        }
        if (after is { } position)
        {
            parameters.Add(Sql.Time(position.CreatedAt));
            parameters.Add(Sql.Int(position.Number));
            parameters.Add(Sql.Uuid(position.Id));
            sql.Append($" AND (created_at, number, id) < ({Sql.ParameterName(parameters.Count - 2)}, {Sql.ParameterName(parameters.Count - 1)}, {Sql.ParameterName(parameters.Count)})");
        }
        if (audience is not null)
        {
            sql.Append(" AND (versions.kind = 'published' OR changeset_id IS NULL OR changeset_id IN (SELECT id FROM seen))");
        }
        sql.Append(" ORDER BY created_at DESC, number DESC, id DESC LIMIT $2");
        return await ListAsync(sql.ToString(), MapVersion, ct, [.. parameters]).ConfigureAwait(false);
    }

    public ValueTask<VersionRow?> GetLatestCheckpointAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct) =>
        SingleAsync(
            // FOR KEY SHARE: versions.prune (FOR UPDATE SKIP LOCKED) can't remove the checkpoint this transaction is about to name
            // as a parent; one it removed first is simply not found.
            $"SELECT {VersionColumns} FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'checkpoint' AND changeset_id IS NOT DISTINCT FROM $3 ORDER BY number DESC LIMIT 1 FOR KEY SHARE",
            MapVersion, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId));

    public async ValueTask<int> GetLastLayerPublishNumberAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, 
            "SELECT coalesce(max(number), 0) FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'published' AND changeset_id IS NOT DISTINCT FROM $3",
            Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    // What versions.prune keeps (both halves check it; the delete again on its own, fresh snapshot): a checkpoint a published
    // version names as a parent, a part's newest version (numbers never repeat), and a layer's newest checkpoint while the
    // layer still has a draft of the part.
    private const string PrunableCheckpoint = """
        v.kind = 'checkpoint'
        AND NOT EXISTS (SELECT 1 FROM versions p WHERE p.entry_id = v.entry_id AND p.kind = 'published' AND v.id = ANY (p.parent_version_ids))
        AND EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.number > v.number)
        AND NOT (
            EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = v.entry_id AND d.locale = v.locale AND d.changeset_id IS NOT DISTINCT FROM v.changeset_id)
            AND NOT EXISTS (SELECT 1 FROM versions c WHERE c.entry_id = v.entry_id AND c.locale = v.locale AND c.kind = 'checkpoint'
                AND c.changeset_id IS NOT DISTINCT FROM v.changeset_id AND c.number > v.number))
        """;

    public async ValueTask<IReadOnlyList<Guid>> LockPrunableCheckpointsAsync(DateTimeOffset before, int limit, CancellationToken ct) =>
        await ListAsync(
            $"SELECT v.id FROM versions v WHERE v.created_at < $1 AND {PrunableCheckpoint} ORDER BY v.created_at LIMIT $2 FOR UPDATE OF v SKIP LOCKED",
            r => r.GetGuid(0), ct, Sql.Time(before), Sql.Int(limit)).ConfigureAwait(false);

    // A statement of its own: under read committed it reads on a snapshot taken after the candidates were locked, so a
    // publish that committed in between (its FOR KEY SHARE released by then) and named one as a parent is seen.
    public async ValueTask<int> DeleteCheckpointsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? 0 : await ExecuteAsync($"DELETE FROM versions v WHERE v.id = ANY($1) AND {PrunableCheckpoint}", ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetVersionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {VersionColumns} FROM versions WHERE id = ANY($1)", MapVersion, ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public ValueTask<VersionRow?> GetVersionAsOfAsync(Guid entryId, string locale, DateTimeOffset at, CancellationToken ct) =>
        SingleAsync(
            $"SELECT {VersionColumns} FROM versions WHERE entry_id = $1 AND locale = $2 AND kind = 'published' AND created_at <= $3 ORDER BY number DESC LIMIT 1",
            MapVersion, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Time(at));

    public async ValueTask<IReadOnlyList<VersionRow>> GetLastVersionsAsync(Guid entryId, IReadOnlyCollection<string> locales, CancellationToken ct) =>
        locales.Count == 0 ? [] : await ListAsync(
            $"SELECT DISTINCT ON (locale) {VersionColumns} FROM versions WHERE entry_id = $1 AND locale = ANY($2) AND kind = 'published' ORDER BY locale, number DESC",
            MapVersion, ct, Sql.Uuid(entryId), Sql.TextArray(locales)).ConfigureAwait(false);

    public async ValueTask InsertPartAsync(PartRow part, CancellationToken ct)
    {
        TouchFindKeys(part.EntryId);
        await WriteAsync(
            "INSERT INTO parts (entry_id, locale, published_version_id, published_at, first_published_at, revision, field_revisions, created_at, updated_at, " +
            "published_revision, published_field_revisions, publish_until, publish_until_failure, publish_until_retry_at, publish_until_attempts, created_revision) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16)",
            ct, Sql.Uuid(part.EntryId), Sql.Text(part.Locale), Sql.Uuid(part.PublishedVersionId), Sql.Time(part.PublishedAt),
            Sql.Time(part.FirstPublishedAt), Sql.Long(part.Revision), Sql.Jsonb(part.FieldRevisions), Sql.Time(part.CreatedAt), Sql.Time(part.UpdatedAt),
            Sql.Long(part.PublishedRevision), Sql.Jsonb(part.PublishedFieldRevisions), Sql.Time(part.PublishUntil), Sql.NullableJsonb(part.PublishUntilFailure),
            Sql.Time(part.PublishUntilRetryAt), Sql.Int(part.PublishUntilAttempts), Sql.Long(part.CreatedRevision)).ConfigureAwait(false);
    }

    public async ValueTask UpdatePartAsync(PartRow part, CancellationToken ct)
    {
        TouchFindKeys(part.EntryId);
        await WriteAsync(
            "UPDATE parts SET published_version_id = $3, published_at = $4, first_published_at = $5, revision = $6, field_revisions = $7, updated_at = $8, " +
            "published_revision = $9, published_field_revisions = $10, publish_until = $11, publish_until_failure = $12, publish_until_retry_at = $13, " +
            "publish_until_attempts = $14 WHERE entry_id = $1 AND locale = $2",
            ct, Sql.Uuid(part.EntryId), Sql.Text(part.Locale), Sql.Uuid(part.PublishedVersionId), Sql.Time(part.PublishedAt),
            Sql.Time(part.FirstPublishedAt), Sql.Long(part.Revision), Sql.Jsonb(part.FieldRevisions), Sql.Time(part.UpdatedAt),
            Sql.Long(part.PublishedRevision), Sql.Jsonb(part.PublishedFieldRevisions), Sql.Time(part.PublishUntil), Sql.NullableJsonb(part.PublishUntilFailure),
            Sql.Time(part.PublishUntilRetryAt), Sql.Int(part.PublishUntilAttempts)).ConfigureAwait(false);
    }

    public async ValueTask SaveDraftAsync(DraftRow draft, CancellationToken ct)
    {
        if (draft.ChangesetId is null)
        {
            TouchFindKeys(draft.EntryId);
        }
        await WriteAsync(
            """
            INSERT INTO drafts (entry_id, locale, changeset_id, revision, data, parent_id, changed_fields, bases, conflicts, updated_by, updated_at, field_revisions, carried_only)
            VALUES ($1, $2, $11, $3, $4, $5, $6, $7, $8, $9, $10, $12, $13)
            ON CONFLICT ON CONSTRAINT drafts_part_changeset DO UPDATE SET
                revision = EXCLUDED.revision, data = EXCLUDED.data, parent_id = EXCLUDED.parent_id,
                changed_fields = EXCLUDED.changed_fields, bases = EXCLUDED.bases,
                conflicts = EXCLUDED.conflicts, updated_by = EXCLUDED.updated_by, updated_at = EXCLUDED.updated_at,
                field_revisions = EXCLUDED.field_revisions, beside = NULL, carried_only = EXCLUDED.carried_only
            """,
            ct, Sql.Uuid(draft.EntryId), Sql.Text(draft.Locale), Sql.Long(draft.Revision), Sql.Jsonb(draft.Data), Sql.Uuid(draft.ParentId),
            Sql.TextArray(draft.ChangedFields), Sql.Jsonb(draft.Bases), Sql.Jsonb(draft.Conflicts),
            Sql.Actor(draft.UpdatedBy), Sql.Time(draft.UpdatedAt), Sql.Uuid(draft.ChangesetId), Sql.NullableJsonb(draft.FieldRevisions),
            new NpgsqlParameter { Value = draft.CarriedOnly }).ConfigureAwait(false);
    }

    public async ValueTask RecordBesideAsync(Guid entryId, Guid? changesetId, long revision, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE drafts d SET beside = (SELECT coalesce(jsonb_object_agg(p.locale, coalesce(to_jsonb(o.revision), to_jsonb(coalesce(p.published_version_id, (SELECT v.id FROM versions v WHERE v.entry_id = p.entry_id AND v.locale = p.locale AND v.kind = 'published' ORDER BY v.number DESC LIMIT 1))))), '{}'::jsonb)
                FROM parts p LEFT JOIN drafts o ON o.entry_id = p.entry_id AND o.locale = p.locale AND o.changeset_id IS NOT DISTINCT FROM $2
                WHERE p.entry_id = $1 AND p.locale <> d.locale AND (p.locale = '' OR d.locale = ''))
            WHERE d.entry_id = $1 AND d.changeset_id IS NOT DISTINCT FROM $2 AND d.revision = $3
            """,
            ct, Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Long(revision)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetCheckpointsOfDraftsAsync(Guid entryId, IReadOnlyCollection<long> revisions, CancellationToken ct) =>
        revisions.Count == 0 ? [] : await ListAsync(
            $"SELECT {VersionColumns.Replace("data", "'{}'::jsonb", StringComparison.Ordinal)} FROM versions WHERE entry_id = $1 AND kind = 'checkpoint' AND draft_revision = ANY($2) ORDER BY number DESC",
            MapVersion, ct, Sql.Uuid(entryId), Sql.LongArray(revisions)).ConfigureAwait(false);

    public async ValueTask DeleteDraftAsync(Guid entryId, string locale, Guid? changesetId, CancellationToken ct)
    {
        if (changesetId is null)
        {
            TouchFindKeys(entryId);
        }
        await WriteAsync(
            "DELETE FROM reference_index WHERE draft AND from_entry_id = $1 AND from_locale = $2 AND from_changeset_id IS NOT DISTINCT FROM $3",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM drafts WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NOT DISTINCT FROM $3",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask InsertVersionAsync(VersionRow version, CancellationToken ct) =>
        await WriteAsync(
            "INSERT INTO versions (id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at, reason, note, visibility, draft_revision, beside) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17)",
            ct, Sql.Uuid(version.Id), Sql.Uuid(version.EntryId), Sql.Text(version.Locale), Sql.Int(version.Number), Sql.Text(version.Kind),
            Sql.Jsonb(version.Data), Sql.Uuid(version.ParentId), Sql.Text(version.SchemaHash), Sql.UuidArray(version.ParentVersionIds),
            Sql.Uuid(version.ChangesetId), Sql.Actor(version.Actor), Sql.Time(version.CreatedAt), Sql.Text(version.Reason), Sql.Text(version.Note),
            Sql.Text(version.Visibility), Sql.NullableLong(version.DraftRevision), Sql.NullableJsonb(version.Beside)).ConfigureAwait(false);

    public async ValueTask<int> GetLastVersionNumberAsync(Guid entryId, string locale, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT coalesce(max(number), 0) FROM versions WHERE entry_id = $1 AND locale = $2", Sql.Uuid(entryId), Sql.Text(locale));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>A strong ETag derived from a stored document's content, so it changes exactly when the document does.</summary>
    internal static string EtagOf(string docExpression) =>
        $"'\"' || left(encode(sha256(convert_to(({docExpression})::text, 'UTF8')), 'hex'), 32) || '\"'";

    public async ValueTask UpsertPublishedDocumentAsync(PublishedDocumentRow document, CancellationToken ct)
    {
        TouchFindKeyTitles(document.EntryId);
        await WriteAsync(
            $"""
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, sort_keys, visibility)
            SELECT $1, $2, $3, $4, $5, $9, $6, $7, $8, {EtagOf("$5::jsonb")}, p.parent_id, p.sort_key, $10, e.effective_visibility
            FROM entries e LEFT JOIN placements p ON p.entry_id = $2 AND p.site_id = $1
            WHERE e.id = $2
            ON CONFLICT ON CONSTRAINT published_documents_key DO UPDATE SET
                type = EXCLUDED.type, doc = EXCLUDED.doc, ref_ids = EXCLUDED.ref_ids, cache_tags = EXCLUDED.cache_tags,
                schema_hash = EXCLUDED.schema_hash, published_at = EXCLUDED.published_at, etag = EXCLUDED.etag,
                parent_id = EXCLUDED.parent_id, sort_key = EXCLUDED.sort_key, sort_keys = EXCLUDED.sort_keys, visibility = EXCLUDED.visibility
            """,
            ct, Sql.Text(document.SiteId), Sql.Uuid(document.EntryId), Sql.Text(document.Locale), Sql.Text(document.Type),
            Sql.Jsonb(document.DocumentJson), Sql.TextArray(document.CacheTags), Sql.Text(document.SchemaHash),
            Sql.Time(document.PublishedAt), Sql.UuidArray(document.RefIds), Sql.NullableJsonbText(document.SortKeysJson)).ConfigureAwait(false);
    }

    public async ValueTask DeletePublishedDocumentsAsync(Guid entryId, IReadOnlyCollection<DocumentKey> keep, CancellationToken ct)
    {
        TouchFindKeyTitles(entryId);
        await WriteAsync(
            """
            DELETE FROM published_documents d
            WHERE d.entry_id = $1
              AND NOT EXISTS (SELECT 1 FROM unnest($2::text[], $3::text[]) AS k(site_id, locale)
                              WHERE k.site_id IS NOT DISTINCT FROM d.site_id AND k.locale = d.locale)
            """,
            ct, Sql.Uuid(entryId), Sql.NullableTextArray(keep.Select(k => k.SiteId)), Sql.TextArray(keep.Select(k => k.Locale))).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<DocumentStub>> GetDocumentStubsAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync(
            "SELECT site_id, locale, head -> 'sys'->>'title', head -> 'sys'->>'url' FROM published_documents WHERE entry_id = $1",
            r => new DocumentStub(r.GetText(0), r.GetString(1), r.GetText(2), r.GetText(3)),
            ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, IReadOnlyList<LiveDocumentRow>>> GetLiveDocumentsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var rows = ids.Count == 0 ? [] : await ListAsync(
            "SELECT d.entry_id, d.site_id, d.locale, " +
            "(SELECT p.publish_until FROM parts p WHERE p.entry_id = d.entry_id AND p.locale = ''), " +
            "(SELECT p.publish_until FROM parts p WHERE p.entry_id = d.entry_id AND p.locale = d.locale) " +
            "FROM published_documents d WHERE d.entry_id = ANY($1)",
            r => new LiveDocumentRow(r.GetGuid(0), r.GetText(1), r.GetString(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4)),
            ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        return rows.GroupBy(r => r.EntryId).ToDictionary(g => g.Key, g => (IReadOnlyList<LiveDocumentRow>)[.. g]);
    }

    public async ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid>? whole,
        CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync(Referenced.Sql, Referenced.Map, ct, Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales), Sql.Text(null), Sql.NullTextArray(),
            whole is null ? Sql.NullUuidArray() : Sql.UuidArray(whole)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid?>> FindLiveDuplicatesAsync(string type, string? siteId, string locale, string field, IReadOnlyList<string> valuesJson,
        IReadOnlyCollection<Guid> except, CancellationToken ct)
    {
        var result = new Guid?[valuesJson.Count];
        var rows = result.Length == 0 ? [] : await ListAsync(
            // The documents are read once, whatever the join does: each value's first holder, then which of the values asked for it is.
            // IS TRUE keeps each IN a hashed subquery; = ANY of an array is hashed only when the plan is made for these parameters.
            """
            WITH held AS MATERIALIZED (
                SELECT DISTINCT ON (value) value, entry_id
                FROM (SELECT doc->'fields'->$4 AS value, entry_id FROM published_documents WHERE type = $1 AND site_id IS NOT DISTINCT FROM $2 AND locale = $3) d
                WHERE (value IN (SELECT unnest($5::jsonb[]))) IS TRUE AND (entry_id IN (SELECT unnest($6::uuid[]))) IS NOT TRUE
                ORDER BY value, entry_id
            )
            SELECT k.n, h.entry_id FROM unnest($5::jsonb[]) WITH ORDINALITY AS k(value, n) JOIN held h ON h.value = k.value
            """,
            r => (Index: (int)r.GetInt64(0) - 1, Entry: r.GetGuid(1)), ct,
            Sql.Text(type), Sql.Text(siteId), Sql.Text(locale), Sql.Text(field), new() { Value = valuesJson.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb },
            Sql.UuidArray(except)).ConfigureAwait(false);
        foreach (var (index, entry) in rows)
        {
            result[index] = entry;
        }
        return result;
    }

    public async ValueTask<IReadOnlyDictionary<Guid, long>> GetReferencedSizesAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? new Dictionary<Guid, long>() : (await ListAsync(
            // Chosen first, so that only the document that would be read is measured.
            """
            SELECT entry_id, char_length(doc::text)::bigint FROM (
                SELECT DISTINCT ON (d.entry_id) d.entry_id, d.doc FROM published_documents d
                WHERE d.entry_id = ANY($1) AND ($2::text IS NULL OR d.site_id = $2 OR d.site_id IS NULL) AND d.locale = ANY($3)
                ORDER BY d.entry_id, array_position($3, d.locale), d.site_id IS NULL) c
            """,
            r => (Id: r.GetGuid(0), Size: r.GetInt64(1)), ct, Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales)).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Size);

    private const string ReferenceColumns = "from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest";

    /// <summary>The columns with the referring entry's type after them (<see cref="MapTypedReference"/>).</summary>
    private const string TypedReferenceColumns = ReferenceColumns + ", (SELECT t.type FROM entries t WHERE t.id = from_entry_id)";

    private static ReferenceRow MapReference(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetUuid(3), r.GetBoolean(4), r.GetBoolean(5), r.GetString(6), r.GetGuid(7), r.GetString(8), r.GetBoolean(9))
        {
            Latest = r.GetBoolean(10),
        };

    private static ReferenceRow MapTypedReference(NpgsqlDataReader r) => MapReference(r) with { FromType = r.GetString(11) };

    public async ValueTask ReplaceDraftReferencesAsync(Guid entryId, string locale, Guid? changesetId, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        await WriteAsync(
            "DELETE FROM reference_index WHERE draft AND from_entry_id = $1 AND from_locale = $2 AND from_changeset_id IS NOT DISTINCT FROM $3",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
        await InsertReferencesAsync(rows, ct).ConfigureAwait(false);
    }

    public ValueTask InsertVersionReferencesAsync(IReadOnlyList<ReferenceRow> rows, CancellationToken ct) => InsertReferencesAsync(rows, ct);

    public async ValueTask ReplaceVersionReferencesAsync(Guid versionId, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM reference_index WHERE NOT draft AND from_version_id = $1", ct, Sql.Uuid(versionId)).ConfigureAwait(false);
        await InsertReferencesAsync(rows, ct).ConfigureAwait(false);
    }

    private async ValueTask InsertReferencesAsync(IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }
        await WriteAsync(
            $"""
            INSERT INTO reference_index ({ReferenceColumns})
            SELECT * FROM unnest($1::uuid[], $2::text[], $3::uuid[], $4::uuid[], $5::boolean[], $6::boolean[], $7::text[], $8::uuid[], $9::text[], $10::boolean[], $11::boolean[])
            """,
            ct,
            Sql.UuidArray(rows.Select(r => r.FromEntryId)), Sql.TextArray(rows.Select(r => r.FromLocale)),
            Sql.NullableUuidArray(rows.Select(r => r.FromVersionId)), Sql.NullableUuidArray(rows.Select(r => r.FromChangesetId)),
            Sql.BoolArray(rows.Select(r => r.Draft)), Sql.BoolArray(rows.Select(r => r.Published)),
            Sql.TextArray(rows.Select(r => r.FieldPath)), Sql.UuidArray(rows.Select(r => r.ToEntryId)),
            Sql.TextArray(rows.Select(r => r.Kind)), Sql.BoolArray(rows.Select(r => r.Required)), Sql.BoolArray(rows.Select(r => r.Latest))).ConfigureAwait(false);
    }

    public async ValueTask SetPublishedReferencesAsync(Guid entryId, string locale, Guid? publishedVersionId, Guid latestVersionId, Guid? previousVersionId,
        CancellationToken ct) =>
        await WriteAsync(
            "UPDATE reference_index SET published = (from_version_id IS NOT DISTINCT FROM $3), latest = (from_version_id IS NOT DISTINCT FROM $4) " +
            "WHERE NOT draft AND from_entry_id = $1 AND from_locale = $2 " +
            "AND (published OR latest OR from_version_id = $3 OR from_version_id = $4 OR from_version_id = $5)",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(publishedVersionId), Sql.Uuid(latestVersionId), Sql.Uuid(previousVersionId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesToAsync(Guid entryId, bool publishedOnly, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {TypedReferenceColumns} FROM reference_index WHERE to_entry_id = $1 AND (published OR (draft AND NOT $2)) " +
            "ORDER BY from_entry_id, from_locale COLLATE \"C\", draft, field_path",
            MapTypedReference, ct, Sql.Uuid(entryId), Sql.Bool(publishedOnly)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetPublishedReferencesToAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0
            ? []
            : await ListAsync(
                $"SELECT {TypedReferenceColumns} FROM reference_index WHERE to_entry_id = ANY ($1) AND published " +
                "ORDER BY to_entry_id, from_entry_id, from_locale COLLATE \"C\", field_path",
                MapTypedReference, ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Page, string Locale)>> GetFirstReferringPagesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0
            ? []
            : await ListAsync(
                // Each entry's referrers in `reference_index_to_page`'s order, the first with a route in its locale.
                """
                SELECT t.id, f.from_entry_id, f.from_locale
                FROM unnest($1::uuid[]) AS t(id)
                CROSS JOIN LATERAL (
                    SELECT ri.from_entry_id, ri.from_locale FROM reference_index ri
                    WHERE ri.to_entry_id = t.id AND ri.published AND ri.from_entry_id <> t.id
                      AND EXISTS (SELECT 1 FROM routes ro WHERE ro.entry_id = ri.from_entry_id AND (ro.locale = ri.from_locale OR ri.from_locale = '') AND ro.kind = 'canonical')
                    ORDER BY ri.from_entry_id, ri.from_locale COLLATE "C"
                    LIMIT 1) f
                ORDER BY t.id
                """,
                r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesFromAsync(Guid entryId, bool publishedOnly, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE from_entry_id = $1 AND (published OR (draft AND NOT $2)) " +
            "ORDER BY from_locale COLLATE \"C\", draft, field_path, to_entry_id",
            MapReference, ct, Sql.Uuid(entryId), Sql.Bool(publishedOnly)).ConfigureAwait(false);

    public async ValueTask<bool> IsTermUnderAsync(Guid termId, Guid ancestorId, CancellationToken ct) =>
        // Most writes are of a term that has none under it, which is answered without going up.
        (await ListAsync(
            """
            WITH RECURSIVE up(id) AS (
                SELECT $1::uuid
                UNION
                SELECT r.to_entry_id FROM up CROSS JOIN reference_index r WHERE r.from_entry_id = up.id AND r.field_path = 'parent' AND (r.published OR r.draft))
            SELECT CASE WHEN EXISTS (SELECT 1 FROM reference_index c WHERE c.to_entry_id = $2 AND c.field_path = 'parent' AND (c.published OR c.draft))
                THEN EXISTS (SELECT 1 FROM up WHERE id = $2) ELSE false END
            """,
            r => r.GetBoolean(0), ct, Sql.Uuid(termId), Sql.Uuid(ancestorId)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyList<(Guid Term, Guid Parent)>> GetPublishedTermParentsAsync(Guid termId, CancellationToken ct) =>
        await ListAsync(
            """
            WITH RECURSIVE up(term, parent) AS (
                SELECT from_entry_id, to_entry_id FROM reference_index WHERE from_entry_id = $1 AND published AND field_path = 'parent' AND from_locale = ''
                UNION
                SELECT r.from_entry_id, r.to_entry_id FROM up CROSS JOIN reference_index r
                WHERE r.from_entry_id = up.parent AND r.published AND r.field_path = 'parent' AND r.from_locale = '')
            SELECT term, parent FROM up
            """,
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.Uuid(termId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Component)>> GetPublishedSharedComponentsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            "SELECT DISTINCT from_entry_id, to_entry_id FROM reference_index WHERE from_entry_id = ANY($1) AND published AND kind = 'component' ORDER BY from_entry_id, to_entry_id",
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferencePageRow>> GetReferencePageAsync(ReferencePageQuery query, CancellationToken ct)
    {
        var (sql, parameters) = ReferencePageSql(query);
        return await ListAsync(sql, r => new ReferencePageRow(MapTypedReference(r), r.GetInt64(12)), ct, parameters).ConfigureAwait(false);
    }

    internal static (string Sql, NpgsqlParameter[] Parameters) ReferencePageSql(ReferencePageQuery query)
    {
        // The incoming order is the `reference_index_to_page` index (to_entry_id, then this key); outgoing rows are one entry's, sorted
        // here. The row's identity ends the key: rows can agree on everything else.
        var (self, other) = query.Incoming ? ("to_entry_id", "from_entry_id") : ("from_entry_id", "to_entry_id");
        const string Layer = "coalesce(ri.from_changeset_id, '00000000-0000-0000-0000-000000000000'::uuid)";
        var key = $"ri.{other}, ri.from_locale COLLATE \"C\", ri.draft, {Layer}, ri.field_path COLLATE \"C\", ri.id";
        var after = query.After;
        var mapClause = query.FieldKeys is { Count: > 0 }
            ? """
              OR EXISTS (SELECT 1 FROM unnest($11::text[], $12::text[], $13::text[]) AS m(t, k, v)
                          WHERE m.t = (SELECT et.type FROM entries et WHERE et.id = ri.from_entry_id)
                            AND m.k = f
                            AND (ri.field_path = m.v OR left(ri.field_path, length(m.v) + 1) IN (m.v || '.', m.v || '[')))
              """
            : "";
        var mapParameters = query.FieldKeys is { Count: > 0 } fieldKeys
            ? new[]
            {
                Sql.TextArray(fieldKeys.Select(m => m.Type)), Sql.TextArray(fieldKeys.Select(m => m.Key)), Sql.TextArray(fieldKeys.Select(m => m.VersionKey)),
            }
            : [];
        var parameters = new[]
        {
            Sql.Uuid(query.EntryId), Sql.Bool(query.PublishedOnly), Sql.Uuid(query.Changeset),
            Sql.Uuid(after?.Other), Sql.Text(after?.Locale ?? ""), Sql.Bool(after?.Draft ?? false), Sql.Uuid(after?.Changeset ?? Guid.Empty),
            Sql.Text(after?.Path ?? ""), Sql.Int(query.Limit), Sql.Long(after?.Id ?? 0),
        }.Concat(mapParameters).ToArray();
        return (
            $"""
            SELECT {string.Join(", ", ReferenceColumns.Split(", ").Select(c => "ri." + c))}, (SELECT t.type FROM entries t WHERE t.id = ri.from_entry_id), ri.id
            FROM reference_index ri JOIN entries e ON e.id = ri.{other} AND e.lifecycle = 'active'
            WHERE ri.{self} = $1
              AND (ri.published OR ri.latest OR ri.draft)
              AND (ri.published OR (NOT $2 AND (ri.draft OR (ri.latest AND NOT EXISTS (
                  SELECT 1 FROM drafts d
                  WHERE d.entry_id = ri.from_entry_id AND d.locale = ri.from_locale
                    AND d.changeset_id IS NOT DISTINCT FROM $3
                    AND EXISTS (SELECT 1 FROM unnest(d.changed_fields) f
                                WHERE ri.field_path = f OR left(ri.field_path, length(f) + 1) IN (f || '.', f || '[')
                                {mapClause}))))))
              AND (ri.published OR (NOT $2 AND (ri.from_changeset_id IS NULL OR ri.from_changeset_id = $3)))
              AND ($4::uuid IS NULL OR ({key}) > ($4, $5 COLLATE "C", $6, $7, $8 COLLATE "C", $10))
            ORDER BY {key}
            LIMIT $9
            """,
            parameters);
    }

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetChangesetReferencesToAsync(Guid changesetId, Guid entryId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {ReferenceColumns} FROM reference_index WHERE draft AND from_changeset_id = $1 AND to_entry_id = $2 AND from_entry_id <> $2 " +
            "ORDER BY from_entry_id, from_locale COLLATE \"C\", field_path",
            MapReference, ct, Sql.Uuid(changesetId), Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask SetCreatedInAsync(Guid entryId, Guid? changesetId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("UPDATE entries SET created_in = $2 WHERE id = $1", ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesCreatedInAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT id FROM entries WHERE created_in = $1 ORDER BY id", r => r.GetGuid(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<bool> IsUnpublishedEntryHeldAsync(Guid entryId, CancellationToken ct)
    {
        // What PurgeUnpublishedEntryAsync doesn't remove and the entry's foreign keys would refuse.
        await using var command = await CommandAsync(ct, """
            SELECT EXISTS (SELECT 1 FROM parts WHERE entry_id = $1 AND (published_version_id IS NOT NULL OR first_published_at IS NOT NULL))
                OR EXISTS (SELECT 1 FROM versions WHERE (entry_id = $1 AND kind <> 'checkpoint') OR (parent_id = $1 AND entry_id <> $1))
                OR EXISTS (SELECT 1 FROM published_documents WHERE entry_id = $1)
                OR EXISTS (SELECT 1 FROM placements WHERE entry_id = $1 OR parent_id = $1)
                OR EXISTS (SELECT 1 FROM routes WHERE entry_id = $1 OR anchor_entry_id = $1 OR source_entry_id = $1)
                OR EXISTS (SELECT 1 FROM search_documents WHERE entry_id = $1)
                OR EXISTS (SELECT 1 FROM reference_index WHERE NOT draft AND (from_entry_id = $1 OR to_entry_id = $1))
                OR EXISTS (SELECT 1 FROM drafts WHERE parent_id = $1 AND entry_id <> $1)
                OR EXISTS (SELECT 1 FROM draft_places WHERE parent_id = $1 AND entry_id <> $1)
            """, Sql.Uuid(entryId));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<IReadOnlyList<Guid>> GetDraftsUnderAsync(Guid changesetId, Guid entryId, CancellationToken ct) =>
        await ListAsync("""
            SELECT entry_id FROM drafts WHERE changeset_id = $1 AND parent_id = $2 AND entry_id <> $2
            UNION
            SELECT entry_id FROM draft_places WHERE parent_id = $2 AND entry_id <> $2
            ORDER BY entry_id
            """, r => r.GetGuid(0), ct, Sql.Uuid(changesetId), Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask PurgeUnpublishedEntryAsync(Guid entryId, Guid createdIn, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        var id = Sql.Uuid(entryId);
        await WriteAsync("DELETE FROM reference_index WHERE draft AND (from_entry_id = $1 OR to_entry_id = $1)", ct, id).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_documents WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        // The search indexer's rows of its draft documents (the foreign key cascades too, for one the indexer writes meanwhile).
        await WriteAsync("DELETE FROM draft_search_documents WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_routes WHERE entry_id = $1 OR derived_from = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM changes WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM drafts WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        // What still names it as a parent is from before a move took the page elsewhere (the move change says where it is).
        await WriteAsync("UPDATE drafts SET parent_id = NULL WHERE changeset_id = $2 AND parent_id = $1", ct, Sql.Uuid(entryId), Sql.Uuid(createdIn)).ConfigureAwait(false);
        await WriteAsync("UPDATE versions SET parent_id = NULL WHERE changeset_id = $2 AND parent_id = $1 AND kind = 'checkpoint' AND entry_id <> $1", ct, Sql.Uuid(entryId),
            Sql.Uuid(createdIn)).ConfigureAwait(false);
        // Never published, so its only versions are its drafts' checkpoints.
        await WriteAsync("DELETE FROM versions WHERE entry_id = $1 AND kind = 'checkpoint'", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM parts WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM entries WHERE id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
    }

    // Changesets

    private const string ChangesetColumns =
        "id, title, description, kind, owner, owner_key, state, publish_at, scheduled_by, content_hash, failure, version, created_at, updated_at, published_at, " +
        "attempts, retry_at";

    private static ChangesetRow MapChangeset(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetString(3), r.GetActor(4), r.GetText(5), r.GetString(6), r.GetTimeOrNull(7),
            r.IsDBNull(8) ? null : r.GetFullActor(8), r.GetText(9), r.IsDBNull(10) ? null : r.GetObject(10), r.GetInt64(11), r.GetTime(12), r.GetTime(13),
            r.GetTimeOrNull(14))
        {
            Attempts = r.GetInt32(15),
            RetryAt = r.GetTimeOrNull(16),
        };

    private static NpgsqlParameter[] ChangesetParameters(ChangesetRow c) =>
    [
        Sql.Uuid(c.Id), Sql.Text(c.Title), Sql.Text(c.Description), Sql.Text(c.Kind), Sql.Actor(c.Owner), Sql.Text(c.OwnerKey), Sql.Text(c.State),
        Sql.Time(c.PublishAt), Sql.NullableFullActor(c.ScheduledBy), Sql.Text(c.ContentHash), Sql.NullableJsonb(c.Failure), Sql.Long(c.Version),
        Sql.Time(c.CreatedAt), Sql.Time(c.UpdatedAt), Sql.Time(c.PublishedAt), Sql.Int(c.Attempts), Sql.Time(c.RetryAt),
    ];

    private const string ChangesetValues = "$1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17";

    public async ValueTask InsertChangesetAsync(ChangesetRow changeset, CancellationToken ct) =>
        await WriteAsync($"INSERT INTO changesets ({ChangesetColumns}) VALUES ({ChangesetValues})", ct, ChangesetParameters(changeset)).ConfigureAwait(false);

    public ValueTask<ChangesetRow?> GetChangesetAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {ChangesetColumns} FROM changesets WHERE id = $1", MapChangeset, ct, Sql.Uuid(id));

    public async ValueTask<IReadOnlyDictionary<Guid, ChangesetRow>> GetChangesetsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0
            ? new Dictionary<Guid, ChangesetRow>()
            : (await ListAsync($"SELECT {ChangesetColumns} FROM changesets WHERE id = ANY($1)", MapChangeset, ct, Sql.UuidArray(ids)).ConfigureAwait(false))
                .ToDictionary(c => c.Id);

    public ValueTask<ChangesetRow?> GetChangesetForUpdateAsync(Guid id, CancellationToken ct) =>
        SingleAsync($"SELECT {ChangesetColumns} FROM changesets WHERE id = $1 FOR NO KEY UPDATE", MapChangeset, ct, Sql.Uuid(id));

    public async ValueTask<ChangesetRow?> LockChangesetAsync(Guid id, bool exclusive, CancellationToken ct)
    {
        await AdvisoryLockAsync("changeset:" + id.ToString(), exclusive, beforeWrites: false, Fail.ChangesetBusy, ct).ConfigureAwait(false);
        return await GetChangesetAsync(id, ct).ConfigureAwait(false);
    }

    public async ValueTask UpdateChangesetAsync(ChangesetRow changeset, CancellationToken ct) =>
        await WriteAsync(
            "UPDATE changesets SET title = $2, description = $3, kind = $4, owner = $5, owner_key = $6, state = $7, publish_at = $8, scheduled_by = $9, " +
            "content_hash = $10, failure = $11, version = $12, created_at = $13, updated_at = $14, published_at = $15, attempts = $16, retry_at = $17 WHERE id = $1",
            ct, ChangesetParameters(changeset)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetRow>> ListChangesetsAsync(IReadOnlyCollection<string>? states, string? kind, int limit, CancellationToken ct,
        (DateTimeOffset UpdatedAt, Guid Id)? after = null, ChangesetListFilter? filter = null)
    {
        NpgsqlParameter[] parameters =
        [
            states is null ? Sql.NullTextArray() : Sql.TextArray(states), Sql.Text(kind), Sql.Int(limit),
            Sql.Time(after?.UpdatedAt), Sql.Uuid(after?.Id), Sql.Text(filter?.OwnerId), Sql.Text(filter?.AuthorId),
            Sql.Text(filter?.NotAuthor?.Kind.ToString().ToLowerInvariant()), Sql.Text(filter?.NotAuthor?.Id), Sql.Text(filter?.AuthorClient), Sql.Text(filter?.Site),
        ];
        if (filter?.Audience is { } audience)
        {
            parameters = [.. parameters, .. AudienceParameters(audience)];
        }
        return await ListAsync(
            ListChangesetsSql(filter, filter?.ByPublishAt == true),
            MapChangeset, ct, parameters).ConfigureAwait(false);
    }

    internal static string ListChangesetsSql(ChangesetListFilter? filter, bool byPublishAt) =>
            $"SELECT {ChangesetColumns} FROM changesets c WHERE ($1::text[] IS NULL OR state = ANY($1)) AND ($2::text IS NULL OR kind = $2) " +
            (byPublishAt
                ? "AND state IN ('scheduled', 'failed') AND publish_at IS NOT NULL AND ($4::timestamptz IS NULL OR (publish_at, id) > ($4, $5)) "
                : "AND ($4::timestamptz IS NULL OR (updated_at, id) < ($4, $5)) ") +
            "AND ($6::text IS NULL OR owner ->> 'id' = $6) " +
            "AND ($7::text IS NULL OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_id = $7)) " +
            "AND ($8::text IS NULL OR NOT EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_kind = $8 AND a.actor_id = $9)) " +
            "AND ($10::text IS NULL OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND ($7::text IS NULL OR a.actor_id = $7) AND $10 = ANY(a.clients))) " +
            // Touches the site: a draft, a recorded change or a published version (what a published changeset leaves; checkpoints don't count) of one of its entries.
            "AND ($11::text IS NULL OR EXISTS (SELECT 1 FROM drafts d JOIN entries e ON e.id = d.entry_id WHERE d.changeset_id = c.id AND e.site_id = $11) " +
            "OR EXISTS (SELECT 1 FROM changes x JOIN entries e ON e.id = x.entry_id WHERE x.changeset_id = c.id AND e.site_id = $11) " +
            "OR EXISTS (SELECT 1 FROM versions v JOIN entries e ON e.id = v.entry_id WHERE v.changeset_id = c.id AND v.kind = 'published' AND e.site_id = $11) " +
            "OR (c.closed_sites IS NOT NULL AND $11 = ANY(c.closed_sites))) " +
            (filter?.Audience is null ? "" : $"AND {SeenBy("$12", "$13", "$14")} ") +
            (byPublishAt ? "ORDER BY publish_at, id LIMIT $3" : "ORDER BY updated_at DESC, id DESC LIMIT $3");

    public async ValueTask<IReadOnlySet<Guid>> GetSeenChangesetsAsync(IReadOnlyCollection<Guid> changesetIds, ChangesetAudience audience, CancellationToken ct) =>
        changesetIds.Count == 0
            ? new HashSet<Guid>()
            : (await ListAsync($"SELECT c.id FROM changesets c WHERE c.id = ANY($1) AND {SeenBy("$2", "$3", "$4")}", r => r.GetGuid(0), ct,
                [Sql.UuidArray(changesetIds), .. AudienceParameters(audience)]).ConfigureAwait(false)).ToHashSet();

    public async ValueTask RecordClosedSitesAsync(Guid changesetId, CancellationToken ct) =>
        await WriteAsync(
            "UPDATE changesets SET closed_sites = ARRAY(SELECT DISTINCT coalesce(e.site_id, '') FROM entries e WHERE e.id IN " +
            "(SELECT entry_id FROM drafts WHERE changeset_id = $1 UNION SELECT entry_id FROM changes WHERE changeset_id = $1)) WHERE id = $1",
            ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    private static NpgsqlParameter[] AudienceParameters(ChangesetAudience audience) =>
        [Sql.TextArray(audience.Sites), Sql.Text(audience.Kind.ToString().ToLowerInvariant()), Sql.Text(audience.Id)];

    /// <summary>
    /// Whether the changeset <c>c</c> is one the audience sees (<see cref="ChangesetAudience"/>; SQLite's store has the same):
    /// theirs, without entries, or with an entry of a site they read. One that has ended goes by the sites it had then.
    /// </summary>
    private static string SeenBy(string sites, string kind, string id)
    {
        string Of(string table, string extra) =>
            $"EXISTS (SELECT 1 FROM {table} x JOIN entries e ON e.id = x.entry_id WHERE x.changeset_id = c.id{extra} AND coalesce(e.site_id, '') = ANY({sites}))";
        const string Published = " AND x.kind = 'published'";
        return $"((c.owner ->> 'kind' = {kind} AND c.owner ->> 'id' = {id}) " +
            $"OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_kind = {kind} AND a.actor_id = {id}) " +
            $"OR CASE WHEN c.closed_sites IS NOT NULL THEN cardinality(c.closed_sites) = 0 OR c.closed_sites && {sites} " +
            $"ELSE {Of("drafts", "")} OR {Of("changes", "")} OR {Of("versions", Published)} " +
            "OR NOT (EXISTS (SELECT 1 FROM drafts x WHERE x.changeset_id = c.id) OR EXISTS (SELECT 1 FROM changes x WHERE x.changeset_id = c.id) " +
            $"OR EXISTS (SELECT 1 FROM versions x WHERE x.changeset_id = c.id{Published})) END)";
    }

    public async ValueTask LockAgentKeyAsync(string ownerKey, CancellationToken ct) =>
        await AdvisoryLockAsync("agent:" + ownerKey, exclusive: true, beforeWrites: true, Fail.ChangesetBusy, ct).ConfigureAwait(false);

    public ValueTask<ChangesetRow?> GetAgentChangesetAsync(string ownerKey, CancellationToken ct) =>
        SingleAsync(
            $"SELECT {ChangesetColumns} FROM changesets WHERE kind = 'agent' AND owner_key = $1 AND state IN ('open', 'in_review', 'approved')",
            MapChangeset, ct, Sql.Text(ownerKey));

    public async ValueTask<int> CountAgentChangesetsAsync(string ownerKey, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT count(*)::int FROM changesets WHERE kind = 'agent' AND owner_key = $1", Sql.Text(ownerKey));
        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public async ValueTask<ChangesetRow> EnsureAgentChangesetAsync(ChangesetRow create, CancellationToken ct)
    {
        await WriteAsync(
            $"INSERT INTO changesets ({ChangesetColumns}) VALUES ({ChangesetValues}) " +
            "ON CONFLICT (owner_key) WHERE kind = 'agent' AND state IN ('open', 'in_review', 'approved') DO NOTHING",
            ct, ChangesetParameters(create)).ConfigureAwait(false);
        return await SingleAsync(
            $"SELECT {ChangesetColumns} FROM changesets WHERE kind = 'agent' AND owner_key = $1 AND state IN ('open', 'in_review', 'approved')",
            MapChangeset, ct, Sql.Text(create.OwnerKey)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The agent's changeset disappeared while it was being created.");
    }

    public async ValueTask<IReadOnlyList<ChangesetRow>> GetScheduledChangesetsAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {ChangesetColumns} FROM changesets WHERE state = 'scheduled' ORDER BY publish_at, id", MapChangeset, ct).ConfigureAwait(false);

    public async ValueTask<bool> HasDueChangesetAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = await CommandAsync(ct, "SELECT EXISTS (SELECT 1 FROM changesets WHERE state = 'scheduled' AND publish_at <= $1 AND (retry_at IS NULL OR retry_at <= $1))", Sql.Time(now));
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private const string ReviewColumns = "id, changeset_id, kind, content_hash, actor::text, method, comment, at";

    private const string ReviewSelect = ReviewColumns + ", voided_at";

    private static ChangesetReviewRow MapReview(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetFullActor(4), r.GetText(5), r.GetText(6), r.GetTime(7)) { VoidedAt = r.IsDBNull(8) ? null : r.GetTime(8) };

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ReviewSelect} FROM changeset_reviews WHERE changeset_id = $1 ORDER BY seq", MapReview, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ReviewSelect} FROM changeset_reviews WHERE changeset_id = ANY($1) ORDER BY changeset_id, seq", MapReview, ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public ValueTask<ChangesetReviewRow?> GetLastSeenReviewAsync(Guid changesetId, CancellationToken ct) =>
        SingleAsync($"SELECT {ReviewSelect}, seen FROM changeset_reviews WHERE changeset_id = $1 AND seen IS NOT NULL ORDER BY seq DESC LIMIT 1",
            r => MapReview(r) with { Seen = r.GetArray(9) }, ct, Sql.Uuid(changesetId));

    public async ValueTask<IReadOnlyList<Guid>> GetApprovedWithVoidedApprovalsAsync(CancellationToken ct) =>
        await ListAsync("""
            SELECT c.id FROM changesets c
            WHERE c.state = 'approved'
              AND EXISTS (SELECT 1 FROM changeset_reviews r WHERE r.changeset_id = c.id AND r.kind = 'approved' AND r.voided_at IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM changeset_reviews r WHERE r.changeset_id = c.id AND r.kind = 'approved' AND r.voided_at IS NULL
                  AND r.seq > coalesce((SELECT max(x.seq) FROM changeset_reviews x WHERE x.changeset_id = c.id AND x.kind IN ('rejected', 'dropped')), 0))
            ORDER BY c.id
            """, r => r.GetGuid(0), ct).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidRevokedApprovalsAsync(DateTimeOffset at, CancellationToken ct) =>
        await ListAsync($"""
            UPDATE changeset_reviews r SET voided_at = $1
            FROM api_tokens t, changesets c
            WHERE r.kind = 'approved' AND r.voided_at IS NULL AND r.actor ->> 'tokenId' = t.id::text AND t.revoked_at IS NOT NULL
              AND c.id = r.changeset_id AND c.state NOT IN ('published', 'abandoned')
            RETURNING {string.Join(", ", ReviewColumns.Split(", ").Select(c => "r." + c))}, r.voided_at
            """, MapReview, ct, Sql.Time(at)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> VoidLocalDeveloperApprovalsAsync(DateTimeOffset at, CancellationToken ct) =>
        await ListAsync($"""
            UPDATE changeset_reviews r SET voided_at = $1
            FROM changesets c
            WHERE r.kind = 'approved' AND r.voided_at IS NULL AND r.actor ->> 'id' = $2
              AND c.id = r.changeset_id AND c.state NOT IN ('published', 'abandoned')
            RETURNING {string.Join(", ", ReviewColumns.Split(", ").Select(c => "r." + c))}, r.voided_at
            """, MapReview, ct, Sql.Time(at), Sql.Text(Operations.Actor.LocalDeveloperId)).ConfigureAwait(false);

    public async ValueTask InsertReviewAsync(ChangesetReviewRow review, CancellationToken ct) =>
        await WriteAsync($"INSERT INTO changeset_reviews ({ReviewColumns.Replace("::text", "", StringComparison.Ordinal)}, seen) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", ct,
            Sql.Uuid(review.Id), Sql.Uuid(review.ChangesetId), Sql.Text(review.Kind), Sql.Text(review.ContentHash), Sql.NullableFullActor(review.Actor), Sql.Text(review.Method),
            Sql.Text(review.Comment), Sql.Time(review.At), Sql.NullableJsonb(review.Seen)).ConfigureAwait(false);

    public async ValueTask RecordAuthorsAsync(IReadOnlyCollection<ChangesetAuthorRow> authors, CancellationToken ct)
    {
        foreach (var author in authors)
        {
            // DO NOTHING takes no row lock on a known author (concurrent writes of one actor into one changeset don't wait
            // on each other); the flag is set only the first time an agent's write comes.
            var kind = author.Kind.ToString().ToLowerInvariant();
            await WriteAsync("""
                INSERT INTO changeset_authors (changeset_id, actor_kind, actor_id, agent, first_at, clients)
                VALUES ($1, $2, $3, $4, $5, CASE WHEN $6::text IS NULL THEN '{}'::text[] ELSE ARRAY[$6::text] END)
                ON CONFLICT (changeset_id, actor_kind, actor_id) DO NOTHING
                """, ct, Sql.Uuid(author.ChangesetId), Sql.Text(kind), Sql.Text(author.Id), Sql.Bool(author.Agent), Sql.Time(author.FirstAt),
                Sql.Text(author.Client)).ConfigureAwait(false);
            if (author.Agent || author.Client is not null)
            {
                // Only when something is new (the first agent write, a client not seen yet): a known author's row isn't locked.
                await WriteAsync("""
                    UPDATE changeset_authors SET agent = agent OR $4,
                        clients = CASE WHEN $5::text IS NULL OR $5::text = ANY(clients) THEN clients ELSE array_append(clients, $5::text) END
                    WHERE changeset_id = $1 AND actor_kind = $2 AND actor_id = $3
                      AND ((NOT agent AND $4) OR ($5::text IS NOT NULL AND NOT ($5::text = ANY(clients))))
                    """, ct, Sql.Uuid(author.ChangesetId), Sql.Text(kind), Sql.Text(author.Id), Sql.Bool(author.Agent), Sql.Text(author.Client)).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT changeset_id, actor_kind, actor_id, agent, first_at FROM changeset_authors WHERE changeset_id = $1 ORDER BY first_at, actor_id",
            r => new ChangesetAuthorRow(r.GetGuid(0), Enum.Parse<Aronia.Operations.ActorKind>(r.GetString(1), ignoreCase: true), r.GetString(2), r.GetBoolean(3), r.GetTime(4)), ct,
            Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync("SELECT changeset_id, actor_kind, actor_id, agent, first_at FROM changeset_authors WHERE changeset_id = ANY($1) ORDER BY changeset_id, first_at, actor_id",
            r => new ChangesetAuthorRow(r.GetGuid(0), Enum.Parse<Aronia.Operations.ActorKind>(r.GetString(1), ignoreCase: true), r.GetString(2), r.GetBoolean(3), r.GetTime(4)), ct,
            Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, DateTimeOffset>> GetLastReviewRequestsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        (await ListAsync("""
            SELECT DISTINCT ON (changeset_id) changeset_id, at FROM changeset_reviews
            WHERE changeset_id = ANY($1) AND kind = 'requested' ORDER BY changeset_id, seq DESC
            """, r => (r.GetGuid(0), r.GetTime(1)), ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false)).ToDictionary(x => x.Item1, x => x.Item2);

    public async ValueTask<ChangesetRow?> ClaimDueChangesetAsync(DateTimeOffset now, CancellationToken ct)
    {
        var due = await ListAsync(
            "SELECT id FROM changesets WHERE state = 'scheduled' AND publish_at <= $1 AND (retry_at IS NULL OR retry_at <= $1) ORDER BY publish_at, id",
            r => r.GetGuid(0), ct, Sql.Time(now)).ConfigureAwait(false);
        foreach (var id in due)
        {
            // The caller holds the publish lock, so no other publisher claims it meanwhile; the row is read again after
            // the lock, since a transaction that held it may have changed it.
            if (await LockChangesetAsync(id, exclusive: true, ct).ConfigureAwait(false) is { State: "scheduled" } changeset && changeset.PublishAt <= now && (changeset.RetryAt is null || changeset.RetryAt <= now))
            {
                return changeset;
            }
        }
        return null;
    }

    private const string ChangeColumns = "changeset_id, entry_id, locale, kind, payload, created_at, created_by";

    private static ChangeRow MapChange(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetText(2), r.GetString(3), r.GetObject(4), r.GetTime(5), r.GetActor(6));

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id = $1 ORDER BY entry_id, kind, locale COLLATE \"C\" NULLS FIRST",
            MapChange, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? []
            : await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id = $1 AND entry_id = ANY($2) ORDER BY entry_id, kind, locale COLLATE \"C\" NULLS FIRST",
                MapChange, ct, Sql.Uuid(changesetId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id = ANY($1) ORDER BY changeset_id, entry_id, kind, locale COLLATE \"C\" NULLS FIRST",
            MapChange, ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public async ValueTask<(IReadOnlyList<Guid> Ids, int Total)> ListChangesetEntriesAsync(Guid changesetId, Guid? after, int limit, CancellationToken ct)
    {
        var rows = await ListAsync(
            "WITH ids AS (SELECT entry_id FROM drafts WHERE changeset_id = $1 UNION SELECT entry_id FROM changes WHERE changeset_id = $1) " +
            "SELECT p.entry_id, t.total FROM (SELECT count(*)::int AS total FROM ids) t " +
            "LEFT JOIN LATERAL (SELECT entry_id FROM ids WHERE $2::uuid IS NULL OR entry_id > $2 ORDER BY entry_id LIMIT $3) p ON true",
            r => (Id: r.GetUuid(0), Total: r.GetInt32(1)), ct, Sql.Uuid(changesetId), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false);
        return ([.. rows.Select(r => r.Id).OfType<Guid>()], rows.Count == 0 ? 0 : rows[0].Total);
    }

    public async ValueTask<IReadOnlyList<Guid>> GetChangesetPublishedEntriesAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id FROM versions WHERE changeset_id = $1 AND kind = 'published' ORDER BY entry_id", r => r.GetGuid(0), ct, Sql.Uuid(changesetId))
            .ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetChangesetPublishedVersionsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {VersionColumns} FROM versions WHERE changeset_id = $1 AND kind = 'published' ORDER BY entry_id, locale, number",
            MapVersion, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangeRow>> GetEntryChangesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {string.Join(", ", ChangeColumns.Split(", ").Select(c => "c." + c))} FROM changes c JOIN changesets s ON s.id = c.changeset_id " +
            "WHERE c.entry_id = $1 AND s.state NOT IN ('published', 'abandoned') ORDER BY c.changeset_id, c.kind, c.locale COLLATE \"C\" NULLS FIRST",
            MapChange, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask InsertChangeAsync(ChangeRow change, CancellationToken ct) =>
        await WriteAsync(
            $"INSERT INTO changes ({ChangeColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT ON CONSTRAINT changes_key DO UPDATE SET payload = EXCLUDED.payload",
            ct, Sql.Uuid(change.ChangesetId), Sql.Uuid(change.EntryId), Sql.Text(change.Locale), Sql.Text(change.Kind), Sql.Jsonb(change.Payload),
            Sql.Time(change.CreatedAt), Sql.Actor(change.CreatedBy)).ConfigureAwait(false);

    public async ValueTask DeleteChangesAsync(Guid changesetId, Guid entryId, string? kind, CancellationToken ct) =>
        await WriteAsync("DELETE FROM changes WHERE changeset_id = $1 AND entry_id = $2 AND ($3::text IS NULL OR kind = $3)",
            ct, Sql.Uuid(changesetId), Sql.Uuid(entryId), Sql.Text(kind)).ConfigureAwait(false);

    public async ValueTask DeleteChangesetContentAsync(Guid changesetId, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM reference_index WHERE draft AND from_changeset_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_documents WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        // Its draft search documents go with them (the indexer would prune them after the event; a search doesn't wait).
        await WriteAsync("DELETE FROM draft_search_documents WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_routes WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM drafts WHERE changeset_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    public async ValueTask DeleteChangesetAsync(Guid changesetId, CancellationToken ct)
    {
        await DeleteChangesetContentAsync(changesetId, ct).ConfigureAwait(false);
        await WriteAsync("DELETE FROM changesets WHERE id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    // Draft documents

    public async ValueTask ReplaceDraftDocumentsAsync(Guid layerId, Guid entryId, IReadOnlyList<DraftDocumentRow> documents, IReadOnlyList<DraftRouteRow> routes,
        Guid? changesetId, long sourceRevision, CancellationToken ct)
    {
        if (layerId == SharedLayer)
        {
            TouchFindKeyTitles(entryId);
        }
        // Draft documents are derived. Another transaction may project the same entry's (a drafted page below a mount or
        // a moved parent, projected again without its lock): its rows are invisible to this DELETE, so the insert upserts.
        // Every statement checks, against what is committed (READ COMMITTED: each statement sees the newest commits),
        // that the drafts projected are still the newest in the layer, so a stale projection never wins.
        const string current = "$9 = coalesce((SELECT max(revision) FROM drafts WHERE entry_id = $3 AND changeset_id IS NOT DISTINCT FROM $12), 0)";
        await WriteAsync("DELETE FROM draft_documents WHERE layer_id = $1 AND entry_id = $2 AND $3 = coalesce((SELECT max(revision) FROM drafts WHERE entry_id = $2 AND changeset_id IS NOT DISTINCT FROM $4), 0)",
            ct, Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Long(sourceRevision), Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync(DeleteProjectedDraftRoutesSql, ct, Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Long(sourceRevision), Sql.Uuid(changesetId)).ConfigureAwait(false);
        foreach (var d in documents)
        {
            await WriteAsync(
                $"""
                INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, doc, ref_ids, cache_tags, schema_hash, published_at, etag, visibility, sort_keys)
                SELECT $1, $2, $3, $4, $5, $6, $7, $8, $10, $11, $13, {EtagOf("$7::jsonb")}, $14, $15 WHERE {current}
                ON CONFLICT ON CONSTRAINT draft_documents_key DO UPDATE SET tombstone = EXCLUDED.tombstone, type = EXCLUDED.type, doc = EXCLUDED.doc,
                    ref_ids = EXCLUDED.ref_ids, cache_tags = EXCLUDED.cache_tags, schema_hash = EXCLUDED.schema_hash, published_at = EXCLUDED.published_at, etag = EXCLUDED.etag,
                    visibility = EXCLUDED.visibility, sort_keys = EXCLUDED.sort_keys
                """,
                ct, Sql.Uuid(d.LayerId), Sql.Text(d.SiteId), Sql.Uuid(d.EntryId), Sql.Text(d.Locale), Sql.Bool(d.Tombstone), Sql.Text(d.Type),
                Sql.Jsonb(d.DocumentJson), Sql.UuidArray(d.RefIds), Sql.Long(sourceRevision), Sql.TextArray(d.CacheTags), Sql.Text(d.SchemaHash), Sql.Uuid(changesetId),
                Sql.Time(d.PublishedAt), Sql.Text(d.Visibility), Sql.NullableJsonbText(d.SortKeysJson)).ConfigureAwait(false);
        }
        foreach (var r in routes)
        {
            await WriteAsync(
                "INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from) " +
                "SELECT $1, $2, $3, $4, $5, $6, $7, $8, $10, $11 WHERE $9 = coalesce((SELECT max(revision) FROM drafts WHERE entry_id = $5 AND changeset_id IS NOT DISTINCT FROM $12), 0)",
                ct, Sql.Uuid(r.LayerId), Sql.Text(r.SiteId), Sql.Text(r.Locale), Sql.Text(r.Path), Sql.Uuid(r.EntryId), Sql.Text(r.Kind), Sql.Time(r.CreatedAt),
                Sql.Text(r.AnchorKey), Sql.Long(sourceRevision), Sql.Uuid(r.AnchorEntryId), Sql.Uuid(r.DerivedFrom), Sql.Uuid(changesetId)).ConfigureAwait(false);
        }
    }

    public async ValueTask DeleteDraftDocumentsAsync(Guid entryId, IReadOnlyCollection<Guid> keep, CancellationToken ct)
    {
        if (!keep.Contains(SharedLayer))
        {
            TouchFindKeyTitles(entryId);
        }
        await WriteAsync("DELETE FROM draft_documents WHERE entry_id = $1 AND NOT (layer_id = ANY($2))", ct, Sql.Uuid(entryId), Sql.UuidArray(keep)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_routes WHERE entry_id = $1 AND derived_from IS NULL AND kind <> 'mount' AND NOT (layer_id = ANY($2))", ct, Sql.Uuid(entryId), Sql.UuidArray(keep)).ConfigureAwait(false);
    }

    public async ValueTask DeleteDraftDocumentsAsync(IReadOnlyDictionary<Guid, IReadOnlyCollection<Guid>> keep, CancellationToken ct)
    {
        if (keep.Count == 0)
        {
            return;
        }
        foreach (var (entryId, layers) in keep)
        {
            if (!layers.Contains(SharedLayer))
            {
                TouchFindKeyTitles(entryId);
            }
        }
        var kept = keep.SelectMany(k => k.Value.Select(layer => (Entry: k.Key, Layer: layer))).ToList();
        NpgsqlParameter[] Values() => [Sql.UuidArray(keep.Keys), Sql.UuidArray([.. kept.Select(k => k.Entry)]), Sql.UuidArray([.. kept.Select(k => k.Layer)])];
        // The entries come by their index; the pairs kept are looked up in a hash of them, never joined.
        const string dropped = "entry_id = ANY($1) AND (entry_id, layer_id) NOT IN (SELECT k.entry_id, k.layer_id FROM unnest($2::uuid[], $3::uuid[]) AS k(entry_id, layer_id))";
        await WriteAsync($"DELETE FROM draft_documents WHERE {dropped}", ct, Values()).ConfigureAwait(false);
        await WriteAsync($"DELETE FROM draft_routes WHERE derived_from IS NULL AND kind <> 'mount' AND {dropped}", ct, Values()).ConfigureAwait(false);
    }
}
