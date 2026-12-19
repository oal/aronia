-- Who made a service or read token before every token made with another recorded it as details.parent (Postgres'
-- migration 0015).
CREATE INDEX api_tokens_creator ON api_tokens (((created_by ->> 'id')));

-- Tokens left by a deletion or disabling that predates that lineage record only name the person in created_by; they
-- must not outlive it either. Revoke them and everything made with them. Besides users disabled or deleted now, the
-- audit log's user.disabled events catch a user disabled before upgrading and enabled again before it (old disables
-- did not revoke their tokens). The audit log is kept, so that history is there for every disable the host recorded.
WITH RECURSIVE roots(id) AS (
    SELECT id FROM api_tokens
    WHERE created_by ->> 'kind' = 'user'
      AND ((length(created_by ->> 'id') = 29
            AND substr(created_by ->> 'id', 1, 13) = 'deleted-user:'
            AND NOT substr(created_by ->> 'id', 14) GLOB '*[^0-9a-f]*')
           OR created_by ->> 'id' IN (SELECT id FROM users WHERE disabled_at IS NOT NULL)
           OR EXISTS (SELECT 1 FROM events e WHERE e.type = 'user.disabled' AND e.payload ->> 'user' = api_tokens.created_by ->> 'id'))
    UNION
    SELECT t.id FROM roots l CROSS JOIN api_tokens t ON t.details ->> 'parent' = +l.id
    UNION
    SELECT t.id FROM roots l CROSS JOIN api_tokens t ON t.created_by ->> 'id' = 'service:' || +l.id
        AND t.created_by ->> 'kind' = 'service' AND t.details ->> 'parent' IS NULL
)
UPDATE api_tokens SET revoked_at = coalesce(revoked_at, strftime('%Y-%m-%dT%H:%M:%f000Z', 'now'))
WHERE id IN (SELECT id FROM roots) AND revoked_at IS NULL;

-- Every approval given with a token now revoked is voided for good, as in a revoke's transaction (the next
-- retention.expired sweep moves an approved changeset left without an approval back to in_review and records it).
UPDATE changeset_reviews SET voided_at = strftime('%Y-%m-%dT%H:%M:%f000Z', 'now')
WHERE kind = 'approved' AND voided_at IS NULL
  AND actor ->> 'tokenId' IN (SELECT id FROM api_tokens WHERE revoked_at IS NOT NULL)
  AND changeset_id IN (SELECT id FROM changesets WHERE state NOT IN ('published', 'abandoned'));
