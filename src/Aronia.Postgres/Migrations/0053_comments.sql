-- Comments on content (docs/spec/15-comments.md), beside it and never part of it. site_id is the entry's, which never changes.
-- A comment is open until resolved_at is set; fixed_in is the changeset it is fixed in.
CREATE TABLE comments (
    id uuid NOT NULL,
    entry_id uuid NOT NULL,
    site_id text,
    locale text,
    path text,
    quote text,
    quote_before text,
    quote_after text,
    quoted integer,
    body text NOT NULL,
    author jsonb NOT NULL,
    agent boolean NOT NULL,
    created_at timestamptz NOT NULL,
    fixed_in uuid,
    fixed_by jsonb,
    fixed_agent boolean NOT NULL DEFAULT false,
    fixed_at timestamptz,
    resolved_by jsonb,
    resolved_at timestamptz,
    CONSTRAINT comments_pkey PRIMARY KEY (id),
    CONSTRAINT comments_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE,
    CONSTRAINT comments_fixed_in_fkey FOREIGN KEY (fixed_in) REFERENCES changesets(id) ON DELETE SET NULL
);
CREATE INDEX comments_entry ON comments (entry_id, created_at, id);
CREATE INDEX comments_open_entry ON comments (entry_id, created_at, id) WHERE resolved_at IS NULL;
CREATE INDEX comments_open_site ON comments (site_id, entry_id, created_at, id) WHERE resolved_at IS NULL;
CREATE INDEX comments_fixed_in ON comments (fixed_in, entry_id, created_at, id) WHERE fixed_in IS NOT NULL;
CREATE TABLE comment_replies (
    id uuid NOT NULL,
    comment_id uuid NOT NULL,
    body text NOT NULL,
    author jsonb NOT NULL,
    agent boolean NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT comment_replies_pkey PRIMARY KEY (id),
    CONSTRAINT comment_replies_comment_id_fkey FOREIGN KEY (comment_id) REFERENCES comments(id) ON DELETE CASCADE
);
CREATE INDEX comment_replies_comment ON comment_replies (comment_id, created_at, id);
