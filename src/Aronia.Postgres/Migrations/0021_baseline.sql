-- Aronia system schema: the baseline. Runs in one transaction with search_path set to the configured schema, so
-- names are unqualified. The migrations up to 0021 were squashed into this one, which keeps the last one's number: a database
-- that has them all goes on from here. Every later change is a new numbered file, applied once and never edited. See
-- docs/spec/05-storage.md.

-- =====================================================================================================================
-- Sites, locales and applied schemas
-- What the code declares (sites, locales) and the manifests applied to this database.
-- =====================================================================================================================

-- A mirror of the code-declared sites, for foreign keys and joins.
CREATE TABLE sites (
    id text NOT NULL,
    config_hash text NOT NULL,
    updated_at timestamptz NOT NULL,
    default_locale text,
    ordinal integer,
    CONSTRAINT sites_pkey PRIMARY KEY (id)
);

-- Each locale's text-search configuration. Startup adds the sites' locales with a configuration matching their language
-- (english for en, norwegian for nb, simple when Postgres has none); an operator may change it, and startup keeps it.
CREATE TABLE locales (
    code text NOT NULL,
    fts_config regconfig NOT NULL DEFAULT 'simple',
    CONSTRAINT locales_pkey PRIMARY KEY (code)
);

-- Applied manifests. The latest row is the schema the database serves; the history drives read-time upgrades.
CREATE TABLE schema_revisions (
    id uuid NOT NULL,
    number integer NOT NULL,
    hash text NOT NULL,
    manifest jsonb NOT NULL,
    plan jsonb NOT NULL,
    applied_at timestamptz NOT NULL,
    applied_by jsonb NOT NULL,
    history jsonb,
    CONSTRAINT schema_revisions_pkey PRIMARY KEY (id),
    CONSTRAINT schema_revisions_number_key UNIQUE (number)
);
CREATE INDEX schema_revisions_hash ON schema_revisions (hash);

-- Approved schema plans: a person's approval of a plan's hash, which lets schema.apply run its destructive steps
-- outside development.
CREATE TABLE schema_approvals (
    plan_hash text NOT NULL,
    from_hash text,
    to_hash text NOT NULL,
    approver jsonb NOT NULL,
    method text NOT NULL,
    approved_at timestamptz NOT NULL,
    CONSTRAINT schema_approvals_pkey PRIMARY KEY (plan_hash)
);

-- Content migrations applied, by id: the migration changeset they wrote (whether it published is the changeset's state).
CREATE TABLE content_migrations (
    id text NOT NULL,
    changeset_id uuid NOT NULL,
    applied_at timestamptz NOT NULL,
    applied_by jsonb NOT NULL,
    CONSTRAINT content_migrations_pkey PRIMARY KEY (id)
);

-- =====================================================================================================================
-- Content: entries, parts, versions and drafts
-- The write model. Versions are immutable; drafts are the working copies.
-- =====================================================================================================================

-- Identity only. site_id is null for shared entries.
-- visibility is the entry's own as the shared draft has it (the published one for a live entry; docs/spec/09-security.md#visibility,
-- ADR 0032): 'public', or one requirement in the read model's text form (names joined by '|', any of which admits a reader:
-- 'signedIn', 'members|staff'). effective_visibility is what the read model's documents carry: its own, its type's minimum and, for
-- a placed tree page, its parent's effective visibility (requirements joined by '&', all of which must hold). Publishing and schema
-- actions write it, and recompute a page's subtree when its own changes or it moves.
-- original_published_at is when an entry brought in from elsewhere (a plan's import, a seed) was first published there
-- (docs/spec/03-content-model.md#original-publish-time): its first publish here records it as its parts' firstPublishedAt and
-- publishedAt. Null for every other entry; the event log keeps the moment it really published.
CREATE TABLE entries (
    id uuid NOT NULL,
    type text NOT NULL,
    site_id text,
    lifecycle text NOT NULL DEFAULT 'active',
    created_at timestamptz NOT NULL,
    created_by jsonb NOT NULL,
    revision bigint NOT NULL DEFAULT 0,
    created_in uuid,
    singleton_key text,
    visibility text NOT NULL DEFAULT 'public',
    effective_visibility text NOT NULL DEFAULT 'public',
    original_published_at timestamptz,
    CONSTRAINT entries_pkey PRIMARY KEY (id),
    CONSTRAINT entries_lifecycle_check CHECK (lifecycle IN ('active', 'deleted')),
    CONSTRAINT entries_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX entries_created ON entries (created_at DESC, id DESC);
CREATE INDEX entries_created_in ON entries (created_in) WHERE created_in IS NOT NULL;
CREATE INDEX entries_type ON entries (type);
CREATE UNIQUE INDEX entries_singleton ON entries (type, site_id, singleton_key) WHERE singleton_key IS NOT NULL;

-- One row per invariant part (locale '') or variant. revision is the last draft revision issued for the part.
CREATE TABLE parts (
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    published_version_id uuid,
    published_at timestamptz,
    first_published_at timestamptz,
    revision bigint NOT NULL DEFAULT 0,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    field_revisions jsonb NOT NULL DEFAULT '{}',
    published_revision bigint NOT NULL DEFAULT 0,
    published_field_revisions jsonb NOT NULL DEFAULT '{}',
    CONSTRAINT parts_pkey PRIMARY KEY (entry_id, locale),
    CONSTRAINT parts_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id)
);

-- Immutable full snapshots. Inserted only. visibility is the entry's own, which an invariant part's published version went live with.
CREATE TABLE versions (
    id uuid NOT NULL,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    number integer NOT NULL,
    kind text NOT NULL,
    data jsonb NOT NULL,
    parent_id uuid,
    schema_hash text NOT NULL,
    parent_version_ids uuid[] NOT NULL DEFAULT '{}',
    changeset_id uuid,
    actor jsonb NOT NULL,
    created_at timestamptz NOT NULL,
    reason text,
    note text,
    visibility text,
    CONSTRAINT versions_pkey PRIMARY KEY (id),
    CONSTRAINT versions_checkpoint_reason CHECK ((kind = 'checkpoint') = (reason IS NOT NULL)),
    CONSTRAINT versions_entry_id_locale_number_key UNIQUE (entry_id, locale, number),
    CONSTRAINT versions_kind_check CHECK (kind IN ('published', 'checkpoint')),
    CONSTRAINT versions_reason_check CHECK (reason IN ('save', 'autosave', 'review', 'discard')),
    CONSTRAINT versions_entry_id_locale_fkey FOREIGN KEY (entry_id, locale) REFERENCES parts(entry_id, locale),
    CONSTRAINT versions_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id)
);
CREATE INDEX versions_changeset ON versions (changeset_id) WHERE changeset_id IS NOT NULL;
CREATE INDEX versions_checkpoints_created ON versions (created_at) WHERE kind = 'checkpoint';
CREATE INDEX versions_entry_history ON versions (entry_id, created_at DESC, number DESC, id DESC);
CREATE INDEX versions_layer_checkpoints ON versions (entry_id, locale, changeset_id, number DESC) WHERE kind = 'checkpoint';

-- Mutable drafts: a full snapshot plus the top-level fields that differ from the base, the published version each
-- changed field was based on, and the revision at which each field last changed (for patch merging).
-- changeset_id is null for the shared draft.
CREATE TABLE drafts (
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    changeset_id uuid,
    revision bigint NOT NULL,
    data jsonb NOT NULL,
    parent_id uuid,
    changed_fields text[] NOT NULL,
    bases jsonb NOT NULL,
    conflicts jsonb NOT NULL DEFAULT '[]',
    updated_by jsonb NOT NULL,
    updated_at timestamptz NOT NULL,
    field_revisions jsonb,
    CONSTRAINT drafts_part_changeset UNIQUE NULLS NOT DISTINCT (entry_id, locale, changeset_id),
    CONSTRAINT drafts_entry_id_locale_fkey FOREIGN KEY (entry_id, locale) REFERENCES parts(entry_id, locale),
    CONSTRAINT drafts_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id)
);
CREATE INDEX drafts_changeset ON drafts (changeset_id) WHERE changeset_id IS NOT NULL;

-- Drafted places (M14-A4). A tree page without a placement (never published,
-- unpublished in every locale, or deleted) has its place in the shared draft's tree in a row of its own: the parent it
-- hangs under and its sort key among its siblings there. It lives in a row of its own, never on the shared invariant
-- draft, because every path that throws away a draft that changes nothing (an edit undone, autosave, drafts.discard, a
-- rebase after a changeset publishes) could delete it and leave the page at the site's top level.
--
-- draft_places   one row per tree page outside changesets without a placement; it goes away when publishing places
--                the page (or with the entry), and nothing else deletes it. Written by creates, moves and re-keys in the
--                shared draft, by restores, and by publishing when it takes a page down (unpublish, delete) or moves an
--                unplaced one (docs/spec/05-storage.md#drafted-places). A changeset's places are its create and move
--                changes, which live as long as the changeset.
--   parent_id    the parent in the shared draft's tree (null at the top of the site)
--   sort_key     the page's fractional key among its siblings, placed and unplaced alike (null: after its keyed
--                siblings, by id); publishing takes it as a recorded key (SiblingPlacer)
CREATE TABLE draft_places (
    entry_id uuid NOT NULL,
    parent_id uuid,
    sort_key text COLLATE pg_catalog."C",
    CONSTRAINT draft_places_pkey PRIMARY KEY (entry_id),
    CONSTRAINT draft_places_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE,
    CONSTRAINT draft_places_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id)
);
CREATE INDEX draft_places_children ON draft_places (parent_id, sort_key, entry_id);

