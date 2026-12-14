-- An entry brought in from elsewhere (a plan's import, a seed) may keep the time it was first published there
-- (docs/spec/03-content-model.md#original-publish-time): its first publish here records this as its parts'
-- firstPublishedAt and publishedAt instead of the moment of that publish. Null for every other entry. Only the entry's
-- first publish reads it; the event log keeps the moment it really published.
ALTER TABLE entries ADD COLUMN IF NOT EXISTS original_published_at timestamptz;
