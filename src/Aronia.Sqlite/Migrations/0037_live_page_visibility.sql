-- A live page's effective visibility is its own, its type's minimum and every ancestor's, joined. Publishing a page that
-- had been taken down and moved could leave it, or a page below it, wider than that. Each live page is compared with its
-- chain, and one that admits a reader the chain refuses gets the chain's rule. A page that is narrower stays as it is,
-- so the upgrade opens nothing. Pages without a published placement aren't live and keep what they have.
WITH RECURSIVE chain(page, entry_id) AS (
    SELECT entry_id, entry_id FROM placements
    UNION
    SELECT c.page, p.parent_id FROM chain c JOIN placements p ON p.entry_id = c.entry_id WHERE p.parent_id IS NOT NULL
), minimum(type, names) AS MATERIALIZED (
    SELECT t.value ->> '$.key',
           CASE WHEN EXISTS (SELECT 1 FROM json_each(t.value, '$.visibility') n WHERE n.value = 'signedIn') THEN 'signedIn'
                ELSE (SELECT group_concat(o.value, '|') FROM (SELECT n.value FROM json_each(t.value, '$.visibility') n ORDER BY n.value) o) END
    FROM (SELECT manifest FROM schema_revisions ORDER BY number DESC LIMIT 1) s, json_each(s.manifest, '$.types') t
    WHERE json_type(t.value, '$.visibility') = 'array'
      AND NOT EXISTS (SELECT 1 FROM json_each(t.value, '$.visibility') n WHERE n.value = 'public')
), requirement(page, names) AS MATERIALIZED (
    SELECT c.page, r.value
    FROM chain c JOIN entries e ON e.id = c.entry_id JOIN json_each('["' || replace(e.visibility, '&', '","') || '"]') r
    WHERE e.visibility <> 'public'
    UNION
    SELECT c.page, m.names
    FROM chain c JOIN entries e ON e.id = c.entry_id JOIN minimum m ON m.type = e.type
    WHERE m.names IS NOT NULL
), kept(page, names) AS MATERIALIZED (
    -- A requirement goes when another of the page's implies it: every group implies signedIn, fewer names imply more.
    SELECT r.page, r.names FROM requirement r
    WHERE NOT EXISTS (
        SELECT 1 FROM requirement o
        WHERE o.page = r.page AND o.names <> r.names
          AND (r.names = 'signedIn' OR NOT EXISTS (
              SELECT 1 FROM json_each('["' || replace(o.names, '|', '","') || '"]') n
              WHERE instr('|' || r.names || '|', '|' || n.value || '|') = 0)))
), wider(page) AS MATERIALIZED (
    SELECT DISTINCT k.page FROM kept k JOIN entries e ON e.id = k.page
    WHERE NOT EXISTS (
        SELECT 1 FROM json_each('["' || replace(e.effective_visibility, '&', '","') || '"]') s
        WHERE s.value <> 'public' AND (k.names = 'signedIn' OR NOT EXISTS (
            SELECT 1 FROM json_each('["' || replace(s.value, '|', '","') || '"]') n
            WHERE instr('|' || k.names || '|', '|' || n.value || '|') = 0)))
), corrected(page, visibility) AS (
    SELECT o.page, group_concat(o.names, '&')
    FROM (SELECT k.page, k.names FROM kept k JOIN wider w ON w.page = k.page ORDER BY k.page, k.names) o
    GROUP BY o.page
)
UPDATE entries SET effective_visibility = c.visibility FROM corrected c WHERE entries.id = c.page;

-- What the read model holds of a page follows the page.
UPDATE published_documents SET visibility = e.effective_visibility
FROM entries e JOIN placements p ON p.entry_id = e.id
WHERE e.id = published_documents.entry_id AND published_documents.visibility <> e.effective_visibility;

UPDATE search_documents SET visibility = e.effective_visibility
FROM entries e JOIN placements p ON p.entry_id = e.id
WHERE e.id = search_documents.entry_id AND search_documents.visibility <> e.effective_visibility;
