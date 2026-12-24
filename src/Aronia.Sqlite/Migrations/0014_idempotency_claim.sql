-- An idempotency key claimed by an operation that acts outside Aronia before it acts has no result until it commits one
-- (docs/spec/06-api.md#concurrency-and-idempotency). SQLite changes a column's constraint by making the table anew.
ALTER TABLE idempotency_keys RENAME TO idempotency_keys_old;
CREATE TABLE idempotency_keys (
    actor TEXT NOT NULL,
    key TEXT NOT NULL,
    operation TEXT NOT NULL,
    request_hash TEXT NOT NULL,
    result TEXT,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    CONSTRAINT idempotency_keys_pkey PRIMARY KEY (actor, key)
) STRICT;
INSERT INTO idempotency_keys (actor, key, operation, request_hash, result, created_at, expires_at)
    SELECT actor, key, operation, request_hash, result, created_at, expires_at FROM idempotency_keys_old;
DROP TABLE idempotency_keys_old;
CREATE INDEX idempotency_keys_expiry ON idempotency_keys (expires_at);
