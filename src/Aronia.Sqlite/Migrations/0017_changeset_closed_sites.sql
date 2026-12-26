-- The sites of a changeset's entries when it was published or abandoned ('' for shared entries), a JSON array: its
-- drafts are gone then, and who sees it goes by these (docs/spec/09-security.md#changesets-and-sites). Null while it is
-- under way.
ALTER TABLE changesets ADD COLUMN closed_sites text;
