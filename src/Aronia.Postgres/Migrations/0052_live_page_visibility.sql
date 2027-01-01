-- A live page's effective visibility is its own, its type's minimum and every ancestor's, joined. Publishing a page that
-- had been taken down and moved could leave it, or a page below it, wider than that. Each live page is compared with its
-- chain, and one that admits a reader the chain refuses gets the chain's rule. A page that is narrower stays as it is,
-- so the upgrade opens nothing. Pages without a published placement aren't live and keep what they have.
WITH RECURSIVE chain(page, entry_id) AS (
    SELECT entry_id, entry_id FROM placements
    UNION
    SELECT c.page, p.parent_id FROM chain c JOIN placements p ON p.entry_id = c.entry_id WHERE p.parent_id IS NOT NULL
), minimum(type, names) AS (
    SELECT t.value ->> 'key',
           CASE WHEN t.value -> 'visibility' @> '["signedIn"]' THEN 'signedIn'
                ELSE (SELECT string_agg(n.value, '|' ORDER BY n.value COLLATE "C") FROM jsonb_array_elements_text(t.value -> 'visibility') n) END
    FROM (SELECT manifest FROM schema_revisions ORDER BY number DESC LIMIT 1) s, jsonb_array_elements(s.manifest -> 'types') t
    WHERE jsonb_typeof(t.value -> 'visibility') = 'array' AND NOT t.value -> 'visibility' @> '["public"]'
), requirement(page, names) AS (
    SELECT c.page, r.names
    FROM chain c JOIN entries e ON e.id = c.entry_id CROSS JOIN LATERAL string_to_table(e.visibility, '&') AS r(names)
    WHERE r.names <> 'public'
    UNION
    SELECT c.page, m.names
    FROM chain c JOIN entries e ON e.id = c.entry_id JOIN minimum m ON m.type = e.type
    WHERE m.names IS NOT NULL
), kept(page, names) AS (
    -- A requirement goes when another of the page's implies it: every group implies signedIn, fewer names imply more.
    SELECT r.page, r.names FROM requirement r
    WHERE NOT EXISTS (
        SELECT 1 FROM requirement o
        WHERE o.page = r.page AND o.names <> r.names
          AND (r.names = 'signedIn' OR string_to_array(o.names, '|') <@ string_to_array(r.names, '|')))
), wider(page) AS (
    SELECT DISTINCT k.page FROM kept k JOIN entries e ON e.id = k.page
    WHERE NOT EXISTS (
        SELECT 1 FROM string_to_table(e.effective_visibility, '&') AS s(names)
        WHERE s.names <> 'public' AND (k.names = 'signedIn' OR string_to_array(s.names, '|') <@ string_to_array(k.names, '|')))
), corrected(page, visibility) AS (
    SELECT k.page, string_agg(k.names, '&' ORDER BY k.names COLLATE "C") FROM kept k JOIN wider w ON w.page = k.page GROUP BY k.page
)
UPDATE entries e SET effective_visibility = c.visibility FROM corrected c WHERE e.id = c.page;

-- What the read model holds of a page follows the page.
UPDATE published_documents d SET visibility = e.effective_visibility
FROM entries e JOIN placements p ON p.entry_id = e.id
WHERE e.id = d.entry_id AND d.visibility <> e.effective_visibility;

UPDATE search_documents d SET visibility = e.effective_visibility
FROM entries e JOIN placements p ON p.entry_id = e.id
WHERE e.id = d.entry_id AND d.visibility <> e.effective_visibility;

-- The vector search module makes its table itself, so a site without the module has none.
DO $$
BEGIN
    IF to_regclass('vector_chunks') IS NOT NULL THEN
        UPDATE vector_chunks d SET visibility = e.effective_visibility
        FROM entries e JOIN placements p ON p.entry_id = e.id
        WHERE e.id = d.entry_id AND d.visibility <> e.effective_visibility;
    END IF;
END
$$;
