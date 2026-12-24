-- Idempotency keys claimed by an operation that acts outside Aronia before it acts (docs/spec/06-api.md#concurrency-and-idempotency):
-- result is null until the operation's own transaction commits its result.
ALTER TABLE idempotency_keys ALTER COLUMN result DROP NOT NULL;
