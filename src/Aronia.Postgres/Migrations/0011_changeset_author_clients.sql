-- The clients an author wrote to a changeset through (M22-B, docs/spec/06-api.md#changesets): changesets.list's
-- authorClient lists the changesets an actor wrote to through a client, the admin assistant's (aronia-assistant) among
-- them. Authors recorded before have none, so they are found by actor only.
ALTER TABLE changeset_authors ADD COLUMN IF NOT EXISTS clients text[] NOT NULL DEFAULT '{}';
