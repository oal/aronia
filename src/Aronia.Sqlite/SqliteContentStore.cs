using Aronia.Content;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Sqlite;

internal sealed partial class SqliteContentStore(SqliteSession session) : SqliteStoreBase(session), IContentStore
{
    public ValueTask AcquirePublishLockAsync(CancellationToken ct) => Session.BecomeWriterAsync(ct);

    // Nothing to hold back: a statement is a function call here, not a round trip.
    public void DeferWrites(bool defer = true)
    {
    }

    public ValueTask FlushWritesAsync(CancellationToken ct) => ValueTask.CompletedTask;

    private const string EntryColumns = "id, type, site_id, lifecycle, created_at, created_by, revision, created_in, singleton_key, visibility, effective_visibility, original_published_at";

    private static EntryRow MapEntry(SqliteDataReader r) =>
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
        ids.Count == 0 ? [] : await ListAsync($"SELECT {EntryColumns} FROM entries WHERE id IN (SELECT value FROM json_each($1))", MapEntry, ct, Sql.UuidArray(ids))
            .ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, string?>> GetEntrySitesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string?>();
        }
        var rows = await ListAsync("SELECT id, site_id FROM entries WHERE id IN (SELECT value FROM json_each($1))", r => (Id: r.GetGuid(0), Site: r.GetText(1)), ct,
            Sql.UuidArray(ids)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.Site);
    }

    /// <summary>An object with only the values under some keys (a JSON array) of a JSON column, read by the keys asked for.</summary>
    private static string OnlyKeys(string column, string keys) =>
        $"(SELECT json_group_object(k.value, json({column} -> k.value)) FROM (SELECT DISTINCT value FROM json_each({keys})) k WHERE {column} -> k.value IS NOT NULL)";

    public async ValueTask<IReadOnlyDictionary<Guid, long>> GetEntrySizesAsync(IReadOnlyCollection<Guid> ids, Guid? changeset, CancellationToken ct, IReadOnlyCollection<string>? onlyKeys = null)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, long>();
        }
        string Data(string column) => onlyKeys is null ? column : OnlyKeys(column, "$3");
        var rows = await ListAsync(
            $"""
            WITH ids(id) AS (SELECT value FROM json_each($1)),
            drafts_size AS (
                SELECT entry_id, sum(length({Data("drafts.data")}) + length(bases) + length(conflicts)) AS size FROM drafts
                WHERE entry_id IN (SELECT id FROM ids) AND (changeset_id IS NULL OR changeset_id = $2)
                GROUP BY entry_id
            ),
            published_size AS (
                SELECT p.entry_id, sum(length({Data("v.data")})) AS size FROM parts p JOIN versions v ON v.id = p.published_version_id
                WHERE p.entry_id IN (SELECT id FROM ids) AND p.published_version_id IS NOT NULL
                GROUP BY p.entry_id
            ),
            last_size AS (
                SELECT entry_id, sum(length({Data("last.data")})) AS size FROM (
                    SELECT p.entry_id, v.data, ROW_NUMBER() OVER (PARTITION BY v.entry_id, v.locale ORDER BY v.number DESC) AS rn
                    FROM versions v JOIN parts p ON p.entry_id = v.entry_id AND p.locale = v.locale
                    WHERE p.entry_id IN (SELECT id FROM ids) AND p.published_version_id IS NULL AND p.first_published_at IS NOT NULL AND v.kind = 'published'
                ) last WHERE rn = 1 GROUP BY entry_id
            )
            SELECT e.id, COALESCE(d.size, 0) + COALESCE(p.size, 0) + COALESCE(l.size, 0)
            FROM entries e JOIN ids ON ids.id = e.id
            LEFT JOIN drafts_size d ON d.entry_id = e.id
            LEFT JOIN published_size p ON p.entry_id = e.id
            LEFT JOIN last_size l ON l.entry_id = e.id
            """,
            r => (Id: r.GetGuid(0), Size: r.GetInt64(1)), ct, [Sql.UuidArray(ids), Sql.Uuid(changeset), .. onlyKeys is null ? Array.Empty<SqliteParameter>() : [Sql.TextArray(onlyKeys)]]).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.Size);
    }

    public async ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> GetEntryInputsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct, IReadOnlyCollection<string>? onlyKeys = null, DraftsOf? only = null)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EntryInputs>();
        }
        string Columns(string columns, string row) =>
            string.Join(", ", columns.Split(", ").Select(c => c == "data" && onlyKeys is not null ? OnlyKeys($"{row}.data", "$2") : $"{row}.{c}"));
        SqliteParameter[] Values() => onlyKeys is null ? [Sql.UuidArray(ids)] : [Sql.UuidArray(ids), Sql.TextArray(onlyKeys)];
        var entries = await ListAsync($"SELECT {EntryColumns} FROM entries WHERE id IN (SELECT value FROM json_each($1))", MapEntry, ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        var parts = (await ListAsync($"SELECT {PartColumns} FROM parts WHERE entry_id IN (SELECT value FROM json_each($1)) ORDER BY entry_id, locale", MapPart, ct, Sql.UuidArray(ids)).ConfigureAwait(false))
            .ToLookup(p => p.EntryId);
        var layers = only is null ? "" : $" AND (d.changeset_id IS NULL OR d.changeset_id = ${(onlyKeys is null ? 2 : 3)})";
        var drafts = (await ListAsync($"SELECT {Columns(DraftColumns, "d")} FROM drafts d WHERE entry_id IN (SELECT value FROM json_each($1)){layers} ORDER BY entry_id, changeset_id NULLS FIRST, locale", MapDraft, ct,
            only is { } read ? [.. Values(), Sql.Uuid(read.Changeset)] : Values()).ConfigureAwait(false)).ToLookup(d => d.EntryId);
        var versions = (await ListAsync(
            $"SELECT {Columns(VersionColumns, "v")} FROM versions v WHERE id IN (SELECT published_version_id FROM parts WHERE entry_id IN (SELECT value FROM json_each($1)) AND published_version_id IS NOT NULL)",
            MapVersion, ct, Values()).ConfigureAwait(false)).ToLookup(v => v.EntryId);
        var last = (await ListAsync(
            $"SELECT {Columns(VersionColumns, "v")} FROM versions v " +
            "JOIN parts p ON p.entry_id = v.entry_id AND p.locale = v.locale " +
            "WHERE p.entry_id IN (SELECT value FROM json_each($1)) AND p.published_version_id IS NULL AND p.first_published_at IS NOT NULL AND v.kind = 'published' " +
            "AND NOT EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.kind = 'published' AND n.number > v.number)",
            MapVersion, ct, Values()).ConfigureAwait(false)).ToLookup(v => v.EntryId);
        // Placements and drafted places in one read: a tree page has one or the other.
        var places = await ListAsync(
            $"SELECT {PlacementColumns}, false FROM placements WHERE entry_id IN (SELECT value FROM json_each($1)) " +
            "UNION ALL SELECT entry_id, parent_id, sort_key, NULL, NULL, NULL, true FROM draft_places WHERE entry_id IN (SELECT value FROM json_each($1))",
            r => r.GetBoolean(6) ? (object)new DraftPlaceRow(r.GetGuid(0), r.GetUuid(1), r.GetText(2)) : MapPlacement(r),
            ct, Sql.UuidArray(ids)).ConfigureAwait(false);
        var placements = new Dictionary<Guid, PlacementRow>();
        var drafted = new Dictionary<Guid, DraftPlaceRow>();
        foreach (var place in places)
        {
            if (place is PlacementRow placement)
            {
                placements.Add(placement.EntryId, placement);
            }
            else
            {
                var draft = (DraftPlaceRow)place;
                drafted.Add(draft.EntryId, draft);
            }
        }
        var changes = (await ListAsync(
            $"SELECT {string.Join(", ", ChangeColumns.Split(", ").Select(c => "c." + c))} FROM changes c JOIN changesets s ON s.id = c.changeset_id " +
            "WHERE c.entry_id IN (SELECT value FROM json_each($1)) AND s.state NOT IN ('published', 'abandoned') ORDER BY c.entry_id, c.changeset_id, c.kind, c.locale NULLS FIRST",
            MapChange, ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToLookup(c => c.EntryId);
        return entries.ToDictionary(e => e.Id, e => new EntryInputs(e, Rows(parts, e.Id), Rows(drafts, e.Id), Rows(versions, e.Id), Rows(last, e.Id),
            placements.GetValueOrDefault(e.Id), Rows(changes, e.Id)) { Place = drafted.GetValueOrDefault(e.Id) });
    }

    private static IReadOnlyList<T> Rows<T>(ILookup<Guid, T> lookup, Guid id) =>
        lookup.Contains(id) ? lookup[id].ToArray() : Array.Empty<T>();

    private readonly HashSet<Guid> _heldEntries = [];

    private static readonly Guid SharedLayer = Guid.Empty;

    private readonly HashSet<Guid> _findKeysTouched = [];

    private readonly HashSet<Guid> _findKeyTitlesTouched = [];

    private readonly HashSet<Guid> _createdEntries = [];

    private readonly HashSet<string> _findKeySitesTouched = new(StringComparer.Ordinal);

    private readonly HashSet<string> _findKeyTreeTypesTouched = new(StringComparer.Ordinal);

    private void TouchFindKeys(Guid entryId) => _findKeysTouched.Add(entryId);

    private void TouchFindKeyTitles(Guid entryId) => _findKeyTitlesTouched.Add(entryId);

    internal void TouchFindKeySites(IEnumerable<string> sites) => _findKeySitesTouched.UnionWith(sites);

    internal void TouchFindKeyTreeTypes(IEnumerable<string> types) => _findKeyTreeTypesTouched.UnionWith(types);

    /// <summary>The entries whose find keys are derived again: by id ($1), type ($2) and site ($3, with the shared entries when $4).</summary>
    private const string FindKeyEntries = """
        SELECT value FROM json_each($1)
        UNION SELECT id FROM entries WHERE type IN (SELECT value FROM json_each($2))
        UNION SELECT id FROM entries WHERE $4 AND (site_id IS NULL OR site_id IN (SELECT value FROM json_each($3)))
        """;

    /// <summary>The entries whose find keys are written, with what a title key is read against.</summary>
    private static readonly string FindKeyTargets = $"""
        SELECT e.id, e.type, e.site_id, e.lifecycle, e.created_at, v.shared, inv.published_version_id, inv.first_published_at,
               coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                        (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)) AS site_locale
        FROM entries e JOIN (SELECT 1 AS shared UNION ALL SELECT 0) v JOIN parts inv ON inv.entry_id = e.id AND inv.locale = ''
        WHERE e.id IN ({FindKeyEntries}) AND e.created_in IS NULL
        """;

    /// <summary>The key map of <see cref="RefreshFindKeys"/>: per target entry, view and locale, the key of the title <c>entry_find_keys</c> reads there.</summary>
    private static readonly string RefreshKeysSql = $"""
        WITH e AS MATERIALIZED (
            {FindKeyTargets}
        ),
        entry_locales AS MATERIALIZED (
            SELECT p.entry_id AS entry_id, p.locale AS locale FROM parts p JOIN e ON e.id = p.entry_id WHERE p.locale <> ''
            UNION SELECT e.id, e.site_locale FROM e WHERE e.site_locale IS NOT NULL
        )
        SELECT e.id, e.shared, l.locale,
               CASE WHEN (e.shared = 1 OR e.first_published_at IS NULL)
                      AND EXISTS (SELECT 1 FROM draft_documents dd
                                  WHERE dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = l.locale AND NOT dd.tombstone)
                    THEN 1 ELSE 0 END AS draft_found,
               CASE WHEN (e.shared = 1 OR e.first_published_at IS NULL) THEN
                   (SELECT dd.head -> 'sys' ->> 'title' FROM draft_documents dd
                    WHERE dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = l.locale AND NOT dd.tombstone
                    ORDER BY dd.site_id NULLS LAST LIMIT 1)
               END AS draft_title,
               CASE WHEN EXISTS (SELECT 1 FROM published_documents pd
                                 WHERE pd.entry_id = e.id AND pd.locale = l.locale)
                    THEN 1 ELSE 0 END AS published_found,
               (SELECT pd.head -> 'sys' ->> 'title' FROM published_documents pd
                WHERE pd.entry_id = e.id AND pd.locale = l.locale ORDER BY pd.site_id NULLS LAST LIMIT 1) AS published_title
        FROM e JOIN entry_locales l ON l.entry_id = e.id
        """;

    private static readonly string InsertFindKeys = $"""
        WITH e AS MATERIALIZED (
            {FindKeyTargets}
        ),
        l AS MATERIALIZED (
            SELECT e.*, coalesce(
                (SELECT lp.locale FROM parts lp
                 WHERE lp.entry_id = e.id AND lp.locale <> ''
                   AND (lp.published_version_id IS NOT NULL
                        OR ((e.shared OR e.first_published_at IS NULL)
                            AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = lp.locale AND d.changeset_id IS NULL)))
                 ORDER BY lp.locale = e.site_locale DESC, lp.locale LIMIT 1),
                e.site_locale) AS title_locale
            FROM e
        ),
        k AS MATERIALIZED (
            SELECT l.*, km.key AS default_key,
                   (SELECT max(w.at) FROM (
                        SELECT d.updated_at AS at FROM drafts d WHERE l.shared AND d.entry_id = l.id AND d.changeset_id IS NULL
                        UNION ALL
                        SELECT pv.created_at FROM parts vp JOIN versions pv ON pv.id = vp.published_version_id WHERE vp.entry_id = l.id) w) AS edited_at,
                   l.shared AND EXISTS (SELECT 1 FROM tree_types tt WHERE tt.type = l.type)
                       AND NOT EXISTS (SELECT 1 FROM placements pl WHERE pl.entry_id = l.id) AS unplaced
            FROM l LEFT JOIN temp.entry_find_keymap km ON km.entry_id = l.id AND km.shared = l.shared AND km.locale = l.title_locale
        )
        INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key)
        SELECT k.id, k.shared, p.locale, k.type, k.site_id, k.lifecycle,
               CASE WHEN k.published_version_id IS NULL OR (p.locale <> '' AND p.published_version_id IS NULL) THEN 'draft'
                    WHEN k.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = k.id AND d.locale IN (p.locale, '') AND d.changeset_id IS NULL
                                              AND json_array_length(d.changed_fields) > 0) THEN 'changed'
                    ELSE 'published' END,
               CASE WHEN p.locale = '' OR p.locale = k.title_locale THEN k.default_key ELSE km.key END,
               k.default_key,
               coalesce(k.edited_at, k.created_at),
               coalesce(CASE WHEN k.shared THEN (SELECT d.updated_by ->> 'id' FROM drafts d WHERE d.entry_id = k.id AND d.locale = p.locale AND d.changeset_id IS NULL) END,
                        (SELECT pv.actor ->> 'id' FROM versions pv WHERE pv.id = p.published_version_id)),
               CASE WHEN k.unplaced AND p.locale = '' THEN coalesce(dp.parent_id, '00000000-0000-0000-0000-000000000000') END,
               CASE WHEN k.unplaced AND p.locale = '' THEN dp.sort_key END
        FROM k JOIN parts p ON p.entry_id = k.id LEFT JOIN temp.entry_find_keymap km ON km.entry_id = k.id AND km.shared = k.shared AND km.locale = p.locale
        LEFT JOIN draft_places dp ON dp.entry_id = k.id
        WHERE p.locale = '' OR p.published_version_id IS NOT NULL
              OR (k.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = k.id AND d.locale = p.locale AND d.changeset_id IS NULL))
        """;

    internal async ValueTask RefreshFindKeysAsync(CancellationToken ct)
    {
        if (HasFindKeysToRefresh)
        {
            await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
            RefreshFindKeys();
        }
    }

    private bool HasFindKeysToRefresh => _findKeysTouched.Count > 0 || _findKeyTitlesTouched.Count > 0 || _findKeySitesTouched.Count > 0 || _findKeyTreeTypesTouched.Count > 0;

    /// <summary>The number of batches the last find-keys refresh made (read by tests to hold the work to batches).</summary>
    internal int FindKeyRefreshBatches { get; private set; }

    internal void RefreshFindKeys()
    {
        var ids = _findKeysTouched.Concat(_findKeyTitlesTouched.Where(id => _heldEntries.Contains(id) || _createdEntries.Contains(id))).Distinct().ToArray();
        if (ids.Length == 0 && _findKeySitesTouched.Count == 0 && _findKeyTreeTypesTouched.Count == 0)
        {
            return;
        }
        var (types, sites) = (_findKeyTreeTypesTouched.ToArray(), _findKeySitesTouched.ToArray());
        _findKeysTouched.Clear();
        _findKeyTitlesTouched.Clear();
        _findKeySitesTouched.Clear();
        _findKeyTreeTypesTouched.Clear();
        SqliteParameter[] parameters = [Sql.UuidArray(ids), Sql.TextArray(types), Sql.TextArray(sites), Sql.Bool(sites.Length > 0)];
        FindKeyRefreshBatches = 0;
        Session.Write(db =>
        {
            EnsureFindKeyMap(db);
            var targetIds = db.List($"SELECT DISTINCT value FROM ({FindKeyEntries})", r => r.GetGuid(0), parameters);
            var total = 0;
            foreach (var batch in targetIds.Chunk(1000))
            {
                total += RefreshFindKeysBatch(db, batch);
            }
            return total;
        });
    }

    /// <summary>Recomputes every entry's find keys in batches of about 1 000, for the startup callback after a rebuild.</summary>
    internal void RefreshAllFindKeys()
    {
        FindKeyRefreshBatches = 0;
        Session.Write(db =>
        {
            EnsureFindKeyMap(db);
            var total = 0;
            var after = "";
            while (true)
            {
                var ids = db.List("SELECT id FROM entries WHERE id > $1 ORDER BY id LIMIT 1000", r => r.GetGuid(0), Sql.Text(after));
                if (ids.Count == 0)
                {
                    return total;
                }
                total += RefreshFindKeysBatch(db, ids);
                after = ids[^1].ToString();
            }
        });
    }

    private static void EnsureFindKeyMap(SqliteDb db) =>
        db.Execute("CREATE TEMP TABLE IF NOT EXISTS entry_find_keymap (entry_id TEXT NOT NULL, shared INTEGER NOT NULL, locale TEXT NOT NULL, key TEXT, PRIMARY KEY (entry_id, shared, locale)) WITHOUT ROWID");

    private int RefreshFindKeysBatch(SqliteDb db, IReadOnlyList<Guid> ids)
    {
        SqliteParameter[] parameters = [Sql.UuidArray(ids), Sql.TextArray([]), Sql.TextArray([]), Sql.Bool(false)];
        var rows = db.List(RefreshKeysSql, r => (Id: r.GetGuid(0), Shared: r.GetInt64(1), Locale: r.GetString(2),
            DraftFound: r.GetInt32(3) != 0, Draft: r.GetText(4), PublishedFound: r.GetInt32(5) != 0, Published: r.GetText(6)), parameters);
        var keys = new JsonArray();
        foreach (var row in rows)
        {
            var title = row.DraftFound ? row.Draft : row.PublishedFound ? row.Published : null;
            keys.Add((JsonNode)new JsonArray(JsonValue.Create(row.Id.ToString()), JsonValue.Create(row.Shared), JsonValue.Create(row.Locale),
                JsonValue.Create(DocumentSortKeys.TitleKey(title, row.Locale))));
        }
        db.Execute("DELETE FROM temp.entry_find_keymap");
        db.Execute("INSERT INTO temp.entry_find_keymap (entry_id, shared, locale, key) SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3 FROM json_each($1)",
            Sql.Text(keys.ToJsonString()));
        var deleted = db.Execute($"DELETE FROM entry_find_keys WHERE entry_id IN ({FindKeyEntries})", parameters);
        var inserted = db.Execute(InsertFindKeys, parameters);
        FindKeyRefreshBatches++;
        return deleted + inserted;
    }

    // Every lock of the core is the one right to write: whoever has it is alone, so the locks' order can't deadlock and the
    // rule that they come before a transaction's first write (ADR 0022) has nothing left to protect.
    public async ValueTask<EntryRow?> LockEntryAsync(Guid id, CancellationToken ct)
    {
        await LockEntriesAsync([id], ct).ConfigureAwait(false);
        return await GetEntryAsync(id, ct).ConfigureAwait(false);
    }

    public async ValueTask LockEntriesAsync(IReadOnlyList<Guid> sortedIds, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        if (Session.Wrote && sortedIds.Any(id => !_heldEntries.Contains(id)))
        {
            throw TooLate("Entry locks");
        }
        _heldEntries.UnionWith(sortedIds);
    }

    /// <summary>One writer can't get this wrong here, but the same code on Postgres can: the rule holds on both (ADR 0022).</summary>
    private static InvalidOperationException TooLate(string locks) => new($"{locks} were taken after the transaction's first write; take them before any write (ADR 0022).");

    private readonly HashSet<(string, Guid?, Guid?)> _heldPlacements = [];

    public ValueTask LockPlacementAsync(string siteId, Guid? layer, Guid? parentId, bool beforeWrites, CancellationToken ct)
    {
        if (_heldPlacements.Add((siteId, layer, parentId)) && beforeWrites && Session.Wrote)
        {
            throw TooLate("Placement locks");
        }
        return Session.BecomeWriterAsync(ct);
    }

    public async ValueTask<long> NextRevisionAsync(Guid id, CancellationToken ct) =>
        (await WriteListAsync("UPDATE entries SET revision = revision + 1 WHERE id = $1 RETURNING revision", r => r.GetInt64(0), ct, Sql.Uuid(id)).ConfigureAwait(false))[0];

    public async ValueTask<IReadOnlyDictionary<Guid, EntryHead>> GetEntryHeadsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (await ListAsync(
            "SELECT id, type, site_id, lifecycle, created_in FROM entries WHERE id IN (SELECT value FROM json_each($1))",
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
                   coalesce((SELECT group_concat(DISTINCT v.locale)
                             FROM (
                                 SELECT DISTINCT p.locale FROM parts p
                                 WHERE p.entry_id = e.id AND p.locale <> '' AND p.published_version_id IS NOT NULL
                                 UNION
                                 SELECT d.locale FROM drafts d
                                 WHERE d.entry_id = e.id AND d.locale <> '' AND (d.changeset_id IS NULL OR d.changeset_id = $2)
                             ) v), '')
            FROM entries e
            WHERE e.id IN (SELECT value FROM json_each($1)) AND e.lifecycle = 'active'
            """,
            r => new EntryVariantsRow(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetUuid(3),
                r.GetText(4) is { Length: > 0 } locales ? [.. locales.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)] : []),
            ct, Sql.UuidArray(ids), Sql.Uuid(layer)).ConfigureAwait(false);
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

    public async ValueTask<IReadOnlyDictionary<Guid, string>> GetEffectiveVisibilitiesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? new Dictionary<Guid, string>() :
        (await ListAsync("SELECT id, effective_visibility FROM entries WHERE id IN (SELECT value FROM json_each($1))", r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(ids)).ConfigureAwait(false))
            .ToDictionary(x => x.Item1, x => x.Item2);

    public async ValueTask SetLifecycleAsync(Guid id, string lifecycle, CancellationToken ct)
    {
        TouchFindKeys(id);
        await WriteAsync("UPDATE entries SET lifecycle = $2 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(lifecycle)).ConfigureAwait(false);
    }

    private const string PartColumns =
        "entry_id, locale, published_version_id, published_at, first_published_at, revision, field_revisions, created_at, updated_at, published_revision, published_field_revisions, " +
        "publish_until, publish_until_failure, publish_until_retry_at, publish_until_attempts, created_revision";

    private static PartRow MapPart(SqliteDataReader r) =>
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
        await ListAsync($"SELECT {PartColumns} FROM parts WHERE entry_id = $1 ORDER BY locale", MapPart, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PartUntilRow>> GetPublishUntilAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            "SELECT entry_id, locale, published_version_id IS NOT NULL, publish_until, publish_until_retry_at, publish_until_attempts, publish_until_failure " +
            "FROM parts WHERE entry_id IN (SELECT value FROM json_each($1)) AND publish_until IS NOT NULL",
            r => new PartUntilRow(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetObject(6)),
            ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PartUntilRow>> GetDuePublishUntilAsync(DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            "SELECT entry_id, locale, published_version_id IS NOT NULL, publish_until, publish_until_retry_at, publish_until_attempts, publish_until_failure " +
            "FROM parts WHERE published_version_id IS NOT NULL AND publish_until IS NOT NULL AND publish_until <= $1 " +
            "AND (publish_until_retry_at IS NULL OR publish_until_retry_at <= $1) ORDER BY publish_until, entry_id, locale",
            r => new PartUntilRow(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetTimeOrNull(3), r.GetTimeOrNull(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetObject(6)),
            ct, Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask<bool> HasDuePublishUntilAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT 1 FROM parts WHERE published_version_id IS NOT NULL AND publish_until IS NOT NULL AND publish_until <= $1 " +
            "AND (publish_until_retry_at IS NULL OR publish_until_retry_at <= $1) LIMIT 1", r => r.GetInt32(0), ct, Sql.Time(now)).ConfigureAwait(false)).Count > 0;

    private const string DraftColumns = "entry_id, locale, changeset_id, revision, data, parent_id, changed_fields, bases, conflicts, updated_by, updated_at, field_revisions, beside, carried_only";

    private static DraftRow MapDraft(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetInt64(3), r.GetObject(4), r.GetUuid(5),
            r.GetTexts(6), r.GetObject(7), r.GetArray(8), r.GetActor(9), r.GetTime(10))
        {
            FieldRevisions = r.IsDBNull(11) ? null : r.GetObject(11),
            Beside = r.IsDBNull(12) ? null : r.GetObject(12),
            CarriedOnly = r.GetInt32(13) != 0,
        };

    public async ValueTask<IReadOnlyList<DraftRow>> GetSharedDraftsAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"SELECT {DraftColumns} FROM drafts WHERE entry_id = $1 AND changeset_id IS NULL ORDER BY locale", MapDraft, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    // One writer at a time: a transaction that writes has nothing to wait for.
    public async ValueTask<IReadOnlyList<DraftRow>> GetDraftsAsync(Guid entryId, CancellationToken ct, bool forUpdate = false) =>
        await ListAsync($"SELECT {DraftColumns} FROM drafts WHERE entry_id = $1 ORDER BY changeset_id NULLS FIRST, locale", MapDraft, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    /// <summary>A changeset's drafts are read with only the fields they change, for its content hash; the entry inputs have them whole.</summary>
    private static readonly string ChangedDraftColumns = DraftColumns.Replace("data", OnlyKeys("data", "changed_fields"), StringComparison.Ordinal);

    public async ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangedDraftColumns} FROM drafts WHERE changeset_id = $1 ORDER BY entry_id, locale", MapDraft, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid EntryId, string Locale)>> GetChangesetDraftPartsAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0
            ? []
            : await ListAsync("SELECT entry_id, locale FROM drafts WHERE changeset_id = $1 AND entry_id IN (SELECT value FROM json_each($2)) ORDER BY entry_id, locale",
                r => (r.GetGuid(0), r.GetString(1)), ct, Sql.Uuid(changesetId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRow>> GetChangesetDraftsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangedDraftColumns} FROM drafts WHERE changeset_id IN (SELECT value FROM json_each($1)) ORDER BY changeset_id, entry_id, locale", MapDraft, ct,
            Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    private const string VersionColumns = "id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at, reason, note, visibility, draft_revision, beside";

    private static VersionRow MapVersion(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetObject(5), r.GetUuid(6), r.GetString(7),
            r.GetGuids(8), r.GetUuid(9), r.GetActor(10), r.GetTime(11))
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
        var columns = VersionColumns.Replace("data", "'{}'", StringComparison.Ordinal);
        var parameters = new List<SqliteParameter> { Sql.Uuid(entryId), Sql.Int(limit) };
        var prefix = "";
        if (audience is not null)
        {
            // Each distinct changeset of the entry's history is decided once, in a materialized CTE, before the outer filter:
            // one correlated EXISTS per row would read the changeset's rows (and its checkpoints) again for every row.
            parameters.Add(Sql.TextArray(audience.Sites));
            parameters.Add(Sql.Text(audience.Kind.ToString().ToLowerInvariant()));
            parameters.Add(Sql.Text(audience.Id));
            var p = parameters.Count;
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

    public async ValueTask<IReadOnlyList<VersionRow>> GetVersionsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await ListAsync($"SELECT {VersionColumns} FROM versions WHERE id IN (SELECT value FROM json_each($1))", MapVersion, ct, Sql.UuidArray(ids)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetLastVersionsAsync(Guid entryId, IReadOnlyCollection<string> locales, CancellationToken ct) =>
        locales.Count == 0 ? [] : await ListAsync(
            $"SELECT {VersionColumns} FROM versions v WHERE entry_id = $1 AND locale IN (SELECT value FROM json_each($2)) AND kind = 'published' " +
            "AND NOT EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.kind = 'published' AND n.number > v.number) ORDER BY locale",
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
            ON CONFLICT (entry_id, locale, coalesce(changeset_id, '')) DO UPDATE SET
                revision = EXCLUDED.revision, data = EXCLUDED.data, parent_id = EXCLUDED.parent_id,
                changed_fields = EXCLUDED.changed_fields, bases = EXCLUDED.bases,
                conflicts = EXCLUDED.conflicts, updated_by = EXCLUDED.updated_by, updated_at = EXCLUDED.updated_at,
                field_revisions = EXCLUDED.field_revisions, beside = NULL, carried_only = EXCLUDED.carried_only
            """,
            ct, Sql.Uuid(draft.EntryId), Sql.Text(draft.Locale), Sql.Long(draft.Revision), Sql.Jsonb(draft.Data), Sql.Uuid(draft.ParentId),
            Sql.TextArray(draft.ChangedFields), Sql.Jsonb(draft.Bases), Sql.Jsonb(draft.Conflicts),
            Sql.Actor(draft.UpdatedBy), Sql.Time(draft.UpdatedAt), Sql.Uuid(draft.ChangesetId), Sql.NullableJsonb(draft.FieldRevisions),
            new SqliteParameter { Value = draft.CarriedOnly ? 1 : 0 }).ConfigureAwait(false);
    }

    public async ValueTask RecordBesideAsync(Guid entryId, Guid? changesetId, long revision, CancellationToken ct) =>
        await WriteAsync(
            """
            UPDATE drafts AS d SET beside = (SELECT json_group_object(p.locale, coalesce(o.revision, p.published_version_id,
                    (SELECT v.id FROM versions v WHERE v.entry_id = p.entry_id AND v.locale = p.locale AND v.kind = 'published' ORDER BY v.number DESC LIMIT 1)))
                FROM parts p LEFT JOIN drafts o ON o.entry_id = p.entry_id AND o.locale = p.locale AND o.changeset_id IS $2
                WHERE p.entry_id = $1 AND p.locale <> d.locale AND (p.locale = '' OR d.locale = ''))
            WHERE d.entry_id = $1 AND d.changeset_id IS $2 AND d.revision = $3
            """,
            ct, Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Long(revision)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<VersionRow>> GetCheckpointsOfDraftsAsync(Guid entryId, IReadOnlyCollection<long> revisions, CancellationToken ct) =>
        revisions.Count == 0 ? [] : await ListAsync(
            $"SELECT {VersionColumns.Replace("data", "'{}'", StringComparison.Ordinal)} FROM versions WHERE entry_id = $1 AND kind = 'checkpoint' AND draft_revision IN (SELECT value FROM json_each($2)) ORDER BY number DESC",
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

    public async ValueTask UpsertPublishedDocumentAsync(PublishedDocumentRow document, CancellationToken ct)
    {
        TouchFindKeyTitles(document.EntryId);
        await WriteAsync(
            $"""
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, ref_ids, cache_tags, schema_hash, published_at, etag, parent_id, sort_key, sort_keys, visibility)
            SELECT $1, $2, $3, $4, $5, $9, $6, $7, $8, etag($5), p.parent_id, p.sort_key, $10, e.effective_visibility
            FROM entries e LEFT JOIN placements p ON p.entry_id = e.id AND p.site_id = $1
            WHERE e.id = $2
            ON CONFLICT (coalesce(site_id, ''), entry_id, locale) DO UPDATE SET
                type = EXCLUDED.type, doc = EXCLUDED.doc, ref_ids = EXCLUDED.ref_ids, cache_tags = EXCLUDED.cache_tags,
                schema_hash = EXCLUDED.schema_hash, published_at = EXCLUDED.published_at, etag = EXCLUDED.etag,
                parent_id = EXCLUDED.parent_id, sort_key = EXCLUDED.sort_key, sort_keys = EXCLUDED.sort_keys, visibility = EXCLUDED.visibility
            """,
            ct, Sql.Text(document.SiteId), Sql.Uuid(document.EntryId), Sql.Text(document.Locale), Sql.Text(document.Type),
            Sql.Jsonb(document.DocumentJson), Sql.TextArray(document.CacheTags), Sql.Text(document.SchemaHash),
            Sql.Time(document.PublishedAt), Sql.UuidArray(document.RefIds), Sql.Text(document.SortKeysJson)).ConfigureAwait(false);
    }

    public async ValueTask DeletePublishedDocumentsAsync(Guid entryId, IReadOnlyCollection<DocumentKey> keep, CancellationToken ct)
    {
        TouchFindKeyTitles(entryId);
        await WriteAsync(
            """
            DELETE FROM published_documents AS d
            WHERE d.entry_id = $1
              AND NOT EXISTS (SELECT 1 FROM json_each($2) k
                              WHERE k.value ->> 0 IS d.site_id AND k.value ->> 1 = d.locale)
            """,
            ct, Sql.Uuid(entryId), Sql.Jsonb(new JsonArray([.. keep.Select(k => new JsonArray(k.SiteId, k.Locale))]))).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<ReferencedRow>> GetReferencedAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid>? whole,
        CancellationToken ct) =>
        ValueTask.FromResult(Session.Read(db => Referenced.Read(db, Aronia.Query.ReadSource.Published, siteId, locales, ids, whole, null), ct));

    public async ValueTask<IReadOnlyDictionary<Guid, long>> GetReferencedSizesAsync(string? siteId, IReadOnlyList<string> locales, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? new Dictionary<Guid, long>() : (await ListAsync(
            """
            SELECT entry_id, size FROM (
                SELECT d.entry_id, length(d.doc) AS size, row_number() OVER (PARTITION BY d.entry_id ORDER BY chain.key, d.site_id IS NULL) AS rn
                FROM published_documents d JOIN json_each($3) chain ON chain.value = d.locale
                WHERE d.entry_id IN (SELECT value FROM json_each($1)) AND ($2 IS NULL OR d.site_id = $2 OR d.site_id IS NULL)
            ) WHERE rn = 1
            """,
            r => (Id: r.GetGuid(0), Size: r.GetInt64(1)), ct, Sql.UuidArray(ids), Sql.Text(siteId), Sql.TextArray(locales)).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Size);

    private const string ReferenceColumns = "from_entry_id, from_locale, from_version_id, from_changeset_id, draft, published, field_path, to_entry_id, kind, required, latest";

    /// <summary>The columns with the referring entry's type after them (<see cref="MapTypedReference"/>).</summary>
    private const string TypedReferenceColumns = ReferenceColumns + ", (SELECT t.type FROM entries t WHERE t.id = from_entry_id)";

    private static ReferenceRow MapReference(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetUuid(3), r.GetBoolean(4), r.GetBoolean(5), r.GetString(6), r.GetGuid(7), r.GetString(8), r.GetBoolean(9))
        {
            Latest = r.GetBoolean(10),
        };

    private static ReferenceRow MapTypedReference(SqliteDataReader r) => MapReference(r) with { FromType = r.GetString(11) };

    public async ValueTask ReplaceDraftReferencesAsync(Guid entryId, string locale, Guid? changesetId, IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        await WriteAsync(
            "DELETE FROM reference_index WHERE draft AND from_entry_id = $1 AND from_locale = $2 AND from_changeset_id IS NOT DISTINCT FROM $3",
            ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId)).ConfigureAwait(false);
        await InsertReferencesAsync(rows, ct).ConfigureAwait(false);
    }

    public ValueTask InsertVersionReferencesAsync(IReadOnlyList<ReferenceRow> rows, CancellationToken ct) => InsertReferencesAsync(rows, ct);

    private async ValueTask InsertReferencesAsync(IReadOnlyList<ReferenceRow> rows, CancellationToken ct)
    {
        foreach (var r in rows)
        {
            await WriteAsync($"INSERT INTO reference_index ({ReferenceColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)", ct,
                Sql.Uuid(r.FromEntryId), Sql.Text(r.FromLocale), Sql.Uuid(r.FromVersionId), Sql.Uuid(r.FromChangesetId), Sql.Bool(r.Draft), Sql.Bool(r.Published),
                Sql.Text(r.FieldPath), Sql.Uuid(r.ToEntryId), Sql.Text(r.Kind), Sql.Bool(r.Required), Sql.Bool(r.Latest)).ConfigureAwait(false);
        }
    }

    /// <summary>Each branch finds its rows by an index of its own: SQLite reads the whole table for an OR of them, and every publish runs this.</summary>
    internal const string SetPublishedReferencesSql = """
        UPDATE reference_index SET published = (from_version_id IS NOT DISTINCT FROM $3), latest = (from_version_id IS NOT DISTINCT FROM $4)
        WHERE NOT draft AND from_entry_id = $1 AND from_locale = $2 AND id IN (
            SELECT id FROM reference_index WHERE from_entry_id = $1 AND published
            UNION ALL SELECT id FROM reference_index WHERE from_entry_id = $1 AND latest
            UNION ALL SELECT id FROM reference_index WHERE from_version_id IN ($3, $4, $5))
        """;

    public async ValueTask SetPublishedReferencesAsync(Guid entryId, string locale, Guid? publishedVersionId, Guid latestVersionId, Guid? previousVersionId,
        CancellationToken ct) =>
        await WriteAsync(
            SetPublishedReferencesSql, ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(publishedVersionId), Sql.Uuid(latestVersionId), Sql.Uuid(previousVersionId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ReferenceRow>> GetReferencesToAsync(Guid entryId, bool publishedOnly, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {TypedReferenceColumns} FROM reference_index WHERE to_entry_id = $1 AND (published OR (draft AND NOT $2)) " +
            "ORDER BY from_entry_id, from_locale, draft, field_path",
            MapTypedReference, ct, Sql.Uuid(entryId), Sql.Bool(publishedOnly)).ConfigureAwait(false);

    public async ValueTask SetCreatedInAsync(Guid entryId, Guid? changesetId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("UPDATE entries SET created_in = $2 WHERE id = $1", ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

    private const string ChangesetColumns =
        "id, title, description, kind, owner, owner_key, state, publish_at, scheduled_by, content_hash, failure, version, created_at, updated_at, published_at, " +
        "attempts, retry_at";

    private static ChangesetRow MapChangeset(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetText(2), r.GetString(3), r.GetActor(4), r.GetText(5), r.GetString(6), r.GetTimeOrNull(7),
            r.IsDBNull(8) ? null : r.GetFullActor(8), r.GetText(9), r.IsDBNull(10) ? null : r.GetObject(10), r.GetInt64(11), r.GetTime(12), r.GetTime(13),
            r.GetTimeOrNull(14))
        {
            Attempts = r.GetInt32(15),
            RetryAt = r.GetTimeOrNull(16),
        };

    private static SqliteParameter[] ChangesetParameters(ChangesetRow c) =>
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
            : (await ListAsync($"SELECT {ChangesetColumns} FROM changesets WHERE id IN (SELECT value FROM json_each($1))", MapChangeset, ct, Sql.UuidArray(ids)).ConfigureAwait(false))
                .ToDictionary(c => c.Id);

    public async ValueTask<ChangesetRow?> LockChangesetAsync(Guid id, bool exclusive, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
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
        SqliteParameter[] parameters =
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
            $"SELECT {ChangesetColumns} FROM changesets c WHERE ($1 IS NULL OR state IN (SELECT value FROM json_each($1))) AND ($2 IS NULL OR kind = $2) " +
            (byPublishAt
                ? "AND state IN ('scheduled', 'failed') AND publish_at IS NOT NULL AND ($4 IS NULL OR (publish_at, id) > ($4, $5)) "
                : "AND ($4 IS NULL OR (updated_at, id) < ($4, $5)) ") +
            "AND ($6 IS NULL OR owner ->> 'id' = $6) " +
            "AND ($7 IS NULL OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_id = $7)) " +
            "AND ($8 IS NULL OR NOT EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_kind = $8 AND a.actor_id = $9)) " +
            "AND ($10 IS NULL OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND ($7 IS NULL OR a.actor_id = $7) AND EXISTS (SELECT 1 FROM json_each(a.clients) j WHERE j.value = $10))) " +
            // Touches the site: a draft, a recorded change or a published version (what a published changeset leaves; checkpoints don't count) of one of its entries.
            "AND ($11 IS NULL OR EXISTS (SELECT 1 FROM drafts d JOIN entries e ON e.id = d.entry_id WHERE d.changeset_id = c.id AND e.site_id = $11) " +
            "OR EXISTS (SELECT 1 FROM changes x JOIN entries e ON e.id = x.entry_id WHERE x.changeset_id = c.id AND e.site_id = $11) " +
            "OR EXISTS (SELECT 1 FROM versions v JOIN entries e ON e.id = v.entry_id WHERE v.changeset_id = c.id AND v.kind = 'published' AND e.site_id = $11) " +
            "OR (c.closed_sites IS NOT NULL AND EXISTS (SELECT 1 FROM json_each(c.closed_sites) cs WHERE cs.value = $11))) " +
            (filter?.Audience is null ? "" : $"AND {SeenBy("$12", "$13", "$14")} ") +
            (byPublishAt ? "ORDER BY publish_at, id LIMIT $3" : "ORDER BY updated_at DESC, id DESC LIMIT $3");

    public async ValueTask<IReadOnlySet<Guid>> GetSeenChangesetsAsync(IReadOnlyCollection<Guid> changesetIds, ChangesetAudience audience, CancellationToken ct) =>
        changesetIds.Count == 0
            ? new HashSet<Guid>()
            : (await ListAsync($"SELECT c.id FROM changesets c WHERE c.id IN (SELECT value FROM json_each($1)) AND {SeenBy("$2", "$3", "$4")}", r => r.GetGuid(0), ct,
                [Sql.UuidArray(changesetIds), .. AudienceParameters(audience)]).ConfigureAwait(false)).ToHashSet();

    public async ValueTask RecordClosedSitesAsync(Guid changesetId, CancellationToken ct) =>
        await WriteAsync(
            "UPDATE changesets SET closed_sites = (SELECT json_group_array(DISTINCT coalesce(e.site_id, '')) FROM entries e WHERE e.id IN " +
            "(SELECT entry_id FROM drafts WHERE changeset_id = $1 UNION SELECT entry_id FROM changes WHERE changeset_id = $1)) WHERE id = $1",
            ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    private static SqliteParameter[] AudienceParameters(ChangesetAudience audience) =>
        [Sql.TextArray(audience.Sites), Sql.Text(audience.Kind.ToString().ToLowerInvariant()), Sql.Text(audience.Id)];

    /// <summary>
    /// Whether the changeset <c>c</c> is one the audience sees (<see cref="ChangesetAudience"/>; Postgres' store has the same):
    /// theirs, without entries, or with an entry of a site they read. One that has ended goes by the sites it had then.
    /// </summary>
    private static string SeenBy(string sites, string kind, string id)
    {
        string Of(string table, string extra) =>
            $"EXISTS (SELECT 1 FROM {table} x JOIN entries e ON e.id = x.entry_id WHERE x.changeset_id = c.id{extra} AND coalesce(e.site_id, '') IN (SELECT value FROM json_each({sites})))";
        const string Published = " AND x.kind = 'published'";
        return $"((c.owner ->> 'kind' = {kind} AND c.owner ->> 'id' = {id}) " +
            $"OR EXISTS (SELECT 1 FROM changeset_authors a WHERE a.changeset_id = c.id AND a.actor_kind = {kind} AND a.actor_id = {id}) " +
            $"OR CASE WHEN c.closed_sites IS NOT NULL THEN c.closed_sites = '[]' OR EXISTS (SELECT 1 FROM json_each(c.closed_sites) s WHERE s.value IN (SELECT value FROM json_each({sites}))) " +
            $"ELSE {Of("drafts", "")} OR {Of("changes", "")} OR {Of("versions", Published)} " +
            "OR NOT (EXISTS (SELECT 1 FROM drafts x WHERE x.changeset_id = c.id) OR EXISTS (SELECT 1 FROM changes x WHERE x.changeset_id = c.id) " +
            $"OR EXISTS (SELECT 1 FROM versions x WHERE x.changeset_id = c.id{Published})) END)";
    }

    public async ValueTask<IReadOnlyList<ChangesetRow>> GetScheduledChangesetsAsync(CancellationToken ct) =>
        await ListAsync($"SELECT {ChangesetColumns} FROM changesets WHERE state = 'scheduled' ORDER BY publish_at, id", MapChangeset, ct).ConfigureAwait(false);

    public async ValueTask<bool> HasDueChangesetAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT 1 FROM changesets WHERE state = 'scheduled' AND publish_at <= $1 AND (retry_at IS NULL OR retry_at <= $1) LIMIT 1", r => r.GetInt32(0), ct,
            Sql.Time(now)).ConfigureAwait(false)).Count > 0;

    private const string ReviewSelect = "id, changeset_id, kind, content_hash, actor, method, comment, at, voided_at";

    private static ChangesetReviewRow MapReview(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetFullActor(4), r.GetText(5), r.GetText(6), r.GetTime(7)) { VoidedAt = r.IsDBNull(8) ? null : r.GetTime(8) };

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ReviewSelect} FROM changeset_reviews WHERE changeset_id = $1 ORDER BY seq", MapReview, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public ValueTask<ChangesetReviewRow?> GetLastSeenReviewAsync(Guid changesetId, CancellationToken ct) =>
        SingleAsync($"SELECT {ReviewSelect}, seen FROM changeset_reviews WHERE changeset_id = $1 AND seen IS NOT NULL ORDER BY seq DESC LIMIT 1",
            r => MapReview(r) with { Seen = r.GetArray(9) }, ct, Sql.Uuid(changesetId));

    public async ValueTask<IReadOnlyList<ChangesetReviewRow>> GetReviewsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ReviewSelect} FROM changeset_reviews WHERE changeset_id IN (SELECT value FROM json_each($1)) ORDER BY changeset_id, seq", MapReview, ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public async ValueTask RecordAuthorsAsync(IReadOnlyCollection<ChangesetAuthorRow> authors, CancellationToken ct)
    {
        foreach (var author in authors)
        {
            // DO NOTHING takes no row lock on a known author (concurrent writes of one actor into one changeset don't wait
            // on each other); the flag is set only the first time an agent's write comes.
            var kind = author.Kind.ToString().ToLowerInvariant();
            await WriteAsync("""
                INSERT INTO changeset_authors (changeset_id, actor_kind, actor_id, agent, first_at, clients)
                VALUES ($1, $2, $3, $4, $5, CASE WHEN $6 IS NULL THEN '[]' ELSE json_array($6) END)
                ON CONFLICT (changeset_id, actor_kind, actor_id) DO NOTHING
                """, ct, Sql.Uuid(author.ChangesetId), Sql.Text(kind), Sql.Text(author.Id), Sql.Bool(author.Agent), Sql.Time(author.FirstAt),
                Sql.Text(author.Client)).ConfigureAwait(false);
            if (author.Agent || author.Client is not null)
            {
                // Only when something is new (the first agent write, a client not seen yet): a known author's row isn't locked.
                await WriteAsync("""
                    UPDATE changeset_authors SET agent = agent OR $4,
                        clients = CASE WHEN $5 IS NULL OR EXISTS (SELECT 1 FROM json_each(clients) j WHERE j.value = $5) THEN clients ELSE json_insert(clients, '$[#]', $5) END
                    WHERE changeset_id = $1 AND actor_kind = $2 AND actor_id = $3
                      AND ((NOT agent AND $4) OR ($5 IS NOT NULL AND NOT EXISTS (SELECT 1 FROM json_each(clients) j WHERE j.value = $5)))
                    """, ct, Sql.Uuid(author.ChangesetId), Sql.Text(kind), Sql.Text(author.Id), Sql.Bool(author.Agent), Sql.Text(author.Client)).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync("SELECT changeset_id, actor_kind, actor_id, agent, first_at FROM changeset_authors WHERE changeset_id = $1 ORDER BY first_at, actor_id",
            r => new ChangesetAuthorRow(r.GetGuid(0), Enum.Parse<Aronia.Operations.ActorKind>(r.GetString(1), ignoreCase: true), r.GetString(2), r.GetBoolean(3), r.GetTime(4)), ct,
            Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangesetAuthorRow>> GetAuthorsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync("SELECT changeset_id, actor_kind, actor_id, agent, first_at FROM changeset_authors WHERE changeset_id IN (SELECT value FROM json_each($1)) ORDER BY changeset_id, first_at, actor_id",
            r => new ChangesetAuthorRow(r.GetGuid(0), Enum.Parse<Aronia.Operations.ActorKind>(r.GetString(1), ignoreCase: true), r.GetString(2), r.GetBoolean(3), r.GetTime(4)), ct,
            Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, DateTimeOffset>> GetLastReviewRequestsAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        (await ListAsync("""
            SELECT r.changeset_id, r.at FROM changeset_reviews r
            WHERE r.seq IN (SELECT max(m.seq) FROM changeset_reviews m WHERE m.changeset_id IN (SELECT value FROM json_each($1)) AND m.kind = 'requested' GROUP BY m.changeset_id)
            """, r => (r.GetGuid(0), r.GetTime(1)), ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false)).ToDictionary(x => x.Item1, x => x.Item2);

    private const string ChangeColumns = "changeset_id, entry_id, locale, kind, payload, created_at, created_by";

    private static ChangeRow MapChange(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetText(2), r.GetString(3), r.GetObject(4), r.GetTime(5), r.GetActor(6));

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? []
            : await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id = $1 AND entry_id IN (SELECT value FROM json_each($2)) ORDER BY entry_id, kind, locale NULLS FIRST",
                MapChange, ct, Sql.Uuid(changesetId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(Guid changesetId, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id = $1 ORDER BY entry_id, kind, locale NULLS FIRST",
            MapChange, ct, Sql.Uuid(changesetId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<ChangeRow>> GetChangesAsync(IReadOnlyCollection<Guid> changesetIds, CancellationToken ct) =>
        await ListAsync($"SELECT {ChangeColumns} FROM changes WHERE changeset_id IN (SELECT value FROM json_each($1)) ORDER BY changeset_id, entry_id, kind, locale NULLS FIRST",
            MapChange, ct, Sql.UuidArray(changesetIds)).ConfigureAwait(false);

    public async ValueTask<(IReadOnlyList<Guid> Ids, int Total)> ListChangesetEntriesAsync(Guid changesetId, Guid? after, int limit, CancellationToken ct)
    {
        const string ids = "(SELECT entry_id FROM drafts WHERE changeset_id = $1 UNION SELECT entry_id FROM changes WHERE changeset_id = $1)";
        var total = await ListAsync($"SELECT count(*) FROM {ids}", r => r.GetInt32(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        return (await ListAsync($"SELECT entry_id FROM {ids} WHERE $2 IS NULL OR entry_id > $2 ORDER BY entry_id LIMIT $3", r => r.GetGuid(0), ct,
            Sql.Uuid(changesetId), Sql.Uuid(after), Sql.Int(limit)).ConfigureAwait(false), total[0]);
    }

    public async ValueTask<IReadOnlyList<ChangeRow>> GetEntryChangesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {string.Join(", ", ChangeColumns.Split(", ").Select(c => "c." + c))} FROM changes c JOIN changesets s ON s.id = c.changeset_id " +
            "WHERE c.entry_id = $1 AND s.state NOT IN ('published', 'abandoned') ORDER BY c.changeset_id, c.kind, c.locale NULLS FIRST",
            MapChange, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask InsertChangeAsync(ChangeRow change, CancellationToken ct) =>
        await WriteAsync(
            $"INSERT INTO changes ({ChangeColumns}) VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT (changeset_id, entry_id, kind, coalesce(locale, '')) DO UPDATE SET payload = EXCLUDED.payload",
            ct, Sql.Uuid(change.ChangesetId), Sql.Uuid(change.EntryId), Sql.Text(change.Locale), Sql.Text(change.Kind), Sql.Jsonb(change.Payload),
            Sql.Time(change.CreatedAt), Sql.Actor(change.CreatedBy)).ConfigureAwait(false);

    public async ValueTask DeleteChangesetContentAsync(Guid changesetId, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM reference_index WHERE draft AND from_changeset_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_search_documents WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_documents WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_routes WHERE layer_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM drafts WHERE changeset_id = $1", ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
    }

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
        await WriteAsync("DELETE FROM draft_routes WHERE layer_id = $1 AND entry_id = $2 AND kind <> 'mount' AND $3 = coalesce((SELECT max(revision) FROM drafts WHERE entry_id = $2 AND changeset_id IS NOT DISTINCT FROM $4), 0)",
            ct, Sql.Uuid(layerId), Sql.Uuid(entryId), Sql.Long(sourceRevision), Sql.Uuid(changesetId)).ConfigureAwait(false);
        foreach (var d in documents)
        {
            await WriteAsync(
                $"""
                INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, tombstone, type, doc, ref_ids, cache_tags, schema_hash, published_at, etag, visibility, sort_keys)
                SELECT $1, $2, $3, $4, $5, $6, $7, $8, $10, $11, $13, etag($7), $14, $15 WHERE {current}
                ON CONFLICT (layer_id, coalesce(site_id, ''), entry_id, locale) DO UPDATE SET tombstone = EXCLUDED.tombstone, type = EXCLUDED.type, doc = EXCLUDED.doc,
                    ref_ids = EXCLUDED.ref_ids, cache_tags = EXCLUDED.cache_tags, schema_hash = EXCLUDED.schema_hash, published_at = EXCLUDED.published_at, etag = EXCLUDED.etag,
                    visibility = EXCLUDED.visibility, sort_keys = EXCLUDED.sort_keys
                """,
                ct, Sql.Uuid(d.LayerId), Sql.Text(d.SiteId), Sql.Uuid(d.EntryId), Sql.Text(d.Locale), Sql.Bool(d.Tombstone), Sql.Text(d.Type),
                Sql.Jsonb(d.DocumentJson), Sql.UuidArray(d.RefIds), Sql.Long(sourceRevision), Sql.TextArray(d.CacheTags), Sql.Text(d.SchemaHash), Sql.Uuid(changesetId),
                Sql.Time(d.PublishedAt), Sql.Text(d.Visibility), Sql.Text(d.SortKeysJson)).ConfigureAwait(false);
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
        await WriteAsync("DELETE FROM draft_documents WHERE entry_id = $1 AND NOT (layer_id IN (SELECT value FROM json_each($2)))", ct, Sql.Uuid(entryId), Sql.UuidArray(keep)).ConfigureAwait(false);
        await WriteAsync("DELETE FROM draft_routes WHERE entry_id = $1 AND derived_from IS NULL AND kind <> 'mount' AND NOT (layer_id IN (SELECT value FROM json_each($2)))", ct, Sql.Uuid(entryId), Sql.UuidArray(keep)).ConfigureAwait(false);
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
        var kept = keep.SelectMany(k => k.Value.Select(layer => $"{k.Key}/{layer}")).ToList();
        const string dropped = "entry_id IN (SELECT value FROM json_each($1)) AND entry_id || '/' || layer_id NOT IN (SELECT value FROM json_each($2))";
        await WriteAsync($"DELETE FROM draft_documents WHERE {dropped}", ct, Sql.UuidArray(keep.Keys), Sql.TextArray(kept)).ConfigureAwait(false);
        await WriteAsync($"DELETE FROM draft_routes WHERE derived_from IS NULL AND kind <> 'mount' AND {dropped}", ct, Sql.UuidArray(keep.Keys), Sql.TextArray(kept)).ConfigureAwait(false);
    }

    private const string PlacementUntil = "(SELECT json_group_array(json_array(p.locale, p.publish_until)) FROM parts p WHERE p.entry_id = placements.entry_id AND p.publish_until IS NOT NULL)";
    private const string PlacementColumns = "entry_id, parent_id, sort_key, site_id, tree_path, " + PlacementUntil;

    private static PlacementRow MapPlacement(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetUuid(1), r.GetString(2), r.GetString(3))
        {
            TreePath = r.GetString(4),
            PublishUntilTimes = StoredPublishUntil.Parse(r.GetText(5)),
        };

    public ValueTask<PlacementRow?> GetPlacementAsync(Guid entryId, CancellationToken ct) =>
        SingleAsync($"SELECT {PlacementColumns} FROM placements WHERE entry_id = $1", MapPlacement, ct, Sql.Uuid(entryId));

    public async ValueTask<IReadOnlyList<PlacementRow>> GetPlacementsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync($"SELECT {PlacementColumns} FROM placements WHERE entry_id IN (SELECT value FROM json_each($1))", MapPlacement, ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PlacementRow>> GetChildPlacementsAsync(string siteId, Guid? parentId, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {PlacementColumns} FROM placements WHERE site_id = $1 AND parent_id IS NOT DISTINCT FROM $2 ORDER BY sort_key, entry_id",
            MapPlacement, ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false);

    public async ValueTask UpsertPlacementAsync(PlacementRow placement, CancellationToken ct) =>
        await UpsertPlacementAsync(placement, await GetPlacementAsync(placement.EntryId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async ValueTask UpsertPlacementAsync(PlacementRow placement, PlacementRow? old, CancellationToken ct)
    {
        // A page with a placement has no tree_parent in its find keys.
        TouchFindKeys(placement.EntryId);
        await WriteAsync(
            "INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path) VALUES ($1, $2, $3, $4, $5) " +
            "ON CONFLICT (entry_id) DO UPDATE SET parent_id = EXCLUDED.parent_id, sort_key = EXCLUDED.sort_key, site_id = EXCLUDED.site_id, tree_path = EXCLUDED.tree_path",
            ct, Sql.Uuid(placement.EntryId), Sql.Uuid(placement.ParentId), Sql.Text(placement.SortKey), Sql.Text(placement.SiteId), Sql.Text(placement.TreePath)).ConfigureAwait(false);
        // The page's published documents carry its placement in every locale (the tree's index on published_documents).
        await WriteAsync(
            "UPDATE published_documents SET parent_id = $2, sort_key = $3 WHERE entry_id = $1 AND site_id = $4 AND (parent_id, sort_key) IS DISTINCT FROM ($2, $3)",
            ct, Sql.Uuid(placement.EntryId), Sql.Uuid(placement.ParentId), Sql.Text(placement.SortKey), Sql.Text(placement.SiteId)).ConfigureAwait(false);
        if (old is not null && old.TreePath != placement.TreePath)
        {
            // The subtree moves with the page.
            await WriteAsync(
                "UPDATE placements SET tree_path = $2 || substr(tree_path, length($1) + 1) WHERE tree_path > $1 || '/' AND tree_path < $1 || '0'",
                ct, Sql.Text(old.TreePath), Sql.Text(placement.TreePath)).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<Guid>> GetRoutedChildrenAsync(Guid entryId, string siteId, string locale, CancellationToken ct) =>
        await ListAsync(
            "SELECT p.entry_id FROM placements p JOIN routes r ON r.entry_id = p.entry_id AND r.kind = 'canonical' AND r.site_id = $2 AND r.locale = $3 " +
            "WHERE p.parent_id = $1 ORDER BY p.sort_key",
            r => r.GetGuid(0), ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    public async ValueTask<ILookup<Guid, Guid>> GetRoutedChildrenAsync(IReadOnlyCollection<Guid> entryIds, string siteId, string locale, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return Array.Empty<(Guid, Guid)>().ToLookup(x => x.Item1, x => x.Item2);
        }
        var rows = await ListAsync(
            "SELECT p.parent_id, p.entry_id FROM placements p JOIN routes r ON r.entry_id = p.entry_id AND r.kind = 'canonical' AND r.site_id = $2 AND r.locale = $3 " +
            "WHERE p.parent_id IN (SELECT value FROM json_each($1)) ORDER BY p.parent_id, p.sort_key, p.entry_id",
            r => (Parent: r.GetGuid(0), Child: r.GetGuid(1)), ct, Sql.UuidArray(entryIds), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);
        return rows.ToLookup(x => x.Parent, x => x.Child);
    }

    public async ValueTask<TreeChildPage> GetTreeChildrenAsync(string siteId, Guid? parentId, TreeChildRow? after, IReadOnlyCollection<Guid> excluded, int limit,
        CancellationToken ct)
    {
        // Three index ranges, each cut at the limit: placed pages (placements_children; siblings never share a key) and
        // pages without a placement by draft key (entry_find_keys_tree), both after the position by key (a placed page
        // before an unplaced one with the same key), then id, unless the position is past them; then pages without a
        // placement or key, by id. Excluded ids are a hashed filter.
        var parent = parentId is null ? "p.parent_id IS NULL" : "p.parent_id = $2";
        var keyed = after is { Group: 1 or 2 } ? "" : $"""
            SELECT * FROM (SELECT 0 AS g, p.sort_key AS k, p.entry_id, 0 AS r FROM placements p
             WHERE p.site_id = $1 AND {parent} AND ($3 IS NULL OR (p.sort_key >= $3 AND (p.sort_key > $3 OR ($8 = 0 AND p.entry_id > $4))))
               AND p.entry_id NOT IN (SELECT value FROM json_each($6))
             ORDER BY p.sort_key LIMIT $7)
            UNION ALL
            SELECT * FROM (SELECT 3, k.tree_key, k.entry_id, 1 FROM entry_find_keys k
             WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000') AND k.lifecycle = 'active'
               AND k.tree_key IS NOT NULL AND ($3 IS NULL OR (k.tree_key >= $3 AND (k.tree_key > $3 OR $8 = 0 OR k.entry_id > $4)))
               AND k.entry_id NOT IN (SELECT value FROM json_each($6))
             ORDER BY k.tree_key, k.entry_id LIMIT $7)
            UNION ALL
            """;
        var keyless = """
            SELECT * FROM (SELECT 2, '', k.entry_id, 2 FROM entry_find_keys k
             WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000') AND k.lifecycle = 'active'
               AND k.tree_key IS NULL AND ($5 IS NULL OR k.entry_id > $5) AND k.entry_id NOT IN (SELECT value FROM json_each($6))
             ORDER BY k.entry_id LIMIT $7)
            """;
        var keyedAfter = after is { Group: 0 or 3 } ? after : null;
        var rows = await ListAsync(keyed + "\n" + keyless, r => (Row: new TreeChildRow(r.GetInt32(0), r.GetString(1), r.GetGuid(2)), Range: r.GetInt32(3)), ct,
            Sql.Text(siteId), Sql.Uuid(parentId), Sql.Text(keyedAfter?.Key), Sql.Uuid(keyedAfter?.EntryId),
            Sql.Uuid(after is { Group: 2 } ? after.EntryId : null), Sql.UuidArray(excluded), Sql.Int(limit), Sql.Int(keyedAfter?.Group ?? 0)).ConfigureAwait(false);
        var complete = rows.GroupBy(r => r.Range).All(g => g.Count() < limit);
        return new TreeChildPage([.. rows.Select(r => r.Row)], complete);
    }

    public async ValueTask<int> CountTreeChildrenAsync(string siteId, Guid? parentId, IReadOnlyCollection<Guid> excluded, int limit, CancellationToken ct)
    {
        // GetTreeChildrenAsync's ranges, with nothing read beside the indexes while nothing is excluded.
        string Without(string id) => excluded.Count == 0 ? "" : $"AND {id} NOT IN (SELECT value FROM json_each($3))";
        var rows = await ListAsync(
            $"""
            SELECT (SELECT count(*) FROM (SELECT 1 FROM placements p
                     WHERE p.site_id = $1 AND {(parentId is null ? "p.parent_id IS NULL" : "p.parent_id = $2")} {Without("p.entry_id")} LIMIT $4) placed)
                 + (SELECT count(*) FROM (SELECT 1 FROM entry_find_keys k
                     WHERE k.site_id = $1 AND k.tree_parent = coalesce($2, '00000000-0000-0000-0000-000000000000') AND k.lifecycle = 'active' {Without("k.entry_id")} LIMIT $4) unplaced)
            """,
            r => r.GetInt32(0), ct, Sql.Text(siteId), Sql.Uuid(parentId), Sql.UuidArray(excluded), Sql.Int(limit)).ConfigureAwait(false);
        return rows[0];
    }

    public async ValueTask<IReadOnlyList<PlacementRow>> GetDraftChildrenAsync(string siteId, Guid? parentId, CancellationToken ct) =>
        await ListAsync(
            $"""
            SELECT dp.entry_id, dp.parent_id, dp.sort_key FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
            WHERE {(parentId is null ? "dp.parent_id IS NULL" : "dp.parent_id = $2")} AND dp.sort_key IS NOT NULL
              AND e.site_id = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL
            ORDER BY dp.sort_key, dp.entry_id
            """,
            r => new PlacementRow(r.GetGuid(0), r.GetUuid(1), r.GetString(2), siteId), ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false);

    public async ValueTask<string?> GetLastChildKeyAsync(string siteId, Guid? parentId, CancellationToken ct) =>
        (await ListAsync(
            """
            SELECT max(k) FROM (
                SELECT max(p.sort_key) AS k FROM placements p WHERE p.site_id = $1 AND p.parent_id IS $2
                UNION ALL
                SELECT max(dp.sort_key) FROM draft_places dp JOIN entries e ON e.id = dp.entry_id
                WHERE dp.parent_id IS $2 AND e.site_id = $1 AND e.lifecycle = 'active' AND e.created_in IS NULL)
            """,
            r => r.GetText(0), ct, Sql.Text(siteId), Sql.Uuid(parentId)).ConfigureAwait(false))[0];

    public async ValueTask<string?> GetLastChangedChildKeyAsync(Guid changesetId, Guid? parentId, Guid excluding, CancellationToken ct)
    {
        var rows = await ListAsync(
            $"""
            SELECT c.payload ->> 'sortKey' FROM changes c
            WHERE c.changeset_id = $1 AND c.kind IN ('create', 'move') AND c.payload ->> 'parent' {(parentId is null ? "IS NULL" : "= $2")}
              AND c.payload ->> 'sortKey' > '' AND c.entry_id <> $3
            ORDER BY c.payload ->> 'sortKey' DESC LIMIT 1
            """,
            r => r.GetString(0), ct, Sql.Uuid(changesetId), Sql.Text(parentId?.ToString()), Sql.Uuid(excluding)).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public async ValueTask<IReadOnlySet<Guid>> GetTreeParentsAsync(string siteId, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> excluded, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new HashSet<Guid>();
        }
        var rows = await ListAsync(
            """
            SELECT x.value FROM json_each($2) x
            WHERE EXISTS (SELECT 1 FROM placements p WHERE p.site_id = $1 AND p.parent_id = x.value AND p.entry_id NOT IN (SELECT value FROM json_each($3)) )
               OR EXISTS (SELECT 1 FROM entry_find_keys k WHERE k.site_id = $1 AND k.tree_parent = x.value AND k.lifecycle = 'active' AND k.entry_id NOT IN (SELECT value FROM json_each($3)))
            """,
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.UuidArray(ids), Sql.UuidArray(excluded)).ConfigureAwait(false);
        return rows.ToHashSet();
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] :
        await ListAsync($"{RouteSelect} WHERE r.entry_id IN (SELECT value FROM json_each($1)) AND r.kind = 'canonical' ORDER BY r.entry_id, r.site_id, r.locale", MapRoute, ct, Sql.UuidArray(entryIds))
            .ConfigureAwait(false);

    // There are no round trips to save here: many are asked one by one.
    public async ValueTask<ILookup<Guid, Guid>> GetSubtreesAsync(IReadOnlyList<Guid> entryIds, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return Array.Empty<(Guid, Guid)>().ToLookup(x => x.Item1, x => x.Item2);
        }
        var rows = await ListAsync(
            "SELECT r.value, p.entry_id FROM json_each($1) r JOIN placements t ON t.entry_id = r.value " +
            "JOIN placements p ON p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0' ORDER BY r.value, p.entry_id",
            r => (Root: r.GetGuid(0), Entry: r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);
        return rows.ToLookup(r => r.Root, r => r.Entry);
    }

    public async ValueTask<IReadOnlyList<Guid>> GetSubtreeAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync(
            "SELECT p.entry_id FROM placements p, placements t WHERE t.entry_id = $1 AND p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0' ORDER BY p.entry_id",
            r => r.GetGuid(0), ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<int> GetTreeDepthAsync(Guid entryId, Guid? changesetId, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH RECURSIVE up(id) AS (
                SELECT $1
                UNION
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'move')
                        THEN (SELECT c.payload ->> 'parent' FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'move')
                    WHEN EXISTS (SELECT 1 FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'create')
                        THEN (SELECT c.payload ->> 'parent' FROM changes c WHERE c.changeset_id = $2 AND c.entry_id = up.id AND c.kind = 'create')
                    WHEN EXISTS (SELECT 1 FROM placements p WHERE p.entry_id = up.id) THEN (SELECT p.parent_id FROM placements p WHERE p.entry_id = up.id)
                    ELSE (SELECT d.parent_id FROM draft_places d WHERE d.entry_id = up.id)
                END
                FROM up WHERE up.id IS NOT NULL)
            SELECT count(id) - 1 FROM up
            """,
            r => (int)r.GetInt64(0), ct, Sql.Uuid(entryId), Sql.Uuid(changesetId)).ConfigureAwait(false))[0];

    public async ValueTask<bool> IsTreeDeeperAsync(string siteId, Guid entryId, Guid? changesetId, int levels, CancellationToken ct) =>
        (await ListAsync(
            """
            WITH RECURSIVE changed(entry_id, parent_id) AS MATERIALIZED (
                SELECT c.entry_id, c.payload ->> 'parent' FROM changes c WHERE c.changeset_id = $2 AND (c.kind = 'move'
                    OR (c.kind = 'create' AND NOT EXISTS (SELECT 1 FROM changes m WHERE m.changeset_id = $2 AND m.entry_id = c.entry_id AND m.kind = 'move')))),
            down(id, depth) AS (
                SELECT $1, 0
                UNION
                SELECT p.entry_id, down.depth + 1 FROM down CROSS JOIN placements p
                WHERE down.depth <= $4 AND p.site_id = $3 AND p.parent_id = down.id AND p.entry_id NOT IN (SELECT entry_id FROM changed)
                UNION
                SELECT d.entry_id, down.depth + 1 FROM down CROSS JOIN draft_places d
                WHERE down.depth <= $4 AND d.parent_id = down.id AND d.entry_id NOT IN (SELECT entry_id FROM changed)
                UNION
                SELECT c.entry_id, down.depth + 1 FROM down CROSS JOIN changed c WHERE down.depth <= $4 AND c.parent_id = down.id)
            SELECT EXISTS (SELECT 1 FROM down WHERE depth > $4)
            """,
            r => r.GetBoolean(0), ct, Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Text(siteId), Sql.Int(levels)).ConfigureAwait(false))[0];

    public ValueTask<DraftPlaceRow?> GetDraftPlaceAsync(Guid entryId, CancellationToken ct) =>
        SingleAsync("SELECT entry_id, parent_id, sort_key FROM draft_places WHERE entry_id = $1", r => new DraftPlaceRow(r.GetGuid(0), r.GetUuid(1), r.GetText(2)), ct,
            Sql.Uuid(entryId));

    public async ValueTask SetDraftPlaceAsync(Guid entryId, Guid? parentId, string? sortKey, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync(
            "INSERT INTO draft_places (entry_id, parent_id, sort_key) VALUES ($1, $2, $3) " +
            "ON CONFLICT (entry_id) DO UPDATE SET parent_id = EXCLUDED.parent_id, sort_key = coalesce(EXCLUDED.sort_key, draft_places.sort_key)",
            ct, Sql.Uuid(entryId), Sql.Uuid(parentId), Sql.Text(sortKey)).ConfigureAwait(false);
    }

    public async ValueTask DeleteDraftPlaceAsync(Guid entryId, CancellationToken ct)
    {
        TouchFindKeys(entryId);
        await WriteAsync("DELETE FROM draft_places WHERE entry_id = $1", ct, Sql.Uuid(entryId)).ConfigureAwait(false);
    }

    public async ValueTask DeleteHistoryRedirectsAsync(string siteId, string locale, string path, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'redirect' AND source_entry_id IS NULL",
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)).ConfigureAwait(false);

    private const string RouteSelect = """
        SELECT r.site_id, r.locale,
               CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END,
               r.entry_id, r.kind, r.created_at, coalesce(r.anchor_key, a.anchor_key), coalesce(r.anchor_entry_id, a.anchor_entry_id), a.path,
               r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id
        FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
        """;

    internal static RouteRow MapRoute(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetTime(5))
        {
            AnchorKey = r.GetText(6),
            AnchorEntryId = r.GetUuid(7),
            AnchorPath = r.GetText(8),
            Status = r.IsDBNull(9) ? null : r.GetInt32(9),
            Location = r.GetText(10),
            SourceEntryId = r.GetUuid(11),
            ExpiresAt = r.GetTimeOrNull(12),
            Id = r.GetUuid(13),
            AnchorRouteId = r.GetUuid(14),
        };

    public async ValueTask<IReadOnlyList<RouteRow>> GetCanonicalRoutesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind = 'canonical' ORDER BY r.site_id, r.locale", MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetHistoryRedirectsAsync(string siteId, HistoryRedirectPosition? after, int limit, DateTimeOffset now, CancellationToken ct)
    {
        // Each kind has an index of its own (site, locale, path): a range of each, cut at the limit.
        var position = after is null ? "" : "AND (r.locale, r.path, r.id) > ($4, $5, $6)";
        string Of(string kind, string index) => $"""
            SELECT * FROM (
                SELECT r.* FROM routes r INDEXED BY {index}
                WHERE r.site_id = $1 AND r.kind = '{kind}' AND r.source_entry_id IS NULL AND (r.expires_at IS NULL OR r.expires_at > $2) {position}
                ORDER BY r.locale, r.path, r.id LIMIT $3) {index}
            """;
        SqliteParameter[] parameters = [Sql.Text(siteId), Sql.Time(now), Sql.Int(limit),
            .. after is null ? (SqliteParameter[])[] : [Sql.Text(after.Locale), Sql.Text(after.Path), Sql.Uuid(after.Id)]];
        return await ListAsync(
            $"""
            SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id,
                   r.expires_at, r.id, r.anchor_route_id
            FROM ({Of(RouteRow.Redirect, "routes_redirect")} UNION ALL {Of(RouteRow.PrefixRedirect, "routes_prefix_redirect")}) r
            LEFT JOIN routes a ON a.id = r.anchor_route_id
            ORDER BY r.locale, r.path, r.id LIMIT $3
            """, MapRoute, ct, parameters).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetRouteHistoryAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind = 'redirect' ORDER BY r.created_at DESC, r.id DESC",
            MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<PublicationEventRow>> GetPublicationEventsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            """
            SELECT entry_id, position, type, changeset_id, payload, at FROM events
            WHERE entry_id IN (SELECT value FROM json_each($1)) AND type IN ('entry.published', 'entry.unpublished', 'entry.deleted', 'entry.restored')
            ORDER BY entry_id, position
            """,
            r => new PublicationEventRow(r.GetGuid(0), r.GetInt64(1), r.GetString(2), r.GetUuid(3), r.GetObject(4), r.GetTime(5)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask SaveVersionOverlayAsync(VersionOverlayRow overlay, IReadOnlyList<StoredOverlayDocument> documents, IReadOnlyList<Aronia.Query.OverlayRoute> routes,
        CancellationToken ct)
    {
        await ExecuteAsync(
            """
            INSERT INTO version_overlays (layer_id, changeset_id, side, site_id, schema_hash, built_at, last_used_at) VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (layer_id) DO UPDATE SET built_at = EXCLUDED.built_at, last_used_at = EXCLUDED.last_used_at
            """, ct, Sql.Uuid(overlay.LayerId), Sql.Uuid(overlay.ChangesetId), Sql.Text(overlay.Side), Sql.Text(overlay.SiteId), Sql.Text(overlay.SchemaHash),
            Sql.Time(overlay.BuiltAt), Sql.Time(overlay.LastUsedAt)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM overlay_documents WHERE layer_id = $1", ct, Sql.Uuid(overlay.LayerId)).ConfigureAwait(false);
        await ExecuteAsync("DELETE FROM overlay_routes WHERE layer_id = $1", ct, Sql.Uuid(overlay.LayerId)).ConfigureAwait(false);
        foreach (var (d, key) in documents)
        {
            await ExecuteAsync(
                """
                INSERT INTO overlay_documents (layer_id, site_id, entry_id, locale, tombstone, type, visibility, doc, published_at, sort_key, sort_keys)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
                """, ct, Sql.Uuid(overlay.LayerId), Sql.Text(d.SiteId), Sql.Uuid(d.EntryId), Sql.Text(d.Locale), Sql.Bool(d.Tombstone), Sql.Text(d.Type),
                Sql.Text(d.Visibility), Sql.Jsonb(d.DocumentJson), Sql.Time(d.PublishedAt), Sql.Text(key), Sql.Text(d.SortKeysJson)).ConfigureAwait(false);
        }
        foreach (var r in routes)
        {
            await ExecuteAsync(
                """
                INSERT INTO overlay_routes (layer_id, site_id, locale, entry_id, path, anchor_key, anchor_entry_id, anchor_path) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                """, ct, Sql.Uuid(overlay.LayerId), Sql.Text(r.SiteId), Sql.Text(r.Locale), Sql.Uuid(r.EntryId), Sql.Text(r.Path), Sql.Text(r.AnchorKey),
                Sql.Uuid(r.AnchorEntryId), Sql.Text(r.AnchorPath)).ConfigureAwait(false);
        }
    }

    public ValueTask<VersionOverlayRow?> GetVersionOverlayAsync(Guid layerId, CancellationToken ct) =>
        SingleAsync("SELECT layer_id, changeset_id, side, site_id, schema_hash, built_at, last_used_at FROM version_overlays WHERE layer_id = $1",
            r => new VersionOverlayRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetTime(5), r.GetTime(6)), ct, Sql.Uuid(layerId));

    // One statement is enough here: SQLite has one writer, so a preview.createToken's build and its token commit wholly before or
    // after it (Postgres's needs two, see PostgresContentStore).
    public ValueTask<int> PruneVersionOverlaysAsync(string appliedHash, DateTimeOffset usedBefore, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(
            """
            DELETE FROM version_overlays AS v
            WHERE v.last_used_at < $2
               OR (v.schema_hash <> $1 AND NOT EXISTS (
                   SELECT 1 FROM api_tokens t WHERE t.kind = 'preview' AND t.revoked_at IS NULL AND (t.expires_at IS NULL OR t.expires_at > $3)
                   AND t.details -> 'versions' ->> 'overlay' = v.layer_id))
            """, ct, Sql.Text(appliedHash), Sql.Time(usedBefore), Sql.Time(now));

    public async ValueTask<IReadOnlyList<RouteRow>> GetEntryRoutesAsync(Guid entryId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.entry_id = $1 AND r.kind IN ('canonical', 'fallback') ORDER BY r.site_id, r.locale, r.kind",
            MapRoute, ct, Sql.Uuid(entryId)).ConfigureAwait(false);

    public ValueTask<RouteRow?> GetCanonicalRouteAsync(string siteId, string locale, Guid entryId, CancellationToken ct) =>
        SingleAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.entry_id = $3 AND r.kind = 'canonical'",
            MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId));

    public ValueTask<RouteRow?> GetCanonicalRouteWithUntilAsync(string siteId, string locale, Guid entryId, CancellationToken ct) =>
        SingleAsync($"""
            SELECT r.site_id, r.locale,
                   CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END,
                   r.entry_id, r.kind, r.created_at, coalesce(r.anchor_key, a.anchor_key), coalesce(r.anchor_entry_id, a.anchor_entry_id), a.path,
                   r.status, r.location, r.source_entry_id, r.expires_at, r.id, r.anchor_route_id,
                   (SELECT json_group_array(json_array(p.locale, p.publish_until)) FROM parts p
                    WHERE p.entry_id = r.entry_id AND p.publish_until IS NOT NULL)
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.entry_id = $3 AND r.kind = 'canonical'
            """,
            r => MapRoute(r) with { PublishUntilTimes = StoredPublishUntil.Parse(r.GetText(15)) },
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId));

    /// <summary>
    /// The routes of a kind (<c>$4</c>) that serve a full path. The kind is written <c>+$4</c>: compared with the bare parameter, a partial
    /// index on <c>kind</c> makes SQLite plan by its value, and prepare the statement again each time one is bound.
    /// </summary>
    internal const string HoldersSql = """
        SELECT r.site_id, r.locale, r.path, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, NULL AS anchor_path, r.status, r.location, r.source_entry_id, r.expires_at,
               r.id, r.anchor_route_id
        FROM routes r
        WHERE r.site_id = $1 AND r.locale = $2 AND r.kind = +$4 AND r.anchor_route_id IS NULL AND r.path = $3
        UNION ALL
        SELECT r.site_id, r.locale, $3, r.entry_id, r.kind, r.created_at, r.anchor_key, r.anchor_entry_id, a.path, r.status, r.location, r.source_entry_id, r.expires_at,
               r.id, r.anchor_route_id
        FROM routes a
        JOIN routes r ON r.anchor_route_id = a.id AND r.kind = +$4
                     AND r.path = CASE WHEN a.path = '/' THEN substr($3, 2) ELSE substr($3, length(a.path) + 2) END
        WHERE a.site_id = $1 AND a.locale = $2 AND a.kind IN ('mount', 'anchor') AND a.path IN (SELECT value FROM json_each($5))
        """;

    public async ValueTask<IReadOnlyList<RouteRow>> FindRouteHoldersAsync(string siteId, string locale, string path, CancellationToken ct) =>
        await ListAsync(HoldersSql, MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Text(RouteRow.Canonical),
            Sql.TextArray(Aronia.Content.RoutePaths.Prefixes(path))).ConfigureAwait(false);

    public async ValueTask DeleteEntryRouteAsync(string siteId, string locale, Guid entryId, string kind, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND entry_id = $3 AND kind = $4",
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId), Sql.Text(kind)).ConfigureAwait(false);

    public async ValueTask InsertEntryRouteAsync(RouteRow route, CancellationToken ct)
    {
        Guid? anchorId = null;
        if (route.AnchorKey is { } key)
        {
            anchorId = await AnchorIdAsync(route.SiteId, route.Locale, key, route.AnchorEntryId, ct).ConfigureAwait(false);
            if (anchorId is null)
            {
                if (route.AnchorEntryId is not { } anchorEntry || route.AnchorPath is null)
                {
                    throw new InvalidOperationException($"The anchor '{key}' of a route in {route.SiteId}/{route.Locale} doesn't exist; mounts are written before the routes below them.");
                }
                // A reference prefix's anchor row is created with the first route below it.
                anchorId = await InsertAnchorRowAsync(RouteRow.Anchor, route.SiteId, route.Locale, route.AnchorPath, anchorEntry, key, anchorEntry, route.CreatedAt, ct).ConfigureAwait(false);
            }
        }
        if (route.Kind is RouteRow.Canonical or RouteRow.Fallback)
        {
            // A redirect from route history at this path is superseded by the page now there.
            await WriteAsync("DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'redirect' AND source_entry_id IS NULL",
                ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(route.Path)).ConfigureAwait(false);
        }
        await WriteAsync(
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, created_at) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
            ct, Sql.Text(route.SiteId), Sql.Text(route.Locale), Sql.Text(anchorId is null ? route.Path : route.StoredPath), Sql.Uuid(route.EntryId), Sql.Text(route.Kind),
            Sql.Uuid(anchorId), Sql.Text(route.AnchorKey), Sql.Uuid(route.AnchorEntryId), Sql.Int(route.Status), Sql.Time(route.CreatedAt)).ConfigureAwait(false);
    }

    public async ValueTask InsertRedirectAsync(RouteRow redirect, CancellationToken ct)
    {
        var anchorId = redirect.AnchorKey is { } key ? await AnchorIdAsync(redirect.SiteId, redirect.Locale, key, redirect.AnchorEntryId, ct).ConfigureAwait(false) : null;
        await WriteAsync(
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, location, source_entry_id, expires_at, created_at) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)",
            ct, Sql.Text(redirect.SiteId), Sql.Text(redirect.Locale), Sql.Text(redirect.Path), Sql.Uuid(redirect.EntryId), Sql.Text(redirect.Kind), Sql.Uuid(anchorId),
            Sql.Text(redirect.AnchorKey), Sql.Uuid(redirect.AnchorEntryId), Sql.Int(redirect.Status), Sql.Text(redirect.Location), Sql.Uuid(redirect.SourceEntryId),
            Sql.Time(redirect.ExpiresAt), Sql.Time(redirect.CreatedAt)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AnchorPrefixRedirect>> GetPrefixRedirectsAsync(IReadOnlyCollection<Guid> anchorIds, CancellationToken ct) =>
        anchorIds.Count == 0 ? [] :
        // By the index of prefix redirects, of which there are few: the one of anchored routes has every page below the anchor.
        await ListAsync(
            """
            SELECT r.anchor_route_id, r.path, r.created_at, r.expires_at FROM routes r INDEXED BY routes_prefix_redirect
            WHERE r.kind = 'prefixRedirect' AND r.anchor_route_id IN (SELECT value FROM json_each($1))
            """,
            r => new AnchorPrefixRedirect(r.GetGuid(0), r.GetString(1), r.GetTime(2), r.GetTimeOrNull(3)), ct, Sql.UuidArray(anchorIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> GetPathsBehindPrefixRedirectsAsync(string siteId, string locale, IReadOnlyCollection<string> paths, IReadOnlyCollection<Guid> exceptAnchors,
        DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT x.path, c.path, c.entry_id, x.created_at, x.expires_at, c.kind
            FROM routes x INDEXED BY routes_prefix_redirect
            CROSS JOIN routes c INDEXED BY routes_anchored ON c.anchor_route_id = x.anchor_route_id AND c.kind IN ('canonical', 'fallback') AND c.created_at < x.created_at
            WHERE x.site_id = $1 AND x.locale = $2 AND x.path IN (SELECT value FROM json_each($3)) AND x.kind = 'prefixRedirect' AND x.source_entry_id IS NULL
              AND x.anchor_route_id NOT IN (SELECT value FROM json_each($4)) AND (x.expires_at IS NULL OR x.expires_at > $5)
            ORDER BY x.path, CASE WHEN c.kind = 'canonical' THEN 0 ELSE 1 END, c.entry_id
            """,
            r => new RouteRow(siteId, locale, RouteRow.Join(r.GetString(0), r.GetString(1)), r.GetGuid(2), RouteRow.Redirect, r.GetTime(3))
            {
                AnchorPath = r.GetString(0), LeftKind = r.GetString(5), Status = 301, ExpiresAt = r.GetTimeOrNull(4),
            },
            ct, Sql.Text(siteId), Sql.Text(locale), Sql.TextArray(paths), Sql.UuidArray(exceptAnchors), Sql.Time(now)).ConfigureAwait(false);

    public async ValueTask DeletePrefixRedirectsAsync(Guid anchorId, IReadOnlyCollection<string> paths, CancellationToken ct) =>
        await WriteAsync("DELETE FROM routes WHERE anchor_route_id = $1 AND kind = 'prefixRedirect' AND path IN (SELECT value FROM json_each($2))", ct,
            Sql.Uuid(anchorId), Sql.TextArray(paths)).ConfigureAwait(false);

    private const string DeleteHistoryRedirectsForWriteSql =
        """
        DELETE FROM routes WHERE id IN (
            SELECT h.id
            FROM (
                SELECT value ->> 0 AS site_id, value ->> 1 AS locale, value ->> 2 AS path, value ->> 7 AS replaces, value ->> 9 AS prefixes
                FROM json_each($1)) k
            CROSS JOIN routes h INDEXED BY routes_redirect ON h.site_id = k.site_id AND h.locale = k.locale AND h.path = k.path
                                                           AND h.kind = 'redirect' AND h.source_entry_id IS NULL
            WHERE CAST(k.replaces AS INTEGER) = 1
               OR EXISTS (SELECT 1 FROM routes r INDEXED BY routes_full_path WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path
                                                                                AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL)
               OR EXISTS (SELECT 1 FROM routes a INDEXED BY routes_anchor_lookup
                          JOIN routes r INDEXED BY routes_anchored ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                            AND r.path = CASE WHEN a.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(a.path) + 2) END
                          WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                            AND a.path IN (SELECT value FROM json_each(k.prefixes)))
        )
        """;

    private const string InsertHistoryRedirectsSql =
        """
        INSERT INTO routes (site_id, locale, path, entry_id, kind, status, expires_at, created_at)
        SELECT k.site_id, k.locale, k.path, k.entry_id, 'redirect', 301, k.expires_at, k.created_at
        FROM (
            SELECT value ->> 0 AS site_id, value ->> 1 AS locale, value ->> 2 AS path, value ->> 3 AS entry_id, value ->> 4 AS left_kind,
                   value ->> 5 AS created_at, value ->> 6 AS expires_at, value ->> 7 AS replaces, value ->> 8 AS anchor_path, value ->> 9 AS prefixes
            FROM json_each($1)) k
        WHERE NOT EXISTS (SELECT 1 FROM routes r INDEXED BY routes_full_path WHERE r.site_id = k.site_id AND r.locale = k.locale AND r.path = k.path
                                                                                AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL)
          AND NOT EXISTS (SELECT 1 FROM routes a INDEXED BY routes_anchor_lookup
                          JOIN routes r INDEXED BY routes_anchored ON r.anchor_route_id = a.id AND r.kind IN ('canonical', 'fallback')
                            AND r.path = CASE WHEN a.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(a.path) + 2) END
                          WHERE a.site_id = k.site_id AND a.locale = k.locale AND a.kind IN ('mount', 'anchor')
                            AND a.path IN (SELECT value FROM json_each(k.prefixes)))
          AND ((
              (CAST(k.replaces AS INTEGER) = 1 OR NOT EXISTS (SELECT 1 FROM routes x INDEXED BY routes_redirect WHERE x.site_id = k.site_id AND x.locale = k.locale AND x.path = k.path
                                                                              AND x.kind = 'redirect' AND x.source_entry_id IS NULL))
              AND NOT EXISTS (SELECT 1 FROM routes p INDEXED BY routes_prefix_redirect
                              WHERE p.site_id = k.site_id AND p.locale = k.locale AND p.kind = 'prefixRedirect'
                                AND p.path IN (SELECT value FROM json_each(k.prefixes))
                                AND CASE WHEN p.source_entry_id IS NOT NULL THEN NOT (CAST(k.replaces AS INTEGER) = 1) AND length(p.path) >= length(k.anchor_path)
                                    ELSE p.created_at >= k.created_at AND EXISTS (
                                        SELECT 1 FROM routes c INDEXED BY routes_anchored WHERE c.anchor_route_id = p.anchor_route_id AND c.kind IN ('canonical', 'fallback')
                                          AND (c.kind = 'canonical' OR (k.left_kind = 'fallback' AND c.entry_id <= k.entry_id)) AND c.created_at < p.created_at
                                          AND c.path = CASE WHEN p.path = '/' THEN substr(k.path, 2) ELSE substr(k.path, length(p.path) + 2) END) END)))
        """;

    public async ValueTask WriteHistoryRedirectsAsync(IReadOnlyList<RouteHistoryRow> redirects, CancellationToken ct)
    {
        if (redirects.Count == 0)
        {
            return;
        }
        var rows = redirects.Select(r => new string?[]
        {
            r.SiteId, r.Locale, r.Path, Sql.Id(r.EntryId), r.LeftKind, Sql.TimeText(r.CreatedAt),
            r.ExpiresAt is { } expiry ? Sql.TimeText(expiry) : null, r.Replaces ? "1" : "0", r.AnchorPath ?? "",
            new JsonArray([.. RoutePaths.Prefixes(r.Path).Select(x => (JsonNode?)x)]).ToJsonString(),
        }).ToArray();
        await WriteAsync(DeleteHistoryRedirectsForWriteSql, ct, Sql.TextRows(rows)).ConfigureAwait(false);
        await WriteAsync(InsertHistoryRedirectsSql, ct, Sql.TextRows(rows)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<IReadOnlyList<MovedRoute>>> MoveDescendantRoutesAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken ct)
    {
        var moved = new List<IReadOnlyList<MovedRoute>>(moves.Count);
        foreach (var move in moves)
        {
            moved.Add(await MoveBelowAsync(move.SiteId, move.Locale, move.EntryId, move.OldPath, move.NewPath, move.Excluding, ct).ConfigureAwait(false));
        }
        return moved;
    }

    private async ValueTask<IReadOnlyList<MovedRoute>> MoveBelowAsync(string siteId, string locale, Guid entryId, string oldPath, string newPath,
        IReadOnlyCollection<Guid> excludingSubtrees, CancellationToken ct)
    {
        // Postgres does this in one statement whose parts write; here each part is a statement, over the rows the first one finds.
        var oldPrefix = oldPath == "/" ? "" : oldPath;
        var newPrefix = newPath == "/" ? "" : newPath;
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        var rows = await ListAsync(
            """
            SELECT r.id, r.path, r.kind, r.entry_id, p.tree_path FROM routes r JOIN placements p ON p.entry_id = r.entry_id
            WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('canonical', 'fallback') AND r.anchor_route_id IS NULL
              AND r.entry_id IN (SELECT p.entry_id FROM placements p, placements t WHERE t.entry_id = $3 AND p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0')
              AND substr(r.path, 1, length($4) + 1) = $4 || '/'
            ORDER BY r.path, CASE WHEN r.kind = 'canonical' THEN 0 ELSE 1 END, r.entry_id
            """,
            r => (Id: r.GetGuid(0), Path: r.GetString(1), Kind: r.GetString(2), Entry: r.GetGuid(3), TreePath: r.GetString(4)), ct,
            Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId), Sql.Text(oldPrefix)).ConfigureAwait(false);
        // A tree path names every page down to the entry itself.
        var excluded = excludingSubtrees.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal);
        var moved = new List<MovedRoute>();
        foreach (var row in rows.Where(r => excluded.Count == 0 || !r.TreePath.Split('/').Any(excluded.Contains)))
        {
            var path = newPrefix + row.Path[oldPrefix.Length..];
            await WriteAsync("UPDATE routes SET path = $2 WHERE id = $1", ct, Sql.Uuid(row.Id), Sql.Text(path)).ConfigureAwait(false);
            moved.Add(new MovedRoute(row.Entry, row.Path, row.Kind));
            if (row.Kind != RouteRow.Canonical)
            {
                continue;
            }
            // The text snippets are excerpted from is still this document's: only its URL changes.
            await WriteAsync(
                """
                UPDATE search_documents AS s SET snippet_etag = etag(json_set(d.doc, '$.sys.url', $4)) FROM published_documents d
                WHERE d.entry_id = $1 AND d.site_id = $2 AND d.locale = $3 AND s.entry_id = $1 AND s.site_id = $2 AND s.locale = $3 AND s.snippet_etag = d.etag
                """,
                ct, Sql.Uuid(row.Entry), Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)).ConfigureAwait(false);
            await WriteAsync(
                """
                UPDATE published_documents SET doc = json_set(doc, '$.sys.url', $4), etag = etag(json_set(doc, '$.sys.url', $4))
                WHERE entry_id = $1 AND site_id = $2 AND locale = $3
                """,
                ct, Sql.Uuid(row.Entry), Sql.Text(siteId), Sql.Text(locale), Sql.Text(path)).ConfigureAwait(false);
        }
        return moved;
    }

    public async ValueTask DeleteSupersededRedirectsAsync(string siteId, string locale, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        await WriteAsync(
            """
            DELETE FROM routes WHERE kind = 'redirect' AND source_entry_id IS NULL AND site_id = $2 AND locale = $3 AND path IN (
                SELECT c.path FROM routes c WHERE c.kind IN ('canonical', 'fallback') AND c.anchor_route_id IS NULL AND c.site_id = $2 AND c.locale = $3
                                              AND c.entry_id IN (SELECT value FROM json_each($1)))
            """,
            ct, Sql.UuidArray(entryIds), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    public async ValueTask DeleteSupersededRedirectsBelowAsync(RouteRow anchor, CancellationToken ct)
    {
        // From the redirects below the path (usually none), each looked up among the anchor's routes: there can be many of
        // those.
        var prefix = anchor.Path == "/" ? "" : anchor.Path;
        await WriteAsync(
            """
            DELETE FROM routes AS x
            WHERE x.site_id = $1 AND x.locale = $2 AND x.path >= $3 AND x.path < $4 AND x.kind = 'redirect' AND x.source_entry_id IS NULL
              AND EXISTS (SELECT 1 FROM routes c WHERE c.anchor_route_id = $5 AND c.kind IN ('canonical', 'fallback') AND c.path = substr(x.path, $6))
            """,
            ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(prefix + "/"), Sql.Text(prefix + "0"), Sql.Uuid(anchor.Id), Sql.Int(prefix.Length + 2)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetDescendantRoutesAsync(Guid entryId, string siteId, string locale, CancellationToken ct) =>
        await ListAsync(
            $"""
            {RouteSelect}
            WHERE r.site_id = $2 AND r.locale = $3 AND r.kind = 'canonical' AND r.anchor_route_id IS NULL
              AND r.entry_id IN (SELECT p.entry_id FROM placements p, placements t WHERE t.entry_id = $1 AND p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0')
            ORDER BY r.path
            """,
            MapRoute, ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale)).ConfigureAwait(false);

    private async ValueTask<Guid?> AnchorIdAsync(string siteId, string locale, string key, Guid? anchorEntry, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT id FROM routes WHERE site_id = $1 AND locale = $2 AND anchor_key = $3 AND kind IN ('mount', 'anchor') AND anchor_entry_id IS NOT DISTINCT FROM $4", r => (Guid?)r.GetGuid(0), ct,
            Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry)).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    private async ValueTask<Guid> InsertAnchorRowAsync(string kind, string siteId, string locale, string path, Guid entryId, string key, Guid? anchorEntry, DateTimeOffset now,
        CancellationToken ct)
    {
        return (await WriteListAsync(
            "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_key, anchor_entry_id, created_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8) RETURNING id",
            r => r.GetGuid(0), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(path), Sql.Uuid(entryId), Sql.Text(kind), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Time(now)).ConfigureAwait(false))[0];
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetAnchorsAsync(string siteId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.kind IN ('mount', 'anchor') ORDER BY r.anchor_key, r.locale", MapRoute, ct, Sql.Text(siteId)).ConfigureAwait(false);

    public async ValueTask<string?> SetAnchorAsync(RouteRow anchor, IReadOnlyCollection<Guid> along, DateTimeOffset redirectExpiry, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT id, path, entry_id FROM routes WHERE site_id = $1 AND locale = $2 AND kind = $3 AND anchor_key = $4 AND anchor_entry_id IS NOT DISTINCT FROM $5",
            r => (Id: r.GetGuid(0), Path: r.GetString(1), Entry: r.GetGuid(2)), ct,
            Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(anchor.Kind), Sql.Text(anchor.AnchorKey), Sql.Uuid(anchor.AnchorEntryId)).ConfigureAwait(false);
        (Guid Id, string Path, Guid Entry)? existing = rows.Count > 0 ? rows[0] : null;
        Guid id;
        if (existing is not { } row)
        {
            id = await InsertAnchorRowAsync(anchor.Kind, anchor.SiteId, anchor.Locale, anchor.Path, anchor.EntryId, anchor.AnchorKey!, anchor.AnchorEntryId, anchor.CreatedAt, ct).ConfigureAwait(false);
        }
        else
        {
            id = row.Id;
            if (row.Path == anchor.Path && row.Entry == anchor.EntryId)
            {
                return row.Path;
            }
            await WriteAsync("UPDATE routes SET path = $2, entry_id = $3 WHERE id = $1", ct, Sql.Uuid(id), Sql.Text(anchor.Path), Sql.Uuid(anchor.EntryId)).ConfigureAwait(false);
            if (row.Path != anchor.Path)
            {
                // One prefix redirect for everything below the old path.
                await DeleteLeftBehindAsync(row.Path).ConfigureAwait(false);
                await WriteAsync(
                    "INSERT INTO routes (site_id, locale, path, entry_id, kind, anchor_route_id, anchor_key, anchor_entry_id, status, expires_at, created_at) " +
                    "VALUES ($1, $2, $3, $4, 'prefixRedirect', $5, $6, $7, 301, $8, $9)",
                    ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(row.Path), Sql.Uuid(anchor.EntryId), Sql.Uuid(id), Sql.Text(anchor.AnchorKey),
                    Sql.Uuid(anchor.AnchorEntryId), Sql.Time(redirectExpiry), Sql.Time(anchor.CreatedAt)).ConfigureAwait(false);
            }
        }
        if (existing?.Path != anchor.Path)
        {
            // A prefix redirect from the anchor's new path would send its own routes away. One where it already was is of a prefix
            // that left the path since: the URLs below that one still need it when the mount only gets another page.
            await DeleteLeftBehindAsync(anchor.Path).ConfigureAwait(false);
        }
        return existing?.Path;

        async ValueTask DeleteLeftBehindAsync(string path) => await WriteAsync(
            """
            DELETE FROM routes WHERE site_id = $1 AND locale = $2 AND path = $3 AND kind = 'prefixRedirect' AND source_entry_id IS NULL
              AND (anchor_route_id IS NULL OR anchor_route_id NOT IN (SELECT value FROM json_each($4)))
            """,
            ct, Sql.Text(anchor.SiteId), Sql.Text(anchor.Locale), Sql.Text(path), Sql.UuidArray(along)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<(Guid TreeEntry, Guid AnchoredEntry, string Path)>> FindAnchorCollisionsAsync(string siteId, string locale, string key, Guid? anchorEntry,
        string newPath, string below, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT t.entry_id, r.entry_id, t.path
            FROM routes a
            JOIN routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            JOIN routes t ON t.site_id = a.site_id AND t.locale = a.locale AND t.kind = 'canonical' AND t.anchor_route_id IS NULL
                         AND t.path = CASE WHEN $5 = '/' THEN '/' ELSE $5 || '/' END || substr(r.path, length($7) + 1)
            WHERE a.site_id = $1 AND a.locale = $2 AND a.anchor_key = $3 AND a.kind IN ('mount', 'anchor') AND a.anchor_entry_id IS NOT DISTINCT FROM $4
              AND substr(r.path, 1, length($7)) = $7
            ORDER BY t.path LIMIT $6
            """,
            r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(key), Sql.Uuid(anchorEntry), Sql.Text(newPath), Sql.Int(limit), Sql.Text(below)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<RouteRow>> FindAnchorsNearAsync(IReadOnlyCollection<(string SiteId, string Locale, string Path)> places, CancellationToken ct)
    {
        var found = new Dictionary<Guid, RouteRow>();
        foreach (var (siteId, locale, path) in places)
        {
            var below = path.TrimEnd('/');
            foreach (var anchor in await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('mount', 'anchor') AND r.path IN (SELECT value FROM json_each($3))",
                MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.TextArray(Aronia.Content.RoutePaths.Prefixes(RouteRow.Join(path, "-")))).ConfigureAwait(false))
            {
                found[anchor.Id!.Value] = anchor;
            }
            // "0" is the character after "/".
            foreach (var anchor in await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.locale = $2 AND r.kind IN ('mount', 'anchor') AND r.path >= $3 AND r.path < $4",
                MapRoute, ct, Sql.Text(siteId), Sql.Text(locale), Sql.Text(below + "/"), Sql.Text(below + "0")).ConfigureAwait(false))
            {
                found[anchor.Id!.Value] = anchor;
            }
        }
        return [.. found.Values];
    }

    /// <summary>
    /// Goes through the routes of the pair's anchor that has fewer and looks each up below the other. Which one that is comes from asking both
    /// whether they have more than 64, 512, … until one hasn't.
    /// </summary>
    public async ValueTask<IReadOnlyList<(int Pair, Guid UpperEntry, Guid LowerEntry, string Path)>> FindSharedPathsAsync(IReadOnlyList<AnchorPair> pairs, int limit, CancellationToken ct)
    {
        var found = new List<(int Pair, Guid UpperEntry, Guid LowerEntry, string Path)>();
        for (var n = 0; n < pairs.Count && found.Count < limit; n++)
        {
            var pair = pairs[n];
            const string lowers = "l.anchor_route_id = $2 AND l.kind = 'canonical'";
            var uppers = "u.anchor_route_id = $1 AND u.kind = 'canonical'" + (pair.Below.Length > 0 ? " AND u.path >= $3 AND u.path < rtrim($3, '/') || '0'" : "");
            var fromLower = false;
            for (var size = 64L; ; size *= 8)
            {
                var (moreLowers, moreUppers) = (await ListAsync(
                    $"SELECT EXISTS (SELECT 1 FROM routes l WHERE {lowers} ORDER BY l.path LIMIT 1 OFFSET $4), EXISTS (SELECT 1 FROM routes u WHERE {uppers} ORDER BY u.path LIMIT 1 OFFSET $4)",
                    r => (r.GetBoolean(0), r.GetBoolean(1)), ct, Sql.Uuid(pair.Upper), Sql.Uuid(pair.Lower), Sql.Text(pair.Below), Sql.Long(size)).ConfigureAwait(false))[0];
                if (!moreLowers || !moreUppers)
                {
                    fromLower = !moreLowers;
                    break;
                }
            }
            // CROSS JOIN keeps SQLite to the order written.
            found.AddRange(await ListAsync(fromLower
                ? $"SELECT u.entry_id, l.entry_id, l.path FROM routes l CROSS JOIN routes u ON u.anchor_route_id = $1 AND u.kind = 'canonical' AND u.path = $3 || l.path WHERE {lowers} ORDER BY l.path LIMIT $4"
                : $"SELECT u.entry_id, l.entry_id, l.path FROM routes u CROSS JOIN routes l ON {lowers} AND l.path = substr(u.path, length($3) + 1) WHERE {uppers} ORDER BY u.path LIMIT $4",
                r => (n, r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.Uuid(pair.Upper), Sql.Uuid(pair.Lower), Sql.Text(pair.Below), Sql.Int(limit - found.Count)).ConfigureAwait(false));
        }
        return found;
    }

    public async ValueTask<IReadOnlyList<IReadOnlyList<MovedDescendant>>> GetMovedDescendantsAsync(IReadOnlyList<SubtreeMove> moves, CancellationToken ct)
    {
        var descendants = new List<IReadOnlyList<MovedDescendant>>(moves.Count);
        foreach (var move in moves)
        {
            descendants.Add(await MovedBelowAsync(move.EntryId, move.SiteId, move.Locale, move.OldPath, move.NewPath, ct).ConfigureAwait(false));
        }
        return descendants;
    }

    private async ValueTask<IReadOnlyList<MovedDescendant>> MovedBelowAsync(Guid entryId, string siteId, string locale, string oldPath, string newPath,
        CancellationToken ct)
    {
        var oldPrefix = oldPath == "/" ? "" : oldPath;
        var newPrefix = newPath == "/" ? "" : newPath;
        return await ListAsync(
            """
            WITH descendants AS MATERIALIZED (
                SELECT p.entry_id, p.tree_path FROM placements p, placements t WHERE t.entry_id = $1 AND p.tree_path > t.tree_path || '/' AND p.tree_path < t.tree_path || '0'
            ), moved AS (
                SELECT r.entry_id, d.tree_path, $5 || substr(r.path, length($4) + 1) AS new_path
                FROM routes r JOIN descendants d ON d.entry_id = r.entry_id
                WHERE r.site_id = $2 AND r.locale = $3 AND r.kind = 'canonical' AND r.anchor_route_id IS NULL AND substr(r.path, 1, length($4) + 1) = $4 || '/'
            )
            SELECT m.entry_id, m.tree_path, m.new_path,
                   (SELECT t.entry_id FROM routes t
                    WHERE t.site_id = $2 AND t.locale = $3 AND t.kind = 'canonical' AND t.anchor_route_id IS NULL AND t.path = m.new_path
                      AND NOT EXISTS (SELECT 1 FROM descendants x WHERE x.entry_id = t.entry_id) LIMIT 1)
            FROM moved m
            ORDER BY m.new_path
            """,
            r => new MovedDescendant(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetUuid(3)),
            ct, Sql.Uuid(entryId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(oldPrefix), Sql.Text(newPrefix)).ConfigureAwait(false);
    }

    public async ValueTask ReplaceSourceRoutesAsync(Guid sourceEntryId, IReadOnlyList<RouteRow> rows, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM routes WHERE source_entry_id = $1", ct, Sql.Uuid(sourceEntryId)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            await InsertRedirectAsync(row with { SourceEntryId = sourceEntryId }, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<RouteRow>> GetManualRedirectsAsync(string siteId, CancellationToken ct) =>
        await ListAsync($"{RouteSelect} WHERE r.site_id = $1 AND r.source_entry_id IS NOT NULL ORDER BY r.locale, r.path", MapRoute, ct, Sql.Text(siteId)).ConfigureAwait(false);

    public async ValueTask<Guid?> FindSingletonAsync(string type, string? siteId, string key, CancellationToken ct)
    {
        var rows = await ListAsync(
            "SELECT id FROM entries WHERE type = $1 AND site_id IS NOT DISTINCT FROM $2 AND singleton_key = $3", r => (Guid?)r.GetGuid(0), ct,
            Sql.Text(type), Sql.Text(siteId), Sql.Text(key)).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    private async ValueTask InsertDraftRoutesAsync(IReadOnlyList<DraftRouteRow> routes, CancellationToken ct)
    {
        foreach (var r in routes)
        {
            await WriteAsync(
                "INSERT INTO draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from) " +
                "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                ct, Sql.Uuid(r.LayerId), Sql.Text(r.SiteId), Sql.Text(r.Locale), Sql.Text(r.Path), Sql.Uuid(r.EntryId), Sql.Text(r.Kind), Sql.Time(r.CreatedAt),
                Sql.Text(r.AnchorKey), Sql.Uuid(r.AnchorEntryId), Sql.Uuid(r.DerivedFrom)).ConfigureAwait(false);
        }
    }

    private static DraftRouteRow MapDraftRoute(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetGuid(4), r.GetString(5), r.GetTime(6))
        {
            AnchorKey = r.GetText(7),
            AnchorEntryId = r.GetUuid(8),
            DerivedFrom = r.GetUuid(9),
        };

    private const string DraftRouteColumns = "layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from";

    /// <summary>What <c>stack_routes</c> (<see cref="PreviewStack"/>) reads of a stack of one layer, for some entries and beside their published paths: 0 is the published path, 1 a document in the layer, 2 the draft route there.</summary>
    internal const string PageAddressesSql = """
        SELECT entry_id, site_id, locale, max(path) FILTER (WHERE source = 0),
               CASE max(source) WHEN 2 THEN nullif(max(path) FILTER (WHERE source = 2), '') WHEN 0 THEN max(path) END
        FROM (
            SELECT r.entry_id, r.site_id, r.locale, CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END AS path, 0 AS source
            FROM routes r LEFT JOIN routes a ON a.id = r.anchor_route_id WHERE r.entry_id IN (SELECT value FROM json_each($2)) AND r.kind = 'canonical'
            UNION ALL
            SELECT entry_id, site_id, locale, path, 2 FROM (
                SELECT r.*, row_number() OVER (PARTITION BY r.site_id, r.locale, r.entry_id ORDER BY r.derived_from IS NOT NULL, r.rowid DESC) AS n
                FROM draft_routes r WHERE r.entry_id IN (SELECT value FROM json_each($2)) AND +r.layer_id = $1 AND r.kind = 'canonical') WHERE n = 1
            UNION ALL
            SELECT x.entry_id, x.site_id, x.locale, NULL, 1 FROM draft_documents x WHERE x.entry_id IN (SELECT value FROM json_each($2)) AND x.layer_id = $1 AND x.site_id IS NOT NULL
        ) p
        GROUP BY entry_id, site_id, locale
        ORDER BY entry_id, site_id, locale
        """;

    public async ValueTask<IReadOnlyList<PageAddressRow>> GetPageAddressesAsync(Guid layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(PageAddressesSql,
            r => new PageAddressRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetText(3), r.GetText(4)), ct, Sql.Uuid(layerId), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetEntryDraftRoutesAsync(Guid? layerId, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE entry_id IN (SELECT value FROM json_each($1)) AND kind = 'canonical' AND ($2 IS NULL OR layer_id = $2) ORDER BY layer_id, entry_id, site_id, locale",
            MapDraftRoute, ct, Sql.UuidArray(entryIds), Sql.Uuid(layerId)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetDraftRouteLockRowsAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> entryIds,
        IReadOnlyCollection<string> siteIds, CancellationToken ct)
    {
        if (layerIds.Count == 0 || entryIds.Count == 0)
        {
            return [];
        }
        if (layerIds.Count == 1 && entryIds.Count == 1 && siteIds.Count == 1)
        {
            // One page's projection: equalities use the entry, derived and mount indexes (a list of keys would scan).
            return await ListAsync(
                $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = $1 AND entry_id = $2 AND kind = 'canonical' " +
                "UNION ALL " +
                $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = $1 AND derived_from = $2 " +
                "UNION ALL " +
                $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = $1 AND site_id = $3 AND kind = 'mount'",
                MapDraftRoute, ct, Sql.Uuid(layerIds.First()), Sql.Uuid(entryIds.First()), Sql.Text(siteIds.First())).ConfigureAwait(false);
        }
        return await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE entry_id IN (SELECT value FROM json_each($2)) AND layer_id IN (SELECT value FROM json_each($1)) " +
            "AND kind = 'canonical' " +
            "UNION ALL " +
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id IN (SELECT value FROM json_each($1)) AND derived_from IN (SELECT value FROM json_each($2)) " +
            "UNION ALL " +
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id IN (SELECT value FROM json_each($1)) AND site_id IN (SELECT value FROM json_each($3)) AND kind = 'mount'",
            MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(entryIds), Sql.TextArray(siteIds)).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetDerivedDraftRoutesAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> derivedFrom, CancellationToken ct) =>
        await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id IN (SELECT value FROM json_each($1)) AND derived_from IN (SELECT value FROM json_each($2)) ORDER BY layer_id, entry_id, site_id, locale",
            MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(derivedFrom)).ConfigureAwait(false);

    public async ValueTask SaveDerivedDraftRoutesAsync(IReadOnlyCollection<DraftRouteRow> removed, IReadOnlyCollection<DraftRouteRow> written, CancellationToken ct)
    {
        var keys = removed.Concat(written).Select(r => (r.LayerId, r.SiteId, r.Locale, r.EntryId)).Distinct().ToList();
        if (keys.Count > 0)
        {
            // One list of keys, each an array: a list per column would be joined by position, which has no index.
            await WriteAsync(
                """
                DELETE FROM draft_routes WHERE derived_from IS NOT NULL AND entry_id IN (SELECT value ->> 3 FROM json_each($1)) AND (layer_id, site_id, locale, entry_id) IN (
                    SELECT value ->> 0, value ->> 1, value ->> 2, value ->> 3 FROM json_each($1))
                """,
                ct, Sql.TextRows(keys.Select(k => new[] { Sql.Id(k.LayerId), k.SiteId, k.Locale, Sql.Id(k.EntryId) }))).ConfigureAwait(false);
        }
        await InsertDraftRoutesAsync([.. written], ct).ConfigureAwait(false);
    }

    /// <summary>One writer at a time: who writes is the only one, and what it read since is what is committed.</summary>
    public ValueTask LockDraftRoutesSharedAsync(CancellationToken ct) => Session.BecomeWriterAsync(ct);

    /// <summary>One writer at a time: who writes is the only one, and what it read since is what is committed.</summary>
    public async ValueTask<bool> LockDraftRoutesLayersAsync(IReadOnlyCollection<Guid> exclusiveLayers, IReadOnlyCollection<Guid> sharedLayers, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>One writer at a time: who writes is the only one, and what it read since is what is committed.</summary>
    public async ValueTask<bool> LockDraftRoutesAsync(Guid? layerId, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return false;
    }

    public async ValueTask<string?> GetDraftRouteAsync(Guid layerId, string siteId, string locale, Guid entryId, CancellationToken ct)
    {
        // An entry's own draft route wins over one a drafted ancestor derived for it.
        var rows = await ListAsync(
            "SELECT path FROM draft_routes WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND entry_id = $4 AND kind = 'canonical' " +
            "ORDER BY derived_from IS NOT NULL LIMIT 1", r => r.GetString(0), ct,
            Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Uuid(entryId)).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetCanonicalDraftRoutesAsync(IReadOnlyList<Guid> layerIds, IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 || layerIds.Count == 0 ? [] : await ListAsync(
            // Per site, locale and entry: the first layer's, and in it the entry's own draft route before one a drafted
            // ancestor derived for it.
            "SELECT layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id, derived_from " +
            "FROM (SELECT r.*, row_number() OVER (PARTITION BY r.site_id, r.locale, r.entry_id ORDER BY l.key, r.derived_from IS NOT NULL) AS n " +
            "FROM draft_routes r JOIN json_each($1) l ON l.value = r.layer_id WHERE r.entry_id IN (SELECT value FROM json_each($2)) AND r.kind = 'canonical') " +
            "WHERE n = 1 ORDER BY site_id, locale, entry_id",
            MapDraftRoute, ct, Sql.UuidArray(layerIds), Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<DraftRouteRow?> GetLayerMountAsync(Guid layerId, string siteId, string locale, string key, CancellationToken ct) =>
        (await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND kind = 'mount' AND anchor_key = $4 LIMIT 1",
            MapDraftRoute, ct, Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(key)).ConfigureAwait(false)).FirstOrDefault();

    public async ValueTask<IReadOnlyList<DraftRouteRow>> GetLayerMountsAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        keys.Count == 0 ? [] : await ListAsync(
            $"SELECT {DraftRouteColumns} FROM draft_routes WHERE kind = 'mount' AND anchor_key IN (SELECT value FROM json_each($1)) ORDER BY layer_id, site_id, locale, anchor_key",
            MapDraftRoute, ct, Sql.TextArray(keys)).ConfigureAwait(false);

    public async ValueTask SetLayerMountAsync(Guid layerId, string siteId, string locale, string key, Guid? pageId, string? path, DateTimeOffset now, CancellationToken ct)
    {
        await WriteAsync("DELETE FROM draft_routes WHERE layer_id = $1 AND site_id = $2 AND locale = $3 AND kind = 'mount' AND anchor_key = $4",
            ct, Sql.Uuid(layerId), Sql.Text(siteId), Sql.Text(locale), Sql.Text(key)).ConfigureAwait(false);
        if (pageId is { } page && path is not null)
        {
            await InsertDraftRoutesAsync([new DraftRouteRow(layerId, siteId, locale, path, page, RouteRow.Mount, now) { AnchorKey = key }], ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DeleteLayerMountsExceptAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        await WriteAsync("DELETE FROM draft_routes WHERE kind = 'mount' AND anchor_key NOT IN (SELECT value FROM json_each($1))", ct, Sql.TextArray(keys)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetMountLayersAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, site_id FROM draft_routes WHERE entry_id IN (SELECT value FROM json_each($1)) AND kind = 'mount' ORDER BY layer_id, site_id",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.UuidArray(pageIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Layer, string Site)>> GetLayersDraftingAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id, layer_id, site_id FROM draft_documents WHERE entry_id IN (SELECT value FROM json_each($1)) AND site_id IS NOT NULL",
            r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, string Site)>> GetDraftedLayersAsync(IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, site_id FROM draft_documents WHERE type IN (SELECT value FROM json_each($1)) AND site_id IS NOT NULL ORDER BY layer_id, site_id",
            r => (r.GetGuid(0), r.GetString(1)), ct, Sql.TextArray(types)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Entry, Guid Layer)>> GetDraftingLayersAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct) =>
        entryIds.Count == 0 ? [] : await ListAsync("SELECT DISTINCT entry_id, layer_id FROM draft_documents WHERE entry_id IN (SELECT value FROM json_each($1)) ORDER BY entry_id, layer_id",
            r => (r.GetGuid(0), r.GetGuid(1)), ct, Sql.UuidArray(entryIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT layer_id, entry_id, head -> 'sys' ->> 'parent' FROM draft_documents " +
            "WHERE layer_id IN (SELECT value FROM json_each($1)) AND head -> 'sys' ->> 'parent' IN (SELECT value FROM json_each($2)) AND NOT tombstone ORDER BY layer_id, entry_id",
            r => (r.GetGuid(0), r.GetGuid(1), r.GetGuid(2)), ct, Sql.UuidArray(layerIds), Sql.UuidArray(parentIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDraftedChildrenAsync(IReadOnlyCollection<Guid> parentIds, CancellationToken ct) =>
        parentIds.Count == 0
            ? []
            : await ListAsync(DraftedChildrenSql, r => r.GetGuid(0), ct, Sql.UuidArray(parentIds)).ConfigureAwait(false);

    /// <summary>The pages drafted under some parents in any layer, through <c>draft_documents_parent</c>.</summary>
    internal const string DraftedChildrenSql = "SELECT DISTINCT entry_id FROM draft_documents WHERE head -> 'sys' ->> 'parent' IN (SELECT value FROM json_each($1)) ORDER BY entry_id";

    public async ValueTask<IReadOnlyList<Guid>> GetEntriesDraftedInAsync(IReadOnlyCollection<Guid> layerIds, IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("""
            SELECT DISTINCT entry_id FROM draft_documents
            WHERE layer_id IN (SELECT value FROM json_each($1)) AND type IN (SELECT value FROM json_each($2)) AND NOT tombstone ORDER BY entry_id
            """, r => r.GetGuid(0), ct, Sql.UuidArray(layerIds), Sql.TextArray(types)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<Guid>> GetDraftedEntriesAsync(Guid? layerId, IReadOnlyCollection<string> types, CancellationToken ct) =>
        await ListAsync("SELECT DISTINCT entry_id FROM draft_documents WHERE ($1 IS NULL OR layer_id = $1) AND type IN (SELECT value FROM json_each($2)) AND NOT tombstone ORDER BY entry_id",
            r => r.GetGuid(0), ct, Sql.Uuid(layerId), Sql.TextArray(types)).ConfigureAwait(false);

    public async ValueTask<PublishInputs> GetPublishInputsAsync(IReadOnlyCollection<Guid> ids, Guid? layer, IReadOnlyCollection<Guid> placements,
        IReadOnlyCollection<Aronia.Content.SiblingProbe> siblings, CancellationToken ct)
    {
        const string entries = "IN (SELECT value FROM json_each($1))";
        var (some, anyLayer) = (Sql.UuidArray(ids).Value, Sql.Uuid(layer).Value);
        SqliteParameter[] Ids() => [new() { Value = some }];
        SqliteParameter[] IdsAndLayer() => [new() { Value = some }, new() { Value = anyLayer }];
        var revisions = await ListAsync($"SELECT id, revision FROM entries WHERE id {entries}", r => (r.GetGuid(0), r.GetInt64(1)), ct, Ids()).ConfigureAwait(false);
        var drafts = await ListAsync($"SELECT {DraftColumns} FROM drafts WHERE entry_id {entries} ORDER BY entry_id, changeset_id, locale", MapDraft, ct, Ids()).ConfigureAwait(false);
        var stubs = await ListAsync($"SELECT entry_id, site_id, locale, head -> 'sys' ->> 'title', head -> 'sys' ->> 'url' FROM published_documents WHERE entry_id {entries}",
            r => (Entry: r.GetGuid(0), Stub: new DocumentStub(r.GetText(1), r.GetString(2), r.GetText(3), r.GetText(4))), ct, Ids()).ConfigureAwait(false);
        var routes = await GetEntryRoutesAsync(ids, ct).ConfigureAwait(false);
        var referrerRows = await ListAsync(
            $"SELECT {string.Join(", ", ReferenceColumns.Split(", ").Select(c => "ri." + c))}, e.site_id FROM reference_index ri JOIN entries e ON e.id = ri.from_entry_id " +
            $"WHERE ri.to_entry_id {entries} AND ri.published ORDER BY ri.to_entry_id, ri.from_entry_id, ri.from_locale, ri.draft, ri.field_path",
            r => (Reference: MapReference(r), Site: r.GetText(11)), ct, Ids()).ConfigureAwait(false);
        var referrers = referrerRows.Select(r => r.Reference).ToList();
        var referrerSites = new Dictionary<Guid, string?>();
        foreach (var (reference, site) in referrerRows)
        {
            referrerSites[reference.FromEntryId] = site;
        }
        var last = await ListAsync($"SELECT entry_id, locale, max(number) FROM versions WHERE entry_id {entries} GROUP BY entry_id, locale",
            r => (r.GetGuid(0), r.GetString(1), r.GetInt32(2)), ct, Ids()).ConfigureAwait(false);
        var checkpoints = await ListAsync(
            $"""
            SELECT {VersionColumns} FROM versions v WHERE entry_id {entries} AND kind = 'checkpoint' AND changeset_id IS $2
              AND NOT EXISTS (SELECT 1 FROM versions n WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.kind = 'checkpoint' AND n.changeset_id IS $2 AND n.number > v.number)
            """, MapVersion, ct, IdsAndLayer()).ConfigureAwait(false);
        var layers = await ListAsync(
            $"SELECT entry_id, locale, max(number) FROM versions WHERE entry_id {entries} AND kind = 'published' AND changeset_id IS $2 GROUP BY entry_id, locale",
            r => (r.GetGuid(0), r.GetString(1), r.GetInt32(2)), ct, IdsAndLayer()).ConfigureAwait(false);
        var placed = await ListAsync(
            $"""
             WITH RECURSIVE up(id) AS (
                 SELECT value FROM json_each($2)
                 UNION
                 SELECT p.parent_id FROM up JOIN placements p ON p.entry_id = up.id WHERE p.parent_id IS NOT NULL)
             SELECT {PlacementColumns} FROM placements WHERE entry_id IN (SELECT value FROM json_each($1) UNION SELECT id FROM up)
             """, MapPlacement, ct, Sql.UuidArray(ids), Sql.UuidArray(placements)).ConfigureAwait(false);
        var keys = await GetSiblingKeysAsync(some, ids.Count > 0 ? siblings : [], ct).ConfigureAwait(false);
        return new PublishInputs(revisions.ToDictionary(r => r.Item1, r => r.Item2), drafts.ToLookup(d => d.EntryId), stubs.ToLookup(s => s.Entry, s => s.Stub), routes,
            referrers.ToLookup(r => r.ToEntryId), last.ToDictionary(v => (v.Item1, v.Item2), v => v.Item3), checkpoints.ToDictionary(v => (v.EntryId, v.Locale)),
            layers.ToDictionary(v => (v.Item1, v.Item2), v => v.Item3), placed.ToDictionary(p => p.EntryId), keys, referrerSites);
    }

    /// <summary>
    /// What the probes ask of the siblings outside <paramref name="placed"/> (a JSON list of ids): the last one's key, or the first two at or after a key.
    /// A publish may place every page under a parent, and ask from each one's key: each probe reads only up to the next probe's key and takes
    /// the rest from its answer, so no sibling is stepped over twice, and one statement reads the list of ids once.
    /// </summary>
    private async ValueTask<Aronia.Content.SiblingKeyProbes> GetSiblingKeysAsync(object? placed, IReadOnlyCollection<Aronia.Content.SiblingProbe> siblings, CancellationToken ct)
    {
        var answers = new Aronia.Content.SiblingKeyProbes();
        if (siblings.Count == 0)
        {
            return answers;
        }
        // Under each parent the greatest key first, after the probe of the last key.
        var probes = siblings.OrderBy(p => p.SiteId, StringComparer.Ordinal).ThenBy(p => p.ParentId).ThenBy(p => p.Key is not null).ThenByDescending(p => p.Key, StringComparer.Ordinal).ToList();
        var ranges = probes.Select((probe, i) => new[]
        {
            probe.SiteId, probe.ParentId is { } parent ? Sql.Id(parent) : null, probe.Key, i > 0 && Together(probes[i - 1], probe) ? probes[i - 1].Key : null,
        });
        // A blob sorts after every text.
        var found = await ListAsync(
            $"""
            WITH probes(n, site_id, parent_id, key, before) AS MATERIALIZED (
                SELECT key, value ->> 0, value ->> 1, value ->> 2, coalesce(value ->> 3, x'') FROM json_each($2)
            )
            SELECT CASE WHEN k.key IS NULL
                THEN (SELECT json_array(p.sort_key) FROM placements p WHERE p.site_id = k.site_id AND p.parent_id IS k.parent_id
                    AND p.entry_id NOT IN (SELECT value FROM json_each($1)) ORDER BY p.sort_key DESC LIMIT 1)
                ELSE (SELECT json_group_array(f.sort_key) FROM (SELECT p.sort_key FROM placements p WHERE p.site_id = k.site_id AND p.parent_id IS k.parent_id
                    AND p.sort_key >= k.key AND p.sort_key < k.before AND p.entry_id NOT IN (SELECT value FROM json_each($1)) ORDER BY p.sort_key LIMIT 2) f)
                END
            FROM probes k ORDER BY k.n
            """,
            r => r.IsDBNull(0) ? [] : StoredJson.Parse(r.GetString(0))!.AsArray().Select(k => (string)k!).Order(StringComparer.Ordinal).ToList(), ct,
            new SqliteParameter { Value = placed }, Sql.TextRows(ranges)).ConfigureAwait(false);
        List<string> after = [];
        for (var i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            if (probe.Key is null)
            {
                answers.SetLast(probe.SiteId, probe.ParentId, found[i].FirstOrDefault());
                continue;
            }
            after = i > 0 && Together(probes[i - 1], probe) ? [.. found[i].Concat(after).Take(2)] : found[i];
            answers.SetFrom(probe.SiteId, probe.ParentId, probe.Key, after.ElementAtOrDefault(0), after.ElementAtOrDefault(1));
        }
        return answers;

        // Whether the one before asks from a later key under the same parent.
        static bool Together(Aronia.Content.SiblingProbe before, Aronia.Content.SiblingProbe probe) =>
            before.Key is not null && before.SiteId == probe.SiteId && before.ParentId == probe.ParentId;
    }

    public async ValueTask<ILookup<Guid, RouteRow>> GetEntryRoutesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? Array.Empty<RouteRow>().ToLookup(r => r.EntryId) : (await ListAsync(
            $"{RouteSelect} WHERE r.entry_id IN (SELECT value FROM json_each($1)) AND r.kind IN ('canonical', 'fallback') ORDER BY r.entry_id, r.site_id, r.locale, r.kind",
            MapRoute, ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToLookup(r => r.EntryId);

    public async ValueTask<IReadOnlyList<IReadOnlyList<RouteRow>>> FindRouteHoldersAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        var result = new List<IReadOnlyList<RouteRow>>(paths.Count);
        foreach (var (siteId, locale, path) in paths)
        {
            result.Add(await FindRouteHoldersAsync(siteId, locale, path, ct).ConfigureAwait(false));
        }
        return result;
    }

    public async ValueTask<ILookup<Guid, RouteRow>> GetAnchorsOfEntriesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? Array.Empty<RouteRow>().ToLookup(r => r.AnchorEntryId!.Value) : (await ListAsync(
            $"{RouteSelect} WHERE r.kind = 'anchor' AND r.anchor_entry_id IN (SELECT value FROM json_each($1)) ORDER BY r.anchor_entry_id, r.site_id, r.locale, r.anchor_key",
            MapRoute, ct, Sql.UuidArray(ids)).ConfigureAwait(false)).ToLookup(r => r.AnchorEntryId!.Value);

    public async ValueTask DeleteHistoryRedirectsAsync(IReadOnlyList<(string SiteId, string Locale, string Path)> paths, CancellationToken ct)
    {
        foreach (var (siteId, locale, path) in paths)
        {
            await DeleteHistoryRedirectsAsync(siteId, locale, path, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask BumpRevisionAsync(Guid id, CancellationToken ct) =>
        await WriteAsync("UPDATE entries SET revision = revision + 1 WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);

    private const string LeaseColumns = "entry_id, locale, changeset_id, field, actor, agent, session, taken_over_from, acquired_at, renewed_at, expires_at";

    private static LeaseRow MapLease(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetString(3), r.GetActor(4), r.GetBoolean(5), r.GetUuid(6),
            r.IsDBNull(7) ? null : ReadHolders(r.GetString(7)), r.GetTime(8), r.GetTime(9), r.GetTime(10));

    private static IReadOnlyList<LeaseHolder> ReadHolders(string json)
    {
        using var document = JsonDocument.Parse(json, StoredJson.Options);
        var holders = new List<LeaseHolder>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var actor = element.Deserialize(AroniaJson.Context.ActorRef)!;
            var agent = element.TryGetProperty("agent", out var value) && value.ValueKind == JsonValueKind.True;
            var locale = element.TryGetProperty("locale", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            var field = element.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";
            holders.Add(new LeaseHolder(actor, agent, locale, field));
        }
        return holders;
    }

    public async ValueTask<IReadOnlyList<LeaseRow>> GetLeasesAsync(IReadOnlyCollection<Guid> entryIds, DateTimeOffset now, CancellationToken ct)
    {
        if (entryIds.Count == 0)
        {
            return [];
        }
        return await ListAsync(
            $"""
            SELECT {string.Join(", ", LeaseColumns.Split(", ").Select(c => "l." + c))} FROM draft_leases l
            LEFT JOIN changesets s ON s.id = l.changeset_id
            WHERE l.entry_id IN (SELECT value FROM json_each($1)) AND l.expires_at > $2 AND (l.changeset_id IS NULL OR s.state IN ('open', 'in_review', 'approved'))
            ORDER BY l.entry_id, l.changeset_id NULLS FIRST, l.locale, l.field
            """, MapLease, ct, Sql.UuidArray(entryIds), Sql.Time(now)).ConfigureAwait(false);
    }

    public async ValueTask<bool> AnyLeaseAsync(DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE expires_at > $1)", r => r.GetBoolean(0), ct, Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyLeaseInChangesetAsync(Guid changesetId, DateTimeOffset now, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM draft_leases WHERE changeset_id = $1 AND expires_at > $2)", r => r.GetBoolean(0), ct,
            Sql.Uuid(changesetId), Sql.Time(now)).ConfigureAwait(false))[0];

    public async ValueTask<bool> AnyVersionOfChangesetAsync(Guid changesetId, CancellationToken ct) =>
        (await ListAsync("SELECT EXISTS (SELECT 1 FROM versions WHERE changeset_id = $1)", r => r.GetBoolean(0), ct, Sql.Uuid(changesetId)).ConfigureAwait(false))[0];

    public async ValueTask<bool> ReportPresenceAsync(PresenceRow presence, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await ListAsync(
            """
            INSERT INTO presence (entry_id, locale, changeset_id, holder, actor, agent, since, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (entry_id, locale, coalesce(changeset_id, ''), holder) DO UPDATE SET
                actor = excluded.actor, agent = excluded.agent,
                since = CASE WHEN presence.expires_at <= $9 THEN excluded.since ELSE presence.since END,
                expires_at = excluded.expires_at
            RETURNING since
            """,
            r => r.GetTime(0), ct,
            Sql.Uuid(presence.EntryId), Sql.Text(presence.Locale), Sql.Uuid(presence.ChangesetId), Sql.Text(presence.Holder), Sql.Actor(presence.Actor),
            Sql.Bool(presence.Agent), Sql.Time(presence.Since), Sql.Time(presence.ExpiresAt), Sql.Time(now)).ConfigureAwait(false);
        return rows.Count > 0 && rows[0] == presence.Since;
    }

    public async ValueTask<bool> LeavePresenceAsync(Guid entryId, string locale, Guid? changesetId, string holder, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await ListAsync(
            "DELETE FROM presence WHERE entry_id = $1 AND locale = $2 AND changeset_id IS $3 AND holder = $4 RETURNING expires_at > $5",
            r => r.GetBoolean(0), ct, Sql.Uuid(entryId), Sql.Text(locale), Sql.Uuid(changesetId), Sql.Text(holder), Sql.Time(now)).ConfigureAwait(false);
        return rows.Count > 0 && rows[0];
    }

    public async ValueTask<IReadOnlyList<PresenceRow>> GetPresenceAsync(DateTimeOffset now, Guid? entryId, Guid? changesetId, int offset, int limit, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT p.entry_id, p.locale, p.changeset_id, p.holder, p.actor, p.agent, p.since, p.expires_at
            FROM presence p
            JOIN entries e ON e.id = p.entry_id
            LEFT JOIN changesets s ON s.id = p.changeset_id
            WHERE p.expires_at > $1
              AND ($2 IS NULL OR p.entry_id = $2)
              AND ($3 IS NULL OR p.changeset_id = $3)
              AND (p.changeset_id IS NULL OR s.state IN ('open', 'in_review', 'approved'))
            ORDER BY p.entry_id, p.changeset_id NULLS FIRST, p.locale, p.holder
            LIMIT $4 OFFSET $5
            """, MapPresence, ct, Sql.Time(now), Sql.Uuid(entryId), Sql.Uuid(changesetId), Sql.Int(Math.Clamp(limit, 1, 10_000)), Sql.Int(Math.Max(0, offset))).ConfigureAwait(false);

    private static PresenceRow MapPresence(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.GetString(3), r.GetActor(4), r.GetBoolean(5), r.GetTime(6), r.GetTime(7));

    public async ValueTask<IReadOnlyList<LiveHold>> GetLiveHoldsAsync(DateTimeOffset now, CancellationToken ct) =>
        await ListAsync(
            """
            SELECT entry_id, locale, changeset_id, field, 0 AS presence, actor AS holder FROM draft_leases WHERE expires_at > $1
            UNION ALL
            SELECT entry_id, locale, changeset_id, NULL AS field, 1 AS presence, holder FROM presence WHERE expires_at > $1
            ORDER BY 1, 3, 2, 4, 5, 6
            """, r => new LiveHold(r.GetGuid(0), r.GetString(1), r.GetUuid(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.GetString(5)), ct, Sql.Time(now)).ConfigureAwait(false);
}
