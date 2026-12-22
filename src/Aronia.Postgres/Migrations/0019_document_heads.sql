-- Every stored document gets a head (docs/spec/05-storage.md#document-heads): the document with its fields cut to an asset's
-- file and alternative text, which is what titles, URLs, dates, parents and reference stubs are read from. A document is stored
-- compressed and out of line, so reading sys from doc unpacked all of it each time. Postgres derives head from doc on every write, so
-- no writer can leave it behind. New documents are compressed with LZ4, which unpacks several times faster than pglz, and those
-- there are written again with it: a column's setting is for new values only.
--
-- This rewrites the three tables of documents, their indexes included, once: it reads and writes about their size, needs that
-- much free disk beside them until it commits, and holds them exclusively meanwhile (reads wait).

-- All three at once, in the order the reads of a preview take them: a host of the version before may be reading meanwhile. Taken one by
-- one as the script goes, drafts would be held while published documents are waited for, and a reader the other way round.
LOCK TABLE published_documents, draft_documents, overlay_documents IN ACCESS EXCLUSIVE MODE;

-- Null, not left out, where there is no file or text, as a stub shows them. jsonb_build_object isn't immutable, which a generated column needs.
CREATE FUNCTION document_head(doc jsonb) RETURNS jsonb
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN CASE WHEN jsonb_typeof(doc -> 'fields') = 'object'
        THEN jsonb_set(jsonb_set((doc - 'fields') || '{"fields": {}}'::jsonb,
            '{fields,blob}', coalesce(doc -> 'fields' -> 'blob', 'null'::jsonb)), '{fields,alt}', coalesce(doc -> 'fields' -> 'alt', 'null'::jsonb))
        ELSE doc END;

DROP INDEX draft_documents_parent;

DO $$
DECLARE
    documents text;
    -- A server can be built without LZ4. Its documents stay as they are, and only the head is added.
    lz4 boolean := EXISTS (SELECT 1 FROM pg_settings WHERE name = 'default_toast_compression' AND 'lz4' = ANY (enumvals));
    head text := 'ADD COLUMN head jsonb NOT NULL GENERATED ALWAYS AS (document_head(doc)) STORED';
BEGIN
    FOREACH documents IN ARRAY ARRAY['published_documents', 'draft_documents', 'overlay_documents'] LOOP
        IF NOT lz4 THEN
            EXECUTE format('ALTER TABLE %I %s', documents, head);
            CONTINUE;
        END IF;
        BEGIN
            -- One rewrite for both. The expression unpacks each document: copied as it is, it would keep its compression.
            EXECUTE format('ALTER TABLE %I ALTER COLUMN doc TYPE jsonb USING doc || ''{}''::jsonb, ALTER COLUMN doc SET COMPRESSION lz4, %s', documents, head);
        EXCEPTION WHEN feature_not_supported THEN
            -- Someone's own view reads the column, which can't be given a type then: two rewrites, the same result.
            EXECUTE format('ALTER TABLE %I ALTER COLUMN doc SET COMPRESSION lz4', documents);
            EXECUTE format('UPDATE %I SET doc = doc || ''{}''::jsonb', documents);
            EXECUTE format('ALTER TABLE %I %s', documents, head);
        END;
    END LOOP;
END $$;

-- A table written anew has no visibility map, which index-only scans (the tree's) need, and its new column no statistics. Autovacuum
-- counts changes since, so it wouldn't come for long. VACUUM can't run here: the migrator does it when it finds this, however
-- often it was stopped before it had. A new database gets neither: statistics taken of empty tables would plan for empty ones.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM published_documents) OR EXISTS (SELECT 1 FROM draft_documents) OR EXISTS (SELECT 1 FROM overlay_documents) THEN
        COMMENT ON FUNCTION document_head(jsonb) IS 'vacuum pending';
    END IF;
END $$;

CREATE INDEX draft_documents_parent ON draft_documents (((head -> 'sys') ->> 'parent'));

-- As in 0012, with titles read from head.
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
            (SELECT dd.head -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = dl.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.head -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = dl.locale
             ORDER BY pd.site_id LIMIT 1))), ''), 200) AS key
    ) dt
    LEFT JOIN LATERAL (
        SELECT left(nullif(lower(coalesce(
            (SELECT dd.head -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = p.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.head -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = p.locale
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
