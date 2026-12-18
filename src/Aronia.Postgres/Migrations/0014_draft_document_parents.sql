-- Pages drafted under a parent, in any layer: publishing a page that moves or goes live finds the pages drafted under it
-- (their routes in each layer follow its path) without reading every draft document.
CREATE INDEX draft_documents_parent ON draft_documents (((doc -> 'sys') ->> 'parent'));
