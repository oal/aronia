namespace Aronia.PropertyTests;

/// <summary>
/// The checks of <see cref="Invariants"/> that SQLite can't run as Postgres spells them (no <c>LATERAL</c>, no arrays),
/// written again with the same meaning. A change to one there is a change here.
/// </summary>
internal static class SqliteChecks
{
    public const string Ids = "(SELECT value FROM json_each($1))";

    public const string UnchangedFields = $"""
        SELECT count(*) FROM drafts d
        JOIN parts p ON p.entry_id = d.entry_id AND p.locale = d.locale
        JOIN versions v ON v.id = p.published_version_id
        JOIN json_each(d.changed_fields) f
        WHERE d.entry_id IN {Ids} AND canonical(v.data -> f.value) IS canonical(d.data -> f.value)
          AND NOT EXISTS (SELECT 1 FROM json_each(d.conflicts) m WHERE m.value ->> 'field' = f.value AND m.value ->> 'changeset' IS NOT NULL)
        """;

    public const string StrayMarkers = $"""
        SELECT count(*) FROM drafts d JOIN json_each(d.conflicts) m
        WHERE d.entry_id IN {Ids} AND (m.value ->> 'field') NOT IN (SELECT value FROM json_each(d.changed_fields))
        """;

    public const string StaleDocuments = $"""
        SELECT count(*) FROM published_documents pd
        JOIN parts p ON p.entry_id = pd.entry_id AND (p.locale = '' OR p.locale = pd.locale)
        LEFT JOIN versions v ON v.id = p.published_version_id
        WHERE pd.entry_id IN {Ids} AND (v.id IS NULL
          OR EXISTS (SELECT 1 FROM json_each(v.data) kv WHERE canonical(pd.doc -> 'fields' -> kv.key) IS NOT canonical(v.data -> kv.key)))
        """;

    public const string DraftSearch = $"""
        WITH drafted AS (SELECT layer_id, site_id, entry_id, locale FROM draft_documents WHERE NOT tombstone AND entry_id IN {Ids}),
             indexed AS (SELECT layer_id, site_id, entry_id, locale FROM draft_search_documents WHERE entry_id IN {Ids}),
             unindexed AS (SELECT * FROM drafted EXCEPT SELECT * FROM indexed),
             stale AS (SELECT * FROM indexed EXCEPT SELECT * FROM drafted)
        SELECT coalesce(group_concat(x.side || ' ' || x.entry_id || ' in ' || x.layer_id || ' (' || x.locale || ')', '; '), '')
        FROM (SELECT 'unindexed' AS side, * FROM unindexed UNION ALL SELECT 'stale', * FROM stale) x
        """;

    /// <summary>That the full-text indexes hold the words of the search documents, all and no others: FTS5 fails the statement otherwise.</summary>
    public static readonly string[] SearchIndexes =
    [
        "INSERT INTO search_index (search_index, rank) VALUES ('integrity-check', 1)",
        "INSERT INTO draft_search_index (draft_search_index, rank) VALUES ('integrity-check', 1)",
        "INSERT INTO search_title_index (search_title_index, rank) VALUES ('integrity-check', 1)",
        "INSERT INTO draft_search_title_index (draft_search_title_index, rank) VALUES ('integrity-check', 1)",
    ];

