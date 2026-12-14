-- Entries of a type without [Title] are named by its first text field with a value (#79, docs/spec/03-content-model.md#system-fields):
-- among the text fields that aren't retired and that every reader gets (no visibility, no required permission), in the
-- type's order; asset types keep going by their file. Documents written before had no title (sys.title null); this names
-- them by the applied manifest as EntryLoader.Title does, so the Query API, references' stubs, the tree, entries.find's
-- sort and search agree with what the core now writes. Their entries' find keys are derived again, and forgetting the
-- search configurations makes the indexer's next run rebuild the search documents (as 0008 does), which weigh the title.
CREATE TEMPORARY TABLE fallback_title_fields ON COMMIT DROP AS
SELECT t ->> 'key' AS type, array_agg(f ->> 'key' ORDER BY n) AS keys
FROM (SELECT manifest FROM schema_revisions ORDER BY number DESC LIMIT 1) applied,
     jsonb_array_elements(applied.manifest -> 'types') t,
     jsonb_array_elements(t -> 'fields') WITH ORDINALITY AS field(f, n)
WHERE jsonb_typeof(t -> 'titleField') IS DISTINCT FROM 'string'
  AND jsonb_typeof(t -> 'assetKind') IS DISTINCT FROM 'string'
  AND f ->> 'kind' = 'text'
  AND (f -> 'retired') IS DISTINCT FROM 'true'::jsonb
  AND jsonb_typeof(f -> 'requiresPermission') IS DISTINCT FROM 'string'
  AND CASE WHEN jsonb_typeof(f -> 'visibility') = 'array' THEN jsonb_array_length(f -> 'visibility') = 0 ELSE true END
GROUP BY 1;

CREATE TEMPORARY TABLE fallback_titled (type text NOT NULL) ON COMMIT DROP;

WITH titled AS (
    SELECT p.site_id, p.entry_id, p.locale,
           (SELECT p.doc -> 'fields' ->> k FROM unnest(c.keys) WITH ORDINALITY AS u(k, o)
            WHERE jsonb_typeof(p.doc -> 'fields' -> k) = 'string' AND btrim(p.doc -> 'fields' ->> k, E' \t\n\r') <> ''
            ORDER BY o LIMIT 1) AS title
    FROM published_documents p JOIN fallback_title_fields c ON c.type = p.type
    WHERE jsonb_typeof(p.doc -> 'sys' -> 'title') IS DISTINCT FROM 'string'),
named AS (
    UPDATE published_documents d
    SET doc = jsonb_set(d.doc, '{sys,title}', to_jsonb(t.title)),
        etag = '"' || left(encode(sha256(convert_to(jsonb_set(d.doc, '{sys,title}', to_jsonb(t.title))::text, 'UTF8')), 'hex'), 32) || '"'
    FROM titled t
    WHERE t.title IS NOT NULL AND d.site_id IS NOT DISTINCT FROM t.site_id AND d.entry_id = t.entry_id AND d.locale = t.locale
    RETURNING d.type)
INSERT INTO fallback_titled SELECT DISTINCT type FROM named;

WITH titled AS (
    SELECT p.layer_id, p.site_id, p.entry_id, p.locale,
           (SELECT p.doc -> 'fields' ->> k FROM unnest(c.keys) WITH ORDINALITY AS u(k, o)
            WHERE jsonb_typeof(p.doc -> 'fields' -> k) = 'string' AND btrim(p.doc -> 'fields' ->> k, E' \t\n\r') <> ''
            ORDER BY o LIMIT 1) AS title
    FROM draft_documents p JOIN fallback_title_fields c ON c.type = p.type
    WHERE NOT p.tombstone AND p.doc ? 'sys' AND jsonb_typeof(p.doc -> 'sys' -> 'title') IS DISTINCT FROM 'string'),
named AS (
    UPDATE draft_documents d
    SET doc = jsonb_set(d.doc, '{sys,title}', to_jsonb(t.title)),
        etag = '"' || left(encode(sha256(convert_to(jsonb_set(d.doc, '{sys,title}', to_jsonb(t.title))::text, 'UTF8')), 'hex'), 32) || '"'
    FROM titled t
    WHERE t.title IS NOT NULL AND d.layer_id = t.layer_id AND d.site_id IS NOT DISTINCT FROM t.site_id AND d.entry_id = t.entry_id AND d.locale = t.locale
    RETURNING d.type)
INSERT INTO fallback_titled SELECT DISTINCT type FROM named;

SELECT refresh_entry_find_keys('{}'::uuid[], array_agg(DISTINCT type)) FROM fallback_titled HAVING count(*) > 0;

DELETE FROM system_keys WHERE name = 'search.fts' AND EXISTS (SELECT 1 FROM fallback_titled);