-- Edit leases (M11-D, docs/spec/13-admin.md#edit-leases). One row per part and
-- layer an open form holds: an entry's variant (locale '' for a type without variants: its invariant part) in the shared
-- draft (changeset_id null) or a changeset's drafts. A lease also covers the entry's invariant part in that layer. A row
-- is live while expires_at is in the future and its changeset (if any) is still writable; expired rows are ignored when
-- read and removed by retention.expired. The holder is the actor (kind, id, client) and, for an agent, its client: the
-- same person's other tabs and sessions share a lease.
CREATE TABLE draft_leases (
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    changeset_id uuid,
    actor jsonb NOT NULL,
    agent boolean NOT NULL DEFAULT false,
    session uuid,
    taken_over_from jsonb,
    acquired_at timestamptz NOT NULL,
    renewed_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT draft_leases_part UNIQUE NULLS NOT DISTINCT (entry_id, locale, changeset_id),
    CONSTRAINT draft_leases_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE
);
CREATE INDEX draft_leases_expires ON draft_leases (expires_at);

-- The reference index: every reference from every version and every draft, with its field path. A version's rows
-- carry from_version_id; a draft's rows carry the draft's key (entry, locale, changeset) and list only the references
-- in the fields the draft changes, since its unchanged fields are the published version's. published marks the rows
-- of each part's current published version.
CREATE TABLE reference_index (
    from_entry_id uuid NOT NULL,
    from_locale text NOT NULL,
    from_version_id uuid,
    from_changeset_id uuid,
    draft boolean NOT NULL,
    published boolean NOT NULL DEFAULT false,
    field_path text NOT NULL,
    to_entry_id uuid NOT NULL,
    kind text NOT NULL,
    required boolean NOT NULL,
    id bigint GENERATED ALWAYS AS IDENTITY,
    CONSTRAINT reference_index_check CHECK (draft = (from_version_id IS NULL)),
    CONSTRAINT reference_index_check1 CHECK (NOT (draft AND published)),
    CONSTRAINT reference_index_kind_check CHECK (kind IN ('ref', 'asset', 'link', 'richTextLink', 'component')),
    CONSTRAINT reference_index_from_entry_id_fkey FOREIGN KEY (from_entry_id) REFERENCES entries(id),
    CONSTRAINT reference_index_from_version_id_fkey FOREIGN KEY (from_version_id) REFERENCES versions(id),
    CONSTRAINT reference_index_to_entry_id_fkey FOREIGN KEY (to_entry_id) REFERENCES entries(id)
);
CREATE INDEX reference_index_from_draft ON reference_index (from_entry_id, from_locale, from_changeset_id) WHERE draft;
CREATE INDEX reference_index_from_published ON reference_index (from_entry_id) WHERE published;
CREATE INDEX reference_index_from_version ON reference_index (from_version_id) WHERE from_version_id IS NOT NULL;
CREATE INDEX reference_index_to ON reference_index (to_entry_id);
CREATE INDEX reference_index_to_page ON reference_index (to_entry_id, from_entry_id, from_locale COLLATE "C", draft, COALESCE(from_changeset_id, '00000000-0000-0000-0000-000000000000'::uuid), field_path COLLATE "C", id) WHERE published OR draft;
CREATE INDEX reference_index_to_published ON reference_index (to_entry_id) WHERE published;

-- An entry's sort keys in two views, for entries not only in a changeset (created_in null): as the shared drafts have it
-- (shared), and as published (not shared: what a changeset's view reads of an entry the changeset doesn't change). One
-- row per part the entry has in the view: its invariant part always, a variant when it is published (or, as the shared
-- drafts have it, has a shared draft). The invariant part's row stands for the entry (no status or locale filter, and
-- every filter on a type without variants). Derived: refresh_entry_find_keys writes them from entries, parts, drafts,
-- versions and the documents, and the content store calls it for the entries a transaction wrote, at commit
-- (docs/spec/05-storage.md).
--   status             the part's status in the view, as entries.get reports it: draft (not live), published, or (shared
--                      only) changed: live, with a shared draft of it or of the invariant part that changes a field
--   title_key          the title in the part's locale (the invariant part's row: in the entry's default locale) from the
--                      view's document (the shared draft document, else the published one), lower case, at most 200
--                      characters, null when there is none
--   default_title_key  the title in the entry's default locale, on every row (the order for "a status in any locale")
--   edited_at          the entry's last edit in the view: its newest shared draft (shared only) or published version, else
--                      its creation
CREATE TABLE entry_find_keys (
    entry_id uuid NOT NULL,
    shared boolean NOT NULL,
    locale text NOT NULL,
    type text NOT NULL,
    site_id text,
    lifecycle text NOT NULL,
    status text NOT NULL,
    title_key text,
    default_title_key text,
    edited_at timestamptz NOT NULL,
    editor text,
    tree_parent uuid,
    tree_key text COLLATE pg_catalog."C",
    CONSTRAINT entry_find_keys_pkey PRIMARY KEY (entry_id, shared, locale)
);
CREATE INDEX entry_find_keys_any_edited ON entry_find_keys (type, lifecycle, shared, status, edited_at, entry_id) WHERE locale <> '';
CREATE INDEX entry_find_keys_any_title ON entry_find_keys (type, lifecycle, shared, status, default_title_key, entry_id) WHERE locale <> '';
CREATE INDEX entry_find_keys_edited ON entry_find_keys (type, lifecycle, shared, locale, edited_at, entry_id);
CREATE INDEX entry_find_keys_editor ON entry_find_keys (editor, lifecycle, shared, edited_at, entry_id) WHERE editor IS NOT NULL;
CREATE INDEX entry_find_keys_status_edited ON entry_find_keys (type, lifecycle, shared, locale, status, edited_at, entry_id);
CREATE INDEX entry_find_keys_status_title ON entry_find_keys (type, lifecycle, shared, locale, status, title_key, entry_id);
CREATE INDEX entry_find_keys_title ON entry_find_keys (type, lifecycle, shared, locale, title_key, entry_id);
CREATE INDEX entry_find_keys_tree ON entry_find_keys (site_id, tree_parent, tree_key, entry_id) WHERE (tree_parent IS NOT NULL) AND (lifecycle = 'active');

-- =====================================================================================================================
-- Read models and routing
-- Documents as the Query API reads them, the tree and the routes.
-- =====================================================================================================================

-- A document's head (docs/spec/05-storage.md#document-heads): the document with its fields cut to an asset's file and alternative
-- text, which is what titles, URLs, dates, parents and reference stubs are read from. A document is stored compressed and out of
-- line, so reading sys from doc would unpack all of it. The tables of documents generate it, so no writer can leave it behind.
-- Null, not left out, where there is no file or text, as a stub shows them. jsonb_build_object isn't immutable, which a generated column needs.
CREATE FUNCTION document_head(doc jsonb) RETURNS jsonb
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN CASE WHEN jsonb_typeof(doc -> 'fields') = 'object'
        THEN jsonb_set(jsonb_set((doc - 'fields') || '{"fields": {}}'::jsonb,
            '{fields,blob}', coalesce(doc -> 'fields' -> 'blob', 'null'::jsonb)), '{fields,alt}', coalesce(doc -> 'fields' -> 'alt', 'null'::jsonb))
        ELSE doc END;

