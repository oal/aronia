-- The pages a changeset puts under a parent, by key: a create or a move asks for the last one, however much the changeset holds.
CREATE INDEX changes_parent ON changes (changeset_id, (payload ->> 'parent'), (payload ->> 'sortKey') COLLATE "C") WHERE kind IN ('create', 'move');