    /// <summary><see cref="Invariants.FindKeysSql"/>.</summary>
    public const string FindKeys = $"""
        WITH views(shared) AS (VALUES (1), (0)
        ), tree(type) AS (
            SELECT t.value ->> 'key' FROM (SELECT manifest FROM schema_revisions ORDER BY number DESC LIMIT 1) r, json_each(r.manifest -> 'types') t
            WHERE t.value -> 'route' ->> 'tree'
        ), titles AS (
            SELECT v.shared, k.entry_id, k.locale,
                   CASE
                       WHEN EXISTS (SELECT 1 FROM draft_documents dd
                                    WHERE (v.shared OR NOT EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = k.entry_id AND pi.locale = '' AND pi.first_published_at IS NOT NULL))
                                      AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = k.entry_id AND dd.locale = k.locale AND NOT dd.tombstone)
                       THEN (SELECT min(nullif(dd.sort_keys ->> '$."sys.title"', '!!')) FROM draft_documents dd
                             WHERE (v.shared OR NOT EXISTS (SELECT 1 FROM parts pi WHERE pi.entry_id = k.entry_id AND pi.locale = '' AND pi.first_published_at IS NOT NULL))
                               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = k.entry_id AND dd.locale = k.locale AND NOT dd.tombstone)
                       WHEN EXISTS (SELECT 1 FROM published_documents pd WHERE pd.entry_id = k.entry_id AND pd.locale = k.locale)
                       THEN (SELECT min(nullif(pd.sort_keys ->> '$."sys.title"', '!!')) FROM published_documents pd WHERE pd.entry_id = k.entry_id AND pd.locale = k.locale)
                   END AS title
            FROM (SELECT DISTINCT entry_id, locale FROM draft_documents UNION SELECT entry_id, locale FROM published_documents) k
            CROSS JOIN views v
            WHERE k.entry_id IN {Ids}
        ), seen AS (
            SELECT e.id, e.type, e.site_id, e.lifecycle, e.created_at, v.shared, inv.published_version_id IS NOT NULL AS live, inv.first_published_at IS NULL AS fresh,
                   coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id), (SELECT s.default_locale FROM sites s WHERE s.ordinal = (SELECT min(ordinal) FROM sites))) AS std
            FROM entries e CROSS JOIN views v JOIN parts inv ON inv.entry_id = e.id AND inv.locale = ''
            WHERE e.id IN {Ids} AND e.created_in IS NULL
        ), has AS (
            SELECT e.id, e.shared, h.locale FROM seen e JOIN parts h ON h.entry_id = e.id AND h.locale <> ''
            WHERE h.published_version_id IS NOT NULL
               OR ((e.shared OR e.fresh) AND h.locale IN (SELECT d.locale FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL))
        ), shown AS (
            SELECT e.*, CASE WHEN NOT EXISTS (SELECT 1 FROM has h WHERE h.id = e.id AND h.shared = e.shared)
                               OR EXISTS (SELECT 1 FROM has h WHERE h.id = e.id AND h.shared = e.shared AND h.locale = e.std) THEN e.std
                             ELSE (SELECT min(h.locale) FROM has h WHERE h.id = e.id AND h.shared = e.shared) END AS dl
            FROM seen e
        ), derived AS (
            SELECT e.id AS entry_id, e.shared, p.locale, e.type, e.site_id, e.lifecycle,
                   CASE WHEN e.live AND (p.locale = '' OR p.published_version_id IS NOT NULL)
                        THEN CASE WHEN e.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.changeset_id IS NULL
                                               AND (d.locale = p.locale OR d.locale = '') AND json_array_length(d.changed_fields) > 0)
                                  THEN 'changed' ELSE 'published' END
                        ELSE 'draft' END AS status,
                   (SELECT t.title FROM titles t WHERE t.shared = e.shared AND t.entry_id = e.id AND t.locale = CASE WHEN p.locale = '' THEN e.dl ELSE p.locale END) AS title_key,
                   (SELECT t.title FROM titles t WHERE t.shared = e.shared AND t.entry_id = e.id AND t.locale = e.dl) AS default_title_key,
                   (SELECT max(at) FROM (
                       SELECT max(d.updated_at) AS at FROM drafts d WHERE e.shared AND d.entry_id = e.id AND d.changeset_id IS NULL
                       UNION ALL SELECT max(pv.created_at) FROM parts vp JOIN versions pv ON pv.id = vp.published_version_id WHERE vp.entry_id = e.id
                       UNION ALL SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM drafts d WHERE e.shared AND d.entry_id = e.id AND d.changeset_id IS NULL)
                             AND NOT EXISTS (SELECT 1 FROM parts vp WHERE vp.entry_id = e.id AND vp.published_version_id IS NOT NULL)
                            THEN e.created_at END)) AS edited_at,
                   coalesce((SELECT d.updated_by ->> 'id' FROM drafts d WHERE e.shared AND d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL),
                            (SELECT pv.actor ->> 'id' FROM versions pv WHERE pv.id = p.published_version_id)) AS editor,
                   CASE WHEN e.shared AND p.locale = '' AND NOT EXISTS (SELECT 1 FROM placements pl WHERE pl.entry_id = e.id) AND e.type IN (SELECT type FROM tree)
                        THEN coalesce((SELECT dp.parent_id FROM draft_places dp WHERE dp.entry_id = e.id), '00000000-0000-0000-0000-000000000000') END AS tree_parent,
                   CASE WHEN e.shared AND p.locale = '' AND NOT EXISTS (SELECT 1 FROM placements pl WHERE pl.entry_id = e.id) AND e.type IN (SELECT type FROM tree)
                        THEN (SELECT dp.sort_key FROM draft_places dp WHERE dp.entry_id = e.id) END AS tree_key
            FROM shown e JOIN parts p ON p.entry_id = e.id
            WHERE p.locale = '' OR p.published_version_id IS NOT NULL
               OR (e.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL))
        ), stored AS (
            SELECT entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key
            FROM entry_find_keys WHERE entry_id IN {Ids}
        ), missing AS (SELECT * FROM derived EXCEPT SELECT * FROM stored), extra AS (SELECT * FROM stored EXCEPT SELECT * FROM derived)
        SELECT (SELECT count(*) FROM missing) + (SELECT count(*) FROM extra)
        """;
}
