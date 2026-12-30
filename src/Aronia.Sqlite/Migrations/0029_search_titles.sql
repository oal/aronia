-- The words of a search document's title by themselves, with an index of their own: entries.search puts entries found by their title
-- first, and looks those up whatever their age (docs/spec/06-api.md#searching-entries-and-the-authoring-tree). As a column of
-- search_index, a common word would be read in every page that has it to find the few with it in the title. Null until the search
-- indexer has built every search document again, which it does at the start of its next pass.
ALTER TABLE search_documents ADD COLUMN title TEXT;
ALTER TABLE draft_search_documents ADD COLUMN title TEXT;
-- A search document without a title makes the indexer rebuild them all, as one without words does; these keep the check cheap.
CREATE INDEX search_documents_titleless ON search_documents (entry_id) WHERE title IS NULL;
CREATE INDEX draft_search_documents_titleless ON draft_search_documents (entry_id) WHERE title IS NULL;

CREATE VIRTUAL TABLE search_title_index USING fts5(title, content = 'search_documents', content_rowid = 'id', tokenize = 'ascii');

CREATE TRIGGER search_title_index_insert AFTER INSERT ON search_documents BEGIN
    INSERT INTO search_title_index (rowid, title) VALUES (new.id, new.title);
END;

CREATE TRIGGER search_title_index_delete AFTER DELETE ON search_documents BEGIN
    INSERT INTO search_title_index (search_title_index, rowid, title) VALUES ('delete', old.id, old.title);
END;

CREATE TRIGGER search_title_index_update AFTER UPDATE OF title ON search_documents WHEN old.title IS NOT new.title BEGIN
    INSERT INTO search_title_index (search_title_index, rowid, title) VALUES ('delete', old.id, old.title);
    INSERT INTO search_title_index (rowid, title) VALUES (new.id, new.title);
END;

CREATE VIRTUAL TABLE draft_search_title_index USING fts5(title, content = 'draft_search_documents', content_rowid = 'id', tokenize = 'ascii');

CREATE TRIGGER draft_search_title_index_insert AFTER INSERT ON draft_search_documents BEGIN
    INSERT INTO draft_search_title_index (rowid, title) VALUES (new.id, new.title);
END;

CREATE TRIGGER draft_search_title_index_delete AFTER DELETE ON draft_search_documents BEGIN
    INSERT INTO draft_search_title_index (draft_search_title_index, rowid, title) VALUES ('delete', old.id, old.title);
END;

CREATE TRIGGER draft_search_title_index_update AFTER UPDATE OF title ON draft_search_documents WHEN old.title IS NOT new.title BEGIN
    INSERT INTO draft_search_title_index (draft_search_title_index, rowid, title) VALUES ('delete', old.id, old.title);
    INSERT INTO draft_search_title_index (rowid, title) VALUES (new.id, new.title);
END;

INSERT INTO search_title_index (search_title_index) VALUES ('rebuild');
INSERT INTO draft_search_title_index (draft_search_title_index) VALUES ('rebuild');
DELETE FROM system_keys WHERE name = 'search.fts';
