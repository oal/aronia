-- Aronia's system schema on SQLite (a spike, docs/plans/sqlite.md): the Postgres schema after its last migration, in
-- SQLite's terms. UUIDs are lowercase text (so they order as in Postgres and equal the ids inside JSON), timestamps are
-- UTC text of one fixed width (so they order as text), JSON and arrays are JSON text, booleans are 0 and 1. A unique
-- constraint that treats NULLs as equal in Postgres is a unique index over coalesce(..., '') here.

CREATE TABLE api_tokens (
    id TEXT NOT NULL,
    kind TEXT NOT NULL,
    token_hash BLOB NOT NULL,
    display TEXT NOT NULL,
    name TEXT NOT NULL,
    user_id TEXT,
    client TEXT,
    agent INTEGER DEFAULT false NOT NULL,
    scopes TEXT DEFAULT '[]' NOT NULL,
    roles TEXT DEFAULT '[]' NOT NULL,
    site_id TEXT,
    details TEXT DEFAULT '{}' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL,
    expires_at TEXT,
    last_used_at TEXT,
    revoked_at TEXT,
    CONSTRAINT api_tokens_kind_check CHECK ((kind IN ('personal', 'service', 'read', 'preview', 'oauth'))),
    CONSTRAINT api_tokens_pkey PRIMARY KEY (id),
    CONSTRAINT api_tokens_token_hash_key UNIQUE (token_hash)
) STRICT;

