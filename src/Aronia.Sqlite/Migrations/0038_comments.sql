-- Comments on content (docs/spec/15-comments.md), beside it and never part of it. site_id is the entry's, which never changes.
-- A comment is open until resolved_at is set; fixed_in is the changeset it is fixed in.
CREATE TABLE comments (
    id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    site_id TEXT,
    locale TEXT,
    path TEXT,
    quote TEXT,
    quote_before TEXT,
    quote_after TEXT,
    quoted INTEGER,
    body TEXT NOT NULL,
    author TEXT NOT NULL,
    agent INTEGER NOT NULL,
    created_at TEXT NOT NULL,
    fixed_in TEXT,
    fixed_by TEXT,
    fixed_agent INTEGER NOT NULL DEFAULT false,
    fixed_at TEXT,
    resolved_by TEXT,
    resolved_at TEXT,
    CONSTRAINT comments_pkey PRIMARY KEY (id),
    CONSTRAINT comments_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT comments_fixed_in_fkey FOREIGN KEY (fixed_in) REFERENCES changesets(id) ON DELETE SET NULL DEFERRABLE INITIALLY DEFERRED
) STRICT;
CREATE INDEX comments_entry ON comments (entry_id, created_at, id);
CREATE INDEX comments_open_entry ON comments (entry_id, created_at, id) WHERE resolved_at IS NULL;
CREATE INDEX comments_open_site ON comments (site_id, entry_id, created_at, id) WHERE resolved_at IS NULL;
CREATE INDEX comments_fixed_in ON comments (fixed_in, entry_id, created_at, id) WHERE fixed_in IS NOT NULL;
CREATE TABLE comment_replies (
    id TEXT NOT NULL,
    comment_id TEXT NOT NULL,
    body TEXT NOT NULL,
    author TEXT NOT NULL,
    agent INTEGER NOT NULL,
    created_at TEXT NOT NULL,
    CONSTRAINT comment_replies_pkey PRIMARY KEY (id),
    CONSTRAINT comment_replies_comment_id_fkey FOREIGN KEY (comment_id) REFERENCES comments(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
CREATE INDEX comment_replies_comment ON comment_replies (comment_id, created_at, id);
