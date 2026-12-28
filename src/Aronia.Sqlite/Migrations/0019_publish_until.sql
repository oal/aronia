-- Publish until: when a published part ends, kept with published state (docs/spec/03-content-model.md#publish-until).
ALTER TABLE parts ADD COLUMN publish_until TEXT;
ALTER TABLE parts ADD COLUMN publish_until_failure TEXT;
ALTER TABLE parts ADD COLUMN publish_until_retry_at TEXT;
ALTER TABLE parts ADD COLUMN publish_until_attempts INTEGER DEFAULT 0 NOT NULL;
CREATE INDEX parts_publish_until ON parts (publish_until) WHERE publish_until IS NOT NULL;

-- The changes table anew with the publishUntil kind (SQLite can't alter a CHECK constraint).
CREATE TABLE changes_new (
    changeset_id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    locale TEXT,
    kind TEXT NOT NULL,
    payload TEXT DEFAULT '{}' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL,
    CONSTRAINT changes_kind_check CHECK ((kind IN ('create', 'move', 'unpublish', 'delete', 'restore', 'visibility', 'publishUntil'))),
    CONSTRAINT changes_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT changes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO changes_new (changeset_id, entry_id, locale, kind, payload, created_at, created_by)
SELECT changeset_id, entry_id, locale, kind, payload, created_at, created_by FROM changes;
DROP TABLE changes;
ALTER TABLE changes_new RENAME TO changes;
CREATE UNIQUE INDEX changes_key ON changes (changeset_id, entry_id, kind, coalesce(locale, ''));
CREATE INDEX changes_entry ON changes (entry_id);
CREATE INDEX changes_parent ON changes (changeset_id, payload ->> 'parent', payload ->> 'sortKey') WHERE kind IN ('create', 'move');
