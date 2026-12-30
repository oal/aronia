-- The words of a search document's title by themselves, with an index of their own: entries.search puts entries found by their title
-- first, and looks those up whatever their age (docs/spec/06-api.md#searching-entries-and-the-authoring-tree). Null until the search
-- indexer has built every search document again, which it does at the start of its next pass.
ALTER TABLE search_documents ADD COLUMN title tsvector;
ALTER TABLE draft_search_documents ADD COLUMN title tsvector;
CREATE INDEX search_documents_title ON search_documents USING gin (title);
CREATE INDEX draft_search_documents_title ON draft_search_documents USING gin (title);
DELETE FROM system_keys WHERE name = 'search.fts';
