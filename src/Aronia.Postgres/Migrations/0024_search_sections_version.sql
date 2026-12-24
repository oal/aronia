-- Search text and snippets are read by one C# pass now (SearchTexts), and rich text stops at embedded components, so
-- search documents made by the earlier rules are stale. Forgetting the recorded fingerprint makes the search indexer
-- build every search document again on its first pass. (SQLite records SearchSections.Version and SearchText.Version in
-- its fingerprint and rebuilds without a script.)
DELETE FROM system_keys WHERE name = 'search.fts';
