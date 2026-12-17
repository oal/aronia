-- Files in the blob store whose row is gone (docs/spec/10-platform.md#media): a job that removes a blob or a cached transform
-- records their storage keys here in the transaction that removes the rows, deletes the files after it, and then forgets
-- them. What a run leaves behind, the next one finishes.
CREATE TABLE removed_files (
    storage_key text NOT NULL,
    blob_sha256 text NOT NULL,
    removed_at timestamptz NOT NULL,
    CONSTRAINT removed_files_pkey PRIMARY KEY (storage_key)
);

-- When the same bytes were last uploaded again: the collector's grace period starts over, since an entry that will name the
-- blob may follow. Null for a blob uploaded once.
ALTER TABLE blobs ADD COLUMN last_uploaded_at timestamptz;
