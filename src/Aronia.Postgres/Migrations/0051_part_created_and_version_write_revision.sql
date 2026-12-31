-- When a part was created and when a checkpoint's write happened, by the entry's revision sequence: an undo tells a
-- language added since from one that was there by these, also after the event log has dropped the creation event.
ALTER TABLE parts ADD COLUMN created_revision bigint NOT NULL DEFAULT 0;
UPDATE parts p SET created_revision = e.revision FROM entries e WHERE e.id = p.entry_id;
ALTER TABLE versions ADD COLUMN write_revision bigint;
