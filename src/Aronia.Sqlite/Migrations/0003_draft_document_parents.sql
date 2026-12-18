-- Pages drafted under a parent, in any layer (Postgres' migration 0014).
CREATE INDEX draft_documents_parent ON draft_documents (((doc -> 'sys') ->> 'parent'));
