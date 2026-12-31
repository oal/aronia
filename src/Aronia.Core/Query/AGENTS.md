# The query engine

- Query API reads go through `QueryEngine` (never straight to storage from an endpoint): the endpoint list in
  `QueryApi` maps routes and generates `docs/openapi/query.v1.json` (accept a change with `ARONIA_UPDATE_SNAPSHOTS=1`).
  Plans name their source (`ReadSource`: published, or a preview `StackSource`); only `QuerySql.Relation` (documents)
  and `RouteSql.Effective` (canonical routes) know what a source reads. A new read path takes the scope's source and
  reader (`Reader.Filter` for SQL, `Reader.Sees` for rows) and must work for a stack (join a stack's relation through
  `LATERAL` with the correlation in its `WHERE`: a plain join isn't pushed into the union); `PreviewTests` and
  `QueryProperties` (stack versus publishing in order) are the checks.
- Query API caps live in the engine and the endpoints, shared by REST, batch and GraphQL: `QueryOptions.MaxWhereTerms`
  (counted in `QueryParser.ParseWhere`) and `MaxRequestBytes` (POST bodies, `AuthoringEndpoints.ReadBodyAsync(context,
  limit)`).
- A listing has two shapes ([05](../../../docs/spec/05-storage.md#read-model-query-api)): merged from index ranges (published,
  named types, sorted by something an index gives, within `MaxRanges` and `MaxRangeTerms`), or one statement over every match. `DocumentQuery.RangeTypes` chooses; each provider's `QuerySql` has one of each
  (`Merged`, `ReadRanges`); SQLite reads one type, one locale, site-scoped, with an offset as one statement (`QuerySql.Merges`). A change to how listings read is a change to both shapes on both providers: `ListingProperties` holds them to each other and to
  an in-memory reference, `ListingRangeTests` and the SQLite `ListingTests` count blocks and steps.
- Reads that don't need each other's answers go in one round trip: `IQueryStore.TogetherAsync` (one batch on one connection on Postgres, in order on
  SQLite), or `DocumentShaper.Alongside` for one that can go with the shaper's next read. Don't start tasks for them inside the engine: a read never
  holds a connection while it waits for another, and nothing it started may outlive it. What a session of `BeginQueryReadAsync` needs of the query store it
  asks its own `StackReads`, never `IStorage.Query` (#420). An operation may ask `Query` for what takes a read's connection, never for one of its own pool. `ConcurrentReadTests`
  hold this on pools of one and two connections, and count a page's and a list's round trips.
- Whether an address leads somewhere is answered one at a time by `QueryEngine.ResolveAsync` and for many together by `LeadsSomewhereAsync` (statistics'
  missing pages); they share the rules' helpers. A change to one is a change to both: `LeadsSomewhere.CompareAsync` (`tests/Aronia.TestStorage`) asks both ways after
  every step of the route programs, and in `SiteLocalePlanTests` and `StatisticsFixTests`.
- Field visibility (M20-B): `[Computed]` values have rules of their own (`[Visibility]`, `[RequiresPermission]`, `[PersonalData]`), so what decides who gets a
  value goes through `ContentTypeSchema.DocumentFields`, never `Fields` alone. A computed property with a `[Visibility]` is `partial`: the generator writes its getter, which asks
  the `ComputedAccess` that `ReadModel.Restrict` gives each instance it makes, so a new way to make instances for a reader does that too. A new path that builds documents for a reader goes through `DocumentShaper` (which drops
  fields `FieldSchema.Admits` refuses, references' stubs and aliases included), and a new way to filter or sort runs
  `QueryEngine.CheckHidden`; `FieldVisibilityTests` and `GraphQLProperties` (which fails on a hidden value in either
  answer) are the checks. `FieldSchema.Visibility` is the rule reads use: on a host running an older model than the applied one,
  `ContentSchema.Follow` joins the applied model's to it (on a copy: [the applied model while a host runs](../AGENTS.md)); a schema plan compares `DeclaredVisibility` (and `DeclaredTitleFields`).
  It joins `[RequiresPermission]` and `[PersonalData]` the same way: ask `FieldSchema.MissingPermission`/`RequiredPermissions` and `PersonalData` (`ContentTypeSchema.IsPersonal`
  for a stored key), never `Manifest`'s, which only a plan compares; a new rule about who reads or changes a value is joined in `FieldSchema.FollowRules` (`OlderHostFieldRuleTests`).
  What only the applied model knows is left out by `DocumentShaper` (`PublishedReads.DropUnknown`, and `HideFields` for an unknown
  type). `OlderSiteHostTests` and `OlderModelTests` hold it. Nested fields only the applied
  model knows go along with writes by `UnknownFields`: a write that copies stored values passes them as `stored` to `EntryWrites.PatchAsync`
  (`OlderHostNestedFieldTests`). A new field kind or index that holds values must leave fields with a visibility out of search.
- Visibility (M20-A): a stored visibility is `VisibilityRule`'s text form (`public`, or requirements joined by `&`, each
  names joined by `|`); `visibility_admits` in SQL (on SQLite `SqliteDb.Admits`) and `Reader.Sees` are the same rule, and a read path filters with
  `visibility_admits` (`SearchSql.VisibilityFilter` writes the clause) or `Reader.Sees`, never a plain `= ANY` alone. `entries.effective_visibility` is written by
  publishing (`Publisher`, `Visibilities.CascadeAsync` for the subtree after a visibility change or a move) and schema
  actions only; a new way to place or publish a tree page keeps it in step (the route programs' invariant fails
  otherwise). A direct read of something live the reader isn't admitted to answers `QueryResult.RestrictedRead`; every
  other read leaves it out. The visitor header's `public` is a visitor who isn't signed in: front ends that read with
  one token for every visitor send it (`withVisitor(null)`), or the token's groups reach them. Every client an adapter hands out is made so; a new export of
  an adapter joins its `visitor.test.ts`.
- The tree (`GET /sites/{site}/tree`, [06](../../../docs/spec/06-api.md#trees)) is a paged depth-first walk: one recursive
  statement per page (`TreeSql`, published and stack variants) over `published_documents`' own `parent_id` and
  `sort_key` (the tree index on `published_documents`). Every writer of a published document keeps those two in step with
  `placements` (publishing, moves, projecting again, schema actions). `Invariants.TreeColumnsSql` (every site and
  locale) checks it after every step of the route programs (`RouteRunner`: creates, renames, moves, unpublishes,
  republishes, deletes and restores, now and in changesets) and after each case of the stack properties
  (`TreeProperties`' stack case, and `QueryProperties`, which publishes a second locale's variant too); the note
  programs' `Invariants` leave tree pages out. A new writer of either table must keep it green. Siblings never share a
  sort key (`placements_sibling_key`, checked at commit): every placement goes through `SiblingPlacer` (`Publisher`,
  over the sibling keys `GetPublishInputsAsync` prefetches; `MoveEntryHandler`'s changeset view; `StackPlacements` for
  a preview stack, layer by layer), which moves a recorded key a sibling holds right after it. A page that
  isn't placed has a draft sort key and a drafted parent in the shared draft: its **drafted place**, a row
  of its own (`draft_places`), never on its drafts, so nothing that drops a draft (an edit undone,
  `drafts.discard`, a rebase) moves the page. It is written only through `IContentStore.SetDraftPlaceAsync` (creates,
  moves and re-keys in the shared draft, restores, publishing when it takes a page down or moves it unplaced) and
  removed by publishing when it places the page (`DeleteDraftPlaceAsync`) or with the entry; a changeset's places are
  its `create`/`move` changes. Unplaced pages count as siblings (`GetDraftChildrenAsync`, `GetLastChildKeyAsync`),
  `refresh_entry_find_keys` derives `tree_parent`/`tree_key` from it, the entry loader reads it as
  `LoadedEntry.SharedPlace` (its `CurrentParent`, and `Created`, which publishing takes as a recorded key through
  `SiblingPlacer`), and a preview stack reads its key. **Whoever chooses a sort key takes `LockPlacementAsync` under the
  parent first** (creates, moves, restores, re-keys; a plan's steps as they go; ADR 0022's lock order). A new way to
  create, move, unplace or re-key a page writes the place there; the route programs check every unplaced page has a
  keyed place under a parent outside changesets and that `sites.tree` shows it there (`Invariants.DraftPlacesSql`),
  and that edits undone, discards, changeset publishes and publishing keep the shared tree's order (`KeepsPlaceAsync`). Moving a published page in
  the shared draft needs a confirm token (`entries.move`); tests use `Http.PostConfirmed` or `Routes.MoveAsync`. A page's cost is bounded by `limit` and
  `QueryOptions.TreeBudget` (hidden pages stepped over), never by the tree: keep it that way (no per-tree reads, no
  sort of a whole level). Cursors are `TreeCursor` (binary, signed, bound to site, locale, root and depth; every
  failure `badCursor`); `tree_versions` counts each locale's `r:` tags for `meta.treeVersion`. The checks are
  `TreeProperties` (a reference walk with random readers, limits, budgets and depths; a stack against publishing its
  layers, with programs that tie keys on purpose), `TreeFixTests`, `NavigationTests` (paging under change, cursor tampering) and `TreeBenchmark` (`ARONIA_PERF=1`). The routes listing pages by (locale, entry id) through one index
  range; don't sort routes by path there.
- A search's candidates on Postgres are chosen by one of two statements that must agree (`SearchSql.CutFirstCandidates` and `JoinedCandidates`): a change to what counts goes into both, and `SearchCandidateTests` holds them.
  `CutFirstCandidates` leaves other types out by the search document's own `type`, so what renames a type key renames it there in the same transaction (`RenameTypeKeyAsync`, both providers).
- A search's count uses the ranking's candidate SQL (`CompileCount` over `CutFirstCandidates`/`JoinedCandidates`; SQLite `Published` with 1 001).
- Search documents trail publishing: the `SearchIndexer` (worker role) reads the event log. Tests call
  `SearchIndexer.RunAsync` (or `RebuildAsync`) before searching. It also keeps `draft_search_documents` (each
  layer's draft documents) from the same events for `entries.search`, so the same goes for authoring search after a
  draft write. `AdminReadsBenchmark` (`ARONIA_PERF=1`) measures `entries.search` and `sites.tree` at size,
  `EntryFindBenchmark` `entries.find` (`editedBy` included).
  A published document's search document keeps the text its snippets are excerpted from ([10](../../../docs/spec/10-platform.md#search)): `SearchSections.SourceOf`
  makes it, and both storages call `SourceOf` while answering when none is kept (`SearchSnippetTests` compare snippets with the kept text and without). A change to that text or its outline raises
  `SearchSections.Version` and has the index built again (a Postgres migration that deletes `search.fts`; SQLite's `SearchText.Version`). A kept text is read only with the etag and
  fields it was made by: a new read of it goes through `Kept` (both storages' `SearchSql`), and a write that changes a published document but not its texts carries `snippet_etag` along, as a move does.
  Referenced titles come only from targets' published documents (`ReferencedTitles.Resolve`), in the referrer's reading chain, never from drafts; they go into `tsv` and `words`, never `Parts`, snippets or vector paragraphs (`WithoutReferences`). A target's event cache tags name only published referrers, so `SearchIndexer` also finds draft referrers in `reference_index` (`FindDraftReferrersAsync`) and, after a visibility change, the pages drafted below the changed page (`FindDraftChildrenAsync`); it compares each referrer's `referenced_titles` hash (`FindOutdatedReferencedTitlesAsync`) before rewriting it.
