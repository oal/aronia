-- Files in the blob store whose row is gone (Postgres' migration 0013).
CREATE TABLE removed_files (
    storage_key TEXT NOT NULL,
    blob_sha256 TEXT NOT NULL,
    removed_at TEXT NOT NULL,
    CONSTRAINT removed_files_pkey PRIMARY KEY (storage_key)
) STRICT;

-- When the same bytes were last uploaded again.
ALTER TABLE blobs ADD COLUMN last_uploaded_at TEXT;
