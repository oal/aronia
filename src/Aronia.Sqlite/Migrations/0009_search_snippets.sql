-- A search document keeps the text its snippets are excerpted from, and which heading each part of it is under (Postgres'
-- migration 0020, docs/spec/10-platform.md#search). SearchText.Version has changed too, so the indexer's next run builds every
-- search document again, which fills them; until then a snippet is made from the document, as before.
ALTER TABLE search_documents ADD COLUMN snippet_text TEXT;
ALTER TABLE search_documents ADD COLUMN snippet_outline TEXT;
ALTER TABLE search_documents ADD COLUMN snippet_etag TEXT;
ALTER TABLE search_documents ADD COLUMN snippet_fields TEXT;
