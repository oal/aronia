-- Sort keys per document (docs/plans/sorting.md, ADR 0040): one key per sorted text field, its title for now
-- ({"sys.title": key}, as Aronia.Content.DocumentSortKeys writes it). Nullable for tombstones, and before the startup
-- rebuild fills the rows an older database has.
ALTER TABLE published_documents ADD COLUMN sort_keys jsonb;
ALTER TABLE draft_documents ADD COLUMN sort_keys jsonb;
ALTER TABLE overlay_documents ADD COLUMN sort_keys jsonb;

-- The find keys' title keys compare as bytes, as the key's language order does (the columns' btree indexes follow).
ALTER TABLE entry_find_keys ALTER COLUMN title_key TYPE text COLLATE "C";
ALTER TABLE entry_find_keys ALTER COLUMN default_title_key TYPE text COLLATE "C";

-- A listing sorted by title: one type's documents in a site and locale, in the key's byte order (the language's
-- alphabet), with missing and empty titles (null) sorted last ascending and first descending. Titles index as text,
-- so their column and the query expression are the same with COLLATE "C".
CREATE INDEX published_documents_title ON published_documents (site_id, type, locale, (nullif(sort_keys ->> 'sys.title', '!!') COLLATE "C"), entry_id);

-- The find keys' title keys are copied from the stored document keys: lower case and 200 characters are gone.
CREATE OR REPLACE FUNCTION refresh_entry_find_keys(ids uuid[], types text[]) RETURNS void
    LANGUAGE sql
    VOLATILE SET search_path FROM CURRENT SET jit = off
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
    LEFT JOIN LATERAL (
        SELECT dd.head -> 'sys' ->> 'title' AS title, dd.sort_keys ->> 'sys.title' AS key
        FROM draft_documents dd
        WHERE (v.shared OR inv.first_published_at IS NULL)
          AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = dl.locale AND NOT dd.tombstone
        ORDER BY dd.site_id LIMIT 1
    ) dtd ON true
    LEFT JOIN LATERAL (
        SELECT pd.head -> 'sys' ->> 'title' AS title, pd.sort_keys ->> 'sys.title' AS key
        FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = dl.locale
        ORDER BY pd.site_id LIMIT 1
    ) ptd ON true
    CROSS JOIN LATERAL (
        SELECT CASE WHEN dtd.title IS NOT NULL THEN nullif(dtd.key, '!!')
                    WHEN ptd.title IS NOT NULL THEN nullif(ptd.key, '!!') END AS key
    ) dt
    LEFT JOIN LATERAL (
        SELECT dd.head -> 'sys' ->> 'title' AS title, dd.sort_keys ->> 'sys.title' AS key
        FROM draft_documents dd
        WHERE (v.shared OR inv.first_published_at IS NULL)
          AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = p.locale AND NOT dd.tombstone
        ORDER BY dd.site_id LIMIT 1
    ) ddpt ON true
    LEFT JOIN LATERAL (
        SELECT pd.head -> 'sys' ->> 'title' AS title, pd.sort_keys ->> 'sys.title' AS key
        FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = p.locale
        ORDER BY pd.site_id LIMIT 1
    ) pdpt ON true
    LEFT JOIN LATERAL (
        SELECT CASE WHEN ddpt.title IS NOT NULL THEN nullif(ddpt.key, '!!')
                    WHEN pdpt.title IS NOT NULL THEN nullif(pdpt.key, '!!') END AS key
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