-- One row per (site, entry, locale) where an entry is live; site_id is null for shared entries.
CREATE TABLE published_documents (
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    type text NOT NULL,
    visibility text NOT NULL DEFAULT 'public',
    doc jsonb NOT NULL,
    ref_ids uuid[] NOT NULL DEFAULT '{}',
    cache_tags text[] NOT NULL DEFAULT '{}',
    schema_hash text NOT NULL,
    published_at timestamptz NOT NULL,
    etag text NOT NULL,
    parent_id uuid,
    sort_key text COLLATE pg_catalog."C",
    head jsonb NOT NULL GENERATED ALWAYS AS (document_head(doc)) STORED,
    CONSTRAINT published_documents_key UNIQUE NULLS NOT DISTINCT (site_id, entry_id, locale),
    CONSTRAINT published_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT published_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX published_documents_listing ON published_documents (site_id, type, locale, published_at DESC, entry_id);
CREATE INDEX published_documents_tree ON published_documents (site_id, locale, parent_id, sort_key, entry_id) INCLUDE (visibility) WHERE sort_key IS NOT NULL;

-- Draft documents: the shape of published documents for one layer (layer_id is a changeset id, or the nil UUID for
-- the shared drafts). Written with every draft write and reprojected when a publish changes the entry. A tombstone
-- marks an unpublish or delete inside a changeset.
CREATE TABLE draft_documents (
    layer_id uuid NOT NULL,
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    tombstone boolean NOT NULL DEFAULT false,
    type text NOT NULL,
    visibility text NOT NULL DEFAULT 'public',
    doc jsonb NOT NULL,
    ref_ids uuid[] NOT NULL DEFAULT '{}',
    cache_tags text[] NOT NULL DEFAULT '{}',
    schema_hash text NOT NULL,
    published_at timestamptz,
    etag text NOT NULL,
    head jsonb NOT NULL GENERATED ALWAYS AS (document_head(doc)) STORED,
    CONSTRAINT draft_documents_key UNIQUE NULLS NOT DISTINCT (layer_id, site_id, entry_id, locale),
    CONSTRAINT draft_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT draft_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX draft_documents_entry ON draft_documents (entry_id);
CREATE INDEX draft_documents_layer_entry ON draft_documents (layer_id, entry_id);
-- Pages drafted under a parent, in any layer: publishing a page that moves or goes live finds the pages drafted under it
-- (their routes in each layer follow its path) without reading every draft document.
CREATE INDEX draft_documents_parent ON draft_documents (((head -> 'sys') ->> 'parent'));

-- The published placement of tree pages. tree_path (ltree) arrives with subtree queries.
CREATE TABLE placements (
    entry_id uuid NOT NULL,
    parent_id uuid,
    sort_key text NOT NULL COLLATE pg_catalog."C",
    site_id text NOT NULL,
    tree_path text NOT NULL COLLATE pg_catalog."C",
    CONSTRAINT placements_pkey PRIMARY KEY (entry_id),
    CONSTRAINT placements_sibling_key UNIQUE NULLS NOT DISTINCT (site_id, parent_id, sort_key) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT placements_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT placements_parent_id_fkey FOREIGN KEY (parent_id) REFERENCES entries(id),
    CONSTRAINT placements_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX placements_tree_path ON placements (tree_path text_pattern_ops);

-- The content types whose pages sit in a site's tree (route tree: true in the manifest), kept by schema apply.
CREATE TABLE tree_types (
    type text NOT NULL,
    CONSTRAINT tree_types_pkey PRIMARY KEY (type)
);

-- How often each site's tree and routes changed in a locale: bumped with every event that carries r:{site}:{locale}
-- (the tag that purges trees and route sets), so a client paging the tree can tell it changed between pages.
CREATE TABLE tree_versions (
    site_id text NOT NULL,
    locale text NOT NULL,
    version bigint NOT NULL,
    CONSTRAINT tree_versions_pkey PRIMARY KEY (site_id, locale)
);

-- Every path a site answers: canonical routes (one per entry and locale), mounts and anchors that place sections
-- of the tree, redirects and fallbacks. The exclusion constraints keep anchored and mounted paths unique at commit.
CREATE TABLE routes (
    id uuid NOT NULL DEFAULT uuidv7(),
    site_id text NOT NULL,
    locale text NOT NULL,
    path text NOT NULL,
    entry_id uuid NOT NULL,
    kind text NOT NULL,
    anchor_route_id uuid,
    anchor_entry_id uuid,
    status integer,
    expires_at timestamptz,
    created_at timestamptz NOT NULL,
    anchor_key text,
    location text,
    source_entry_id uuid,
    CONSTRAINT routes_pkey PRIMARY KEY (id),
    CONSTRAINT routes_anchor_path EXCLUDE USING btree (site_id WITH =, locale WITH =, anchor_key WITH =, path WITH =) WHERE (kind = 'anchor') DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_anchored_path EXCLUDE USING btree (anchor_route_id WITH =, path WITH =) WHERE ((kind = 'canonical') AND (anchor_route_id IS NOT NULL)) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_canonical_path EXCLUDE USING btree (site_id WITH =, locale WITH =, path WITH =) WHERE ((kind = 'canonical') AND (anchor_route_id IS NULL)) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT routes_kind_check CHECK (kind IN ('canonical', 'mount', 'anchor', 'redirect', 'prefixRedirect', 'fallback')),
    CONSTRAINT routes_anchor_entry_id_fkey FOREIGN KEY (anchor_entry_id) REFERENCES entries(id),
    CONSTRAINT routes_anchor_route_id_fkey FOREIGN KEY (anchor_route_id) REFERENCES routes(id),
    CONSTRAINT routes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT routes_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id),
    CONSTRAINT routes_source_entry_id_fkey FOREIGN KEY (source_entry_id) REFERENCES entries(id)
);
CREATE INDEX routes_anchor_entry ON routes (anchor_entry_id) WHERE anchor_entry_id IS NOT NULL;
CREATE INDEX routes_anchor_lookup ON routes (site_id, locale, path) WHERE kind IN ('mount', 'anchor');
CREATE INDEX routes_anchored ON routes (anchor_route_id, path) WHERE anchor_route_id IS NOT NULL;
CREATE INDEX routes_entry ON routes (entry_id);
CREATE INDEX routes_full_path ON routes (site_id, locale, path) WHERE (kind IN ('canonical', 'fallback')) AND (anchor_route_id IS NULL);
CREATE INDEX routes_path_prefix ON routes (site_id, locale, path text_pattern_ops);
CREATE INDEX routes_prefix_redirect ON routes (site_id, locale, path) WHERE kind = 'prefixRedirect';
CREATE INDEX routes_redirect ON routes (site_id, locale, path) WHERE kind = 'redirect';
CREATE INDEX routes_source ON routes (source_entry_id) WHERE source_entry_id IS NOT NULL;
CREATE UNIQUE INDEX routes_anchor ON routes (site_id, locale, anchor_key, anchor_entry_id) WHERE kind = 'anchor';
CREATE UNIQUE INDEX routes_canonical_entry ON routes (site_id, locale, entry_id) WHERE kind = 'canonical';
CREATE UNIQUE INDEX routes_mount ON routes (site_id, locale, anchor_key) WHERE kind = 'mount';

-- Draft routes per layer, written with the layer's draft documents. Not unique: drafts may collide until a publish
-- validates them.
CREATE TABLE draft_routes (
    layer_id uuid NOT NULL,
    site_id text NOT NULL,
    locale text NOT NULL,
    path text NOT NULL,
    entry_id uuid NOT NULL,
    kind text NOT NULL,
    created_at timestamptz NOT NULL,
    anchor_key text,
    anchor_entry_id uuid,
    derived_from uuid,
    CONSTRAINT draft_routes_kind_check CHECK (kind IN ('canonical', 'mount', 'anchor', 'redirect', 'prefixRedirect', 'fallback')),
    CONSTRAINT draft_routes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT draft_routes_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX draft_routes_derived ON draft_routes (layer_id, derived_from) WHERE derived_from IS NOT NULL;
CREATE INDEX draft_routes_entry ON draft_routes (entry_id);
CREATE INDEX draft_routes_path ON draft_routes (layer_id, site_id, locale, path);
-- A layer's own mounts: a row or two among the routes it derives for every page below what it moves. Each page projected again
-- in the layer asks for them, which read all of the layer's routes each time.
CREATE INDEX draft_routes_mount ON draft_routes (layer_id, site_id, locale, anchor_key) WHERE kind = 'mount';

-- =====================================================================================================================
-- Changesets
-- Structural changes, authors and reviews of a changeset.
-- =====================================================================================================================

-- A changeset: forked drafts (in drafts, keyed by changeset_id) and structural changes (in changes), published
-- atomically, now or at publish_at. version is the row version for optimistic concurrency; content_hash is the hash of
-- exactly what would publish, as last computed (at schedule and publish). owner_key identifies an agent's per-client
-- changeset (actor id and client), of which each actor and client has at most one open.
CREATE TABLE changesets (
    id uuid NOT NULL,
    title text NOT NULL,
    description text,
    kind text NOT NULL,
    owner jsonb NOT NULL,
    owner_key text,
    state text NOT NULL,
    publish_at timestamptz,
    scheduled_by jsonb,
    content_hash text,
    failure jsonb,
    version bigint NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    published_at timestamptz,
    attempts integer NOT NULL DEFAULT 0,
    retry_at timestamptz,
    CONSTRAINT changesets_pkey PRIMARY KEY (id),
    CONSTRAINT changesets_check CHECK ((state <> 'scheduled') OR ((publish_at IS NOT NULL) AND (scheduled_by IS NOT NULL))),
    CONSTRAINT changesets_kind_check CHECK (kind IN ('named', 'agent', 'migration', 'sync')),
    CONSTRAINT changesets_state_check CHECK (state IN ('open', 'in_review', 'approved', 'scheduled', 'publishing', 'published', 'failed', 'abandoned'))
);
CREATE INDEX changesets_agent_owner ON changesets (owner_key) WHERE kind = 'agent';
CREATE INDEX changesets_listing ON changesets (updated_at DESC, id);
CREATE INDEX changesets_scheduled ON changesets (publish_at, id) WHERE state = 'scheduled';
CREATE UNIQUE INDEX changesets_agent_open ON changesets (owner_key) WHERE (kind = 'agent') AND (state IN ('open', 'in_review', 'approved'));

-- Structural changes in a changeset. locale is null for a change to the whole entry.
CREATE TABLE changes (
    changeset_id uuid NOT NULL,
    entry_id uuid NOT NULL,
    locale text,
    kind text NOT NULL,
    payload jsonb NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL,
    created_by jsonb NOT NULL,
    CONSTRAINT changes_key UNIQUE NULLS NOT DISTINCT (changeset_id, entry_id, kind, locale),
    CONSTRAINT changes_kind_check CHECK (kind IN ('create', 'move', 'unpublish', 'delete', 'restore', 'visibility')),
    CONSTRAINT changes_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id),
    CONSTRAINT changes_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id)
);
CREATE INDEX changes_entry ON changes (entry_id);

-- Everyone who wrote to a changeset (its drafts or structural changes): an agent's writes count for its user, whose id
-- the agent acts with. agent is true once any of their writes came through an agent client. clients are those they wrote through
-- (changesets.list's authorClient; the admin assistant's is aronia-assistant).
CREATE TABLE changeset_authors (
    changeset_id uuid NOT NULL,
    actor_kind text NOT NULL,
    actor_id text NOT NULL,
    agent boolean NOT NULL DEFAULT false,
    first_at timestamptz NOT NULL,
    clients text[] NOT NULL DEFAULT '{}',
    CONSTRAINT changeset_authors_pkey PRIMARY KEY (changeset_id, actor_kind, actor_id),
    CONSTRAINT changeset_authors_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE
);

-- The review history of a changeset. An approval is a person's, bound to content_hash (what publishing would apply
-- when they approved): it counts while that is still the changeset's hash, no rejection came after it, and the approver
-- can still approve (checked again when it is used). actor is the full actor for approvals (re-checked), else who did it.
CREATE TABLE changeset_reviews (
    id uuid NOT NULL,
    seq bigint GENERATED ALWAYS AS IDENTITY,
    changeset_id uuid NOT NULL,
    kind text NOT NULL,
    content_hash text NOT NULL,
    actor jsonb NOT NULL,
    method text,
    comment text,
    at timestamptz NOT NULL,
    voided_at timestamptz,
    CONSTRAINT changeset_reviews_pkey PRIMARY KEY (id),
    CONSTRAINT changeset_reviews_kind_check CHECK (kind IN ('requested', 'approved', 'rejected', 'dropped')),
    CONSTRAINT changeset_reviews_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE
);
CREATE INDEX changeset_reviews_approval_token ON changeset_reviews (((actor ->> 'tokenId'))) WHERE (kind = 'approved') AND (voided_at IS NULL);
CREATE INDEX changeset_reviews_changeset ON changeset_reviews (changeset_id, seq);

