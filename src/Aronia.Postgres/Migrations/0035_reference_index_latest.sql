-- latest marks the rows of each part's last published version, whether or not it is still published, so where-used can
-- list an unpublished part's references as entries.get reads it.
ALTER TABLE reference_index ADD COLUMN latest boolean NOT NULL DEFAULT false;

UPDATE reference_index ri
SET latest = true
WHERE ri.published
   OR (NOT ri.draft
       AND EXISTS (
           SELECT 1 FROM parts p
           JOIN versions v ON v.entry_id = p.entry_id AND v.locale = p.locale
           WHERE p.entry_id = ri.from_entry_id
             AND p.locale = ri.from_locale
             AND ri.from_version_id = v.id
             AND v.kind = 'published'
             AND (p.published_version_id = v.id
                  OR (p.published_version_id IS NULL AND p.first_published_at IS NOT NULL
                      AND NOT EXISTS (SELECT 1 FROM versions n
                                      WHERE n.entry_id = v.entry_id AND n.locale = v.locale AND n.kind = 'published' AND n.number > v.number)))));

DROP INDEX reference_index_to_page;
CREATE INDEX reference_index_to_page ON reference_index (to_entry_id, from_entry_id, from_locale COLLATE "C", draft, COALESCE(from_changeset_id, '00000000-0000-0000-0000-000000000000'::uuid), field_path COLLATE "C", id) WHERE published OR draft OR latest;
CREATE INDEX reference_index_from_latest ON reference_index (from_entry_id) WHERE latest;
