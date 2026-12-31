-- When a part was created, by the entry's revision sequence: an undo tells a language added since from one that was
-- there by this, also after the event log has dropped the creation event. Existing parts keep 0 (the default) rather
-- than the entry's current revision: their true creation revision isn't stored, and a later number would make every
-- pre-existing language look added since an older write.
ALTER TABLE parts ADD COLUMN created_revision INTEGER DEFAULT 0 NOT NULL;
