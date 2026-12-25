-- A blank [Title] field is no title (#669): a stored document from before keeps "" or only spaces in sys.title.
-- The document's head is generated from doc; its etag follows the rewritten doc. The sort.keys marker was raised too
-- (DocumentSortKeys.MarkerFor), so startup rebuilds the sort keys and entry_find_keys from the rewritten documents.
UPDATE published_documents
SET doc = json_set(doc, '$.sys.title', json('null')),
    etag = etag(json_set(doc, '$.sys.title', json('null')))
WHERE json_type(doc, '$.sys.title') = 'text'
  AND trim(json_extract(doc, '$.sys.title'), char(32, 9, 10, 13)) = '';

UPDATE draft_documents
SET doc = json_set(doc, '$.sys.title', json('null')),
    etag = etag(json_set(doc, '$.sys.title', json('null')))
WHERE json_type(doc, '$.sys.title') = 'text'
  AND trim(json_extract(doc, '$.sys.title'), char(32, 9, 10, 13)) = '';

UPDATE overlay_documents
SET doc = json_set(doc, '$.sys.title', json('null'))
WHERE json_type(doc, '$.sys.title') = 'text'
  AND trim(json_extract(doc, '$.sys.title'), char(32, 9, 10, 13)) = '';
