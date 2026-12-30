-- The input as the call that used the token sent it, when it named an entry by path or URL: a repeat finds its result by this
-- once the path is gone (docs/spec/06-api.md#dry-runs). Null for an unused token and for a call that named no path.
ALTER TABLE confirm_tokens ADD COLUMN sent_hash text;