CREATE TABLE authorization_requests (
    id TEXT NOT NULL,
    binding_hash BLOB NOT NULL,
    request TEXT NOT NULL,
    user_id TEXT,
    csrf TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    ceremony TEXT,
    CONSTRAINT authorization_requests_pkey PRIMARY KEY (id),
    CONSTRAINT authorization_requests_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE authorizations (
    id TEXT NOT NULL,
    user_id TEXT NOT NULL,
    client_id TEXT NOT NULL,
    client_name TEXT NOT NULL,
    scopes TEXT NOT NULL,
    audience TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    revoked_at TEXT,
    issuer TEXT,
    first_party INTEGER DEFAULT false NOT NULL,
    CONSTRAINT authorizations_pkey PRIMARY KEY (id),
    CONSTRAINT authorizations_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE blobs (
    sha256 TEXT NOT NULL,
    size INTEGER NOT NULL,
    media_type TEXT NOT NULL,
    storage_key TEXT NOT NULL,
    width INTEGER,
    height INTEGER,
    duration REAL,
    metadata TEXT DEFAULT '{}' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT,
    CONSTRAINT blobs_sha256_check CHECK ((length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9a-f]*')),
    CONSTRAINT blobs_pkey PRIMARY KEY (sha256)
) STRICT;

CREATE TABLE changes (
    changeset_id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    locale TEXT,
    kind TEXT NOT NULL,
    payload TEXT DEFAULT '{}' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL,
    CONSTRAINT changes_kind_check CHECK ((kind IN ('create', 'move', 'unpublish', 'delete', 'restore', 'visibility'))),
    CONSTRAINT changes_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT changes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE changeset_authors (
    changeset_id TEXT NOT NULL,
    actor_kind TEXT NOT NULL,
    actor_id TEXT NOT NULL,
    agent INTEGER DEFAULT false NOT NULL,
    first_at TEXT NOT NULL,
    clients TEXT DEFAULT '[]' NOT NULL,
    CONSTRAINT changeset_authors_pkey PRIMARY KEY (changeset_id, actor_kind, actor_id),
    CONSTRAINT changeset_authors_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE changeset_reviews (
    id TEXT NOT NULL,
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    changeset_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    actor TEXT NOT NULL,
    method TEXT,
    comment TEXT,
    at TEXT NOT NULL,
    voided_at TEXT,
    CONSTRAINT changeset_reviews_kind_check CHECK ((kind IN ('requested', 'approved', 'rejected', 'dropped'))),
    CONSTRAINT changeset_reviews_pkey UNIQUE (id),
    CONSTRAINT changeset_reviews_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE changesets (
    id TEXT NOT NULL,
    title TEXT NOT NULL,
    description TEXT,
    kind TEXT NOT NULL,
    owner TEXT NOT NULL,
    owner_key TEXT,
    state TEXT NOT NULL,
    publish_at TEXT,
    scheduled_by TEXT,
    content_hash TEXT,
    failure TEXT,
    version INTEGER DEFAULT 1 NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    published_at TEXT,
    attempts INTEGER DEFAULT 0 NOT NULL,
    retry_at TEXT,
    CONSTRAINT changesets_check CHECK (((state <> 'scheduled') OR ((publish_at IS NOT NULL) AND (scheduled_by IS NOT NULL)))),
    CONSTRAINT changesets_kind_check CHECK ((kind IN ('named', 'agent', 'migration', 'sync'))),
    CONSTRAINT changesets_state_check CHECK ((state IN ('open', 'in_review', 'approved', 'scheduled', 'publishing', 'published', 'failed', 'abandoned'))),
    CONSTRAINT changesets_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE client_metadata_cache (
    client_id TEXT NOT NULL,
    document TEXT NOT NULL,
    fetched_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    CONSTRAINT client_metadata_cache_pkey PRIMARY KEY (client_id)
) STRICT;

CREATE TABLE clients (
    id TEXT NOT NULL,
    kind TEXT NOT NULL,
    name TEXT NOT NULL,
    metadata TEXT DEFAULT '{}' NOT NULL,
    secret_hash BLOB,
    secret_display TEXT,
    roles TEXT DEFAULT '[]' NOT NULL,
    scopes TEXT DEFAULT '[]' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT,
    secret_rotated_at TEXT,
    last_used_at TEXT,
    expires_at TEXT,
    registered_from TEXT,
    CONSTRAINT clients_kind_check CHECK ((kind IN ('dynamic', 'service'))),
    CONSTRAINT clients_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE confirm_tokens (
    token_hash BLOB NOT NULL,
    actor TEXT NOT NULL,
    operation TEXT NOT NULL,
    input_hash TEXT NOT NULL,
    state_hash TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    used_at TEXT,
    result TEXT,
    CONSTRAINT confirm_tokens_pkey PRIMARY KEY (token_hash)
) STRICT;

CREATE TABLE consumers (
    name TEXT NOT NULL,
    tx_id INTEGER DEFAULT 0 NOT NULL,
    position INTEGER DEFAULT 0 NOT NULL,
    updated_at TEXT NOT NULL,
    CONSTRAINT consumers_pkey PRIMARY KEY (name)
) STRICT;

CREATE TABLE content_migrations (
    id TEXT NOT NULL,
    changeset_id TEXT NOT NULL,
    applied_at TEXT NOT NULL,
    applied_by TEXT NOT NULL,
    CONSTRAINT content_migrations_pkey PRIMARY KEY (id),
    CONSTRAINT content_migrations_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE data_protection_keys (
    name TEXT NOT NULL,
    xml TEXT NOT NULL,
    created_at TEXT NOT NULL,
    CONSTRAINT data_protection_keys_pkey PRIMARY KEY (name)
) STRICT;

CREATE TABLE draft_documents (
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    tombstone INTEGER DEFAULT false NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    doc TEXT NOT NULL,
    ref_ids TEXT DEFAULT '[]' NOT NULL,
    cache_tags TEXT DEFAULT '[]' NOT NULL,
    schema_hash TEXT NOT NULL,
    published_at TEXT,
    etag TEXT NOT NULL,
    CONSTRAINT draft_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE draft_leases (
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    changeset_id TEXT,
    actor TEXT NOT NULL,
    agent INTEGER DEFAULT false NOT NULL,
    session TEXT,
    taken_over_from TEXT,
    acquired_at TEXT NOT NULL,
    renewed_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    CONSTRAINT draft_leases_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_leases_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE draft_places (
    entry_id TEXT NOT NULL,
    parent_id TEXT,
    sort_key TEXT,
    CONSTRAINT draft_places_pkey PRIMARY KEY (entry_id),
    CONSTRAINT draft_places_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_places_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE draft_routes (
    layer_id TEXT NOT NULL,
    site_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    path TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    created_at TEXT NOT NULL,
    anchor_key TEXT,
    anchor_entry_id TEXT,
    derived_from TEXT,
    CONSTRAINT draft_routes_kind_check CHECK ((kind IN ('canonical', 'mount', 'anchor', 'redirect', 'prefixRedirect', 'fallback'))),
    CONSTRAINT draft_routes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_routes_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

-- The search documents of draft documents, as search_documents below are of published ones.
CREATE TABLE draft_search_documents (
    id INTEGER PRIMARY KEY,
    layer_id TEXT NOT NULL,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    type TEXT NOT NULL,
    indexed_at TEXT NOT NULL,
    tsv TEXT NOT NULL,
    CONSTRAINT draft_search_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT draft_search_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE drafts (
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    changeset_id TEXT,
    revision INTEGER NOT NULL,
    data TEXT NOT NULL,
    parent_id TEXT,
    changed_fields TEXT NOT NULL,
    bases TEXT NOT NULL,
    conflicts TEXT DEFAULT '[]' NOT NULL,
    updated_by TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    field_revisions TEXT,
    CONSTRAINT drafts_changeset FOREIGN KEY (changeset_id) REFERENCES changesets(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT drafts_entry_id_locale_fkey FOREIGN KEY (entry_id, locale) REFERENCES parts(entry_id, locale) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT drafts_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE entries (
    id TEXT NOT NULL,
    type TEXT NOT NULL,
    site_id TEXT,
    lifecycle TEXT DEFAULT 'active' NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL,
    revision INTEGER DEFAULT 0 NOT NULL,
    created_in TEXT,
    singleton_key TEXT,
    visibility TEXT DEFAULT 'public' NOT NULL,
    effective_visibility TEXT DEFAULT 'public' NOT NULL,
    original_published_at TEXT,
    CONSTRAINT entries_lifecycle_check CHECK ((lifecycle IN ('active', 'deleted'))),
    CONSTRAINT entries_pkey PRIMARY KEY (id),
    CONSTRAINT entries_created_in_fkey FOREIGN KEY (created_in) REFERENCES changesets(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT entries_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE entry_find_keys (
    entry_id TEXT NOT NULL,
    shared INTEGER NOT NULL,
    locale TEXT NOT NULL,
    type TEXT NOT NULL,
    site_id TEXT,
    lifecycle TEXT NOT NULL,
    status TEXT NOT NULL,
    title_key TEXT,
    default_title_key TEXT,
    edited_at TEXT NOT NULL,
    editor TEXT,
    tree_parent TEXT,
    tree_key TEXT,
    CONSTRAINT entry_find_keys_pkey PRIMARY KEY (entry_id, shared, locale)
) STRICT;

CREATE TABLE environment (
    id INTEGER NOT NULL,
    environment_id TEXT NOT NULL,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    created_at TEXT NOT NULL,
    adopted_at TEXT,
    adopted_by TEXT,
    adopted_from TEXT,
    CONSTRAINT environment_id_check CHECK ((id = 1)),
    CONSTRAINT environment_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE events (
    position INTEGER PRIMARY KEY AUTOINCREMENT,
    id TEXT NOT NULL,
    type TEXT NOT NULL,
    retention TEXT NOT NULL,
    entry_id TEXT,
    changeset_id TEXT,
    actor TEXT NOT NULL,
    payload TEXT NOT NULL,
    cache_tags TEXT DEFAULT '[]' NOT NULL,
    at TEXT NOT NULL,
    tx_id INTEGER DEFAULT 0 NOT NULL,
    CONSTRAINT events_retention_check CHECK ((retention IN ('draft', 'audit'))),
    CONSTRAINT events_id_key UNIQUE (id)
) STRICT;

CREATE TABLE grants (
    user_id TEXT NOT NULL,
    role TEXT NOT NULL,
    source TEXT NOT NULL,
    created_at TEXT NOT NULL,
    granted_by TEXT,
    local_developer INTEGER DEFAULT false NOT NULL,
    site TEXT,
    subtree TEXT,
    types TEXT,
    locales TEXT,
    own_only INTEGER DEFAULT false NOT NULL,
    limits_key TEXT DEFAULT '' NOT NULL,
    CONSTRAINT grants_pkey PRIMARY KEY (user_id, role, source, limits_key),
    CONSTRAINT grants_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE graphql_documents (
    id TEXT NOT NULL,
    document TEXT NOT NULL,
    operations TEXT DEFAULT '[]' NOT NULL,
    registered_at TEXT NOT NULL,
    registered_by TEXT NOT NULL,
    schema_hash TEXT NOT NULL,
    CONSTRAINT graphql_documents_id_check CHECK ((length(id) = 64 AND id NOT GLOB '*[^0-9a-f]*')),
    CONSTRAINT graphql_documents_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE handler_failures (
    handler TEXT NOT NULL,
    event_id TEXT NOT NULL,
    tx_id INTEGER NOT NULL,
    position INTEGER NOT NULL,
    event_type TEXT NOT NULL,
    state TEXT NOT NULL,
    attempts INTEGER NOT NULL,
    error TEXT NOT NULL,
    first_failed_at TEXT NOT NULL,
    last_failed_at TEXT NOT NULL,
    next_attempt_at TEXT,
    CONSTRAINT handler_failures_state_check CHECK ((state IN ('retrying', 'parked', 'replay'))),
    CONSTRAINT handler_failures_pkey PRIMARY KEY (handler, event_id)
) STRICT;

CREATE TABLE idempotency_keys (
    actor TEXT NOT NULL,
    key TEXT NOT NULL,
    operation TEXT NOT NULL,
    request_hash TEXT NOT NULL,
    result TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    CONSTRAINT idempotency_keys_pkey PRIMARY KEY (actor, key)
) STRICT;

CREATE TABLE job_runs (
    id TEXT DEFAULT (uuidv7()) NOT NULL,
    job TEXT NOT NULL,
    concurrency_key TEXT NOT NULL,
    trigger TEXT NOT NULL,
    state TEXT NOT NULL,
    actor TEXT,
    attempts INTEGER DEFAULT 0 NOT NULL,
    not_before TEXT NOT NULL,
    lease_until TEXT,
    started_at TEXT,
    heartbeat_at TEXT,
    finished_at TEXT,
    result TEXT,
    error TEXT,
    created_at TEXT NOT NULL,
    input TEXT,
    key TEXT,
    CONSTRAINT job_runs_state_check CHECK ((state IN ('queued', 'running', 'succeeded', 'failed'))),
    CONSTRAINT job_runs_trigger_check CHECK ((trigger IN ('schedule', 'manual', 'code'))),
    CONSTRAINT job_runs_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE jobs (
    name TEXT NOT NULL,
    next_run_at TEXT,
    updated_at TEXT NOT NULL,
    state TEXT,
    CONSTRAINT jobs_pkey PRIMARY KEY (name)
) STRICT;

CREATE TABLE locales (
    code TEXT NOT NULL,
    fts_config TEXT DEFAULT 'simple' NOT NULL,
    CONSTRAINT locales_pkey PRIMARY KEY (code)
) STRICT;

CREATE TABLE oauth_grants (
    token_hash BLOB NOT NULL,
    kind TEXT NOT NULL,
    authorization_id TEXT,
    details TEXT DEFAULT '{}' NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    used_at TEXT,
    user_code_hash BLOB,
    CONSTRAINT oauth_grants_kind_check CHECK ((kind IN ('code', 'refresh', 'device'))),
    CONSTRAINT oauth_grants_pkey PRIMARY KEY (token_hash),
    CONSTRAINT oauth_grants_authorization_id_fkey FOREIGN KEY (authorization_id) REFERENCES authorizations(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE parts (
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    published_version_id TEXT,
    published_at TEXT,
    first_published_at TEXT,
    revision INTEGER DEFAULT 0 NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    field_revisions TEXT DEFAULT '{}' NOT NULL,
    published_revision INTEGER DEFAULT 0 NOT NULL,
    published_field_revisions TEXT DEFAULT '{}' NOT NULL,
    CONSTRAINT parts_pkey PRIMARY KEY (entry_id, locale),
    CONSTRAINT parts_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT parts_published_version FOREIGN KEY (published_version_id) REFERENCES versions(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE passkeys (
    credential_id BLOB NOT NULL,
    user_id TEXT NOT NULL,
    name TEXT,
    public_key BLOB NOT NULL,
    sign_count INTEGER NOT NULL,
    transports TEXT DEFAULT '[]' NOT NULL,
    user_verified INTEGER NOT NULL,
    backup_eligible INTEGER NOT NULL,
    backed_up INTEGER NOT NULL,
    attestation_object BLOB NOT NULL,
    client_data_json BLOB NOT NULL,
    created_at TEXT NOT NULL,
    last_used_at TEXT,
    CONSTRAINT passkeys_pkey PRIMARY KEY (credential_id),
    CONSTRAINT passkeys_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE placements (
    entry_id TEXT NOT NULL,
    parent_id TEXT,
    sort_key TEXT NOT NULL,
    site_id TEXT NOT NULL,
    tree_path TEXT NOT NULL,
    CONSTRAINT placements_pkey PRIMARY KEY (entry_id),
    CONSTRAINT placements_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT placements_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT placements_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE published_documents (
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    doc TEXT NOT NULL,
    ref_ids TEXT DEFAULT '[]' NOT NULL,
    cache_tags TEXT DEFAULT '[]' NOT NULL,
    schema_hash TEXT NOT NULL,
    published_at TEXT NOT NULL,
    etag TEXT NOT NULL,
    parent_id TEXT,
    sort_key TEXT,
    CONSTRAINT published_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT published_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE recovery_requests (
    id TEXT NOT NULL,
    email TEXT NOT NULL,
    base_url TEXT NOT NULL,
    requested_at TEXT NOT NULL,
    CONSTRAINT recovery_requests_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE reference_index (
    from_entry_id TEXT NOT NULL,
    from_locale TEXT NOT NULL,
    from_version_id TEXT,
    from_changeset_id TEXT,
    draft INTEGER NOT NULL,
    published INTEGER DEFAULT false NOT NULL,
    field_path TEXT NOT NULL,
    to_entry_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    required INTEGER NOT NULL,
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    CONSTRAINT reference_index_check CHECK ((draft = (from_version_id IS NULL))),
    CONSTRAINT reference_index_check1 CHECK ((NOT (draft AND published))),
    CONSTRAINT reference_index_kind_check CHECK ((kind IN ('ref', 'asset', 'link', 'richTextLink', 'component'))),
    CONSTRAINT reference_index_from_entry_id_fkey FOREIGN KEY (from_entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT reference_index_from_version_id_fkey FOREIGN KEY (from_version_id) REFERENCES versions(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT reference_index_to_entry_id_fkey FOREIGN KEY (to_entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE routes (
    id TEXT DEFAULT (uuidv7()) NOT NULL,
    site_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    path TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    anchor_route_id TEXT,
    anchor_entry_id TEXT,
    status INTEGER,
    expires_at TEXT,
    created_at TEXT NOT NULL,
    anchor_key TEXT,
    location TEXT,
    source_entry_id TEXT,
    CONSTRAINT routes_kind_check CHECK ((kind IN ('canonical', 'mount', 'anchor', 'redirect', 'prefixRedirect', 'fallback'))),
    CONSTRAINT routes_pkey PRIMARY KEY (id),
    CONSTRAINT routes_anchor_entry_id_fkey FOREIGN KEY (anchor_entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_anchor_route_id_fkey FOREIGN KEY (anchor_route_id) REFERENCES routes(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_source_entry_id_fkey FOREIGN KEY (source_entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE runs (
    id TEXT NOT NULL,
    operation TEXT NOT NULL,
    actor TEXT NOT NULL,
    state TEXT NOT NULL,
    input TEXT NOT NULL,
    checkpoint TEXT DEFAULT '{}' NOT NULL,
    progress TEXT DEFAULT '{}' NOT NULL,
    result TEXT,
    problem TEXT,
    cancel_requested INTEGER DEFAULT false NOT NULL,
    attempts INTEGER DEFAULT 0 NOT NULL,
    lease_until TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    finished_at TEXT,
    CONSTRAINT runs_state_check CHECK ((state IN ('queued', 'running', 'succeeded', 'failed', 'cancelled'))),
    CONSTRAINT runs_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE schema_approvals (
    plan_hash TEXT NOT NULL,
    from_hash TEXT,
    to_hash TEXT NOT NULL,
    approver TEXT NOT NULL,
    method TEXT NOT NULL,
    approved_at TEXT NOT NULL,
    CONSTRAINT schema_approvals_pkey PRIMARY KEY (plan_hash)
) STRICT;

CREATE TABLE schema_revisions (
    id TEXT NOT NULL,
    number INTEGER NOT NULL,
    hash TEXT NOT NULL,
    manifest TEXT NOT NULL,
    plan TEXT NOT NULL,
    applied_at TEXT NOT NULL,
    applied_by TEXT NOT NULL,
    history TEXT,
    CONSTRAINT schema_revisions_number_key UNIQUE (number),
    CONSTRAINT schema_revisions_pkey PRIMARY KEY (id)
) STRICT;

-- A published document's words (SearchText): tsv as its locale's text-search configuration has them, and words as written,
-- only where that differs (a language with stems).
CREATE TABLE search_documents (
    id INTEGER PRIMARY KEY,
    site_id TEXT,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    type TEXT NOT NULL,
    visibility TEXT DEFAULT 'public' NOT NULL,
    indexed_at TEXT NOT NULL,
    tsv TEXT NOT NULL,
    words TEXT,
    CONSTRAINT search_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT search_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE sites (
    id TEXT NOT NULL,
    config_hash TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    default_locale TEXT,
    ordinal INTEGER,
    CONSTRAINT sites_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE sync_entries (
    source TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    hash TEXT NOT NULL,
    conflict INTEGER DEFAULT false NOT NULL,
    synced_at TEXT NOT NULL,
    CONSTRAINT sync_entries_pkey PRIMARY KEY (source, entry_id),
    CONSTRAINT sync_entries_source_fkey FOREIGN KEY (source) REFERENCES sync_sources(name) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE sync_pending_bases (
    source TEXT NOT NULL,
    changeset_id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    hash TEXT NOT NULL,
    CONSTRAINT sync_pending_bases_pkey PRIMARY KEY (source, changeset_id, entry_id),
    CONSTRAINT sync_pending_bases_source_fkey FOREIGN KEY (source) REFERENCES sync_sources(name) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE sync_sources (
    name TEXT NOT NULL,
    direction TEXT NOT NULL,
    source_id TEXT,
    source_name TEXT,
    source_kind TEXT,
    cursor TEXT,
    pending_changeset TEXT,
    caught_up INTEGER DEFAULT false NOT NULL,
    last_synced_at TEXT,
    last_published_at TEXT,
    updated_at TEXT NOT NULL,
    CONSTRAINT sync_sources_direction_check CHECK ((direction IN ('pull', 'push'))),
    CONSTRAINT sync_sources_pkey PRIMARY KEY (name)
) STRICT;

CREATE TABLE system_keys (
    name TEXT NOT NULL,
    value BLOB NOT NULL,
    created_at TEXT DEFAULT (strftime('%Y-%m-%dT%H:%M:%f000Z', 'now')) NOT NULL,
    CONSTRAINT system_keys_pkey PRIMARY KEY (name)
) STRICT;

CREATE TABLE throttle_hits (
    key TEXT NOT NULL,
    at TEXT NOT NULL
) STRICT;

CREATE TABLE transform_cache (
    blob_sha256 TEXT NOT NULL,
    params_hash TEXT NOT NULL,
    params TEXT NOT NULL,
    storage_key TEXT NOT NULL,
    media_type TEXT NOT NULL,
    size INTEGER NOT NULL,
    created_at TEXT NOT NULL,
    last_used_at TEXT NOT NULL,
    pregenerated INTEGER DEFAULT false NOT NULL,
    CONSTRAINT transform_cache_pkey PRIMARY KEY (blob_sha256, params_hash),
    CONSTRAINT transform_cache_blob_sha256_fkey FOREIGN KEY (blob_sha256) REFERENCES blobs(sha256) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE transform_queue (
    blob_sha256 TEXT NOT NULL,
    params_hash TEXT NOT NULL,
    params TEXT NOT NULL,
    request TEXT NOT NULL,
    queued_at TEXT NOT NULL,
    attempts INTEGER DEFAULT 0 NOT NULL,
    preset INTEGER DEFAULT false NOT NULL,
    CONSTRAINT transform_queue_pkey PRIMARY KEY (blob_sha256, params_hash)
) STRICT;

CREATE TABLE tree_types (
    type TEXT NOT NULL,
    CONSTRAINT tree_types_pkey PRIMARY KEY (type)
) STRICT;

CREATE TABLE tree_versions (
    site_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    version INTEGER NOT NULL,
    CONSTRAINT tree_versions_pkey PRIMARY KEY (site_id, locale)
) STRICT;

CREATE TABLE user_flows (
    id TEXT NOT NULL,
    kind TEXT NOT NULL,
    binding_hash BLOB NOT NULL,
    link_hash BLOB NOT NULL,
    csrf TEXT NOT NULL,
    ceremony TEXT,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    CONSTRAINT user_flows_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE user_links (
    token_hash BLOB NOT NULL,
    kind TEXT NOT NULL,
    user_id TEXT NOT NULL,
    email TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    used_at TEXT,
    created_by TEXT,
    local_developer INTEGER DEFAULT false NOT NULL,
    CONSTRAINT user_links_kind_check CHECK ((kind IN ('invitation', 'recovery'))),
    CONSTRAINT user_links_pkey PRIMARY KEY (token_hash),
    CONSTRAINT user_links_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE user_logins (
    provider TEXT NOT NULL,
    subject TEXT NOT NULL,
    user_id TEXT NOT NULL,
    created_at TEXT NOT NULL,
    CONSTRAINT user_logins_pkey PRIMARY KEY (provider, subject),
    CONSTRAINT user_logins_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE user_secrets (
    user_id TEXT NOT NULL,
    password_hash TEXT,
    failed_attempts INTEGER DEFAULT 0 NOT NULL,
    locked_until TEXT,
    updated_at TEXT NOT NULL,
    CONSTRAINT user_secrets_pkey PRIMARY KEY (user_id),
    CONSTRAINT user_secrets_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE user_sessions (
    id TEXT NOT NULL,
    user_id TEXT NOT NULL,
    secret_hash BLOB NOT NULL,
    method TEXT NOT NULL,
    authenticated_at TEXT NOT NULL,
    created_at TEXT NOT NULL,
    expires_at TEXT NOT NULL,
    revoked_at TEXT,
    stepped_up_at TEXT,
    step_up_method TEXT,
    ceremony TEXT,
    CONSTRAINT user_sessions_pkey PRIMARY KEY (id),
    CONSTRAINT user_sessions_secret_hash_key UNIQUE (secret_hash),
    CONSTRAINT user_sessions_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE users (
    id TEXT NOT NULL,
    email TEXT,
    name TEXT,
    created_at TEXT NOT NULL,
    last_sign_in_at TEXT,
    invited_at TEXT,
    invited_by TEXT,
    disabled_at TEXT,
    language TEXT,
    CONSTRAINT users_pkey PRIMARY KEY (id)
) STRICT;

CREATE TABLE versions (
    id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    locale TEXT NOT NULL,
    number INTEGER NOT NULL,
    kind TEXT NOT NULL,
    data TEXT NOT NULL,
    parent_id TEXT,
    schema_hash TEXT NOT NULL,
    parent_version_ids TEXT DEFAULT '[]' NOT NULL,
    changeset_id TEXT,
    actor TEXT NOT NULL,
    created_at TEXT NOT NULL,
    reason TEXT,
    note TEXT,
    visibility TEXT,
    CONSTRAINT versions_checkpoint_reason CHECK (((kind = 'checkpoint') = (reason IS NOT NULL))),
    CONSTRAINT versions_kind_check CHECK ((kind IN ('published', 'checkpoint'))),
    CONSTRAINT versions_reason_check CHECK ((reason IN ('save', 'autosave', 'review', 'discard'))),
    CONSTRAINT versions_entry_id_locale_number_key UNIQUE (entry_id, locale, number),
    CONSTRAINT versions_pkey PRIMARY KEY (id),
    CONSTRAINT versions_entry_id_locale_fkey FOREIGN KEY (entry_id, locale) REFERENCES parts(entry_id, locale) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT versions_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE webhook_deliveries (
    id TEXT DEFAULT (uuidv7()) NOT NULL,
    webhook_id TEXT NOT NULL,
    message_id TEXT NOT NULL,
    event_id TEXT,
    type TEXT NOT NULL,
    payload TEXT NOT NULL,
    state TEXT NOT NULL,
    attempts INTEGER DEFAULT 0 NOT NULL,
    next_attempt_at TEXT NOT NULL,
    lease_until TEXT,
    last_status INTEGER,
    last_response TEXT,
    last_error TEXT,
    created_at TEXT NOT NULL,
    delivered_at TEXT,
    reader TEXT,
    CONSTRAINT webhook_deliveries_state_check CHECK ((state IN ('pending', 'sending', 'succeeded', 'dead'))),
    CONSTRAINT webhook_deliveries_pkey PRIMARY KEY (id),
    CONSTRAINT webhook_deliveries_webhook_id_fkey FOREIGN KEY (webhook_id) REFERENCES webhooks(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE webhooks (
    id TEXT DEFAULT (uuidv7()) NOT NULL,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    source TEXT NOT NULL,
    url TEXT NOT NULL,
    events TEXT NOT NULL,
    sites TEXT DEFAULT '[]' NOT NULL,
    types TEXT DEFAULT '[]' NOT NULL,
    locales TEXT DEFAULT '[]' NOT NULL,
    headers TEXT DEFAULT '{}' NOT NULL,
    secret TEXT NOT NULL,
    enabled INTEGER DEFAULT true NOT NULL,
    failures INTEGER DEFAULT 0 NOT NULL,
    disabled_reason TEXT,
    created_at TEXT NOT NULL,
    created_by TEXT,
    updated_at TEXT NOT NULL,
    failing_since TEXT,
    include TEXT,
    "where" TEXT,
    "select" TEXT,
    reader TEXT,
    document_warning TEXT,
    document_warning_at TEXT,
    visibility TEXT,
    CONSTRAINT webhooks_include_check CHECK (((include IS NULL) OR (include = 'document'))),
    CONSTRAINT webhooks_kind_check CHECK ((kind IN ('events', 'revalidate'))),
    CONSTRAINT webhooks_source_check CHECK ((source IN ('api', 'config'))),
    CONSTRAINT webhooks_visibility_check CHECK (((visibility IS NULL) OR (visibility = 'public'))),
    CONSTRAINT webhooks_name_key UNIQUE (name),
    CONSTRAINT webhooks_pkey PRIMARY KEY (id)
) STRICT;

CREATE UNIQUE INDEX changes_key ON changes (changeset_id, entry_id, kind, coalesce(locale, ''));
CREATE UNIQUE INDEX draft_documents_key ON draft_documents (layer_id, coalesce(site_id, ''), entry_id, locale);
CREATE UNIQUE INDEX draft_search_documents_key ON draft_search_documents (layer_id, coalesce(site_id, ''), entry_id, locale);
CREATE INDEX draft_search_documents_entry ON draft_search_documents (entry_id);
CREATE UNIQUE INDEX search_documents_key ON search_documents (coalesce(site_id, ''), entry_id, locale);
CREATE INDEX search_documents_entry ON search_documents (entry_id);
CREATE INDEX search_documents_newest ON search_documents (locale, entry_id, site_id, type);
CREATE INDEX search_documents_wordless ON search_documents (locale) WHERE words IS NULL;
CREATE UNIQUE INDEX draft_leases_part ON draft_leases (entry_id, locale, coalesce(changeset_id, ''));
CREATE UNIQUE INDEX drafts_part_changeset ON drafts (entry_id, locale, coalesce(changeset_id, ''));
CREATE UNIQUE INDEX published_documents_key ON published_documents (coalesce(site_id, ''), entry_id, locale);
CREATE INDEX api_tokens_authorization ON api_tokens (((details ->> 'authorization'))) WHERE ((details ->> 'authorization') IS NOT NULL);
CREATE INDEX api_tokens_client ON api_tokens (((details ->> 'clientId'))) WHERE ((kind = 'oauth') AND (user_id IS NULL));
CREATE INDEX api_tokens_parent ON api_tokens (((details ->> 'parent'))) WHERE ((details ->> 'parent') IS NOT NULL);
CREATE INDEX api_tokens_session ON api_tokens (((details ->> 'session'))) WHERE (kind = 'oauth');
CREATE INDEX api_tokens_user ON api_tokens (user_id, created_at);
CREATE INDEX authorization_requests_expires ON authorization_requests (expires_at);
CREATE INDEX authorizations_client ON authorizations (client_id, user_id, created_at);
CREATE INDEX authorizations_user ON authorizations (user_id, created_at);
CREATE INDEX blobs_created ON blobs (created_at);
CREATE INDEX blobs_source ON blobs (((metadata ->> 'sourceSha256'))) WHERE ((metadata ->> 'sourceSha256') IS NOT NULL);
CREATE INDEX changes_entry ON changes (entry_id);
CREATE INDEX changeset_reviews_approval_token ON changeset_reviews (((actor ->> 'tokenId'))) WHERE ((kind = 'approved') AND (voided_at IS NULL));
CREATE INDEX changeset_reviews_changeset ON changeset_reviews (changeset_id, seq);
CREATE UNIQUE INDEX changesets_agent_open ON changesets (owner_key) WHERE ((kind = 'agent') AND (state IN ('open', 'in_review', 'approved')));
CREATE INDEX changesets_agent_owner ON changesets (owner_key) WHERE (kind = 'agent');
CREATE INDEX changesets_listing ON changesets (updated_at DESC, id);
CREATE INDEX changesets_scheduled ON changesets (publish_at, id) WHERE (state = 'scheduled');
CREATE INDEX clients_expires ON clients (expires_at) WHERE (expires_at IS NOT NULL);
CREATE INDEX clients_kind ON clients (kind, created_at);
CREATE INDEX clients_unused_from ON clients (registered_from, created_at) WHERE ((kind = 'dynamic') AND (last_used_at IS NULL));
CREATE INDEX draft_documents_entry ON draft_documents (entry_id);
CREATE INDEX draft_documents_layer_entry ON draft_documents (layer_id, entry_id);
CREATE INDEX draft_leases_expires ON draft_leases (expires_at);
CREATE INDEX draft_places_children ON draft_places (parent_id, sort_key, entry_id);
CREATE INDEX draft_routes_derived ON draft_routes (layer_id, derived_from) WHERE (derived_from IS NOT NULL);
CREATE INDEX draft_routes_entry ON draft_routes (entry_id);
CREATE INDEX draft_routes_path ON draft_routes (layer_id, site_id, locale, path);
CREATE INDEX drafts_changeset ON drafts (changeset_id) WHERE (changeset_id IS NOT NULL);
CREATE INDEX entries_created ON entries (created_at DESC, id DESC);
CREATE INDEX entries_created_in ON entries (created_in) WHERE (created_in IS NOT NULL);
CREATE UNIQUE INDEX entries_singleton ON entries (type, site_id, singleton_key) WHERE (singleton_key IS NOT NULL);
CREATE INDEX entries_type ON entries (type);
CREATE INDEX entry_find_keys_any_edited ON entry_find_keys (type, lifecycle, shared, status, edited_at, entry_id) WHERE (locale <> '');
CREATE INDEX entry_find_keys_any_title ON entry_find_keys (type, lifecycle, shared, status, default_title_key, entry_id) WHERE (locale <> '');
CREATE INDEX entry_find_keys_edited ON entry_find_keys (type, lifecycle, shared, locale, edited_at, entry_id);
CREATE INDEX entry_find_keys_editor ON entry_find_keys (editor, lifecycle, shared, edited_at, entry_id) WHERE (editor IS NOT NULL);
CREATE INDEX entry_find_keys_status_edited ON entry_find_keys (type, lifecycle, shared, locale, status, edited_at, entry_id);
CREATE INDEX entry_find_keys_status_title ON entry_find_keys (type, lifecycle, shared, locale, status, title_key, entry_id);
CREATE INDEX entry_find_keys_title ON entry_find_keys (type, lifecycle, shared, locale, title_key, entry_id);
CREATE INDEX entry_find_keys_tree ON entry_find_keys (site_id, tree_parent, tree_key, entry_id) WHERE ((tree_parent IS NOT NULL) AND (lifecycle = 'active'));
CREATE INDEX events_actor ON events (((actor ->> 'id')));
CREATE INDEX events_entry ON events (entry_id, position) WHERE (entry_id IS NOT NULL);
CREATE INDEX events_payload_from ON events ((((payload -> 'from') ->> 'id'))) WHERE (((payload -> 'from') ->> 'kind') = 'user');
CREATE INDEX events_payload_owner ON events ((((payload -> 'owner') ->> 'id'))) WHERE (((payload -> 'owner') ->> 'kind') = 'user');
CREATE INDEX events_tx_position ON events (tx_id, position);
CREATE INDEX events_user ON events (((payload ->> 'user'))) WHERE ((payload ->> 'user') IS NOT NULL);
CREATE INDEX graphql_documents_registered ON graphql_documents (registered_at DESC, id DESC);
CREATE INDEX handler_failures_state ON handler_failures (handler, state, tx_id, position);
CREATE INDEX idempotency_keys_expiry ON idempotency_keys (expires_at);
CREATE INDEX job_runs_job ON job_runs (job, created_at DESC);
CREATE INDEX job_runs_queued ON job_runs (not_before) WHERE (state = 'queued');
CREATE INDEX job_runs_running ON job_runs (concurrency_key) WHERE (state = 'running');
CREATE UNIQUE INDEX job_runs_waiting_key ON job_runs (job, key) WHERE ((state = 'queued') AND (attempts = 0) AND (key IS NOT NULL));
CREATE INDEX oauth_grants_authorization ON oauth_grants (authorization_id);
CREATE INDEX oauth_grants_expires ON oauth_grants (expires_at);
CREATE UNIQUE INDEX oauth_grants_user_code ON oauth_grants (user_code_hash) WHERE (user_code_hash IS NOT NULL);
CREATE INDEX passkeys_user ON passkeys (user_id);
CREATE INDEX placements_tree_path ON placements (tree_path );
CREATE INDEX published_documents_listing ON published_documents (site_id, type, locale, published_at DESC, entry_id);
CREATE INDEX published_documents_tree ON published_documents (site_id, locale, parent_id, sort_key, entry_id, visibility) WHERE (sort_key IS NOT NULL);
-- A page's children, in a listing's order (Postgres has no such index).
CREATE INDEX published_documents_parent ON published_documents (site_id, locale, (doc -> 'sys' ->> 'parent'), published_at DESC, entry_id) WHERE (doc -> 'sys' ->> 'parent') IS NOT NULL;
CREATE INDEX recovery_requests_email ON recovery_requests (email);
CREATE INDEX recovery_requests_requested ON recovery_requests (requested_at, id);
CREATE INDEX reference_index_from_draft ON reference_index (from_entry_id, from_locale, from_changeset_id) WHERE draft;
CREATE INDEX reference_index_from_published ON reference_index (from_entry_id) WHERE published;
CREATE INDEX reference_index_from_version ON reference_index (from_version_id) WHERE (from_version_id IS NOT NULL);
CREATE INDEX reference_index_to ON reference_index (to_entry_id);
CREATE INDEX reference_index_to_page ON reference_index (to_entry_id, from_entry_id, from_locale, draft, COALESCE(from_changeset_id, '00000000-0000-0000-0000-000000000000'), field_path, id) WHERE (published OR draft);
CREATE INDEX reference_index_to_published ON reference_index (to_entry_id) WHERE published;
CREATE UNIQUE INDEX routes_anchor ON routes (site_id, locale, anchor_key, anchor_entry_id) WHERE (kind = 'anchor');
CREATE INDEX routes_anchor_entry ON routes (anchor_entry_id) WHERE (anchor_entry_id IS NOT NULL);
CREATE INDEX routes_anchor_lookup ON routes (site_id, locale, path) WHERE (kind IN ('mount', 'anchor'));
CREATE INDEX routes_anchored ON routes (anchor_route_id, path) WHERE (anchor_route_id IS NOT NULL);
CREATE UNIQUE INDEX routes_canonical_entry ON routes (site_id, locale, entry_id) WHERE (kind = 'canonical');
CREATE INDEX routes_entry ON routes (entry_id);
CREATE INDEX routes_full_path ON routes (site_id, locale, path) WHERE ((kind IN ('canonical', 'fallback')) AND (anchor_route_id IS NULL));
CREATE UNIQUE INDEX routes_mount ON routes (site_id, locale, anchor_key) WHERE (kind = 'mount');
CREATE INDEX routes_path_prefix ON routes (site_id, locale, path );
CREATE INDEX routes_prefix_redirect ON routes (site_id, locale, path) WHERE (kind = 'prefixRedirect');
CREATE INDEX routes_redirect ON routes (site_id, locale, path) WHERE (kind = 'redirect');
CREATE INDEX routes_source ON routes (source_entry_id) WHERE (source_entry_id IS NOT NULL);
CREATE INDEX runs_pending ON runs (created_at) WHERE (state IN ('queued', 'running'));
CREATE INDEX schema_revisions_hash ON schema_revisions (hash);
CREATE INDEX throttle_hits_key ON throttle_hits (key, at);
CREATE INDEX transform_cache_used ON transform_cache (last_used_at);
CREATE INDEX transform_queue_order ON transform_queue (preset, queued_at);
CREATE INDEX user_flows_expires ON user_flows (expires_at);
CREATE INDEX user_links_expires ON user_links (expires_at);
CREATE INDEX user_links_user ON user_links (user_id);
CREATE INDEX user_logins_user ON user_logins (user_id);
CREATE INDEX user_sessions_expires ON user_sessions (expires_at);
CREATE INDEX user_sessions_user ON user_sessions (user_id);
CREATE INDEX versions_changeset ON versions (changeset_id) WHERE (changeset_id IS NOT NULL);
CREATE INDEX versions_checkpoints_created ON versions (created_at) WHERE (kind = 'checkpoint');
CREATE INDEX versions_entry_history ON versions (entry_id, created_at DESC, number DESC, id DESC);
-- The versions that name a file, for the blob collector (Postgres has no such index).
CREATE INDEX versions_files ON versions (entry_id) WHERE instr(data, '"sha256"') > 0;
CREATE INDEX versions_layer_checkpoints ON versions (entry_id, locale, changeset_id, number DESC) WHERE (kind = 'checkpoint');
CREATE INDEX webhook_deliveries_created ON webhook_deliveries (created_at);
CREATE INDEX webhook_deliveries_due ON webhook_deliveries (next_attempt_at) WHERE (state IN ('pending', 'sending'));
CREATE UNIQUE INDEX webhook_deliveries_message ON webhook_deliveries (webhook_id, message_id);
CREATE INDEX webhook_deliveries_webhook ON webhook_deliveries (webhook_id, created_at DESC);
CREATE INDEX published_documents_entry ON published_documents (entry_id);
CREATE INDEX placements_siblings ON placements (site_id, parent_id, sort_key, entry_id);

-- Postgres checks a page's path and its place among its siblings at commit, so a transaction may pass through states
-- that break them (two pages swapping slugs). SQLite checks a unique index after every row, so these three rules are
-- checked by the session before it commits (SqliteSession.CheckDeferredAsync), for the rows written: the triggers note them.
-- (Each once, by asking: an OR IGNORE in a trigger doesn't hold when the statement that fired it has an ON CONFLICT of its own.)
CREATE TABLE deferred_checks (
    kind TEXT NOT NULL,
    id TEXT NOT NULL,
    PRIMARY KEY (kind, id)
) STRICT, WITHOUT ROWID;

CREATE TRIGGER routes_path_insert AFTER INSERT ON routes WHEN new.kind IN ('canonical', 'anchor') BEGIN
    INSERT INTO deferred_checks SELECT 'route', new.id WHERE NOT EXISTS (SELECT 1 FROM deferred_checks WHERE kind = 'route' AND id = new.id);
END;

CREATE TRIGGER routes_path_update AFTER UPDATE OF path, site_id, locale, anchor_route_id, kind ON routes WHEN new.kind IN ('canonical', 'anchor') BEGIN
    INSERT INTO deferred_checks SELECT 'route', new.id WHERE NOT EXISTS (SELECT 1 FROM deferred_checks WHERE kind = 'route' AND id = new.id);
END;

CREATE TRIGGER placements_key_insert AFTER INSERT ON placements BEGIN
    INSERT INTO deferred_checks SELECT 'sibling', new.entry_id WHERE NOT EXISTS (SELECT 1 FROM deferred_checks WHERE kind = 'sibling' AND id = new.entry_id);
END;

CREATE TRIGGER placements_key_update AFTER UPDATE OF site_id, parent_id, sort_key ON placements BEGIN
    INSERT INTO deferred_checks SELECT 'sibling', new.entry_id WHERE NOT EXISTS (SELECT 1 FROM deferred_checks WHERE kind = 'sibling' AND id = new.entry_id);
END;

-- Which search documents have a word. The words are kept once, in the search documents: the triggers are the only writers of these
-- indexes, in the transaction of what they index (FTS5's integrity-check compares the two, and the tests run it). The words
-- are ready to look up (SearchText), so the ascii tokenizer only takes them apart at the spaces between them.
CREATE VIRTUAL TABLE search_index USING fts5(tsv, words, content = 'search_documents', content_rowid = 'id', tokenize = 'ascii');

CREATE TRIGGER search_index_insert AFTER INSERT ON search_documents BEGIN
    INSERT INTO search_index (rowid, tsv, words) VALUES (new.id, new.tsv, new.words);
END;

CREATE TRIGGER search_index_delete AFTER DELETE ON search_documents BEGIN
    INSERT INTO search_index (search_index, rowid, tsv, words) VALUES ('delete', old.id, old.tsv, old.words);
END;

CREATE TRIGGER search_index_update AFTER UPDATE OF tsv, words ON search_documents WHEN old.tsv IS NOT new.tsv OR old.words IS NOT new.words BEGIN
    INSERT INTO search_index (search_index, rowid, tsv, words) VALUES ('delete', old.id, old.tsv, old.words);
    INSERT INTO search_index (rowid, tsv, words) VALUES (new.id, new.tsv, new.words);
END;

CREATE VIRTUAL TABLE draft_search_index USING fts5(tsv, content = 'draft_search_documents', content_rowid = 'id', tokenize = 'ascii');

CREATE TRIGGER draft_search_index_insert AFTER INSERT ON draft_search_documents BEGIN
    INSERT INTO draft_search_index (rowid, tsv) VALUES (new.id, new.tsv);
END;

CREATE TRIGGER draft_search_index_delete AFTER DELETE ON draft_search_documents BEGIN
    INSERT INTO draft_search_index (draft_search_index, rowid, tsv) VALUES ('delete', old.id, old.tsv);
END;

CREATE TRIGGER draft_search_index_update AFTER UPDATE OF tsv ON draft_search_documents WHEN old.tsv IS NOT new.tsv BEGIN
    INSERT INTO draft_search_index (draft_search_index, rowid, tsv) VALUES ('delete', old.id, old.tsv);
    INSERT INTO draft_search_index (rowid, tsv) VALUES (new.id, new.tsv);
END;

-- What the planner should expect of a site: rows, then how many share each prefix of the index's columns. Without it SQLite
-- takes a site or a locale for something few rows share, and reads a whole site where an entry's own index has one row. The
-- numbers are written here rather than measured (ANALYZE), so a new database, a test's and a large one get the same plans.
ANALYZE sqlite_schema;
INSERT INTO sqlite_stat1 (tbl, idx, stat) VALUES
    ('changes', 'changes_entry', '2000 2'),
    ('changes', 'changes_key', '2000 50 2 1 1'),
    ('draft_documents', 'draft_documents_entry', '1000 2'),
    ('draft_documents', 'draft_documents_key', '1000 100 90 2 1'),
    ('draft_documents', 'draft_documents_layer_entry', '1000 100 2'),
    ('draft_search_documents', 'draft_search_documents_entry', '1000 2'),
    ('draft_search_documents', 'draft_search_documents_key', '1000 100 90 2 1'),
    ('drafts', 'drafts_changeset', '500 20'),
    ('drafts', 'drafts_part_changeset', '1000 2 2 1'),
    ('entries', 'entries_created', '20000 1 1'),
    ('entries', 'entries_created_in', '200 20'),
    ('entries', 'entries_singleton', '20 4 1 1'),
    ('entries', 'entries_type', '20000 2000'),
    ('entries', 'sqlite_autoindex_entries_1', '20000 1'),
    ('entry_find_keys', 'entry_find_keys_any_edited', '20000 2000 1900 1800 900 1 1'),
    ('entry_find_keys', 'entry_find_keys_any_title', '20000 2000 1900 1800 900 2 1'),
    ('entry_find_keys', 'entry_find_keys_edited', '60000 6000 5700 5400 1800 1 1'),
    ('entry_find_keys', 'entry_find_keys_editor', '30000 3000 2900 2800 1 1'),
    ('entry_find_keys', 'entry_find_keys_status_edited', '60000 6000 5700 5400 1800 900 1 1'),
    ('entry_find_keys', 'entry_find_keys_status_title', '60000 6000 5700 5400 1800 900 2 1'),
    ('entry_find_keys', 'entry_find_keys_title', '60000 6000 5700 5400 1800 2 1'),
    ('entry_find_keys', 'entry_find_keys_tree', '20000 10000 20 1 1'),
    ('events', 'events_actor', '200000 20000'),
    ('events', 'events_entry', '200000 10 1'),
    ('events', 'events_payload_from', '1000 10'),
    ('events', 'events_payload_owner', '1000 10'),
    ('events', 'events_tx_position', '200000 5 1'),
    ('events', 'events_user', '1000 10'),
    ('job_runs', 'job_runs_job', '10000 1000 1'),
    ('job_runs', 'job_runs_queued', '20 2'),
    ('job_runs', 'job_runs_running', '4 1'),
    ('job_runs', 'job_runs_waiting_key', '10 5 1'),
    ('job_runs', 'sqlite_autoindex_job_runs_1', '10000 1'),
    ('placements', 'placements_siblings', '20000 10000 20 1 1'),
    ('placements', 'placements_tree_path', '20000 1'),
    ('placements', 'sqlite_autoindex_placements_1', '20000 1'),
    ('published_documents', 'published_documents_entry', '20000 2'),
    ('published_documents', 'published_documents_key', '20000 10000 2 1'),
    ('published_documents', 'published_documents_listing', '20000 10000 2000 1000 2 1'),
    ('published_documents', 'published_documents_parent', '20000 10000 5000 20 2 1'),
    ('published_documents', 'published_documents_tree', '20000 10000 5000 20 1 1 1'),
    ('reference_index', 'reference_index_from_draft', '5000 3 2 1'),
    ('reference_index', 'reference_index_from_published', '40000 3'),
    ('reference_index', 'reference_index_from_version', '100000 3'),
    ('reference_index', 'reference_index_to', '100000 20'),
    ('reference_index', 'reference_index_to_page', '45000 10 2 2 2 1 1 1'),
    ('reference_index', 'reference_index_to_published', '40000 10'),
    ('routes', 'routes_anchor', '100 50 25 5 1'),
    ('routes', 'routes_anchor_entry', '100 2'),
    ('routes', 'routes_anchor_lookup', '100 50 25 1'),
    ('routes', 'routes_anchored', '5000 50 1'),
    ('routes', 'routes_canonical_entry', '20000 10000 5000 1'),
    ('routes', 'routes_entry', '25000 2'),
    ('routes', 'routes_full_path', '20000 10000 5000 1'),
    ('routes', 'routes_mount', '20 10 5 1'),
    ('routes', 'routes_path_prefix', '25000 12000 6000 2'),
    ('routes', 'routes_prefix_redirect', '100 50 25 1'),
    ('routes', 'routes_redirect', '2000 1000 500 1'),
    ('routes', 'routes_source', '200 2'),
    ('routes', 'sqlite_autoindex_routes_1', '25000 1'),
    ('search_documents', 'search_documents_entry', '20000 2'),
    ('search_documents', 'search_documents_key', '20000 10000 2 1'),
    ('search_documents', 'search_documents_newest', '20000 10000 2 1 1'),
    ('search_documents', 'search_documents_wordless', '10000 10000'),
    ('versions', 'versions_changeset', '10000 50'),
    ('versions', 'versions_checkpoints_created', '50000 2'),
    ('versions', 'versions_entry_history', '200000 10 1 1 1'),
    ('versions', 'versions_files', '5000 5'),
    ('versions', 'versions_layer_checkpoints', '50000 5 3 2 1'),
    ('webhook_deliveries', 'sqlite_autoindex_webhook_deliveries_1', '20000 1'),
    ('webhook_deliveries', 'webhook_deliveries_created', '20000 2'),
    ('webhook_deliveries', 'webhook_deliveries_due', '50 2'),
    ('webhook_deliveries', 'webhook_deliveries_message', '20000 5000 1'),
    ('webhook_deliveries', 'webhook_deliveries_webhook', '20000 5000 1');
ANALYZE sqlite_schema;