-- Version overlays (M24-B, ADR 0037): a published changeset's entries at the versions of one side (before or after), stored once
-- per (changeset, side, site, schema hash) under a layer id derived from that key, and read through these indexes as a layer's
-- rows are. Derived from versions and today's routes and places: removing one loses nothing, a new preview token builds it again.
CREATE TABLE version_overlays (
    layer_id uuid NOT NULL,
    changeset_id uuid NOT NULL,
    side text NOT NULL,
    site_id text NOT NULL,
    schema_hash text NOT NULL,
    built_at timestamptz NOT NULL,
    last_used_at timestamptz NOT NULL,
    CONSTRAINT version_overlays_pkey PRIMARY KEY (layer_id),
    CONSTRAINT version_overlays_side_check CHECK (side IN ('before', 'after')),
    CONSTRAINT version_overlays_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE,
    CONSTRAINT version_overlays_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id) ON DELETE CASCADE
);
CREATE INDEX version_overlays_changeset ON version_overlays (changeset_id);

-- An overlay's documents, shaped as draft_documents are; sort_key is a tree page's place (its published key, or its drafted
-- place's when the changeset took it down and it has no placement).
CREATE TABLE overlay_documents (
    layer_id uuid NOT NULL,
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    tombstone boolean NOT NULL DEFAULT false,
    type text NOT NULL,
    visibility text NOT NULL DEFAULT 'public',
    doc jsonb NOT NULL,
    published_at timestamptz,
    sort_key text,
    head jsonb NOT NULL GENERATED ALWAYS AS (document_head(doc)) STORED,
    CONSTRAINT overlay_documents_key UNIQUE NULLS NOT DISTINCT (layer_id, entry_id, locale, site_id),
    CONSTRAINT overlay_documents_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE
);

-- An overlay's canonical routes, full paths; a null path covers its key (the page has no path on that side).
CREATE TABLE overlay_routes (
    layer_id uuid NOT NULL,
    site_id text NOT NULL,
    locale text NOT NULL,
    entry_id uuid NOT NULL,
    path text,
    anchor_key text,
    anchor_entry_id uuid,
    anchor_path text,
    CONSTRAINT overlay_routes_pkey PRIMARY KEY (layer_id, entry_id, site_id, locale),
    CONSTRAINT overlay_routes_layer_id_fkey FOREIGN KEY (layer_id) REFERENCES version_overlays(layer_id) ON DELETE CASCADE
);
CREATE INDEX overlay_routes_path ON overlay_routes (layer_id, site_id, locale, path);

-- =====================================================================================================================
-- Search
-- Full-text documents, published and per draft layer.
-- =====================================================================================================================

-- The full-text search documents: one per published document (site, entry, locale; shared entries with site_id null),
-- built by the search indexer (an event consumer in the worker role) from the published documents.
-- words are the document's words as written, beside its stems (tsv): the same fields at the same weights in the simple configuration
-- (no stemming, no stop words), which the last word of a prefix search is matched against as a prefix ("usin" finds "using", which
-- tsv has as "use").
-- snippet_text is the text its snippets are excerpted from (docs/spec/10-platform.md#search): building it from the stored document
-- would walk all of its rich text for every hit. snippet_outline says which heading each part of the text is under, snippet_tags what
-- the locale's text-search parser reads as tags in it, and snippet_words its words as written, which a word being typed may begin
-- (words has the whole document's, and a word split by formatting in pieces). They are used only with the document they were made from
-- (snippet_etag, its etag) and by the searchable fields they were made by (snippet_fields); otherwise a snippet is made from the document.
CREATE TABLE search_documents (
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    type text NOT NULL,
    visibility text NOT NULL DEFAULT 'public',
    tsv tsvector NOT NULL,
    indexed_at timestamptz NOT NULL,
    words tsvector,
    snippet_text text,
    snippet_outline text,
    snippet_tags text[],
    snippet_words tsvector,
    snippet_etag text,
    snippet_fields text,
    CONSTRAINT search_documents_key UNIQUE NULLS NOT DISTINCT (site_id, entry_id, locale),
    CONSTRAINT search_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id),
    CONSTRAINT search_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX search_documents_entry ON search_documents (entry_id);
CREATE INDEX search_documents_tsv ON search_documents USING gin (tsv);
CREATE INDEX search_documents_words ON search_documents USING gin (words);
-- A search document without words makes the indexer rebuild them all; this keeps the check at the start of each pass cheap.
CREATE INDEX search_documents_wordless ON search_documents (entry_id) WHERE words IS NULL;

-- LZ4 unpacks several times faster than pglz. A server can be built without it.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_settings WHERE name = 'default_toast_compression' AND 'lz4' = ANY (enumvals)) THEN
        ALTER TABLE published_documents ALTER COLUMN doc SET COMPRESSION lz4;
        ALTER TABLE draft_documents ALTER COLUMN doc SET COMPRESSION lz4;
        ALTER TABLE overlay_documents ALTER COLUMN doc SET COMPRESSION lz4;
        ALTER TABLE search_documents ALTER COLUMN snippet_text SET COMPRESSION lz4, ALTER COLUMN snippet_words SET COMPRESSION lz4;
    END IF;
END $$;

-- The search documents of draft documents (a layer's: the shared drafts' under the nil UUID, a changeset's under its id),
-- built by the search indexer beside search_documents, from the draft documents of the entries the events name
-- (tombstones have none). entries.search reads them for the drafted documents of its layer and search_documents for the rest.
CREATE TABLE draft_search_documents (
    layer_id uuid NOT NULL,
    site_id text,
    entry_id uuid NOT NULL,
    locale text NOT NULL,
    type text NOT NULL,
    tsv tsvector NOT NULL,
    indexed_at timestamptz NOT NULL,
    CONSTRAINT draft_search_documents_key UNIQUE NULLS NOT DISTINCT (layer_id, site_id, entry_id, locale),
    CONSTRAINT draft_search_documents_entry_id_fkey FOREIGN KEY (entry_id) REFERENCES entries(id) ON DELETE CASCADE,
    CONSTRAINT draft_search_documents_site_id_fkey FOREIGN KEY (site_id) REFERENCES sites(id)
);
CREATE INDEX draft_search_documents_entry ON draft_search_documents (entry_id);
CREATE INDEX draft_search_documents_layer ON draft_search_documents (layer_id);
CREATE INDEX draft_search_documents_tsv ON draft_search_documents USING gin (tsv);

-- =====================================================================================================================
-- Blobs and media
-- Stored files and their transforms.
-- =====================================================================================================================

-- Content-addressed files. An asset entry's file field names a blob by its SHA-256; the blob store holds the bytes under
-- storage_key. A blob no version, draft or change references is removed by the blobs.collect job after a grace period, which starts
-- over when the same bytes are uploaded again (last_uploaded_at, null for a blob uploaded once).
CREATE TABLE blobs (
    sha256 text NOT NULL,
    size bigint NOT NULL,
    media_type text NOT NULL,
    storage_key text NOT NULL,
    width integer,
    height integer,
    duration double precision,
    metadata jsonb NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL,
    created_by jsonb,
    last_uploaded_at timestamptz,
    CONSTRAINT blobs_pkey PRIMARY KEY (sha256),
    CONSTRAINT blobs_sha256_check CHECK (sha256 ~ '^[0-9a-f]{64}$')
);
CREATE INDEX blobs_created ON blobs (created_at);
CREATE INDEX blobs_source ON blobs (((metadata ->> 'sourceSha256'))) WHERE metadata ? 'sourceSha256';

-- Files in the blob store whose row is gone (docs/spec/10-platform.md#media): a job that removes a blob or a cached transform
-- records their storage keys here in the transaction that removes the rows, deletes the files after it, and then forgets
-- them. What a run leaves behind, the next one finishes.
-- An upload's file is put before its transaction writes, and its key is recorded here first, pending, so a write that fails or a
-- host that stops leaves a file the collector can remove. A pending row waits for its upload to finish (or its grace to pass).
CREATE TABLE removed_files (
    storage_key text NOT NULL,
    blob_sha256 text NOT NULL,
    removed_at timestamptz NOT NULL,
    pending boolean NOT NULL DEFAULT false,
    CONSTRAINT removed_files_pkey PRIMARY KEY (storage_key)
);

-- Derived images, keyed by the blob and a hash of the canonical transform; cleaned up by last use.
CREATE TABLE transform_cache (
    blob_sha256 text NOT NULL,
    params_hash text NOT NULL,
    params text NOT NULL,
    storage_key text NOT NULL,
    media_type text NOT NULL,
    size bigint NOT NULL,
    created_at timestamptz NOT NULL,
    last_used_at timestamptz NOT NULL,
    pregenerated boolean NOT NULL DEFAULT false,
    CONSTRAINT transform_cache_pkey PRIMARY KEY (blob_sha256, params_hash),
    CONSTRAINT transform_cache_blob_sha256_fkey FOREIGN KEY (blob_sha256) REFERENCES blobs(sha256) ON DELETE CASCADE
);
CREATE INDEX transform_cache_used ON transform_cache (last_used_at);

-- AVIF renders waiting to be generated in the background (M10-A, docs/spec/10-platform.md#media): a request for AVIF when
-- the AVIF budget is full gets WebP and queues its render here; the transforms.avif job renders what is queued (and each
-- AVIF preset of every published image). One row per render, keyed as the transform cache is.
CREATE TABLE transform_queue (
    blob_sha256 text NOT NULL,
    params_hash text NOT NULL,
    params text NOT NULL,
    request jsonb NOT NULL,
    queued_at timestamptz NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    preset boolean NOT NULL DEFAULT false,
    CONSTRAINT transform_queue_pkey PRIMARY KEY (blob_sha256, params_hash)
);
CREATE INDEX transform_queue_order ON transform_queue (preset, queued_at);

-- =====================================================================================================================
-- Identity, OAuth and tokens
-- Users, their sign-ins and sessions, OAuth clients and connections, API tokens.
-- =====================================================================================================================

-- A user: the id is what Aronia:Access:Grants is keyed by (the provider's email, or its subject without one).
CREATE TABLE users (
    id text NOT NULL,
    email text,
    name text,
    created_at timestamptz NOT NULL,
    last_sign_in_at timestamptz,
    invited_at timestamptz,
    invited_by jsonb,
    disabled_at timestamptz,
    language text,
    CONSTRAINT users_pkey PRIMARY KEY (id)
);

-- An upstream identity (issuer and subject) signs in as one user, even when its email changes later.
CREATE TABLE user_logins (
    provider text NOT NULL,
    subject text NOT NULL,
    user_id text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT user_logins_pkey PRIMARY KEY (provider, subject),
    CONSTRAINT user_logins_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX user_logins_user ON user_logins (user_id);

-- A user's password (where Aronia:Identity:Passwords allows them), hashed by ASP.NET Core Identity's password hasher,
-- and the lockout after failed attempts.
CREATE TABLE user_secrets (
    user_id text NOT NULL,
    password_hash text,
    failed_attempts integer NOT NULL DEFAULT 0,
    locked_until timestamptz,
    updated_at timestamptz NOT NULL,
    CONSTRAINT user_secrets_pkey PRIMARY KEY (user_id),
    CONSTRAINT user_secrets_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);

-- WebAuthn credentials (passkeys): what ASP.NET Core Identity's UserPasskeyInfo holds, by the credential id.
CREATE TABLE passkeys (
    credential_id bytea NOT NULL,
    user_id text NOT NULL,
    name text,
    public_key bytea NOT NULL,
    sign_count bigint NOT NULL,
    transports text[] NOT NULL DEFAULT '{}',
    user_verified boolean NOT NULL,
    backup_eligible boolean NOT NULL,
    backed_up boolean NOT NULL,
    attestation_object bytea NOT NULL,
    client_data_json bytea NOT NULL,
    created_at timestamptz NOT NULL,
    last_used_at timestamptz,
    CONSTRAINT passkeys_pkey PRIMARY KEY (credential_id),
    CONSTRAINT passkeys_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX passkeys_user ON passkeys (user_id);

-- A sign-in on the host's own pages (the sign-in, invitation and recovery pages): how and when the person signed in, so
-- a later step can ask for a recent one. Its cookie holds a secret; only the hash is stored.
CREATE TABLE user_sessions (
    id uuid NOT NULL,
    user_id text NOT NULL,
    secret_hash bytea NOT NULL,
    method text NOT NULL,
    authenticated_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    stepped_up_at timestamptz,
    step_up_method text,
    ceremony text,
    CONSTRAINT user_sessions_pkey PRIMARY KEY (id),
    CONSTRAINT user_sessions_secret_hash_key UNIQUE (secret_hash),
    CONSTRAINT user_sessions_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX user_sessions_expires ON user_sessions (expires_at);
CREATE INDEX user_sessions_user ON user_sessions (user_id);

-- Invitation and recovery links, by the SHA-256 of their secret: expiring, used once.
CREATE TABLE user_links (
    token_hash bytea NOT NULL,
    kind text NOT NULL,
    user_id text NOT NULL,
    email text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    used_at timestamptz,
    created_by jsonb,
    local_developer boolean NOT NULL DEFAULT false,
    CONSTRAINT user_links_pkey PRIMARY KEY (token_hash),
    CONSTRAINT user_links_kind_check CHECK (kind IN ('invitation', 'recovery')),
    CONSTRAINT user_links_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX user_links_expires ON user_links (expires_at);
CREATE INDEX user_links_user ON user_links (user_id);

-- A browser on an invitation or recovery page: bound to it by a cookie (the hash of its secret), with the CSRF value
-- its forms post back and the passkey ceremony's state between the options and the answer. Short-lived.
CREATE TABLE user_flows (
    id uuid NOT NULL,
    kind text NOT NULL,
    binding_hash bytea NOT NULL,
    link_hash bytea NOT NULL,
    csrf text NOT NULL,
    ceremony text,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT user_flows_pkey PRIMARY KEY (id)
);
CREATE INDEX user_flows_expires ON user_flows (expires_at);

-- base_url: where the request came in (the issuer), which the link in the email points at.
-- Beside them, the account emails an administrator queued (invitations and recovery links; kind): the users.recovery job takes the
-- oldest, makes its link when it has one, and sends it after commit.
CREATE TABLE recovery_requests (
    id uuid NOT NULL,
    email text NOT NULL,
    base_url text NOT NULL,
    requested_at timestamptz NOT NULL,
    kind text NOT NULL DEFAULT 'recovery',
    user_id text,
    name text,
    language text,
    expires_at timestamptz,
    actor_name text,
    created_by jsonb,
    local_developer boolean NOT NULL DEFAULT false,
    CONSTRAINT recovery_requests_pkey PRIMARY KEY (id)
);
CREATE INDEX recovery_requests_email ON recovery_requests (email);
CREATE INDEX recovery_requests_requested ON recovery_requests (requested_at, id);
CREATE INDEX recovery_requests_user_kind ON recovery_requests (user_id, kind);

-- Roles granted to users in storage: by hand (source 'assigned': users.invite, users.setRoles) or from an identity
-- provider's claims at each sign-in through it (source 'provider:{name}'). Aronia:Access:Grants still adds its own.
-- A grant may be limited (docs/spec/09-security.md#grant-limits-m21, ADR 0033) to a site, a subtree (a page, by id), content types,
-- locales and the holder's own entries; every limit set applies, and grants add up. The same role can be granted twice from one
-- source with different limits: limits_key is a stable text of the limits ('' for none), part of the key.
CREATE TABLE grants (
    user_id text NOT NULL,
    role text NOT NULL,
    source text NOT NULL,
    created_at timestamptz NOT NULL,
    granted_by jsonb,
    local_developer boolean NOT NULL DEFAULT false,
    site text,
    subtree uuid,
    types text[],
    locales text[],
    own_only boolean NOT NULL DEFAULT false,
    limits_key text NOT NULL DEFAULT '',
    CONSTRAINT grants_pkey PRIMARY KEY (user_id, role, source, limits_key),
    CONSTRAINT grants_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);

-- kind 'dynamic': metadata holds what the client registered (redirect_uris, client_uri, logo_uri, scope); expires_at is a
-- day after registration until a connection is made, then the end of its longest connection (retention removes it after).
-- kind 'service': secret_hash is the SHA-256 of its secret (shown once), roles and scopes bound its tokens.
CREATE TABLE clients (
    id text NOT NULL,
    kind text NOT NULL,
    name text NOT NULL,
    metadata jsonb NOT NULL DEFAULT '{}',
    secret_hash bytea,
    secret_display text,
    roles text[] NOT NULL DEFAULT '{}',
    scopes text[] NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL,
    created_by jsonb,
    secret_rotated_at timestamptz,
    last_used_at timestamptz,
    expires_at timestamptz,
    registered_from text,
    CONSTRAINT clients_pkey PRIMARY KEY (id),
    CONSTRAINT clients_kind_check CHECK (kind IN ('dynamic', 'service'))
);
CREATE INDEX clients_expires ON clients (expires_at) WHERE expires_at IS NOT NULL;
CREATE INDEX clients_kind ON clients (kind, created_at);
CREATE INDEX clients_unused_from ON clients (registered_from, created_at) WHERE (kind = 'dynamic') AND (last_used_at IS NULL);

-- Client ID Metadata Documents, as fetched (client_id is the document's HTTPS URL), until they expire.
CREATE TABLE client_metadata_cache (
    client_id text NOT NULL,
    document jsonb NOT NULL,
    fetched_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT client_metadata_cache_pkey PRIMARY KEY (client_id)
);

-- A user's consent to a client for scopes on one resource: the connection its tokens hang from. Revoking it revokes
-- every access and refresh token issued under it.
CREATE TABLE authorizations (
    id uuid NOT NULL,
    user_id text NOT NULL,
    client_id text NOT NULL,
    client_name text NOT NULL,
    scopes text[] NOT NULL,
    audience text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    issuer text,
    first_party boolean NOT NULL DEFAULT false,
    CONSTRAINT authorizations_pkey PRIMARY KEY (id),
    CONSTRAINT authorizations_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX authorizations_client ON authorizations (client_id, user_id, created_at);
CREATE INDEX authorizations_user ON authorizations (user_id, created_at);

-- An authorization request between /oauth/authorize and the consent page: bound to the browser that started it (a hash of
-- its cookie), the user once they signed in, and a CSRF value the consent form must post back. Short-lived.
CREATE TABLE authorization_requests (
    id uuid NOT NULL,
    binding_hash bytea NOT NULL,
    request jsonb NOT NULL,
    user_id text,
    csrf text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    ceremony text,
    CONSTRAINT authorization_requests_pkey PRIMARY KEY (id),
    CONSTRAINT authorization_requests_user_id_fkey FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX authorization_requests_expires ON authorization_requests (expires_at);

-- Authorization codes and refresh tokens, by the SHA-256 of their secret. Each is used once: a code or refresh token
-- presented again after use revokes its authorization (reuse detection).
CREATE TABLE oauth_grants (
    token_hash bytea NOT NULL,
    kind text NOT NULL,
    authorization_id uuid,
    details jsonb NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    used_at timestamptz,
    user_code_hash bytea,
    CONSTRAINT oauth_grants_pkey PRIMARY KEY (token_hash),
    CONSTRAINT oauth_grants_kind_check CHECK (kind IN ('code', 'refresh', 'device')),
    CONSTRAINT oauth_grants_authorization_id_fkey FOREIGN KEY (authorization_id) REFERENCES authorizations(id) ON DELETE CASCADE
);
CREATE INDEX oauth_grants_authorization ON oauth_grants (authorization_id);
CREATE INDEX oauth_grants_expires ON oauth_grants (expires_at);
CREATE UNIQUE INDEX oauth_grants_user_code ON oauth_grants (user_code_hash) WHERE user_code_hash IS NOT NULL;

-- Personal access tokens, service tokens, and the Query API's read and preview tokens. Only a SHA-256 hash of the
-- secret is stored; the typed prefix and the first characters stay readable for lists and secret scanners.
CREATE TABLE api_tokens (
    id uuid NOT NULL,
    kind text NOT NULL,
    token_hash bytea NOT NULL,
    display text NOT NULL,
    name text NOT NULL,
    user_id text,
    client text,
    agent boolean NOT NULL DEFAULT false,
    scopes text[] NOT NULL DEFAULT '{}',
    roles text[] NOT NULL DEFAULT '{}',
    site_id text,
    details jsonb NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL,
    created_by jsonb NOT NULL,
    expires_at timestamptz,
    last_used_at timestamptz,
    revoked_at timestamptz,
    CONSTRAINT api_tokens_pkey PRIMARY KEY (id),
    CONSTRAINT api_tokens_kind_check CHECK (kind IN ('personal', 'service', 'read', 'preview', 'oauth')),
    CONSTRAINT api_tokens_token_hash_key UNIQUE (token_hash)
);
CREATE INDEX api_tokens_authorization ON api_tokens (((details ->> 'authorization'))) WHERE details ? 'authorization';
CREATE INDEX api_tokens_client ON api_tokens (((details ->> 'clientId'))) WHERE (kind = 'oauth') AND (user_id IS NULL);
CREATE INDEX api_tokens_parent ON api_tokens (((details ->> 'parent'))) WHERE details ? 'parent';
CREATE INDEX api_tokens_session ON api_tokens (((details ->> 'session'))) WHERE kind = 'oauth';
CREATE INDEX api_tokens_user ON api_tokens (user_id, created_at);
-- Who made a token: revoking a person's access finds the service and read tokens they made (a user's id, or a service token's
-- "service:{token id}"), then their descendants through api_tokens_parent.
CREATE INDEX api_tokens_creator ON api_tokens (((created_by ->> 'id')));

-- Confirm tokens from dry runs: bound to the actor, the operation, its input and the state the dry run read. Single
-- use: the real call claims the token with one UPDATE ... WHERE used_at IS NULL, and keeps its result for repeats.
CREATE TABLE confirm_tokens (
    token_hash bytea NOT NULL,
    actor text NOT NULL,
    operation text NOT NULL,
    input_hash text NOT NULL,
    state_hash text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    used_at timestamptz,
    result jsonb,
    CONSTRAINT confirm_tokens_pkey PRIMARY KEY (token_hash)
);

-- Throttles for the email and password flows (per address, per IP): one row per attempt, counted over a window.
CREATE TABLE throttle_hits (
    key text NOT NULL,
    at timestamptz NOT NULL
);
CREATE INDEX throttle_hits_key ON throttle_hits (key, at);

-- The ASP.NET Core Data Protection key ring. Every replica
-- reads and writes the same keys, so cookies a host protects (OIDC correlation and nonce, the external sign-in cookie)
-- stay valid across restarts and replicas. `name` is the key element's friendly name; `xml` the element as Data
-- Protection writes it. Rows are only inserted; expired keys stay (Data Protection ignores them), as with any key ring.
CREATE TABLE data_protection_keys (
    name text NOT NULL,
    xml text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT data_protection_keys_pkey PRIMARY KEY (name)
);

-- Secrets the system makes for itself, shared by every replica (the Query API's cursor key when none is configured).
CREATE TABLE system_keys (
    name text NOT NULL,
    value bytea NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT system_keys_pkey PRIMARY KEY (name)
);

-- =====================================================================================================================
-- Operations
-- What the operation executor keeps: idempotency, runs and trusted GraphQL documents.
-- =====================================================================================================================

-- Idempotency keys: (actor, key) to the stored result of the first request, for 24 hours.
CREATE TABLE idempotency_keys (
    actor text NOT NULL,
    key text NOT NULL,
    operation text NOT NULL,
    request_hash text NOT NULL,
    result jsonb NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT idempotency_keys_pkey PRIMARY KEY (actor, key)
);
CREATE INDEX idempotency_keys_expiry ON idempotency_keys (expires_at);

-- Runs: long-running operations (plans applied in chunks), resumable from their checkpoint.
CREATE TABLE runs (
    id uuid NOT NULL,
    operation text NOT NULL,
    actor jsonb NOT NULL,
    state text NOT NULL,
    input jsonb NOT NULL,
    checkpoint jsonb NOT NULL DEFAULT '{}',
    progress jsonb NOT NULL DEFAULT '{}',
    result jsonb,
    problem jsonb,
    cancel_requested boolean NOT NULL DEFAULT false,
    attempts integer NOT NULL DEFAULT 0,
    lease_until timestamptz,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    finished_at timestamptz,
    CONSTRAINT runs_pkey PRIMARY KEY (id),
    CONSTRAINT runs_state_check CHECK (state IN ('queued', 'running', 'succeeded', 'failed', 'cancelled'))
);
CREATE INDEX runs_pending ON runs (created_at) WHERE state IN ('queued', 'running');

-- Trusted GraphQL documents (M9-B2, docs/spec/06-api.md#graphql): registered by a front end's deploy (graphql.registerDocuments),
-- run in production by id (GET /api/query/v1/graphql?id=<sha256>). Content-addressed: the id is the lowercase hex SHA-256 of
-- the document's UTF-8 text, so a row never changes. schema_hash is the read schema it was registered against; whether it is
-- valid against the schema served now is checked when it runs and when it is listed, never stored.
CREATE TABLE graphql_documents (
    id text NOT NULL,
    document text NOT NULL,
    operations text[] NOT NULL DEFAULT '{}',
    registered_at timestamptz NOT NULL,
    registered_by jsonb NOT NULL,
    schema_hash text NOT NULL,
    CONSTRAINT graphql_documents_pkey PRIMARY KEY (id),
    CONSTRAINT graphql_documents_id_check CHECK (id ~ '^[0-9a-f]{64}$')
);
CREATE INDEX graphql_documents_registered ON graphql_documents (registered_at DESC, id DESC);

-- =====================================================================================================================
-- Events, jobs and webhooks
-- The event log and its consumers, scheduled jobs and outgoing webhooks.
-- =====================================================================================================================

-- The append-only event log. position is gap-tolerant and assigned before commit, so it doesn't follow commit
-- order; tx_id records the writing transaction so consumers can read up to the oldest in-flight transaction's
-- horizon (pg_snapshot_xmin) and never skip a late commit.
CREATE TABLE events (
    "position" bigint GENERATED ALWAYS AS IDENTITY,
    id uuid NOT NULL,
    type text NOT NULL,
    retention text NOT NULL,
    entry_id uuid,
    changeset_id uuid,
    actor jsonb NOT NULL,
    payload jsonb NOT NULL,
    cache_tags text[] NOT NULL DEFAULT '{}',
    at timestamptz NOT NULL,
    tx_id xid8 NOT NULL DEFAULT pg_current_xact_id(),
    CONSTRAINT events_pkey PRIMARY KEY ("position"),
    CONSTRAINT events_id_key UNIQUE (id),
    CONSTRAINT events_retention_check CHECK (retention IN ('draft', 'audit'))
);
CREATE INDEX events_actor ON events (((actor ->> 'id')));
CREATE INDEX events_entry ON events (entry_id, "position") WHERE entry_id IS NOT NULL;
CREATE INDEX events_payload_from ON events ((((payload -> 'from') ->> 'id'))) WHERE ((payload -> 'from') ->> 'kind') = 'user';
CREATE INDEX events_payload_owner ON events ((((payload -> 'owner') ->> 'id'))) WHERE ((payload -> 'owner') ->> 'kind') = 'user';
CREATE INDEX events_tx_position ON events (tx_id, "position");
CREATE INDEX events_user ON events (((payload ->> 'user'))) WHERE payload ? 'user';

-- Each event consumer's cursor. Consumers read events ordered by (tx_id, position), only from transactions older than
-- every transaction still in flight (pg_snapshot_xmin), so a transaction that commits late is never skipped.
CREATE TABLE consumers (
    name text NOT NULL,
    tx_id xid8 NOT NULL DEFAULT '0',
    "position" bigint NOT NULL DEFAULT 0,
    updated_at timestamptz NOT NULL,
    CONSTRAINT consumers_pkey PRIMARY KEY (name)
);

-- Declared jobs: when each runs next. The declaration (schedule, timeout, destructive) lives in code.
CREATE TABLE jobs (
    name text NOT NULL,
    next_run_at timestamptz,
    updated_at timestamptz NOT NULL,
    state jsonb,
    CONSTRAINT jobs_pkey PRIMARY KEY (name)
);

-- Each run of a job: queued by the schedule or by hand, claimed with SKIP LOCKED under a lease that heartbeats extend.
-- input is a run's typed input, and key deduplicates runs queued from code while one with it waits to start.
CREATE TABLE job_runs (
    id uuid NOT NULL DEFAULT uuidv7(),
    job text NOT NULL,
    concurrency_key text NOT NULL,
    trigger text NOT NULL,
    state text NOT NULL,
    actor jsonb,
    attempts integer NOT NULL DEFAULT 0,
    not_before timestamptz NOT NULL,
    lease_until timestamptz,
    started_at timestamptz,
    heartbeat_at timestamptz,
    finished_at timestamptz,
    result jsonb,
    error text,
    created_at timestamptz NOT NULL,
    input jsonb,
    key text,
    CONSTRAINT job_runs_pkey PRIMARY KEY (id),
    CONSTRAINT job_runs_state_check CHECK (state IN ('queued', 'running', 'succeeded', 'failed')),
    CONSTRAINT job_runs_trigger_check CHECK (trigger IN ('schedule', 'manual', 'code'))
);
CREATE INDEX job_runs_job ON job_runs (job, created_at DESC);
CREATE INDEX job_runs_queued ON job_runs (not_before) WHERE state = 'queued';
CREATE INDEX job_runs_running ON job_runs (concurrency_key) WHERE state = 'running';
CREATE UNIQUE INDEX job_runs_waiting_key ON job_runs (job, key) WHERE state = 'queued' AND attempts = 0 AND key IS NOT NULL;

-- An event an event handler failed on: retrying (the handler's cursor waits before it), parked (after the last attempt;
-- the cursor moved on) or replay (a person asked for it to be handled again; the handler's loop takes it first). Its
-- row goes in the transaction that handles the event at last, with the handler's writes.
CREATE TABLE handler_failures (
    handler text NOT NULL,
    event_id uuid NOT NULL,
    tx_id xid8 NOT NULL,
    "position" bigint NOT NULL,
    event_type text NOT NULL,
    state text NOT NULL,
    attempts integer NOT NULL,
    error text NOT NULL,
    first_failed_at timestamptz NOT NULL,
    last_failed_at timestamptz NOT NULL,
    next_attempt_at timestamptz,
    CONSTRAINT handler_failures_pkey PRIMARY KEY (handler, event_id),
    CONSTRAINT handler_failures_state_check CHECK (state IN ('retrying', 'parked', 'replay'))
);
CREATE INDEX handler_failures_state ON handler_failures (handler, state, tx_id, "position");

-- Webhooks: from the Authoring API (source 'api') or configuration (source 'config', kept in step at startup).
-- An events webhook may include the document the event is about (docs/spec/10-platform.md#documents-in-deliveries-m18-b; include =
-- 'document'), filtered by a where in the Query API's JSON form and shaped by a select. It reads documents with the rights of the
-- stored actor who last saved its settings (reader, the whole actor, rechecked at dispatch as scheduled publishes are), or only what
-- the public may read (visibility = 'public'). A delivery that went out without its document because the reader lost the rights
-- leaves the warning the webhook shows until a document is read again.
CREATE TABLE webhooks (
    id uuid NOT NULL DEFAULT uuidv7(),
    name text NOT NULL,
    kind text NOT NULL,
    source text NOT NULL,
    url text NOT NULL,
    events text[] NOT NULL,
    sites text[] NOT NULL DEFAULT '{}',
    types text[] NOT NULL DEFAULT '{}',
    locales text[] NOT NULL DEFAULT '{}',
    headers jsonb NOT NULL DEFAULT '{}',
    secret text NOT NULL,
    enabled boolean NOT NULL DEFAULT true,
    failures integer NOT NULL DEFAULT 0,
    disabled_reason text,
    created_at timestamptz NOT NULL,
    created_by jsonb,
    updated_at timestamptz NOT NULL,
    failing_since timestamptz,
    include text,
    "where" jsonb,
    "select" text,
    reader jsonb,
    document_warning text,
    document_warning_at timestamptz,
    visibility text,
    CONSTRAINT webhooks_pkey PRIMARY KEY (id),
    CONSTRAINT webhooks_kind_check CHECK (kind IN ('events', 'revalidate')),
    CONSTRAINT webhooks_name_key UNIQUE (name),
    CONSTRAINT webhooks_source_check CHECK (source IN ('api', 'config')),
    CONSTRAINT webhooks_include_check CHECK (include IS NULL OR include = 'document'),
    CONSTRAINT webhooks_visibility_check CHECK (visibility IS NULL OR visibility = 'public')
);

-- One delivery of one message to one webhook, with its attempts' outcome. Kept for 30 days.
-- reader is whose rights read the document it carries (the reader's key: kind, id and token; the system's for a webhook from
-- configuration; null when it carries no document). A webhook whose reader changes withholds the documents its undelivered deliveries
-- hold, a redelivery does the same, and the sender withholds a document read with other rights than the webhook's reader's when it
-- sends, so a document read with one person's rights never goes to a URL someone else chose.
CREATE TABLE webhook_deliveries (
    id uuid NOT NULL DEFAULT uuidv7(),
    webhook_id uuid NOT NULL,
    message_id text NOT NULL,
    event_id uuid,
    type text NOT NULL,
    payload jsonb NOT NULL,
    state text NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NOT NULL,
    lease_until timestamptz,
    last_status integer,
    last_response text,
    last_error text,
    created_at timestamptz NOT NULL,
    delivered_at timestamptz,
    reader text,
    CONSTRAINT webhook_deliveries_pkey PRIMARY KEY (id),
    CONSTRAINT webhook_deliveries_state_check CHECK (state IN ('pending', 'sending', 'succeeded', 'dead')),
    CONSTRAINT webhook_deliveries_webhook_id_fkey FOREIGN KEY (webhook_id) REFERENCES webhooks(id) ON DELETE CASCADE
);
CREATE INDEX webhook_deliveries_created ON webhook_deliveries (created_at);
CREATE INDEX webhook_deliveries_due ON webhook_deliveries (next_attempt_at) WHERE state IN ('pending', 'sending');
CREATE INDEX webhook_deliveries_webhook ON webhook_deliveries (webhook_id, created_at DESC);
CREATE UNIQUE INDEX webhook_deliveries_message ON webhook_deliveries (webhook_id, message_id);

-- =====================================================================================================================
-- Environments and sync
-- The environment stamp and the sync state against other environments.
-- =====================================================================================================================

-- The environment a database belongs to (M10-B, docs/spec/11-dx-testing.md#environment-sync): one row, stamped by the
-- first host that starts against the database with its configured name and kind, and an id of its own. A host whose
-- configuration names another environment (a pg_dump of production restored on a laptop) starts in restored mode: jobs,
-- webhooks and outbound integrations stay off until environment.adopt stamps the database as this environment's.
CREATE TABLE environment (
    id integer NOT NULL,
    environment_id uuid NOT NULL,
    name text NOT NULL,
    kind text NOT NULL,
    created_at timestamptz NOT NULL,
    adopted_at timestamptz,
    adopted_by jsonb,
    adopted_from jsonb,
    CONSTRAINT environment_pkey PRIMARY KEY (id),
    CONSTRAINT environment_id_check CHECK (id = 1)
);

-- Environment sync (M10-B, docs/spec/11-dx-testing.md#environment-sync): the target keeps, per source, the cursor in the
-- source's change feed it has applied, the source environment it read it from, and the sync changeset still being
-- written or waiting to be published; and, per entry, the hash of the published state the last sync left, so the
-- three-way check can tell an entry the target changed since (and whether the last sync left it as a conflict, so a
-- pull with theirs reads it again).
CREATE TABLE sync_sources (
    name text NOT NULL,
    direction text NOT NULL,
    source_id uuid,
    source_name text,
    source_kind text,
    cursor text,
    pending_changeset uuid,
    caught_up boolean NOT NULL DEFAULT false,
    last_synced_at timestamptz,
    last_published_at timestamptz,
    updated_at timestamptz NOT NULL,
    CONSTRAINT sync_sources_pkey PRIMARY KEY (name),
    CONSTRAINT sync_sources_direction_check CHECK (direction IN ('pull', 'push'))
);

-- Per source and entry, the hash of the published state the last sync left (see sync_sources).
CREATE TABLE sync_entries (
    source text NOT NULL,
    entry_id uuid NOT NULL,
    hash text NOT NULL,
    conflict boolean NOT NULL DEFAULT false,
    synced_at timestamptz NOT NULL,
    CONSTRAINT sync_entries_pkey PRIMARY KEY (source, entry_id),
    CONSTRAINT sync_entries_source_fkey FOREIGN KEY (source) REFERENCES sync_sources(name) ON DELETE CASCADE
);

-- Sync (M10-C1): when a sync changeset goes to review, the target records the hash each of its entries will
-- have once it publishes. A person publishes it later, outside sync; the next sync takes these as the entries' bases, so
-- an edit made here after that publish is a change here (a conflict), not the base.
CREATE TABLE sync_pending_bases (
    source text NOT NULL,
    changeset_id uuid NOT NULL,
    entry_id uuid NOT NULL,
    hash text NOT NULL,
    CONSTRAINT sync_pending_bases_pkey PRIMARY KEY (source, changeset_id, entry_id),
    CONSTRAINT sync_pending_bases_source_fkey FOREIGN KEY (source) REFERENCES sync_sources(name) ON DELETE CASCADE
);

-- =====================================================================================================================
-- Derived data
-- =====================================================================================================================

-- Sort keys for entries.find, kept in step with the content tables by the store at commit.
-- An entry without a variant in its default locale is listed in the first locale it has, by code (FindEntriesHandler.SummaryLocale).
-- Without JIT: the keys of about 50 entries at once can be estimated above jit_above_cost, and compiling the statement took many times
-- as long as running it (#452). CREATE OR REPLACE FUNCTION drops the setting: a later version of the function sets it again.
CREATE FUNCTION refresh_entry_find_keys(ids uuid[], types text[]) RETURNS void
    LANGUAGE sql
    VOLATILE SET search_path FROM CURRENT SET jit = off
    AS $$
    DELETE FROM entry_find_keys WHERE entry_id = ANY (ids) OR type = ANY (types);
    INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor, tree_parent, tree_key)
    SELECT e.id, v.shared, p.locale, e.type, e.site_id, e.lifecycle,
           CASE WHEN inv.published_version_id IS NULL OR (p.locale <> '' AND p.published_version_id IS NULL) THEN 'draft'
                WHEN v.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale IN (p.locale, '') AND d.changeset_id IS NULL
                                          AND cardinality(d.changed_fields) > 0) THEN 'changed'
                ELSE 'published' END,
           CASE WHEN p.locale = '' OR p.locale = dl.locale THEN dt.key ELSE pt.key END,
           dt.key,
           coalesce(le.at, e.created_at),
           coalesce(CASE WHEN v.shared THEN sd.by END, (SELECT pv.actor ->> 'id' FROM versions pv WHERE pv.id = p.published_version_id)),
           CASE WHEN tp.tree THEN coalesce(dp.parent_id, '00000000-0000-0000-0000-000000000000') END,
           CASE WHEN tp.tree THEN dp.sort_key END
    FROM entries e
    CROSS JOIN (VALUES (true), (false)) AS v(shared)
    JOIN parts inv ON inv.entry_id = e.id AND inv.locale = ''
    JOIN parts p ON p.entry_id = e.id
    LEFT JOIN LATERAL (
        SELECT d.updated_by ->> 'id' AS by FROM drafts d
        WHERE v.shared AND d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL
    ) sd ON true
    CROSS JOIN LATERAL (
        SELECT v.shared AND p.locale = '' AND EXISTS (SELECT 1 FROM tree_types tt WHERE tt.type = e.type)
               AND NOT EXISTS (SELECT 1 FROM placements pl WHERE pl.entry_id = e.id) AS tree
    ) tp
    LEFT JOIN draft_places dp ON tp.tree AND dp.entry_id = e.id
    CROSS JOIN LATERAL (
        SELECT coalesce((SELECT s.default_locale FROM sites s WHERE s.id = e.site_id),
                        (SELECT s.default_locale FROM sites s WHERE s.ordinal IS NOT NULL ORDER BY s.ordinal LIMIT 1)) AS locale
    ) std
    CROSS JOIN LATERAL (
        SELECT coalesce(
            (SELECT lp.locale FROM parts lp
             WHERE lp.entry_id = e.id AND lp.locale <> ''
               AND (lp.published_version_id IS NOT NULL
                    OR ((v.shared OR inv.first_published_at IS NULL)
                        AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = lp.locale AND d.changeset_id IS NULL)))
             ORDER BY lp.locale = std.locale DESC, lp.locale COLLATE "C" LIMIT 1),
            std.locale) AS locale
    ) dl
    CROSS JOIN LATERAL (
        SELECT left(nullif(lower(coalesce(
            (SELECT dd.head -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = dl.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.head -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = dl.locale
             ORDER BY pd.site_id LIMIT 1))), ''), 200) AS key
    ) dt
    LEFT JOIN LATERAL (
        SELECT left(nullif(lower(coalesce(
            (SELECT dd.head -> 'sys' ->> 'title' FROM draft_documents dd
             WHERE (v.shared OR inv.first_published_at IS NULL)
               AND dd.layer_id = '00000000-0000-0000-0000-000000000000' AND dd.entry_id = e.id AND dd.locale = p.locale AND NOT dd.tombstone
             ORDER BY dd.site_id LIMIT 1),
            (SELECT pd.head -> 'sys' ->> 'title' FROM published_documents pd WHERE pd.entry_id = e.id AND pd.locale = p.locale
             ORDER BY pd.site_id LIMIT 1))), ''), 200) AS key
        WHERE p.locale <> '' AND p.locale IS DISTINCT FROM dl.locale
    ) pt ON true
    CROSS JOIN LATERAL (
        SELECT max(w.at) AS at FROM (
            SELECT d.updated_at AS at FROM drafts d WHERE v.shared AND d.entry_id = e.id AND d.changeset_id IS NULL
            UNION ALL
            SELECT pv.created_at FROM parts vp JOIN versions pv ON pv.id = vp.published_version_id WHERE vp.entry_id = e.id
        ) w
    ) le
    WHERE (e.id = ANY (ids) OR e.type = ANY (types)) AND e.created_in IS NULL
      AND (p.locale = '' OR p.published_version_id IS NOT NULL
           OR (v.shared AND EXISTS (SELECT 1 FROM drafts d WHERE d.entry_id = e.id AND d.locale = p.locale AND d.changeset_id IS NULL)))
    ON CONFLICT (entry_id, shared, locale) DO UPDATE SET
        type = EXCLUDED.type, site_id = EXCLUDED.site_id, lifecycle = EXCLUDED.lifecycle, status = EXCLUDED.status,
        title_key = EXCLUDED.title_key, default_title_key = EXCLUDED.default_title_key, edited_at = EXCLUDED.edited_at,
        editor = EXCLUDED.editor, tree_parent = EXCLUDED.tree_parent, tree_key = EXCLUDED.tree_key;
$$;

-- Whether a reader who unlocks seen ('public', 'signedIn' and its groups) is admitted by a visibility in the read model's
-- text form: every requirement (split on '&') names something it unlocks (split on '|'). A single name, the only form
-- without groups, is the plain comparison. Aronia.Content.VisibilityRule.Admits is the same rule.
CREATE FUNCTION visibility_admits(v text, seen text[]) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT
AS $$
    SELECT v = ANY (seen) OR ((strpos(v, '|') > 0 OR strpos(v, '&') > 0)
        AND NOT EXISTS (SELECT 1 FROM unnest(string_to_array(v, '&')) AS r(requirement) WHERE NOT (string_to_array(r.requirement, '|') && seen)))
$$;

-- =====================================================================================================================
-- Foreign keys that point at a table made further down
-- =====================================================================================================================

ALTER TABLE content_migrations ADD CONSTRAINT content_migrations_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id);
ALTER TABLE entries ADD CONSTRAINT entries_created_in_fkey FOREIGN KEY (created_in) REFERENCES changesets(id);
ALTER TABLE parts ADD CONSTRAINT parts_published_version FOREIGN KEY (published_version_id) REFERENCES versions(id);
ALTER TABLE drafts ADD CONSTRAINT drafts_changeset FOREIGN KEY (changeset_id) REFERENCES changesets(id);
ALTER TABLE draft_leases ADD CONSTRAINT draft_leases_changeset_id_fkey FOREIGN KEY (changeset_id) REFERENCES changesets(id) ON DELETE CASCADE;
