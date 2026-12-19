-- Files put before the row that names them (docs/spec/10-platform.md#media): an upload's file is put before its
-- transaction writes, and its key is recorded here first so a write that fails or a host that stops leaves a file the
-- collector can remove. A pending row waits for its upload to finish (or its grace to pass) before the collector takes it.
ALTER TABLE removed_files ADD COLUMN pending boolean NOT NULL DEFAULT false;

-- Queued account emails (invitations and recovery links an administrator made) beside the recovery requests people ask
-- for on /auth/recover: the users.recovery job takes the oldest, makes its link when it has one, and sends it after commit.
ALTER TABLE recovery_requests ADD COLUMN kind text NOT NULL DEFAULT 'recovery';
ALTER TABLE recovery_requests ADD COLUMN user_id text;
ALTER TABLE recovery_requests ADD COLUMN name text;
ALTER TABLE recovery_requests ADD COLUMN language text;
ALTER TABLE recovery_requests ADD COLUMN expires_at timestamptz;
ALTER TABLE recovery_requests ADD COLUMN actor_name text;
ALTER TABLE recovery_requests ADD COLUMN created_by jsonb;
ALTER TABLE recovery_requests ADD COLUMN local_developer boolean NOT NULL DEFAULT false;
CREATE INDEX recovery_requests_user_kind ON recovery_requests (user_id, kind);
