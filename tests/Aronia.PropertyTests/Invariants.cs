using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>
/// Storage-level invariants from docs/spec/03-content-model.md#invariants-summary, checked after every step of a
/// program for the entries it uses. They hold whatever the program did, so they need no model.
/// </summary>
public sealed class Invariants(string connectionString, IReadOnlyList<Guid> entries)
{
    private readonly Dictionary<Guid, string> _versions = [];
    private readonly Dictionary<Guid, string> _types = [];

    public async Task CheckAsync()
    {
        await using var connection = await TestDb.OpenAsync(connectionString);
        var ids = entries.ToArray();

        // 2. Versions are immutable: every version seen before is still there, unchanged.
        await using (var command = connection.Command("SELECT id, md5(data::text || number::text || kind) FROM aronia.versions WHERE entry_id = ANY($1)"))
        {
            command.Bind(ids);
            await using var reader = await command.ExecuteReaderAsync();
            var now = new Dictionary<Guid, string>();
            while (await reader.ReadAsync())
            {
                now[reader.GetGuid(0)] = reader.GetString(1);
            }
            foreach (var (id, hash) in _versions)
            {
                if (!now.TryGetValue(id, out var current) || current != hash)
                {
                    throw new PropertyFailure($"Version {id} changed or disappeared.");
                }
            }
            foreach (var (id, hash) in now)
            {
                _versions[id] = hash;
            }
        }

        // 1. An entry's id and type never change.
        await using (var command = connection.Command("SELECT id, type FROM aronia.entries WHERE id = ANY($1)"))
        {
            command.Bind(ids);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var type = reader.GetString(1);
                if (_types.TryGetValue(reader.GetGuid(0), out var was) && was != type)
                {
                    throw new PropertyFailure($"Entry {reader.GetGuid(0)} changed type from {was} to {type}.");
                }
                _types[reader.GetGuid(0)] = type;
            }
        }
        // 3. Published content changes only through a publish: a part's published version is a published version of that part.
        await ZeroAsync(connection, ids, "a part's published version isn't a published version of that part", """
            SELECT count(*) FROM aronia.parts p JOIN aronia.versions v ON v.id = p.published_version_id
            WHERE p.entry_id = ANY($1) AND (v.kind <> 'published' OR v.entry_id <> p.entry_id OR v.locale <> p.locale)
            """);
        await ZeroAsync(connection, ids, "a deleted entry, or one whose invariant part isn't published, has published documents", """
            SELECT count(*) FROM aronia.published_documents pd JOIN aronia.entries e ON e.id = pd.entry_id
            LEFT JOIN aronia.parts p ON p.entry_id = e.id AND p.locale = ''
            WHERE pd.entry_id = ANY($1) AND (e.lifecycle <> 'active' OR p.published_version_id IS NULL)
            """);
        await ZeroAsync(connection, ids, "a draft's changed field equals the published value (identical values never stay in a draft)", connection.Of("""
            SELECT count(*) FROM aronia.drafts d
            JOIN aronia.parts p ON p.entry_id = d.entry_id AND p.locale = d.locale
            JOIN aronia.versions v ON v.id = p.published_version_id
            CROSS JOIN LATERAL unnest(d.changed_fields) AS f(field)
            WHERE d.entry_id = ANY($1) AND (v.data -> f.field) IS NOT DISTINCT FROM (d.data -> f.field)
            """, SqliteChecks.UnchangedFields));
        await ZeroAsync(connection, ids, "a conflict marker is on a field the draft doesn't change", connection.Of("""
            SELECT count(*) FROM aronia.drafts d CROSS JOIN LATERAL jsonb_array_elements(d.conflicts) AS m(marker)
            WHERE d.entry_id = ANY($1) AND NOT ((m.marker ->> 'field') = ANY(d.changed_fields))
            """, SqliteChecks.StrayMarkers));
        // 5. Published documents reflect published state only: each holds its parts' published versions (the invariant
        // part's and its locale's variant's).
        await ZeroAsync(connection, ids, "a published document differs from its published versions", connection.Of("""
            SELECT count(*) FROM aronia.published_documents pd
            JOIN aronia.parts p ON p.entry_id = pd.entry_id AND (p.locale = '' OR p.locale = pd.locale)
            LEFT JOIN aronia.versions v ON v.id = p.published_version_id
            WHERE pd.entry_id = ANY($1) AND (v.id IS NULL
              OR EXISTS (SELECT 1 FROM jsonb_each(v.data) AS kv(key, value) WHERE (pd.doc -> 'fields' -> kv.key) IS DISTINCT FROM kv.value))
            """, SqliteChecks.StaleDocuments));
        // entries.find's sort keys (entry_find_keys) are what they derive from: a row per part present in the shared drafts.
        await ZeroAsync(connection, ids, "an entry's find keys differ from what they derive from", connection.Of(FindKeysSql, SqliteChecks.FindKeys));
        // The tree index: a published document's parent and sort key are its placement's (none without one).
        await ZeroAsync(connection, ids, "a published document's parent or sort key isn't its placement's", TreeColumnsSql + " AND pd.entry_id = ANY($1)");
        // Preview: only a layer with a draft of an entry has its draft documents (or, for a changeset that takes the entry
        // down, its tombstones); and every such layer has them while the entry is active and its invariant part is
        // published (deleted entries have none; a layer can't show a variant without the invariant part).
        await ZeroAsync(connection, ids, "a layer has draft documents of an entry it has no draft of", """
            SELECT count(*) FROM (SELECT DISTINCT entry_id, layer_id, tombstone FROM aronia.draft_documents WHERE entry_id = ANY($1)) dd
            WHERE NOT EXISTS (SELECT 1 FROM aronia.drafts d WHERE d.entry_id = dd.entry_id
              AND coalesce(d.changeset_id, '00000000-0000-0000-0000-000000000000'::uuid) = dd.layer_id)
              AND NOT (dd.tombstone AND EXISTS (SELECT 1 FROM aronia.changes c WHERE c.entry_id = dd.entry_id AND c.changeset_id = dd.layer_id
                AND c.kind IN ('delete', 'unpublish')))
            """);
        await ZeroAsync(connection, ids, "a layer with a draft of a live entry has no draft documents", """
            SELECT count(*) FROM (
                SELECT DISTINCT d.entry_id, coalesce(d.changeset_id, '00000000-0000-0000-0000-000000000000'::uuid) AS layer, d.changeset_id FROM aronia.drafts d
                JOIN aronia.entries e ON e.id = d.entry_id AND e.lifecycle = 'active'
                JOIN aronia.parts p ON p.entry_id = d.entry_id AND p.locale = '' AND p.published_version_id IS NOT NULL
                WHERE d.entry_id = ANY($1)
                  -- The layer can show the entry in a locale: a variant is published, or drafted in the layer.
                  AND (EXISTS (SELECT 1 FROM aronia.parts v WHERE v.entry_id = d.entry_id AND v.locale <> '' AND v.published_version_id IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM aronia.drafts dv WHERE dv.entry_id = d.entry_id AND dv.locale <> '' AND dv.changeset_id IS NOT DISTINCT FROM d.changeset_id))
            ) d
            WHERE NOT EXISTS (SELECT 1 FROM aronia.draft_documents dd WHERE dd.entry_id = d.entry_id AND dd.layer_id = d.layer)
            """);
        // An entry made in a changeset exists only there until it publishes (which clears created_in) or is abandoned (which
        // removes the entry): none points at a finished changeset, where nothing could reach it. Over every entry, the
        // programs' throwaway ones (CreateIn) included.
        await ZeroAsync(connection, ids, "an entry exists only in a changeset that was published or abandoned", connection.Of("""
            SELECT count(*) FROM aronia.entries e JOIN aronia.changesets c ON c.id = e.created_in
            -- Over every entry: the program's ids ($1) are only bound, as ZeroAsync binds them for every check.
            WHERE c.state IN ('published', 'abandoned') AND cardinality($1::uuid[]) >= 0
            """, "SELECT count(*) FROM entries e JOIN changesets c ON c.id = e.created_in WHERE c.state IN ('published', 'abandoned') AND $1 IS NOT NULL"));
        // M20-A: every live document carries its entry's effective visibility (what every publish path writes).
        await ZeroAsync(connection, ids, "every live document carries its entry's effective visibility", """
            SELECT count(*) FROM aronia.published_documents pd JOIN aronia.entries e ON e.id = pd.entry_id
            WHERE pd.entry_id = ANY($1) AND pd.visibility <> e.effective_visibility
            """);
    }

    /// <summary>
    /// Once the search indexer has caught up, the draft search documents of <paramref name="ids"/> are exactly their draft
    /// documents that aren't tombstones (entries.search): none of a draft, layer or entry that is gone, none missing.
    /// Running the indexer at points in a program also makes every later removal of an entry or a changeset meet its rows.
    /// </summary>
    public static async Task CheckDraftSearchAsync(string connectionString, IReadOnlyCollection<Guid> ids)
    {
        await using var connection = await TestDb.OpenAsync(connectionString);
        await using var command = connection.Command(
            connection.Of("""
            WITH drafted AS (SELECT layer_id, site_id, entry_id, locale FROM aronia.draft_documents WHERE NOT tombstone AND entry_id = ANY($1)),
                 indexed AS (SELECT layer_id, site_id, entry_id, locale FROM aronia.draft_search_documents WHERE entry_id = ANY($1))
            SELECT coalesce(string_agg(x.side || ' ' || x.entry_id || ' in ' || x.layer_id || ' (' || x.locale || ')', '; '), '')
            FROM ((SELECT 'unindexed' AS side, * FROM (TABLE drafted EXCEPT TABLE indexed) a)
                  UNION ALL (SELECT 'stale', * FROM (TABLE indexed EXCEPT TABLE drafted) b)) x
            """, SqliteChecks.DraftSearch));
        command.Bind(ids.ToArray());
        if ((string)(await command.ExecuteScalarAsync())! is { Length: > 0 } differences)
        {
            throw new PropertyFailure($"The draft search documents differ from the draft documents after indexing: {differences}.");
        }
        foreach (var check in connection.IsSqlite ? SqliteChecks.SearchIndexes : [])
        {
            await connection.ExecuteAsync(connection.Of("", check));
        }
    }

    /// <summary>
    /// After the worker ran (<paramref name="ranWorker"/>), no scheduled changeset is due and still waiting (03, invariant
    /// 8: content operations can't break a scheduled changeset; it publishes or fails, it doesn't hang).
    /// </summary>
    public async Task CheckScheduledAsync(DateTimeOffset now, bool ranWorker)
    {
        if (!ranWorker)
        {
            return;
        }
        await using var connection = await TestDb.OpenAsync(connectionString);
        await using var command = connection.Command("SELECT count(*) FROM aronia.changesets WHERE state = 'scheduled' AND publish_at <= $1 AND retry_at IS NULL");
        command.Bind(now);
        if ((long)(await command.ExecuteScalarAsync())! != 0)
        {
            throw new PropertyFailure("A scheduled changeset is due but the worker left it scheduled.");
        }
    }

    /// <summary>
    /// The layers' own mounts that don't follow from what the layer drafts: at another page than its settings point to (as
    /// drafted there, else as published), at another path than that page has in the layer, or where the published one is.
    /// A mount without a path (the layer clears the news page) names the settings, which the layer drafts without a news
    /// page, and hides a published mount.
    /// </summary>
    internal const string LayerMountsSql = """
        SELECT m.layer_id, m.path, m.locale FROM aronia.draft_routes m
        WHERE m.kind = 'mount' AND m.path = '' AND (
            NOT EXISTS (
                SELECT 1 FROM aronia.entries s
                JOIN aronia.draft_documents d ON d.entry_id = s.id AND d.layer_id = m.layer_id AND d.locale = m.locale
                WHERE s.id = m.entry_id AND s.type = 'settings' AND s.site_id = m.site_id AND d.doc -> 'fields' -> 'newsPage' ->> 'id' IS NULL)
            OR NOT EXISTS (SELECT 1 FROM aronia.routes r WHERE r.kind = 'mount' AND r.site_id = m.site_id AND r.locale = m.locale AND r.anchor_key = m.anchor_key))
        UNION ALL
        SELECT m.layer_id, m.path, m.locale FROM aronia.draft_routes m
        WHERE m.kind = 'mount' AND m.path <> '' AND (
            NOT EXISTS (
                SELECT 1 FROM aronia.entries s
                LEFT JOIN aronia.draft_documents d ON d.entry_id = s.id AND d.layer_id = m.layer_id AND d.locale = m.locale
                LEFT JOIN aronia.published_documents p ON p.entry_id = s.id AND p.locale = m.locale
                WHERE s.type = 'settings' AND s.site_id = m.site_id AND CAST(m.entry_id AS text) = coalesce(d.doc, p.doc) -> 'fields' -> 'newsPage' ->> 'id')
            OR m.path <> coalesce(
                (SELECT r.path FROM aronia.draft_routes r WHERE r.layer_id = m.layer_id AND r.locale = m.locale AND r.site_id = m.site_id AND r.entry_id = m.entry_id AND r.kind = 'canonical'
                 ORDER BY r.derived_from IS NOT NULL LIMIT 1),
                (SELECT r.path FROM aronia.routes r WHERE r.entry_id = m.entry_id AND r.locale = m.locale AND r.site_id = m.site_id AND r.kind = 'canonical'), '')
            OR EXISTS (SELECT 1 FROM aronia.routes r WHERE r.kind = 'mount' AND r.site_id = m.site_id AND r.locale = m.locale AND r.anchor_key = m.anchor_key AND r.path = m.path))
        """;

    /// <summary>
    /// The tree pages a layer drafts whose own route there isn't directly below their parent's path in that layer: the
    /// parent's own or derived route there, else its published one (what publishing the layer gives). A parent whose draft
    /// went (discarded, undone, taken out of the changeset) leaves its children below its published path.
    /// </summary>
    internal const string DraftChildRoutesSql = """
        SELECT t.layer_id, t.entry_id, t.path, t.parent_path, t.parent FROM (
            SELECT c.layer_id, c.entry_id, c.path, d.doc -> 'sys' ->> 'parent' AS parent, coalesce(
                (SELECT p.path FROM aronia.draft_routes p WHERE p.layer_id = c.layer_id AND p.site_id = c.site_id AND p.locale = c.locale
                   AND p.entry_id = (d.doc -> 'sys' ->> 'parent')::uuid AND p.kind = 'canonical' ORDER BY p.derived_from IS NOT NULL LIMIT 1),
                (SELECT p.path FROM aronia.routes p WHERE p.site_id = c.site_id AND p.locale = c.locale
                   AND p.entry_id = (d.doc -> 'sys' ->> 'parent')::uuid AND p.kind = 'canonical')) AS parent_path
            FROM aronia.draft_routes c
            JOIN aronia.draft_documents d ON d.layer_id = c.layer_id AND d.entry_id = c.entry_id AND d.locale = c.locale AND d.site_id = c.site_id
            WHERE c.kind = 'canonical' AND c.derived_from IS NULL AND c.path <> '' AND NOT d.tombstone AND d.doc -> 'sys' ->> 'parent' IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM aronia.draft_documents pd WHERE pd.layer_id = c.layer_id AND pd.locale = c.locale
                              AND pd.entry_id = (d.doc -> 'sys' ->> 'parent')::uuid AND pd.tombstone)
        ) t
        WHERE t.parent_path IS NOT NULL AND t.parent_path <> ''
          AND NOT (t.path LIKE (CASE WHEN t.parent_path = '/' THEN '' ELSE t.parent_path END) || '/%'
                   AND t.path NOT LIKE (CASE WHEN t.parent_path = '/' THEN '' ELSE t.parent_path END) || '/%/%')
        """;

    /// <summary>
    /// What is wrong with the drafted places (M14-A4), one row per page and problem: every tree page outside changesets
    /// without a placement (active or deleted) has a drafted place with a sort key, under a parent that exists outside
    /// changesets in its site (a deleted parent stays restorable); no other entry has one; and an open changeset's create
    /// of a tree page names a parent that exists in that changeset's view.
    /// </summary>
    internal const string DraftPlacesSql = """
        SELECT e.id, 'no drafted place' FROM aronia.entries e
        WHERE e.created_in IS NULL AND e.type IN (SELECT type FROM aronia.tree_types)
          AND NOT EXISTS (SELECT 1 FROM aronia.placements p WHERE p.entry_id = e.id)
          AND NOT EXISTS (SELECT 1 FROM aronia.draft_places dp WHERE dp.entry_id = e.id)
        UNION ALL
        SELECT dp.entry_id, 'no sort key' FROM aronia.draft_places dp WHERE dp.sort_key IS NULL
        UNION ALL
        SELECT dp.entry_id, 'its parent ' || dp.parent_id || ' isn''t a page outside changesets in its site' FROM aronia.draft_places dp
        JOIN aronia.entries e ON e.id = dp.entry_id
        WHERE dp.parent_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM aronia.entries pe WHERE pe.id = dp.parent_id AND pe.created_in IS NULL AND pe.site_id = e.site_id)
        UNION ALL
        SELECT dp.entry_id, 'a drafted place on a placed page, a changeset''s page or a page outside the tree' FROM aronia.draft_places dp
        JOIN aronia.entries e ON e.id = dp.entry_id
        WHERE e.created_in IS NOT NULL OR e.type NOT IN (SELECT type FROM aronia.tree_types)
           OR EXISTS (SELECT 1 FROM aronia.placements p WHERE p.entry_id = dp.entry_id)
        UNION ALL
        SELECT c.entry_id, 'its create in ' || c.changeset_id || ' names a parent that changeset doesn''t see' FROM aronia.changes c
        JOIN aronia.changesets cs ON cs.id = c.changeset_id AND cs.state NOT IN ('published', 'abandoned')
        JOIN aronia.entries e ON e.id = c.entry_id
        WHERE c.kind = 'create' AND e.type IN (SELECT type FROM aronia.tree_types) AND c.payload ->> 'parent' IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM aronia.entries pe WHERE pe.id = (c.payload ->> 'parent')::uuid
                          AND (pe.created_in IS NULL OR pe.created_in = c.changeset_id))
        """;

    /// <summary>Published documents whose tree columns differ from their placement (append a filter on <c>pd</c>).</summary>
    internal const string TreeColumnsSql = """
        SELECT count(*) FROM aronia.published_documents pd
        LEFT JOIN aronia.placements p ON p.entry_id = pd.entry_id AND p.site_id = pd.site_id
        WHERE (pd.parent_id, pd.sort_key) IS DISTINCT FROM (p.parent_id, p.sort_key)
        """;

    /// <summary>
    /// The rows of <c>entry_find_keys</c> that differ from a derivation of them from scratch, either way, for the entries
    /// in <c>$1</c>. Written apart from the migration's <c>refresh_entry_find_keys</c>, from 06's definitions, in two views
    /// of an entry not only in a changeset: as the shared drafts have it (shared) and as published (what a changeset's view
    /// reads of entries it doesn't touch). A row per part the entry has in the view (the invariant part; a variant
    /// published or, shared, with a shared draft); its status there; the title in its locale (the invariant part's, and
    /// every row's default title: in the entry's default locale, the first site's for a shared entry, or the first locale by code
    /// the entry has in the view when it isn't written in that one), from the shared
    /// draft document (shared, or an entry never published) or the published one, lower case and at most 200 characters; the entry's newest shared
    /// draft (shared) or published version, else its creation; the part's last writer (its shared draft's, shared, else its
    /// published version's); and, on the shared invariant row of a tree page without a placement, the parent its shared
    /// draft names (the nil UUID at the top).
    /// </summary>
    internal const string FindKeysSql = """
        WITH views AS (SELECT * FROM (VALUES (true), (false)) v(shared)
        ), titles AS (
            -- Per view, entry and locale: shared (and, since M15-A, published for an entry never published, which has no
            -- published document: a changeset's view reads such an entry from its shared draft), the shared draft
            -- document's title when there is one (not a tombstone); else the published one's.
            SELECT v.shared, k.entry_id, k.locale, left(nullif(lower(coalesce(
                       (SELECT min(dd.doc -> 'sys' ->> 'title') FROM aronia.draft_documents dd
                        WHERE (v.shared OR NOT EXISTS (SELECT 1 FROM aronia.parts pi WHERE pi.entry_id = k.entry_id AND pi.locale = '' AND pi.first_published_at IS NOT NULL))
                          AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = k.entry_id AND dd.locale = k.locale AND NOT dd.tombstone),
                       (SELECT min(pd.doc -> 'sys' ->> 'title') FROM aronia.published_documents pd WHERE pd.entry_id = k.entry_id AND pd.locale = k.locale))), ''), 200) AS title
            FROM (SELECT DISTINCT entry_id, locale FROM aronia.draft_documents UNION SELECT entry_id, locale FROM aronia.published_documents) k
            CROSS JOIN views v
            WHERE k.entry_id = ANY($1)
        ), derived AS (
            SELECT e.id AS entry_id, v.shared, p.locale, e.type, e.site_id, e.lifecycle,
                   CASE WHEN inv.published_version_id IS NOT NULL AND (p.locale = '' OR p.published_version_id IS NOT NULL)
                        THEN CASE WHEN v.shared AND EXISTS (SELECT 1 FROM aronia.drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL
                                               AND (d.locale = p.locale OR d.locale = '') AND array_length(d.changed_fields, 1) > 0)
                                  THEN 'changed' ELSE 'published' END
                        ELSE 'draft' END AS status,
                   (SELECT t.title FROM titles t WHERE t.shared = v.shared AND t.entry_id = e.id
                      AND t.locale = CASE WHEN p.locale = '' THEN dl.locale ELSE p.locale END) AS title_key,
                   (SELECT t.title FROM titles t WHERE t.shared = v.shared AND t.entry_id = e.id AND t.locale = dl.locale) AS default_title_key,
                   greatest(
                       (SELECT max(d.updated_at) FROM aronia.drafts d WHERE v.shared AND d.entry_id = e.id AND d.changeset_id IS NULL),
                       (SELECT max(pv.created_at) FROM aronia.parts vp JOIN aronia.versions pv ON pv.id = vp.published_version_id WHERE vp.entry_id = e.id),
                       CASE WHEN NOT EXISTS (SELECT 1 FROM aronia.drafts d WHERE v.shared AND d.entry_id = e.id AND d.changeset_id IS NULL)
                             AND NOT EXISTS (SELECT 1 FROM aronia.parts vp WHERE vp.entry_id = e.id AND vp.published_version_id IS NOT NULL)
                            THEN e.created_at END) AS edited_at,
                   coalesce((SELECT d.updated_by ->> 'id' FROM aronia.drafts d WHERE v.shared AND d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL),
                            (SELECT pv.actor ->> 'id' FROM aronia.versions pv WHERE pv.id = p.published_version_id)) AS editor,
                   CASE WHEN v.shared AND p.locale = '' AND NOT EXISTS (SELECT 1 FROM aronia.placements pl WHERE pl.entry_id = e.id)
                             AND e.type IN (SELECT t ->> 'key' FROM (SELECT manifest FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1) r,
                                            jsonb_array_elements(r.manifest -> 'types') t WHERE t -> 'route' ->> 'tree' = 'true')
                        THEN coalesce((SELECT dp.parent_id FROM aronia.draft_places dp WHERE dp.entry_id = e.id),
                                      '00000000-0000-0000-0000-000000000000') END AS tree_parent,
                   CASE WHEN v.shared AND p.locale = '' AND NOT EXISTS (SELECT 1 FROM aronia.placements pl WHERE pl.entry_id = e.id)
                             AND e.type IN (SELECT t ->> 'key' FROM (SELECT manifest FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1) r,
                                            jsonb_array_elements(r.manifest -> 'types') t WHERE t -> 'route' ->> 'tree' = 'true')
                        THEN (SELECT dp.sort_key FROM aronia.draft_places dp WHERE dp.entry_id = e.id) END AS tree_key
            FROM aronia.entries e
            CROSS JOIN views v
            JOIN aronia.parts inv ON inv.entry_id = e.id AND inv.locale = ''
            JOIN aronia.parts p ON p.entry_id = e.id
            CROSS JOIN LATERAL (SELECT coalesce(s.default_locale, f.default_locale) AS locale
                                FROM (SELECT 1) one
                                LEFT JOIN aronia.sites s ON s.id = e.site_id
                                LEFT JOIN (SELECT default_locale FROM aronia.sites WHERE ordinal = (SELECT min(ordinal) FROM aronia.sites)) f ON true) std
            CROSS JOIN LATERAL (SELECT CASE WHEN has.locales IS NULL OR std.locale = ANY(has.locales) THEN std.locale ELSE has.locales[1] END AS locale
                                FROM (SELECT array_agg(h.locale ORDER BY h.locale COLLATE "C") AS locales FROM aronia.parts h
                                      WHERE h.entry_id = e.id AND h.locale <> ''
                                        AND (h.published_version_id IS NOT NULL
                                             OR ((v.shared OR inv.first_published_at IS NULL)
                                                 AND h.locale IN (SELECT d.locale FROM aronia.drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL)))) has) dl
            WHERE e.id = ANY($1) AND e.created_in IS NULL
              AND (p.locale = '' OR p.published_version_id IS NOT NULL
                   OR (v.shared AND EXISTS (SELECT 1 FROM aronia.drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL)))
        ), stored AS (
            SELECT entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key FROM aronia.entry_find_keys WHERE entry_id = ANY($1)
        )
        SELECT count(*) FROM ((TABLE derived EXCEPT TABLE stored) UNION ALL (TABLE stored EXCEPT TABLE derived)) x
        """;

    private static async Task ZeroAsync(TestDb connection, Guid[] ids, string what, string sql)
    {
        await using var command = connection.Command(sql);
        command.Bind(ids);
        var count = (long)(await command.ExecuteScalarAsync())!;
        if (count != 0)
        {
            throw new PropertyFailure($"Invariant broken ({count}×): {what}.");
        }
    }
}
