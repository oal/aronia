-- A run's plan beside the run (Postgres' 0022_run_plans.sql says why; here a row is also written whole each time).
CREATE TABLE run_plans (
    run_id TEXT NOT NULL,
    plan TEXT NOT NULL,
    CONSTRAINT run_plans_pkey PRIMARY KEY (run_id),
    CONSTRAINT run_plans_run_id_fkey FOREIGN KEY (run_id) REFERENCES runs(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;
INSERT INTO run_plans (run_id, plan) SELECT id, input -> '$.plan' FROM runs WHERE input -> '$.plan' IS NOT NULL;
UPDATE runs SET input = json_remove(input, '$.plan') WHERE input -> '$.plan' IS NOT NULL;

CREATE INDEX runs_actor ON runs (actor ->> 'id', finished_at);
