-- When a part was created and when a checkpoint's write happened, by the entry's revision sequence: an undo tells a
-- language added since from one that was there by these, also after the event log has dropped the creation event.
ALTER TABLE parts ADD COLUMN created_revision INTEGER DEFAULT 0 NOT NULL;
UPDATE parts SET created_revision = (SELECT e.revision FROM entries e WHERE e.id = parts.entry_id);
ALTER TABLE versions ADD COLUMN write_revision INTEGER;
