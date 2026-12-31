-- events.list: filter by changeset, and by the client an event came through (its first 200 characters, then position).
CREATE INDEX events_changeset ON events (changeset_id, "position") WHERE changeset_id IS NOT NULL;
CREATE INDEX events_client ON events ((substr(actor ->> 'client', 1, 200)), "position");
