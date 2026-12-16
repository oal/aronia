-- An entry without a variant in its default locale is listed in the first locale it has, by code
-- (FindEntriesHandler.SummaryLocale, docs/spec/06-api.md#finding-entries), so its default title key is its title there and
-- no longer null. The function is 0001's with the locale chosen so (dl); the keys of the entries it changes are derived again.
CREATE OR REPLACE FUNCTION refresh_entry_find_keys(ids uuid[], types text[]) RETURNS void
    LANGUAGE sql
    VOLATILE SET search_path FROM CURRENT
    AS $$
    DELETE FROM entry_find_keys WHERE entry_id = ANY (ids) OR type = ANY (types);
    INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key)
    SELECT e.id, v.shared, p.locale, e.type, e.site_id, e.lifecycle,
           CASE WHEN inv.published_version_id IS NULL OR (p.locale <> '' AND p.published_version_id IS NULL) THEN 'draft'
                WHEN v.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale IN (p.locale, '') AND d.changeset_id IS NULL
                                          AND cardinality(d.changed_fields) > 0) THEN 'changed'
                ELSE 'published' END,
           CASE WHEN p.locale = '' OR p.locale = dl.locale THEN dt.key ELSE pt.key END,
           dt.key,
           coalesce(le.at, e.created_at),
           coalesce(CASE WHEN v.shared THEN sd.by END, (SELECT pv.actor ->> 'id' FROM versions pv WHERE pv.id = p.published_version_id)),
           CASE WHEN tp.tree THEN coalesce(dp.parent_id, '00000000-0000-0000-0000-000000000000') END,
           CASE WHEN tp.tree THEN dp.sort_key END
    FROM entries e
    CROSS JOIN (VALUES (true), (false)) AS v(shared)
    JOIN parts inv ON inv.entry_id = e.id AND inv.locale = ''
    JOIN parts p ON p.entry_id = e.id
    LEFT JOIN LATERAL (
        SELECT d.updated_by ->> 'id' AS by FROM drafts d
        WHERE v.shared AND d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL
    ) sd ON true
    CROSS JOIN LATERAL (
        SELECT v.shared AND p.locale = '' AND EXISTS (SELECT 1 FROM tree_types tt WHERE tt.type = e.type)
               AND NOT EXISTS (SELECT 1 FROM placements pl WHERE pl.entry_id = e.id) AS tree
    ) tp
    LEFT JOIN draft_places dp ON tp.tree AND dp.entry_id = e.id
    CROSS JOIN LATERAL (
        SELECT coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                        (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)) AS locale
    ) std
    CROSS JOIN LATERAL (
        SELECT coalesce(
            (SELECT lp.locale FROM parts lp
             WHERE lp.entry_id = e.id AND lp.locale <> ''
               AND (lp.published_version_id IS NOT NULL
                    OR ((v.shared OR inv.first_published_at IS NULL)
                        AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = lp.locale AND d.changeset_id IS NULL)))
             ORDER BY lp.locale = std.locale DESC, lp.locale COLLATE "C" LIMIT 1),
            std.locale) AS locale
    ) dl
    CROSS JOIN LATERAL (
        SELECT left(nullif(lower(coalesce(
            (SELECT dd.doc -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = dl.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.doc -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = dl.locale
             ORDER BY pd.site_id LIMIT 1))), ''), 200) AS key
    ) dt
    LEFT JOIN LATERAL (
        SELECT left(nullif(lower(coalesce(
            (SELECT dd.doc -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = p.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.doc -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = p.locale
             ORDER BY pd.site_id LIMIT 1))), ''), 200) AS key
        WHERE p.locale <> '' AND p.locale IS DISTINCT FROM dl.locale
    ) pt ON true
    CROSS JOIN LATERAL (
        SELECT max(w.at) AS at FROM (
            SELECT d.updated_at AS at FROM drafts d WHERE v.shared AND d.entry_id = e.id AND d.changeset_id IS NULL
            UNION ALL
            SELECT pv.created_at FROM parts vp JOIN versions pv ON pv.id = vp.published_version_id WHERE vp.entry_id = e.id
        ) w
    ) le
    WHERE (e.id = ANY (ids) OR e.type = ANY (types)) AND e.created_in IS NULL
      AND (p.locale = '' OR p.published_version_id IS NOT NULL
           OR (v.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL)))
    ON CONFLICT (entry_id, shared, locale) DO UPDATE SET
        type = EXCLUDED.type, site_id = EXCLUDED.site_id, lifecycle = EXCLUDED.lifecycle, status = EXCLUDED.status,
        title_key = EXCLUDED.title_key, default_title_key = EXCLUDED.default_title_key, edited_at = EXCLUDED.edited_at,
        editor = EXCLUDED.editor, tree_parent = EXCLUDED.tree_parent, tree_key = EXCLUDED.tree_key;
$$;

SELECT refresh_entry_find_keys(array_agg(DISTINCT e.id), '{}')
FROM entries e
JOIN parts p ON p.entry_id = e.id AND p.locale <> ''
WHERE NOT EXISTS (
    SELECT 1 FROM parts dp
    WHERE dp.entry_id = e.id AND dp.published_version_id IS NOT NULL
      AND dp.locale = coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                               (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)))
HAVING count(*) > 0;
