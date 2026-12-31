-- A draft a matched-list carry wrote and nobody edited: publishing its language needs it live.
ALTER TABLE drafts ADD COLUMN carried_only boolean NOT NULL DEFAULT false;
