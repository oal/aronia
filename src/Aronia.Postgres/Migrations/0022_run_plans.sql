-- A run's plan is as large as an import: kept beside the run, so listing runs, claiming one and writing how far it is
-- read and write rows of a few hundred bytes. runs.input keeps the rest (planHash, changeset, kind, migration).
CREATE TABLE run_plans (
    run_id uuid NOT NULL,
    plan jsonb NOT NULL,
    CONSTRAINT run_plans_pkey PRIMARY KEY (run_id),
    CONSTRAINT run_plans_run_id_fkey FOREIGN KEY (run_id) REFERENCES runs(id) ON DELETE CASCADE
);
INSERT INTO run_plans (run_id, plan) SELECT id, input -> 'plan' FROM runs WHERE input ? 'plan';
UPDATE runs SET input = input - 'plan' WHERE input ? 'plan';

-- An actor's runs: how many wait or run, and when one last ended (whose turn it is).
-- ended_at is kept when a run is resumed, where finished_at is cleared.
ALTER TABLE runs ADD COLUMN ended_at timestamptz;
UPDATE runs SET ended_at = finished_at WHERE finished_at IS NOT NULL;
CREATE INDEX runs_actor ON runs ((actor ->> 'id'), ended_at);
