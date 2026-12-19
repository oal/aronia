-- Who made a service or read token before every token made with another recorded it as details.parent: revoking a
-- person's access finds the tokens they made through created_by ->> 'id' (a user's id, or a service token's
-- "service:{token id}"), then their descendants through api_tokens_parent.
CREATE INDEX api_tokens_creator ON api_tokens (((created_by ->> 'id')));

-- Tokens left by a deletion or disabling that predates that lineage record only name the person in created_by; they
-- must not outlive it either. Revoke them and everything made with them. Besides users disabled or deleted now, the
-- audit log's user.disabled events catch a user disabled before upgrading and enabled again before it (old disables
-- did not revoke their tokens). The audit log is kept, so that history is there for every disable the host recorded.
WITH RECURSIVE roots(id) AS (
    SELECT id FROM api_tokens
    WHERE created_by ->> 'kind' = 'user'
      AND (created_by ->> 'id' ~ '^deleted-user:[0-9a-f]{16}$'
           OR created_by ->> 'id' IN (SELECT id FROM users WHERE disabled_at IS NOT NULL)
           OR EXISTS (SELECT 1 FROM events e WHERE e.type = 'user.disabled' AND e.payload ->> 'user' = api_tokens.created_by ->> 'id'))
    UNION
    SELECT c.id FROM roots l
    JOIN LATERAL (
        SELECT t.id FROM api_tokens t WHERE t.details ? 'parent' AND t.details ->> 'parent' = l.id::text
        UNION
        SELECT t.id FROM api_tokens t WHERE t.details ->> 'parent' IS NULL AND t.created_by ->> 'kind' = 'service'
            AND t.created_by ->> 'id' = 'service:' || l.id::text
    ) c ON true
)
UPDATE api_tokens SET revoked_at = now()
WHERE id IN (SELECT id FROM roots) AND revoked_at IS NULL;

-- Every approval given with a token now revoked is voided for good, as in a revoke's transaction (the next
-- retention.expired sweep moves an approved changeset left without an approval back to in_review and records it).
UPDATE changeset_reviews r SET voided_at = now()
WHERE r.kind = 'approved' AND r.voided_at IS NULL
  AND r.actor ->> 'tokenId' IN (SELECT t.id::text FROM api_tokens t WHERE t.revoked_at IS NOT NULL)
  AND r.changeset_id IN (SELECT c.id FROM changesets c WHERE c.state NOT IN ('published', 'abandoned'));
