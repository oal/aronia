-- A publish that moved several pages could store paths built on a parent's old one, and pages below it were then missed when
-- a page above was renamed or moved. Every path follows from the parents, so write them all again.
WITH RECURSIVE tree(entry_id, site_id, path) AS (
    SELECT p.entry_id, p.site_id, p.entry_id::text
    FROM placements p
    WHERE NOT EXISTS (SELECT 1 FROM placements above WHERE above.entry_id = p.parent_id)
    UNION ALL
    SELECT p.entry_id, p.site_id, tree.path || '/' || p.entry_id
    FROM tree
    JOIN placements p ON p.site_id = tree.site_id AND p.parent_id = tree.entry_id
)
UPDATE placements
SET tree_path = tree.path
FROM tree
WHERE tree.entry_id = placements.entry_id AND placements.tree_path <> tree.path;
