-- Publish until: when a published part ends, kept with published state (docs/spec/03-content-model.md#publish-until).
ALTER TABLE parts ADD COLUMN publish_until timestamptz;
ALTER TABLE parts ADD COLUMN publish_until_failure jsonb;
ALTER TABLE parts ADD COLUMN publish_until_retry_at timestamptz;
ALTER TABLE parts ADD COLUMN publish_until_attempts integer NOT NULL DEFAULT 0;
CREATE INDEX parts_publish_until ON parts (publish_until) WHERE publish_until IS NOT NULL;

ALTER TABLE changes DROP CONSTRAINT changes_kind_check;
ALTER TABLE changes ADD CONSTRAINT changes_kind_check CHECK (kind IN ('create', 'move', 'unpublish', 'delete', 'restore', 'visibility', 'publishUntil'));
