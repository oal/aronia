-- Published versions of a changeset, for who sees it and for history: without it finding a published changeset's entries
-- reads every checkpoint the changeset holds (docs/spec/09-security.md#changesets-and-sites).
CREATE INDEX versions_published_changeset ON versions (changeset_id) WHERE kind = 'published' AND changeset_id IS NOT NULL;
