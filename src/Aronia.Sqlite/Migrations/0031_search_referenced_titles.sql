-- The hash of the published titles a search document's [Searchable] references resolved to when it was built (empty when
-- none), so the search indexer can leave a referrer whose titles didn't change alone. Null until the indexer builds it.
ALTER TABLE search_documents ADD COLUMN referenced_titles TEXT;
ALTER TABLE draft_search_documents ADD COLUMN referenced_titles TEXT;
