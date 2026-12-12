-- M18-A: event handlers' failures and parked events, and jobs with input (docs/spec/10-platform.md#event-handlers,
-- docs/adr/0030-event-handlers-commit-with-their-cursor.md).

-- An event an event handler failed on: retrying (the handler's cursor waits before it), parked (after the last attempt;
-- the cursor moved on) or replay (a person asked for it to be handled again; the handler's loop takes it first). Its
-- row goes in the transaction that handles the event at last, with the handler's writes.
CREATE TABLE handler_failures (
    handler text NOT NULL,
    event_id uuid NOT NULL,
    tx_id xid8 NOT NULL,
    "position" bigint NOT NULL,
    event_type text NOT NULL,
    state text NOT NULL,
    attempts integer NOT NULL,
    error text NOT NULL,
    first_failed_at timestamptz NOT NULL,
    last_failed_at timestamptz NOT NULL,
    next_attempt_at timestamptz,
    CONSTRAINT handler_failures_pkey PRIMARY KEY (handler, event_id),
    CONSTRAINT handler_failures_state_check CHECK (state IN ('retrying', 'parked', 'replay'))
);
CREATE INDEX handler_failures_state ON handler_failures (handler, state, tx_id, "position");

-- A run's typed input, and the key that deduplicates runs queued from code while one with it waits to start. The
-- request trigger (work a request left behind) is the code trigger now.
ALTER TABLE job_runs ADD COLUMN input jsonb, ADD COLUMN key text;
ALTER TABLE job_runs DROP CONSTRAINT job_runs_trigger_check;
UPDATE job_runs SET trigger = 'code' WHERE trigger = 'request';
ALTER TABLE job_runs ADD CONSTRAINT job_runs_trigger_check CHECK (trigger IN ('schedule', 'manual', 'code'));
CREATE UNIQUE INDEX job_runs_waiting_key ON job_runs (job, key) WHERE state = 'queued' AND attempts = 0 AND key IS NOT NULL;
