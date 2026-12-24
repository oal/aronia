-- The pages a changeset puts under a parent, by key (Postgres' 0023_changes_parent.sql says why).
CREATE INDEX changes_parent ON changes (changeset_id, payload ->> 'parent', payload ->> 'sortKey') WHERE kind IN ('create', 'move');
