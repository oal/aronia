-- Files put before the row that names them (Postgres' migration 0016): an upload's file is put before its transaction
-- writes, and its key is recorded here first so a write that fails or a host that stops leaves a file the collector can
-- remove. A pending row waits for its upload to finish (or its grace to pass) before the collector takes it.
ALTER TABLE removed_files ADD COLUMN pending INTEGER NOT NULL DEFAULT 0;

-- Queued account emails (invitations and recovery links an administrator made) beside the recovery requests people ask
-- for on /auth/recover: the users.recovery job takes the oldest, makes its link when it has one, and sends it after commit.
ALTER TABLE recovery_requests ADD COLUMN kind TEXT NOT NULL DEFAULT 'recovery';
ALTER TABLE recovery_requests ADD COLUMN user_id TEXT;
ALTER TABLE recovery_requests ADD COLUMN name TEXT;
ALTER TABLE recovery_requests ADD COLUMN language TEXT;
ALTER TABLE recovery_requests ADD COLUMN expires_at TEXT;
ALTER TABLE recovery_requests ADD COLUMN actor_name TEXT;
ALTER TABLE recovery_requests ADD COLUMN created_by TEXT;
ALTER TABLE recovery_requests ADD COLUMN local_developer INTEGER NOT NULL DEFAULT 0;
CREATE INDEX recovery_requests_user_kind ON recovery_requests (user_id, kind);
