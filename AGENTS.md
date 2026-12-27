# Notes for coding agents

Aronia was built milestone by milestone ([roadmap](docs/spec/12-roadmap.md)), and **v0, v1 and v2 are done as far as code
goes**. What remains is the human step: a real site running on it. The spec describes intent and the code
behaviour; keep them in step. Read [README.md](README.md) first, then the spec page for the area you are working on.

- **v0, the dogfood cut (M1–M7 and the gap phase G):** the complete content model with thin surfaces. M1 the path from a
  C# type to a rendered page; M2 the model core (variants, components, references, changesets with field-level merge and
  conflict markers, scheduling, the tree, anchored routes, redirects, singletons, schema plans with expand/contract,
  the key history, the property suite); M3 the operation catalog and Authoring API (authorization in the executor, dry
  runs and confirm tokens, idempotency, tokens, runs and chunked plans, OpenAPI); M4 the query engine and Query API
  (REST, `select`/`where`/`sort`, cache tags, preview stacks, `batch`, full-text search, `LatencyBenchmark`); M5 the
  tools (the typed client, Markdown, the CLI's verbs, plan files, the stdio MCP, `aronia skill`/`doctor`);
  M6 the front end and platform (jobs, webhooks, blobs, NetVips, `@aronia-cms/preview`/`react`/`tanstack-start`,
  `dotnet new aronia`, Aspire, `aronia dev`); M7 the remote MCP server on our own OAuth server (ADR 0023); G draft
  history and restore, `/resolve?url=`, the key ring in Postgres, S3 and Azure blobs, the CLI's browser sign-in.
- **v1, the production cut (M8–M10):** M8 identity and approvals (built-in users and passkeys, providers, invitations
  and recovery, the rest of the OAuth server, approvals with step-up and four-eyes in `ChangesetReviews`, the review UI
  at `/admin`, ADR 0025); M9 read-only GraphQL on the query engine with trusted documents; M10 platform and DX hardening
  (rate limits, AVIF and decompression-bomb checks, vector search (ADR 0026), environment sync and restored mode, the
  Astro adapter and starter, `@aronia-cms/testing`, and in M10-C2 the native CLI distribution (`.github/workflows/release.yml`,
  `packages/aronia-cms` for `npx aronia-cms`, `packaging/`, the OS keychain for token secrets), the `aronia-test` docs blocks,
  "nothing the local developer made works outside development", and the quality-bar report in
  [docs/perf/v1.md](docs/perf/v1.md); and in M10-D the batched publishing pipeline that makes the publish bar hold, a
  change feed bounded by `limit` (a cursor that resumes inside an event), `@aronia-cms/testing` deleting only recorded
  sandboxes, the release workflow's inputs as environment variables, and the local developer's grants, invitations and
  credential chains ignored outside development).
- **v2, the admin cut (M11–M15, [13](docs/spec/13-admin.md)):** M11 admin foundations (the shell, `access.mine`,
  `entries.find`, model labels in en/nb, host pages and emails in the person's language, edit leases); M12 the entry
  editor (the field editor registry, autosave as patches with rebase, history, conflicts); M13 rich text (TipTap on the
  document format) and the preview pane; M14 the Content section (the tree with drafted places, type lists), the media
  library and the Ctrl/Cmd-K palette; M15 the changeset workflow, publishing from the editor, People and the
  accessibility sweep (WCAG 2.2 AA). Each phase's verification fixes went into the next
  phase (`*FixTests` classes). Open decisions before anything is published: the Homebrew and winget names (npm's
  `@aronia-cms` and `aronia-cms` and NuGet's `Aronia.*` are decided; `.github/workflows/nuget.yml` publishes both at one version, npm's first, once README.md's install command names it) and code signing ([12](docs/spec/12-roadmap.md#open-decisions)). The licence is MPL-2.0, and MIT-0 for the template's
  content (ADR 0027): keep starter code that users are meant to copy in the template.
- **After v2 (M18, [12](docs/spec/12-roadmap.md#reacting-to-events-m18)):** M18-A event handlers on the event log
  (a handler decides, a job does) and jobs with typed input queued from code, with `handlers.*` and the CLI's
  `handlers` verbs and the starter's example handler (`AroniaStarter.Cms/Reactions`); M18-B documents in webhook
  deliveries (`include: document`, `where`, `select`, `events.types`); M18-C the admin's System section (webhooks,
  jobs with the JSON input editor and step-up for destructive runs, event handlers; [13](docs/spec/13-admin.md#system)).
- **The Razor front end (M19, [12](docs/spec/12-roadmap.md#the-razor-front-end-m19), ADR 0031, done):** M19-A typed reading in process
  (`Aronia.Reading`); M19-B rendering (`Aronia.Razor`, with the sample site in Razor); M19-C reserved addresses, a host name each for the site
  and the CMS, site-only hosts (`Aronia:Roles=site`) and `dotnet new aronia --frontend razor`.
- **Members-only content (M20, [09](docs/spec/09-security.md#visibility-m20), ADR 0032):** M20-A entry visibility (done): groups declared
  in the model (`[assembly: VisibilityGroup]`, `ARN0036`), `[Visibility]` type minimums, `entries.setVisibility` drafted like a move,
  effective visibility down the tree, `restricted` on direct reads, `Aronia-Visitor-Groups`, the client's `visitor` and the adapters'
  and Razor's handling. M20-B field visibility (done): `[Visibility]` on an entry type's own fields, left out for readers it
  doesn't admit wherever `DocumentShaper` shapes (`FieldSchema.Admits`), `fieldHidden` on `where`/`sort`
  (`QueryEngine.CheckHidden`), never in a search index (`QueryEngine.SearchFields`), `visibility: public` webhooks; sync and
  plan steps carry an entry's own visibility. M20-C restricted files (done): signed, hour-stable `access=` URLs for restricted assets' files.
  M20-D the admin (done): `editor/VisibilityPanel.tsx` in the Details tab, the tree's locks (`sites.tree`'s
  `effectiveVisibility`), the media library's badge, the review's visibility row (`changesets.diff`'s `visibility`); M20 is done.
- **The full-screen preview and the admin assistant (M22, [08](docs/spec/08-agents.md#the-admin-assistant-m22),
  [13](docs/spec/13-admin.md#the-assistant-m22), ADRs 0034 and 0035, done).** The full screen is `/admin/preview`
  (`pages/preview`), with the frame shared with the pane (`editor/preview/frame.ts`), editing on the page through
  `usePageEdits` (`pageEdits.ts`), its sessions in `PageSessions.tsx` (one per entry, locale and layer, kept past their page
  while something isn't saved, handed to the editor through `editor/handOver.ts`; no conflict UI of its own), and
  `aronia:point` in the overlay. The core marks the assistant's tools with
  `[McpTool(Assistant = true)]` (`GET /operations`' `mcpTool.assistant`; `list_tree` on `sites.tree` among them) and gives
  it `assistant.use`, `Actor.AssistantClient` with `Actor.Assistant` (a flag only the assistant's own actor sets, never a
  token's name; tests mark one with `TransformActors`; the person's own leases don't count against it, `EditLeases.Own`),
  `Actor.WithholdsPersonalData` (`EntryLoader.Withhold`, also run by the executor on every result, replay and
  thrown problem: a new result type that carries field values, or text from an exception or a receiver, gets a case there and a line in `WithheldResultTests`, which also runs every operation over an entry with such a value and one of each listed type through it), `Actor.ConfinedTo` (the one changeset the
  assistant's writes may touch; `ChangesetRules.EnsureWithin`, `outsideChangeset`), `changesets.list`'s `authorClient`, `AssistantRules` and the
  `assistant` rate policy (`AssistantCoreTests`; the property suite's `assistantWriter`). The package is `Aronia.Assistant`
  (`AddAssistant()`): `AssistantEndpoints` with the turn at `POST /api/authoring/v1/assistant/turns`, `AssistantTurn`'s loop,
  the `anthropic` and `openai` clients (requests written byte for byte in `Render`), `PointedElement` (the host reads a
  pointed field's value as the assistant's actor over the core's `Drafts.ReadPath`; the browser sends only where),
  `assistant_usage` and budgets, one running turn per person in `assistant_turns` (`AssistantTurnLease`), the session and
  rights read again before every step (`AssistantTurn.StepAsync`), and `PendingConfirmations` that answer a resent Apply from
  what the first did; every way a turn ends answers its open tool calls. What both MCP servers' host side and the assistant
  do to a tool's input and result is `AgentTools` (`Aronia.AspNetCore`). Its tests are `tests/Aronia.IntegrationTests/Assistant` on `ScriptedChatClient`
  (`Aronia.Testing`), never a provider. The admin's side is `packages/admin/src/assistant`: `wire.ts` is the only module
  that knows the endpoint, the conversation is kept as the host returned it and sent back unchanged, it is a tab of the frame's
  panel and is a window over the full screen (`variant="window"`), `pointing.ts`'s `usePointing` offers it a `Pointer` from
  the full screen and the editor's pane, and **Work in** a chosen changeset is `Conversation.chosen`. Stories and tests
  script turns with `testing/assistantScript.ts` and `assistantFixtures.ts` (`assistantHost()`; the full screen's in
  `test/assistant-full-screen.test.tsx`). In `e2e-admin.sh`, `E2E_ONLY=m22a` runs the full screen's flow, `m22b` the panel's
  and `m22` the full screen's assistant, on `scripts/assistant-model.mjs`, a scripted OpenAI-compatible model on loopback
  port 3293 (`ARONIA_E2E_ADMIN_MODEL_PORT`); `ARONIA_E2E_ADMIN_ASSISTANT_{ENDPOINT,MODEL,KEY}` point it at a real model
  instead (keep those in the environment, never in a file).
- **Any field in full screen (M23, [13](docs/spec/13-admin.md#editing-fields-in-full-screen),
  [07](docs/spec/07-frontend.md#fields-opened-over-the-page), done).** `pages/preview/FieldSurface.tsx` opens a field of the page
  over it with the form's own rows, on the page's session (`PageSessions`' `field`/`setField`/`changeField`), as a popover
  (`FieldPopover`, placed by `fieldPlacement.ts`), a dialog without room, or a phone's drawer (`FieldDrawer`; `useDrawer` is
  the rule). `placeField` finds what a path opens. Undo is the session's (`EditorSession.trackUndo`/`canUndo`/`undo`): one three-way
  merge (`model/undo.ts`) keeps what the field would hold without the person's changes, so others' stay; never compute it
  in the surface. It holds no rule and never writes another way; which surface it is never changes once `typed`. An editor
  whose text can be something that isn't a value yet says so with `useUnfinished` (`editor/unfinished.ts`), or closing
  loses it unasked. An editor that takes Escape for something of
  its own prevents the event's default, or the surface asks its question (ProseMirror prevents every Escape, so its text is
  the exception there). The overlay's side is the `open` feature (additive, version 2 stays): `aronia:opened`,
  `aronia:region` and `open`/`rect` on `aronia:focus`, sent only when the other side named it, so older packages on sites keep
  today's behaviour; `test/open.test.ts` and `test/field-surface.test.tsx` hold both ways. `E2E_ONLY=m23` runs its flow.
- **Comparing a changeset on its pages (M24, [13](docs/spec/13-admin.md#comparing-on-the-pages-m24),
  [07](docs/spec/07-frontend.md#comparing-two-frames-m24), ADR 0037, done).** The route is `/admin/changesets/$id/compare`
  (`pages/compare`): three views in the address (`view=`: Text, Text and page, Pages; an entry of only text and rich text opens on
  text where there is room, anything else on pages), the selected entry's changed fields and blocks outlined (a rich-text block
  or table row by its text inside the field's region, the current change stronger), the rail collapsed to titles, standout
  badges and a uses disclosure, change-by-change stepping with `k`/`j` and the diff, drawer and frames moving to the change,
  Reviewed / Looked at ticks and `Reviewed, next entry`, Approve from the bar, and two preview frames scrolled together
  (each page at its own site's preview address, `usePreviewTemplates`). The overlay's side is the `compare` feature and the
  additive `blocks` feature (version 2 stays: `aronia:outline` with changed `blocks`/`current`, `aronia:scrollTo` with `path`/
  `block`, `aronia:scroll`; sent only when the frame named them; the admin's end in `editor/preview/link.ts`) and `static=1`
  frames that open no stream and say only one `aronia:ready` (the changeset page's pictures, `pages/changeset/PagePictures.tsx`,
  at most three pairs live). The overlay re-measures its outline boxes once per frame on page scroll too (sticky elements), and
  matches blocks linearly inside the field's region. An older overlay keeps one slot state per tab, so the admin loads a second
  frame of a site only once one said `compare` (`editor/preview/support.ts`; older: one side at a time, and no pictures). An open
  changeset is compared with what is published; a
  published one as a **version overlay**: its entries at the versions it replaced or published, stored once per changeset and side
  and read like a preview layer (`PreviewSession.versions`). The overlay is written only by `preview.createToken`
  (`VersionOverlayBuilder`); reads never build one, and `previews.pruneOverlays` (`VersionOverlayPruneJob`) removes those no token
  needs. Both providers store and read it (a change to it is a change to both). `changesets.compare` lists a changeset's entries,
  parts, versions and pages for the route; each side's versions are replayed from the publication events (`PublicationHistory`).
  The admin's rich-text diffs are inline by word within paired blocks and tables by row then word in each cell, with short
  unchanged runs folded into the edits, bounded by `DIFF_LIMITS` (`model/diff.ts`; `test/diff.test.ts` holds the adversarial
  sizes); `model/changes.ts` lists an entry's changes in reading order and decides the default view; a changeset card folds
  when ticked (both the open and published pages, sharing `reviewed.ts`). Tests: `VersionOverlayTests`, the overlay sides in
  `QueryProperties`, `SiteOnlyDatabaseTests`, `VersionOverlayBenchmark`; the admin's `compare.test.tsx`, `compare-552.test.tsx`,
  `compare-published.test.tsx`, `compare-link.test.ts`, `changes.test.ts`, `page-pictures.test.tsx`; `@aronia-cms/preview`'s
  `compare.test.ts`. `E2E_ONLY=m24` runs its flow (screenshots in `artifacts/admin-shots/m24/`); the admin demonstration's
  `compare` scene shows it.
- **Write mode, placeholders and the `/` menu ([13](docs/spec/13-admin.md#write-mode),
  [04](docs/spec/04-schema.md#editor-and-query-metadata), ADR 0038, done).** `[WriteMode]` on an entry or page type opens
  its entries in the admin's Edit mode as one document instead of its page, laid out from the model alone
  (`model/writeMode.ts`: `writeLayout`, `opensInWriteMode`). Every field without a `Group` is a place in the flow
  (`[Display(Order)]`, then declaration order; hidden fields left out), the first being the title when it is text and the
  next text field the subtitle; rich text is written in place, a component list is built as blocks, an asset is the
  picture, and any other kind uses its own editor. Grouped fields are chips under them, by group, with the slug and
  computed or retired fields of no group before them; a chip opens the field's editor in a popover placed by
  `fieldPlacement`'s `placeOn`. The form renders `editor/write/WriteDocument.tsx` through the form's
  own `FieldRow`s with an `appearance` (`title`, `lede`, `place`, `block`, `chip`), so conflicts, leases, read-only
  fields, refusals and the preview's links hold there without a second implementation. Enter in the title and subtitle
  moves to the next place, ArrowUp at a place's start goes back (both step over pictures). `editor/elsewhere.ts` lets the
  `/` menu go to the entry's other places, and `write/ListLine.tsx` is the list's last line; Escape or the Back pill
  returns the caret to where it was. Browse shows the entry's page; Translate and assets never use write
  mode. `[Display(Placeholder = …)]`
  is the hint an empty field shows, translated under `{type}.{field}:placeholder`; both attributes are admin metadata on
  the manifest (`types[].writeMode`, `fields[].placeholder`) and change no storage, API or plan. `ARN0039` refuses
  `[WriteMode]` where it doesn't apply or on a type with no ungrouped visible text, rich-text or component-list field to
  write in. The `/` menu (`editor/slash.tsx`, `richtext/slashItems.tsx`) works wherever the form is, lists what the
  field's `allow` permits and its components, filters as typed, and shows Markdown shortcuts; it uses
  `@tiptap/suggestion` (MIT, pinned exactly). Lists insert anywhere: `insert` with `before` or `after` (`Add above` /
  `Add below`, and a pointer-only insert point between items), with the session's property test covering inserts before.
  Tests: `test/write-mode.test.tsx`, `richtext-editor.test.tsx`, `session.properties.test.ts`; the browser's is
  `writemodeFlow` (`E2E_ONLY=writemode`), the demonstration's `write` scene, and the sample's `Article` and `DocPage` use
  it. The website's docs are [How-to: Turn on write mode](https://github.com/oal/aronia-website/blob/main/seed/docs/how-to/write-mode.md)
  and [The entry editor](https://github.com/oal/aronia-website/blob/main/seed/docs/topics/admin/editor.md).
- **The entry on the stage ([13](docs/spec/13-admin.md#layout), [plan](docs/plans/admin-redesign.md), step B1, done).** `EditorLayout`
  (`editor/EditorStage.tsx`) is the frame around the open entry and outlives it: the page, the write document or the form has the stage
  (`data-stage`), the drawer (`EditorDrawer.tsx`; Fields, Problems, Details, History) stands beside it, and `EditorBar.tsx` fills the bar.
  The page's iframe and the one form element are never remounted, whatever the mode, drawer, tab, width or language
  (`test/stage.test.tsx`). The modes are Browse, Edit and Translate, in the address (`mode=`); in Browse the overlay gets
  `aronia:browse` (the additive `browse` feature) and nothing on the page opens a field. Opening the drawer for the person is
  `drawer.show`; `drawer.choose` is their own choice and is remembered (`aronia:drawer:{user}`). In the browser flows `watch` reads
  a model without write mode, so the article's page can be edited beside the form; `writeMode(context)` gives a flow the real one.
- **The Redirects view ([13](docs/spec/13-admin.md#redirects), [06](docs/spec/06-api.md#redirects), issue 525, done).** `redirects.list` and `redirects.check`
  (`Operations/Entries/Redirects.cs`) read redirect entries and route history together, and follow an address by the query engine's own answer
  (`QueryEngine.AnswerAsync`, which `ResolveAsync` shares): never work out a redirect a second time, here or in the admin. `pages/content/Redirects.tsx` takes the type list's place where the type has `redirects`,
  with `AddressTrace.tsx` and `RedirectForm.tsx`. Tests: `RedirectReadTests`, `test/redirects.test.tsx` on `testing/redirectFixtures.ts` (the stories', the demonstration's
  scene `redirects`); `E2E_ONLY=redirects` runs its flow.
- **Statistics (issue 254, [plan](docs/plans/statistics.md), ADR 0039, done).** `Aronia.Statistics` (`AddStatistics()`): counts arrive at
  `POST statistics/collect` or through the core's `IStatisticsCollector`, wait in `StatisticsBuffer` and are added to the module's own tables, which
  `IStatisticsStore.EnsureAsync` makes at startup (no system migration; both stores, both alike). A site-only host sends them on (`StatisticsForwarder`).
  Tests drive both with `FlushAsync`; `StatisticsSupport.cs`' `Stats` makes hosts and events, and a test host counts only with
  `Aronia:Statistics:Enabled=true` (development doesn't). Terms and paths are typed by strangers: never in a log, an exception, a problem or a metric's tag.
  Bots and referrer groups are looked up when reading (`KnownBots`, `KnownReferrers`), so only names are stored; `tests/fixtures/statistics` holds both and
  the text rules. A kind of finding is a row in `FindingRules` and in the plan's table. Test databases are copies of a shared template, which may already
  have the module's tables. Its operations are catalogued with `Module = "statistics"` (`x-aronia-module` in the committed OpenAPI document), and tests over
  all operations add `AddStatistics()` to their hosts. The site's side is `packages/client`'s `statistics.ts` and `collector.ts`, and `Aronia.Razor`'s
  `StatisticsRoutes` and `Components/Statistics.cs` (its script is `packages/razor`'s `statistics.js`). What looks automated is written twice, on purpose
  (`looksAutomated` in `collector.ts`, `KnownBots.LooksAutomated`), held by `bots.json`, which both suites run; so are the browser's body and its refusals
  (`browserEvent`; `StatisticsEventJson`). Which bot it was and what may be stored (`StatisticsText`, `text.json`) are decided once, in the CMS.
  `StatisticsBenchmark` (`ARONIA_PERF=1`) holds `statistics.pages` to 300 ms at 100 000 pages.
  The admin's side ([13](docs/spec/13-admin.md#statistics)) is `packages/admin/src/pages/statistics` with `model/statistics.ts`: no rule of its own, not even
  which findings there are, and nothing on a host without the operations. `components/Charts.tsx` draws with SVG attributes (no `style`), people in
  `--chart-people` and AI in `--chart-ai`, never in one chart. Stories, tests and the demonstration share one made-up host, `testing/statisticsFixtures.ts`
  (`demo/statistics.ts`; scenes `statistics` and `statistics-pages`). `E2E_ONLY=statistics` runs its browser flow on counts it posts to the collect
  endpoint (screenshots in `artifacts/admin-shots/statistics/`): the admin's E2E host counts, so Home there can show findings.

## Build and test

- `dotnet build Aronia.slnx` must finish with zero warnings (warnings are errors). `dotnet test Aronia.slnx` runs
  unit, generator snapshot and integration tests.
- Integration tests start Postgres 18 with Testcontainers. Without `DOCKER_HOST`, `Aronia.Testing` finds the rootless
  Podman socket under `$XDG_RUNTIME_DIR`, and with that socket runs the servers on the host's network on a free
  loopback port (published ports stall 8–32 KB results by ~40 ms there; `ARONIA_TEST_HOST_NETWORK=0` turns it off,
  as `ARONIA_DEV_HOST_NETWORK=0` does for `aronia dev`). Each test clones its own database from a template, so tests run in
  parallel; build on `AroniaTestHost` (see [11 DX](docs/spec/11-dx-testing.md#net-aroniatesting)). A new test container takes
  `.WithCreateParameterModifier(ContainerRuntime.KeepLog)`: journald, often Podman's default, drops log lines on a busy machine.
- Generator output is snapshot-tested. After an intended change to generated code, run the generator tests with
  `ARONIA_UPDATE_SNAPSHOTS=1`, review the `.verified.txt` diff, and commit it.
- A model project's build rewrites its committed `aronia.schema.json`. Commit the manifest with the model change;
  CI builds (`ContinuousIntegrationBuild=true`) fail on a stale manifest and restore in locked mode.
- New operations: a record with `[Operation]` and `[HttpEndpoint]`, at least one `[OperationExample]` (valid against
  its input schema) and `[OperationReasons]` for the typed reasons it returns, a handler, and an entry in
  `AroniaJsonContext` for its input and result. A write also needs a case in `tests/Aronia.IntegrationTests/WriteFixtures.cs`
  (its dry run must equal its real call). Then regenerate the OpenAPI document (`ARONIA_UPDATE_SNAPSHOTS=1` on
  `OpenApiTests`) and commit `docs/openapi/authoring.v1.json`. The generator does the binding; the HTTP route appears
  on its own. Give inputs nullable properties instead of initializers (`int? Limit`): the source-generated JSON
  contract sets every init-only property. An input that takes more than 1 MiB says so (`MaxInputBytes`), and a list or text that work grows with has
  `[MaxItems]` or `[MaxLength]` ([06](docs/spec/06-api.md#input-limits)). A new typed reason needs an entry in `ReasonCatalog`.
- Authorization lives in the executor's policy (scopes, then permissions: the operation's, its `Permissions`, and
  `IRequiresPermissions` on the input); field permissions are checked in `EntryWrites.CheckFieldWrites`, and `FieldRights`
  keeps the nested values a write leaves out and its actor can't change (every caller of `EntryWrites.PatchAsync` passes it;
  `ProtectedNestedValueTests`). Don't check rights in handlers or endpoints. Confirmation (`ctx.RequireConfirmation`) is for rules that need what a dry run
  showed to be confirmed; it is not a boundary.
- An operation runs with the token, user and grants as they are once the request's body is here ([09](docs/spec/09-security.md#identity)): the executor
  asks `TokenAuthenticator.CurrentAsync` itself, so what runs operations needn't. A surface that waits after signing its caller in (for a body, for a person)
  and then does something else asks `OperationExecutor.CurrentAsync`, or signs them in again. What narrows an actor (`Actor.ConfinedTo`, say) is kept by it: a new
  such property that depends on the grants is read again there. `HeldRequestTests` hold every surface.
  An operation that changes what a user may do (sets their grants, disables or deletes them) implements `IChangesAccess` on its input, and the executor takes that user's
  access lock exclusively with the actor's own, in id order: never lock it in a handler. Code outside the executor takes it before any other lock, as `UserAccounts`
  does ([ADR 0022](docs/adr/0022-event-consumers-read-in-transaction-order.md), step 1).
- Grant limits (M21-A, [09](docs/spec/09-security.md#grant-limits-m21)): the executor checks a permission against what
  any grant gives somewhere; where each entry is decides the rest, through `EntryLimits` (core) asking the policy's
  `AuthorizeEntries` (`GrantLimitRules.Decide`) with the entry's `EntryPlace` in the layer written. A create first asks
  about its site alone (`EntryLimits.RequireSite`, the policy's `AuthorizeSite`), before anything of the site is looked up
  (`CreateEntryHandler`, a plan's `RequireStepSiteAsync`). The checks sit at
  the shared choke points (`EntryWrites.SaveDraftAsync`, creates, `entries.move`, `Publisher`, `ChangesetPublishing`,
  approvals, recorded deletes and restores, discards, forks, removing and abandoning); a new way to write, move, publish
  or decide on entries goes through one of them or calls `EntryLimits` itself, and does nothing for actors without a
  limited grant (`EntryLimits.Unlimited`). A check over many entries reads their chains together (`ChainReads.PrefetchAsync`), never one by one. A limited grant never gives a platform permission (`Permissions.Platform`).
  The checks: `GrantLimitTests`, the matrix's limited actors, and the property suite's own-entries writer
  (`NoteModel.Foreign`) and subtree mover (`LimitedMove`). M21-B: the admin reads what the core says the actor may change per
  entry (`entries.get`'s `sys.rights`, `sites.tree` items' `rights`, from `EntryLimits.RightsAsync`; only for limited
  actors) through `packages/admin/src/model/rights.ts`, never a limit rule of its own; People's limited grants are
  `pages/Grants.tsx`. `M21AFixTests` holds the verification fixes; `E2E_ONLY=m21b` runs its admin flow.
- An operation reads and writes through `ctx.Session` only: one that waits for another connection of its own pool while it holds its own stops every
  operation once as many run at once as the pool has connections (#427). The two tests that run every operation do so with one connection
  (`OneOperationsConnection`), where such a wait fails with "The connection pool has been exhausted". They see the passkeys'
  only refused, and no restored database: `A_passkey_is_added_with_one_connection_for_operations` and `RestoredModeTests` have those (#441).
- Every `refused` problem an operation ends with is recorded as `operation.refused` by the executor (`RecordRefusalAsync`, as often as `RefusalLimit` takes it):
  never record one in a handler. A module that keeps rows by user registers an `IUserRecords` (`users.delete` calls it), and one that sends anything to an address
  from configuration an `IUnencryptedConnections` (the startup warning, [09](docs/spec/09-security.md#unencrypted-connections)).
- State a confirm token binds to comes from `ctx.Observe` (entries as loaded, changesets as read, a schema plan): an
  operation reading other state that its effect depends on should observe it too.
- A host publish is portable unless it names its platform: `-p:PublishFor=linux-x64` (restore and publish both) sets
  `RuntimeIdentifier` in the host's project and compiles ahead with ReadyToRun, and the output runs only there (musl and arm64 are
  other platforms) ([02](docs/spec/02-architecture.md#starting-faster-readytorun); Razor sample 724 → 493 ms to ready on a quiet machine, [numbers](docs/perf/v1.md#readytorun)). The samples'
  lock files have `linux-x64` and `linux-arm64` sections, so their hosts list both in `RuntimeIdentifiers` (another platform in a
  locked restore must be listed too) and turn runtime pack downloads off without a platform. The template lists none, so a plain
  restore there is as before. A change to these lines is a change to the three projects. `-r` on the command line reaches the
  referenced projects and rewrites their lock files: don't commit that.
- The npm side is one pnpm workspace (`packages/*` and `samples/web`): `pnpm install`, then `pnpm build` (the
  packages build to `dist/` with `tsc`, the front end with Vite) and `pnpm test` (typecheck + Vitest in each
  project; it needs `pnpm build` first, because the front end typechecks against the packages' `dist/`). Commit
  `pnpm-lock.yaml`.
- `dotnet build` needs Node (22.13 or later) and pnpm: `src/Aronia.Admin` embeds the build of `packages/admin`, and `src/Aronia.Razor` the
  build of `packages/razor`. `src/EmbeddedUi.targets` makes both, only when the package's `dist` is missing or older than the sources
  under `packages/`, and through `scripts/build-embedded-ui.mjs`, whose lock makes builds that run at once take turns over pnpm.
  `src/Aronia.Admin.Demo` uses the same targets for the admin demonstration (below), shipped as static web assets.
  `-p:BuildEmbeddedUi=false` embeds a `dist` built elsewhere. Never commit built files.
- The review UI is `packages/admin` (private). Its tests are Vitest with Testing Library
  on happy-dom against a fake host (`packages/admin/test/harness.tsx`); keep it free of `any`, and of rules (it calls
  the Authoring API only). The page's CSP allows no inline script or style: host settings go in the
  `aronia-config` meta tag `Aronia.Admin` fills in. Storybook (M16-A, local only): `pnpm --filter @aronia-cms/admin
  storybook` (port 6006) or `build-storybook` (CI builds it); every component in `src` (since M16-D every page and dialog)
  gets stories in a `*.stories.tsx` in its own folder (`tags: ["autodocs"]`, no `any`), on the
  fake host in `packages/admin/testing/fakeHost.tsx` that `test/harness.tsx` re-exports and the fixtures in
  `packages/admin/testing/fixtures.ts` (a page's host: `changesetHost`, `assetHost`, `peopleHost`, `settingsHost`,
  `schemaHost`). `test/story-coverage.test.ts` fails on a `.tsx` exporting a component that no stories file beside it
  imports or names in a `// Covers: a.tsx, b.tsx` line (its allow-list says why for the few exceptions), and
  the `test/stories*.test.tsx` files (shares of `test/stories.tsx`, run beside each other) render every story in English/light and Norwegian/dark with axe (a story can't fix its own
  language: `<html lang>` follows the run). Tokens live on `:root` in `styles.css` with the dark values twice
  (`data-theme` and the media query); `test/tokens.test.ts` checks them, `pages.css` and AA contrast. The design system as built (tokens, the named rules, the frame and layouts, how to add a component) is
  [packages/admin/DESIGN.md](packages/admin/DESIGN.md) (sidecar `packages/admin/.impeccable/design.json`); keep it in step with `styles.css`. Its hashed files are served under `/admin/static/` (Vite's
  `assetsDir`); every other `/admin/…` path is the router's (`/admin/assets` is the media library). A page loaded when opened is `lazyPage(() => import(…))` in `router.tsx`, never React's `lazy` ([13](docs/spec/13-admin.md#pages-that-load-when-opened)). The host's own pages (`Aronia.Identity`) are styled only by
  `src/Aronia.Identity/Assets/pages.css` (the admin's tokens, embedded, `style-src 'self'`); keep both token sets in step.
  An admin call that writes the draft outside autosave (restore, resolving a marker) goes through
  `EditorSession.serverWrite`, so typed changes are flushed first and rebased after; a dry run's confirm token comes
  from the typed client's `onConfirmToken`.
- The admin demonstration (`packages/admin/demo`, the marketing site's "I am an editor" demo): the real admin and
  router on the fake host, answered by `demo/host.ts` from content kept in memory (the editor on an article in a
  changeset, with a preview page in `demo/public/preview` fed over a BroadcastChannel, and an agent's changeset to
  review and approve); the other sections answer from their own in-memory hosts beside it (`extra-entries.ts`,
  `people.ts`, `settings.ts`, `system.ts`), and the library scenes' fixtures answer the rest (`demo/scenes.ts`), so
  every section is reachable and its actions work for the life of the page. `demo/offline.ts` wraps the demo's host so
  a call none of them answers, or a `Not found` they return, says the feature isn't available in the offline
  demonstration instead of showing the real admin's `Not found`; the shared fake host keeps its `404` for tests and
  stories. `pnpm --filter @aronia-cms/admin build:demo` writes static files with relative URLs to
  `artifacts/admin-demo` (its own Vite config; `dist/` is untouched). `src/Aronia.Admin.Demo` packs that build as static
  web assets under `/admin-demo/` (`MapStaticAssets` serves them), for the site to take at Aronia's version. The site's
  docs open it at one part of the admin with `?scene=<name>` (`demo/scenes.ts`; the library scenes run on the stories'
  fixtures) and show screenshots of those scenes: `scripts/admin-demo-shots.mjs` captures them, with named pins found by
  selector, into `artifacts/admin-demo/shots` when packing with `-p:AdminDemoShots=true` (nuget.yml does). Every shot is
  also saved at the script's `WIDTHS` and listed under `sources` in `shots.json`, the site's `srcset`. A pin's
  selector must find exactly one visible element, or that pack (and CI, which captures them too) fails: move the pin (and
  tell the site if it is renamed). The scenes' own actions work on content kept in memory (`test/demo-scenes.test.ts`).
  The app never imports `demo/`;
  `pnpm test` typechecks it. A change to an operation the editor or review page calls may need its answer there too.
- The editor's saving (`packages/admin/src/model/patch.ts`'s `EditBuffer`, `src/editor/session.ts`) has a fast-check
  model test, `test/session.properties.test.ts`: a simulated host with the core's patch semantics and a second writer,
  and a second property for Undo in a field open over the page (it never changes what the other writer wrote, and nothing it writes is refused).
  Both hold the lists to their order, and the form's operations to items the draft they are based on has (`placedWithout`
  moves them beside the nearest one left when an unsent or refused item goes).
  A change to `entries.update`'s patch rules (ops, paths, refusals, conflicts) changes its host too; extend its
  commands when the editor gains a way to change content. `ARONIA_PROPERTY_ITERATIONS`/`ARONIA_PROPERTY_SEED` work
  there as in the .NET suites.
- The admin's rich-text editor (`packages/admin/src/editor/richtext`, M13-A) is TipTap with its schema named and shaped
  as the document format, so nothing converts: keep extensions open-source, MIT and pinned exactly, and keep
  `test/richtext-roundtrip.test.ts` green over `tests/fixtures/richtext` (a new node, mark or attribute in the format
  is one in `schema.ts`). The editor is made with `injectCSS: false` and no extension may render a `style` attribute
  (the CSP); its CSS is in `styles.css`. A node view with inputs keeps what it last wrote in local state
  (`ComponentView`): TipTap draws the new node a microtask later and a controlled input loses its caret meanwhile.
- The title rule exists twice, on purpose: `EntryLoader.Title` with `ContentTypeSchema.TitleFields` (core: the `[Title]`
  field, else the first text field with a value that every reader gets) and `packages/admin/src/model/title.ts` (the
  editor's heading follows the fields per keystroke). A change to one is a change to both and to
  `tests/fixtures/titles/cases.json`, which both suites run (`TitleFixtureTests`, `title.test.ts`).
- The slug rule exists twice, on purpose: `Routing.Slugify` (core) and `packages/admin/src/model/slug.ts` (the form's
  slug follows the title per keystroke). A change to one is a change to both and to `tests/fixtures/slugs/cases.json`,
  which both suites run (`SlugFixtureTests`, `slug.test.ts`).
- What a visibility group can be called is written twice, on purpose: `CreateToken.Validate` and `visitorHeader` in `@aronia-cms/client`.
  A change to one is a change to both and to `tests/fixtures/visibility/groups.json`, which both suites run (`VisibilityGroupFixtureTests`,
  `visibility.test.ts`). What a model may declare is stricter (`ARN0036`).
- The link rule exists twice, on purpose: `Markdown.IsSafeHref` (core) and `isSafeHref` in `@aronia-cms/richtext`. A change to one is a
  change to both and to `tests/fixtures/links/cases.json`, which both suites run (`LinkFixtureTests`, `richtext.test.ts`).
- The entry editor (`packages/admin/src/editor`, M12-A): every field editor is registered in `builtins.ts` (`{ kind,
  format?, component, labelling }`), and the form looks each field up there; add an editor there, never a branch on a
  kind in `Form.tsx`. Editors hold no content rules: they send values as patches through the editor session (`set`,
  `unset`, `ops` by item key, never `replacePart`) and show the core's warnings and refusals. `editorFlow` in
  `scripts/admin-shots.mjs` is its browser proof (two browsers, leases, uploads), run by `e2e-admin.sh`.
- `@aronia-cms/client/authoring` is generated from `docs/openapi/authoring.v1.json`: after regenerating the OpenAPI
  document, run `pnpm --filter @aronia-cms/client gen:authoring` and commit `packages/client/src/authoring.gen.ts` (a test
  fails while it is stale).
- CI (`.github/workflows/ci.yml`) runs exactly this with `ContinuousIntegrationBuild=true`: locked restore, build,
  test, `aronia codegen --check` in `samples/`, `pnpm install --frozen-lockfile`, `pnpm build`, `pnpm test`, the admin's
  `build-storybook`, the admin demonstration's screenshots, in a job of its own the
  suites and the template's E2E on SQLite with `e2e-sqlite.sh`, and the E2E scripts (`e2e-m1.sh`, `e2e-mcp.sh`, `e2e-admin.sh`, `e2e-sync.sh`, `e2e-testing.sh`, `e2e-razor.sh`, `e2e-cli-dist.sh`, `e2e-template.sh`, `e2e-efcore.sh`, `e2e-aot.sh`).
  It runs only when started by hand (`workflow_dispatch`; Actions minutes are limited).
- **The local gate is `scripts/gate.sh`** ([11](docs/spec/11-dx-testing.md#the-local-gate) has how it works). Full gates are what made every branch wait an hour, so
  there are two, and who runs which is a rule:
  - **One branch: the quick check.** While working, run the tests you touch (`dotnet test tests/X --filter …`, one Vitest file). Then commit and run
    `scripts/gate.sh` once: build, unit tests, the suites on SQLite, `pnpm test`, by the changed paths. That is all a branch needs before its review; never
    run a full gate, a whole suite by hand or every E2E script for one. A change to one flow runs that flow (`E2E_ONLY=… scripts/e2e-admin.sh`).
  - **A review** starts on the quick check's result (`scripts/gate.sh --plan` in any worktree with the same content) and runs only its own probing tests.
  - **Approved branches: one full gate together.** Whoever coordinates (never an implementer or a reviewer) merges the approved branches, 4–8 if there are
    as many, on `origin/main` into `gate/<name>` and runs `scripts/gate.sh --full` there: every suite on both storages, the timing tests one at a time, and the E2E
    scripts of the changed paths, side by side. The script refuses `--full`, `--all` and `--nightly` on any other branch than `main`, `gate/*` and `release/*`, and lets one run at
    a time in this clone. A batch of one is fine when nothing else is approved or it can't wait; that is the coordinator's
    choice, after the review. An implementer never renames a branch to `gate/…` to run a full gate on it.
  - **When the batch fails:** find the branch it comes from. Fix it in the batch if it's small, else take that branch out. Then run the quick check and the steps that
    failed (`--only a,b`), with those the fix can have changed; not everything again. A batch is ready to merge when each step of its full gate has passed.
  - Nothing goes to `main` before its batch's full gate. The last line names what a gate left out (`PASSED (left to nightly: …)`): say so in the pull request. A new E2E script,
    `src/` or `packages/` folder gets a row in `scripts/gate-lib.mjs`; a path no row knows runs every E2E script in the full gate.
  - `scripts/gate.sh --nightly` runs every step on `main`, with longer property runs and the load, upgrade and crash scripts (not `large.sh`, `security.sh`,
    `sqlite.sh` or `rehearsal.sh`). A release needs `--all` and benchy.
  - **E2E scripts run side by side in a gate**, so they share nothing they write. The gate sets `ARONIA_E2E_PREBUILT=1`: the script then skips the builds the
    gate has done and writes only under its own `artifacts/` folders (a publish goes to `artifacts/e2e-build/<name>`). `scripts/prebuilt.sh` holds the contract;
    by hand, without the variable, a script builds for itself. A new or changed script follows it: one that doesn't read the variable runs alone.
    A step that needs what only one can use takes a `nameLocks` entry in its row (`e2eRow` in `scripts/gate-lib.mjs`). `e2e-aot`'s admin browser run is nightly
    only, so a release's `--all` goes without it on purpose; `scripts/e2e-aot.sh` by hand runs it too.
  - **Never write a gate script or a lock of your own.** If someone stopped your full gate, ask whoever coordinates before you start another; an interrupted quick
    check may simply be run again. The queue is what keeps the worktrees of this clone from
    overloading the machine.
  - **A test with a tight time bound is a timing test**: `[Trait("Timing", "true")]`, or `[timing]` first in a Vitest name. The full gate runs those one at a time, outside the suites, since a
    busy machine fails them for nothing. Prefer counting (statements, steps, allocations) to measuring time, and give a time that only stops a hang 15 seconds or more.
  - A test the gate calls flaky (it failed, then passed three times alone) gets an issue.
- Restore uses nuget.org only (`DisableImplicitLibraryPacksFolder`): a source-built SDK (Fedora's, for one) carries `library-packs` copies of
  `Microsoft.NET.ILLink.Tasks`/`Microsoft.DotNet.ILCompiler` that hash differently, which
  broke CI's locked restore. Their versions follow the SDK's runtime (10.0.16 now, the same in CI); after an SDK
  update, restore with `--force-evaluate` (and `-p:PublishAot=true` on `src/Aronia.Cli` for its AOT lock file).
- On some Linux setups (rootless Podman, a source-built SDK), set `MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0` in shells that run dotnet (the
  E2E script does), and run `dotnet build-server shutdown` when done.
- `tests/Aronia.PropertyTests` is the property-based suite (CsCheck): random programs over localized `note`
  entries (draft and changeset writes in two locales with component lists and nulls, publishes, conflict resolutions,
  abandons, unpublish, delete, restore, delete and restore recorded in changesets, scheduling and the worker, review
  requests), checked against an in-memory model (`NoteModel`,
  which predicts every refusal's reason) and storage invariants after every step; route programs (moves, renames,
  mounts) checked against the route invariants; and concurrent rounds of both (`ConcurrentProperties`), where the model
  must explain each round in some order (linearizability). `UrlHistoryProperties` moves reference prefixes and a mount over a few
  paths and checks that every URL a page ever had leads to the page that had it last, published and in the changeset's preview. Its `Join` brings a
  category and the mount to one path, where the model says whether two pages would share a URL (`AnchorCollisions`, `Invariants.SharedUrlsSql`). The note programs also make throwaway entries in changesets
  (`CreateIn`) and run the search indexer after every step, checking the draft search documents against the draft
  documents (`Invariants.CheckDraftSearchAsync`), so a removal path that forgets a derived table fails there.
  `ARONIA_PROPERTY_ITERATIONS=300` runs them longer; a failure
  prints a seed that `ARONIA_PROPERTY_SEED` replays. Extend `Programs` and `NoteModel` when a change adds a way to
  change content.
- **There are two storage providers** behind `IStorage` ([ADR 0036](docs/adr/0036-sqlite-as-a-second-storage-provider.md)): `Aronia.Postgres`, the
  reference, and `Aronia.Sqlite`, for small sites in one process (how to run one: [02](docs/spec/02-architecture.md#sqlite-storage); its design:
  [docs/plans/sqlite.md](docs/plans/sqlite.md)). **A storage change isn't done until both have it and the suites pass on both** (on Postgres and SQLite, in the batch's full gate; a branch runs its own tests on both).
  - `ARONIA_TEST_STORAGE=sqlite dotnet test tests/Aronia.IntegrationTests` (and `PropertyTests`, `Razor.Tests`, `Cli.IntegrationTests`) runs a suite on
    SQLite, with no container. `tests/Aronia.Sqlite.Tests` always does; it has its own entry point (`Program.cs`), since some tests start
    the test program as a second process.
  - A test about Postgres itself (its plans, locks, migrations, a second process) starts with
    `Assert.SkipWhen(SqliteTestStorage.Selected, "why, and where its counterpart is")`. If its rule holds on SQLite too, write the counterpart in `Aronia.Sqlite.Tests`.
    Prefer asserting through operations or the storage contract, which needs neither. A test's own SQL goes through `Database.*` or `TestDb`
    (`tests/Aronia.TestStorage`), which respell Postgres SQL; give both spellings with `TestDb.Of` where that isn't enough.
  - A change to the system schema is a new file in both `Migrations` folders (in one, when the other has nothing like it: a setting of a Postgres function, say), numbered on from the baselines (Postgres' 0021, SQLite's 0009; a number another branch took is skipped, never reused), after which older versions refuse to start on the database
    (`NewerDatabase` in the core, asked by both providers' migrators; `Aronia:Storage:AllowNewerDatabase`, [02](docs/spec/02-architecture.md#rolling-back-aronia)). A new or changed index on SQLite is also a row in `Statistics.cs`. SQLite plans by those numbers alone: a table without any
    is read by whichever index comes first. `ManyPagesTests` counts each statement's steps when a page or mount with many pages below it moves, with changesets approved, and when many pages of one parent are published; give a new way to move pages a line there. A change to an invariant
    in `Invariants.cs` is a change to `SqliteChecks.cs`, and an answer both storages must give alike can be a fixture
    (`tests/fixtures/entries-find`, written on Postgres with `ARONIA_UPDATE_SNAPSHOTS=1`).
  - What is written once per provider, and changes in both: what a content store makes at commit (`refresh_entry_find_keys`; `SqliteContentStore`'s
    `FindKeyEntries` and `InsertFindKeys`), who a visibility admits (`visibility_admits`; `SqliteDb.Admits`), a document's head
    (`document_head`; `DocumentHead.Sql`: read `sys` and an asset's `blob` and `alt` from `head`, never from `doc`, [05](docs/spec/05-storage.md#document-heads)), a field's value and comparisons in SQL
    (`DocumentSql` and `QuerySql`), published and preview relations and routes (`QuerySql`, `RouteSql`), counts by a field's values (`QuerySql.CompileCounts`), the tree's walk (`TreeSql`; `TreeWalk`),
    which approved changesets a change can stale (`GetApprovedChangesetIdsAffectedByEntriesAsync`; a new kind of edge goes in both and in `AffectedChangesetTests`), and full-text search: Postgres' own
    functions against `SearchText`, `SearchTerms` and `WordForms`, and the EF Core bridge's SQL (`PostgresBridge` and `SqliteBridge`'s
    `Published`, the field translators, decimal guard and type mappings). A change to what `SearchText` makes of a text raises `SearchText.Version`.
  - On SQLite a session inside another joins its transaction, and whoever writes is the only writer: do slow work (HTTP, files, email) before the first write or
    after the commit.
  - A site's tests use `AroniaSqlite.UseInTests()` (`Aronia.Testing`); `dev.storage` in `aronia.json` tells `aronia dev` and the AppHost to start no
    container; the template's `--storage sqlite` sets all three.
  - `scripts/e2e-sqlite.sh` is its end-to-end proof: the published sample host in Production on a file, seeded by the CLI, the built front end on it,
    a second process refused, publish, preview, search, upload, webhook, `storage.backup`, SIGKILL, restore, and the site moved to Postgres and back by
    environment sync, every page compared (that part needs podman; `ARONIA_E2E_SQLITE_MOVE=0` skips it). Ports 5206, 5207, 3206, 3207 and
    55452 (`ARONIA_E2E_SQLITE_{CMS,OTHER,WEB,HOOK,PG}_PORT`). `ARONIA_E2E_STORAGE=sqlite` runs `e2e-template.sh`, `e2e-admin.sh`, `e2e-razor.sh` and `e2e-aot.sh` on SQLite.
  - `scripts/stress/sqlite.sh [load|small|kill|copy|power]` is its stress harness: a load with editors and publishes, the same in a container of 256 MB,
    SIGKILL during publishes, uploads and backups, copies taken under SIGSTOP, and power cuts rebuilt from a recording of the host's writes and syncs (strace). Port 5216
    (`SQLITE_PORT`), results in `artifacts/stress/sqlite/<time>/` and [docs/perf/sqlite.md](docs/perf/sqlite.md).
- `ARONIA_TEST_LOG=<file>` makes test hosts append their warnings and errors to a file: the cause of a 500 a test sees.
- Schema plans: a model change shows up as plan steps (`schema.plan`). Integration tests pretend the database applied an
  older manifest (`SchemaPlanTests.PretendAppliedAsync`), with content stored the old way, then apply. Destructive
  steps need `allowDestructive` (and a confirm token from the dry run). Schema actions reshape storage under the
  publish lock without changing published values; anything that changes routes or values goes through `Publisher`.
  What a step finds stored is asked once the plan's entries are locked (`SchemaApplication.LockAsync`): draft writes don't take the publish lock (`SchemaConcurrentDraftTests`).
  Entries made after that aren't in the plan's judgement: a step that removes stored values asks what it removed them from and throws `JudgeAgain`, which rolls back and
  runs the operation again (`ProblemException.RunAgain`). A new step that drops something does the same, but only for what the analysis would then find
  (`SchemaAnalysis.HoldsRemovedAsync`), never for a step that only reshapes: a host that goes on making entries would use up the four attempts.
  Plans write through the operation handlers. An operation that writes many entries locks them all up front (`LockEntriesAsync`; an entry lock the
  transaction already holds is re-entrant, so the handlers' own locking after that is a no-op).
- A text an index holds needs a bound, which Postgres' btree indexes have (2 704 bytes an entry) and SQLite's don't (#582): a field's is `FieldValues.MaxIndexedBytes`
  (`FieldSchema.IndexesText`; `FieldValues.Check`, and `SchemaAnalysis` for a step that makes an index), a path's `RoutePaths.MaxBytes`. A new index over text someone
  writes, a second one on the same field included, goes by one of them or cuts it, and joins `IndexedTextTests`, whose texts are random: what compresses fits by luck.
- A stored key can have changed hands (#345, [04](docs/spec/04-schema.md#reading-old-versions)): whatever reads a version's stored `Data` runs `SchemaHistory.Rekey`
  with its schema hash first (`EntryLoader` does for what it loads), and stamps new versions with `ctx.VersionHash`. What finds stored values by key in SQL or
  in versions as written asks `FieldSchema.VersionKeys`, what reads rekeyed values, drafts or documents `ReadKeys`, and names in input `GoesBy`. Drafts and documents carry no
  revision, so a plan step that gives a key away rewrites both. `SchemaPlannerTests`' random programs of renames, removals and reuse check every version, draft and document;
  `ReusedFieldKeyTests` the surfaces. An enum member's key is the same (#352, `SchemaHistoryData.MembersTaken`, by field, since a field can move to another enum; `ReusedEnumMemberTests`), but nothing in a draft is moved for it afterwards. A removed component type's record stays (#419, `SchemaHistoryData.Removed`) until a type has its key or names it, which is refused where a value could be misread (`SchemaPlanner.PlanFormerTypes`; `LateComponentRenameTests`). What nothing
  stored can tell apart is refused, whatever is stored: a field renamed in the deploy that gives its key to another (`SchemaPlanner.ReusedAtOnce`), and plain object classes with different key histories that become one (`PlanMergedObjects`).
- Entry and changeset locks are advisory and must be taken before a transaction's first write (the store throws
  otherwise; ADR 0022). Resolve the write target with `WriteTargets.ResolveAsync(..., entry: id)`, which takes the
  locks in order, then load the entry without locking again.
- Entry locks ([ADR 0022](docs/adr/0022-event-consumers-read-in-transaction-order.md#many-entries-179)): every `LockEntriesAsync` also tries for a share of one
  covering lock, and takes it exclusively, instead of a lock per entry, above a quarter of the server's lock table. A writer without its share throws `EntriesBusyException` (`IStorage.IsEntriesBusy`),
  and the executor waits without a connection for a turn (`IStorage.WaitForEntriesAsync`; the process's `EntryQueue`, a third of the operations pool, in order) and
  runs it again in that turn (`BeginAsync(turn)`): its first `LockEntriesAsync` is one statement that waits in Postgres' queue for the share (two seconds) before its entries,
  then for each entry at most `deadlock_timeout` / (2 × entries), so it gives up before a holder of one that waits for the covering lock looks for a deadlock. Up to `Aronia:Storage:EntriesWait` in all, then it answers `entriesBusy` (a run's chunk waits on); a loop outside the executor that locks entries
  treats it as transient. Lock many entries with one `LockEntriesAsync`, never in a loop,
  and take no other advisory lock per entry (Postgres' lock table would run out). Take the publish lock before entry locks: the store throws otherwise. `ManyEntryLocksTests` runs
  on a server of its own with a tiny lock table; its `A_plan_moves_40000_pages` (`ARONIA_PERF=1`) measures a plan over many pages.
- A model project that uses `JsonElement` on purpose silences `ARN0023` with `NoWarn` (generator diagnostics ignore
  `#pragma`).
- Every path that revokes tokens calls `ChangesetReviews.VoidRevokedAsync` in its transaction (approvals given with a
  revoked token are voided for good; `moveState: false` where the transaction holds a user's access lock exclusively,
  see ADR 0022's lock order). A new revoking path must call it too; never purge a token's row, revoked or not, that stored
  work still names: what comes to store an `Actor` to act as later joins `PruneOAuthTokensSql`, in both storages.
- `entries.find`'s sort keys (`entry_find_keys`, M11-A2) are derived: `refresh_entry_find_keys` is
  their definition on Postgres, `SqliteContentStore.FindKeyEntries`/`InsertFindKeys` on SQLite, and the content store calls it at commit for the entries a transaction wrote. A new writer of
  entries, parts, drafts, versions or documents must reach that bookkeeping (go through the store's write paths); the
  property suite's `FindKeysSql` invariant fails otherwise. `EntryFindBenchmark` (`ARONIA_PERF=1`) measures it
  (docs/perf/v2.md).
- Which layer a revision was written in is read from the event log (`IEventStore.IsRevisionOfAnotherLayerAsync`, both providers; [06](docs/spec/06-api.md#concurrency-and-idempotency)),
  and a `baseRevision` of another layer is refused. So a write to a draft takes a revision for one layer only and emits `entry.draftSaved` (or
  `changeset.entryAdded`) with it, in the order of the entry's revisions; a number every view may show (a publish's, a schema plan's) has no such event.
  The property suite's `RevisionModel` holds it.
- Edit leases (M11-D, `EditLeases`, docs/spec/13-admin.md#edit-leases): every draft write to a part checks its live
  leases with `EditLeases.CheckWriteAsync`, called from the core's draft-writing helpers only (`EntryWrites.SaveDraftAsync`,
  `DraftDiscards`, `Forking.WriteForkAsync`), never from handlers; a new way to write, discard or fork drafts goes
  through them or calls it. Others' leases become `ctx.Warn` (`leasedBy`), which the executor attaches to results that
  implement `IWarningResult`: give a new write result `Warnings` and that interface. With `Aronia:Leases:Blocking` the
  check refuses (`draftLeased`). The property suite's `NoteModel` predicts both (`ProgramRunner(host, blockingLeases)`);
  extend it with a new draft write path.
- The host's own pages and emails (`Aronia.Identity`, `UserAccounts`) take every word from `HostText.resx` and
  `HostText.nb.resx` (`src/Aronia.Core/Localization`): a page through `PageText` (`t["Key"]`, `t.Html` encodes the
  template and takes encoded arguments), a problem a page shows as a `HostMessage` (key and arguments; its English is
  what logs and the API see), an email in the recipient's `users.language`. Add a key to both files with the same
  placeholders (`HostTextTests` fails otherwise, and on a key the code names that doesn't exist); developer-facing
  protocol errors (token, register, revoke, client metadata) stay English. Norwegian wording follows `packages/admin/src/i18n/nb.ts`.
- Every draft write goes through `EntryWrites.SaveDraftAsync`, which first runs the autosave history
  (`Checkpoints.AutosaveAsync`: the draft as it stood becomes a checkpoint when it was last written in an earlier bucket
  of `Aronia:History:AutosaveInterval`). Writes that aren't edits (schema actions) pass `autosave: false`. Checkpoints
  share the part's version numbers, so a test that counts version numbers after moving the clock sees them. Restoring a
  version is a patch through `UpdateEntryHandler.ApplyAsync`; keep it that way (field permissions, validation, merge).
- Draft documents and a preview stack's overlay share one projection: `DraftProjection.BuildAsync`. A layer writes
  what it builds; `StackOverlayBuilder` merges an entry's drafts across a stack's layers and builds from the merge,
  per request. Change how drafts project there, and keep `QueryProperties`' preview-equivalence test green
  (`ARONIA_PROPERTY_ITERATIONS=300`). The overlay loads its entries in bulk (`IContentStore.GetEntryInputsAsync` and
  `EntryLoader.Load(ctx, inputs, layer)`, the same view `LoadAsync` builds) on the Query pool; don't add per-entry
  queries to it. `OverlayBenchmark` (`ARONIA_PERF=1`) measures it by overlap.
- Structured data (`packages/client/src/jsonld.ts` and `JsonLdGraph` in `src/Aronia.Core/Reading`,
  [07](docs/spec/07-frontend.md#structured-data)): the graph is defined by `tests/fixtures/jsonld/cases.json`, which both run
  (`jsonld.test.ts`; `FixtureTests` in the Razor tests). A change to a node, an id or what is left out is a change to the cases
  first. Nothing about schema.org goes in the content model, the API or the admin.
- The stega codec is written three times, on purpose: `Aronia.Content.Stega` (the engine's marking, and `Unmark` on
  writes), `@aronia-cms/preview`'s `stega.ts` (the overlay; re-exported by the adapters) and the clean rule
  `withoutMarks` in `packages/client/src/marks.ts` (the client can't import the preview package, which depends on it).
  A change to the mark's form or the clean rule is a change to all three and to `tests/fixtures/stega/cases.json`,
  which every suite runs (`StegaFixtureTests`, `stega.test.ts`, `marks.test.ts`).
- The page cache limit's rule ([07](docs/spec/07-frontend.md#cache-limits)) is written twice, on purpose: `applyCacheLimit` in `@aronia-cms/client`'s `cacheLimit.ts` and
  `CacheLimitRules` in `Aronia.Razor`. A change to one is a change to both and to `tests/fixtures/cache/cases.json` (`cache-limit.test.ts`, `FixtureTests.CacheLimits`).
  The adapters mark a limited page `Aronia-Limited` for `createTagCache` and take it off the answer.
- A site's protective headers ([09](docs/spec/09-security.md#a-sites-pages)) are written twice, on purpose: `packages/client/src/security.ts` (the TanStack Start and Astro adapters) and
  `Aronia.Razor`'s `SiteHeaders`. A change to one is a change to both and to `tests/fixtures/security/cases.json` (`security.test.ts`, `FixtureTests.Security`). The policy is opt-in (`contentSecurity`; who may frame the site is `frameAncestors`, with or without it), and
  every starter and sample opts in, so nothing they show may need an inline script; no nonce may reach a visitor (pages are cached). `scripts/site-browser.mjs` (`checkSite`) is the browser's proof:
  `e2e-template.sh` and `e2e-razor.sh` run it on each front end, in development and built; a new starter page joins its list there.
- An npm version enters `pnpm-lock.yaml` three days after its release at the earliest (`minimumReleaseAge`; a frozen install fails on a newer one): the urgent exception is in
  [CONTRIBUTING.md](CONTRIBUTING.md#dependencies).
- Where a component's fields are addressed for editing on the page is written three times, on purpose: `StegaMarker` (the engine's
  marks), `ViewOf.ScopeOf` (`Aronia.Razor`) and `componentScope` in `@aronia-cms/preview`'s `editable.ts`. A change to one is a
  change to all three and to `tests/fixtures/addresses/cases.json`, which every suite runs (`AddressFixtureTests`,
  `FixtureTests`, `addresses.test.ts`). React's and Astro's component lists get theirs from `componentEdit`
  (`packages/preview/src/views.ts`), so a view never builds an address: give it `edit`, in the samples and starters too.
- Markdown is parsed twice, on purpose: `fromMarkdown` in `@aronia-cms/richtext` and `Aronia.Content.Markdown` (server-side
  `{ "$markdown" }` input). A change to one is a change to both and to `tests/fixtures/richtext/markdown`, which both
  test suites run. Both must stay linear in their input: no recursion input can deepen past `MaxNesting`, no rescan
  per character (use the bracket stack, `TextIndex` and the delimiter stack), no regex that backtracks, whitespace
  only through `IsSpace`/`isMarkdownSpace`. `markdown/adversarial/cases.json` times both; add a case for any new
  construct's worst input. The scratch parity harness idea (feed the same inputs to both and diff) is cheap to redo.
- Derived draft routes (`draft_routes` with `derived_from`: a page's path in a layer that moves something above it) are written by
  `DraftProjection.SaveDerivedAsync` only, as differences, under `LockDraftRoutesAsync` (ADR 0022: a publish or discard takes it for
  every layer, a write that moves pages in a layer for that one), taken before any draft document is written. A refresh derives
  its own entries' rows (`DeriveForAsync`, from each page's ancestors in bulk); the whole subtree is derived only when the moved page
  itself is written. `DerivedDraftRouteTests` counts the round trips and holds a rename against a publish. On Postgres, what asks for a list of
  entries' draft routes in a layer, site or locale goes through `DraftRoutesOf` or `DeleteDraftRoutesOf` (`PostgresContentStore.Routes.cs`), never a join with a list of keys: a move has
  often just written them all, so the statistics are from before (`StaleStatisticsTests`).
- A path and a page's depth have limits (`RoutePaths.MaxBytes`, `MaxDepth`), since both are indexed: publishing refuses what goes beyond them (`Routing`), a draft route is written
  as none (`DraftProjection.Bounded`), and creates and moves ask the layer's depth (`GetTreeDepthAsync`, `IsTreeDeeperAsync`). What stores a path in a new way goes through one of these (`PathLimitTests`).
  What is beyond a limit already is refused only when a change takes it further (`FutureState.WasPathAsync`, `WasDepthAsync`), and a schema plan never refuses (`FutureState.Reroutes`): `DeepTreeTests`
  put such a tree in the database and predict each random move and rename. The property suites' trees and paths stay far below both limits.
- Never recurse over parents, children, references or terms: content decides how many levels there are, and a stack overflow ends the host. Climb with a loop (and one read for the whole way
  up, not one per level), then work back down.
- Every change to published state goes through `Publisher` (prepare after-states, validate against a `FutureState`,
  check scheduled changesets with `ChangesetPublishing.GuardScheduledAsync`, write). Don't add a second publishing
  path. Since M10-D it is batched (the publish bar, [docs/perf/v1.md](docs/perf/v1.md)): plans load in bulk
  (`GetEntryInputsAsync`), validation prefetches routes, holders and anchors (`FutureState.PrefetchRoutesAsync`,
  `PrefetchHoldersAsync`), a check asked for each entry never goes through the values of every entry the state overlays (index them once in `FutureState`, dropped by `Apply`; `FutureStateCostTests`), and `WriteAsync` reads everything its writes need once (`GetPublishInputsAsync`, kept current
  by `PublishWrites`) and defers its writes (`IContentStore.DeferWrites`: statements whose result nothing reads go as
  one `NpgsqlBatch` before the session's next statement of any store, at `FlushWritesAsync`, or at commit). Keep reads
  out of the per-entry write loop: a read there flushes the batch and costs a round trip per entry (count statements
  with a throwaway counter in `PostgresStoreBase` and `QualityBarBenchmark` when in doubt). Store writes whose result
  isn't read use `WriteAsync`, everything else `CommandAsync`/`ExecuteAsync` (which send held-back writes first);
  draft documents are projected again once, after all writes (`DraftProjection.RefreshAsync(ctx, ids)`).
  `FutureState` is laid over by several changes in turn (scheduled changesets): what one of them moves without changing it is in the state for the next as
  a section (`FutureState.Sections`, looked up through `StoredPaths`), and pages planned before follow a later move (`Routing.FollowRoutesAsync`). Whether
  a change moves a page is asked of the state before it (`WasAtAsync`), never of what is stored alone. A new way a
  publish moves URLs must be in both. `ScheduledMoveTests` hold both orders, and `ScheduledMoveProperties` predicts every refusal.
- GraphQL (`src/Aronia.GraphQL`, served since M9-B1) is a second syntax for the same engine: `GraphQLExecutor` parses and
  validates with Hot Chocolate (`HotChocolate.Language`, `HotChocolate.Validation`, `HotChocolate.Types.Mutable` for the
  SDL model; never its executor or `HotChocolate.Types`), compiles each root field to the engine call REST makes with a
  `Selection` (unchecked, a field's sub-selection sits in both `Expand` and `Nested`, as `SelectParser.Parse` leaves it),
  and projects the REST-shaped result. Rules and limits stay in the engine; a GraphQL feature that needs one adds it
  there for REST too (as per-entry-type selections, `Selection.ForEntryType`). Its tests are in
  `tests/Aronia.IntegrationTests/GraphQL` (on the sample model, `SampleContent`); `GraphQLBenchmark` (`ARONIA_PERF=1`)
  measures its overhead (docs/perf/m9-graphql.md). The schema is written by `Sdl/SdlWriter` from the manifest's JSON;
  the same files compile into `Aronia.Generators` (netstandard2.0: no ranges, `GetValueOrDefault`, `TryAdd` or
  `string.Contains(char)` there), which emits `aronia.graphql.g.cs`, and the model build writes `aronia.graphql` beside
  `aronia.schema.json`: commit both after a model change (the starter's too: build a scratch project over its model
  file, or a generated project). Its names follow 06's naming rule; a collision is `ARN0027`. Which fields a count goes by is one rule,
  `CountableFields` (`src/Aronia.Core/Query`), compiled into the engine, the schema writer wherever it runs and the analyzer of typed reads. The endpoint is
  `GraphQLEndpoint` in `Aronia.AspNetCore` (in `QueryApi`'s list; `Aronia:GraphQL` options). Test hosts run in
  development, so ad-hoc documents and introspection are on; `Aronia:Environment=test` with
  `Aronia:Authoring:DevelopmentToken` null turns them off. A change to the limits keeps `GraphQLLimitTests`' adversarial
  set refused within its time bound; add a case for a new construct's worst input. The shape walk (`GraphQLShape`)
  counts every selection it visits, followed or not: keep every step of it a counted one, so its work stays bounded by
  `MaxSelections`.
- Trusted documents (M9-B2): `graphql.registerDocuments` lives in the core (`Operations/GraphQL`) and checks documents
  through `IGraphQLDocumentChecker`, which the host registers as the `GraphQLExecutor`; ids are the lowercase hex SHA-256
  of the exact text (`GraphQLDocumentIds`), never a normalized form. The executor keeps texts by id and parsed,
  validated documents per id and read schema hash (`Trusted`); a request with `DocumentId` skips parsing and validation
  but still coerces variables, compiles and checks the cost budget. Only ad-hoc documents are gated
  (`GraphQLEndpoint.CheckAdHoc`). Tests: `GraphQLTrustedDocumentTests`; outside development use `Aronia:Environment=test`
  as above (a token with the `admin` scope registers).
- Codegen's GraphQL outputs: the CLI compiles `src/Aronia.GraphQL/Sdl/*.cs` in as source (the CLI still references no
  Aronia assembly) and computes the introspection from that SDL (`GraphQLIntrospectionWriter`, with its own lexer,
  `GraphQLSyntax.cs`); `GraphQLDocuments` extracts documents (outside comments and quoted strings) and assembles each
  named query with its fragments. The sample's `codegen.graphql` makes plain `aronia codegen` (in `samples/`) write
  `web/src/aronia.introspection.gen.ts`, `aronia.documents.gen.ts` and `aronia.documents.json`: regenerate and commit
  them after a model change or a change to the front end's GraphQL documents (`GraphQLCodegenTests` and `codegen
  --check` fail while they are stale; the introspection snapshot is `GraphQL.Introspection.Sample` in Aronia.Cli.Tests).
  `GraphQLCommandTests` compares the introspection with the host's own; keep them equal.
- `GraphQLProperties` (property tests) is the REST/GraphQL equivalence suite: it renders one random selection in both
  syntaxes and compares the answers in a shape derived from the selection. Extend its field catalog (`LandingFields`,
  `ArticleFields`, …) when the test model or the GraphQL projection gains a kind; `ARONIA_PROPERTY_ITERATIONS=300`
  runs it longer.
- Rate limits (M10-A): the limiter is the core's `RateLimiter` (`Aronia:RateLimits`, per process); a surface names its
  policy with `RequireRateLimit(policy)` on its endpoints (a group's, then an endpoint's own; the counting wraps the
  request delegate in a finally convention, so it runs before the endpoint's own wrappers, MCP's authentication
  included). A new surface (or a module's endpoints) picks a policy the same way; never count inside a handler. Test
  hosts run in development, where limits are off: set `Aronia:RateLimits:Enabled=true` and a non-loopback
  `RemoteAddress` (loopback is exempt in development unless the request carries forwarding headers) to exercise
  them (`RateLimitTests`, `M10BFixTests`). A token counts against its actor only on a policy whose API accepts it
  (`RateLimiting.Keys`; read and preview tokens as themselves); anything else counts against its network and its prefix
  (an IPv4 /24, an IPv6 /48). The request's counted keys reach the engine as `ReadScope.RateKeys` (the `search` policy
  for new query embeddings). The per-flow security throttles (`HitThrottleAsync`) stay in Postgres; key any per-IP one
  on `ClientNetwork.Of(ip)` (an IPv6 /64).
- Restored mode (M10-B): `EnvironmentState` (a startup task) stamps a database with the host's environment name and
  kind; anything that goes out (jobs, webhooks, email, embedding calls, blob fall-through) asks
  `AllowsOutboundAsync`/`OutboundAllowed` first; add that check to any new outbound path. Test hosts stamp their own
  clone (templates are made without a `HostInfo`); simulate a restore by changing `aronia.environment` and calling
  `RestartAsync` (`RestoredModeTests`). Every Production host started over a development database (as `e2e-m1.sh`
  does) reports `restoredOutboundOn` and keeps working.
- Environment sync (M10-B, `src/Aronia.Core/Sync`): `SyncApplier` applies pages as plans through `PlanExecutor`, after
  locking every entry the steps touch and before anything is written (blob rows for fall-through included; read blobs
  with `GetBlobAsync`, not the key-share-locking `GetBlobsAsync`, before those locks). Publishing a sync changeset is a
  separate step at the start of a call (`FinishAsync`), so the publishing pipeline takes its locks first. Tests run two
  hosts (`SyncTests`: the source with `listen: true`, the target configured with its URL and a `content:read` token);
  the source's feed trails its commits, so wait on `sync.changes` after the target's cursor before pulling. Since
  M10-B2: before the plan, the applier restores deleted entries in the changeset (`EntryLoader` lets a layer that
  records an entry's restore draft it), forks parts unpublished here into it (`changesets.addEntry` from shared) and
  removes the changeset's drafts of parts coming down; anything it writes before `PlanExecutor.ApplyAsync` comes after
  `PlanExecutor.LockAsync`, and a settlement of a changeset a person published (`SettleAsync`) is written after the
  page's locks too. `sync.fetchFiles` (`aronia sync files`, #196) fetches every blob that still falls through (`metadata.fallthrough`)
  and that its asset uses, a page a call: `FetchSyncFilesPreparer` reads the rows and fetches before the executor opens the
  transaction (`IOperationPreparer`, `OperationContext.Prepared`: slow work that writes no storage, once per call), and the handler
  only writes (touch, `removed_files` for a blob collected meanwhile, removing the metadata). A restricted asset's file is fetched
  with the `access` the source's `sync.changes` signs for the source's `Token` (`SyncBlob.Access`).
  `FinishAsync` validates an open changeset first and removes the entries publishing's problems name
  (`ProblemException.Entry`, set by `Publisher.ValidateAsync` and `Routing.PlanAsync`), then publishes on the next
  step. `sync.readPersonalData` is an explicit permission (`Permissions.Explicit`: `*` doesn't stand for it; the local
  developer holds it); a test source that should send personal data runs in development or grants it in a role.
  M10-C1: a sync changeset that goes to review (or is found waiting) records the hash each entry will have once it
  publishes (`sync_pending_bases`, computed with `Publisher.Prepare`); settling one a person published takes those as
  the bases, never the entries' state when the next sync runs (an edit made after that publish must stay a conflict).
- Images (M10-A): every upload and render checks `ImageLimits.Check` on the header the processor's `Probe` reads
  (frames, decoded bytes), after `ImageParts.Check` counted the file's segments, chunks or boxes; keep new decoding paths behind both. AVIF encodes take an `AvifBudget` slot (non-blocking for
  requests, which fall back to WebP with `no-store`; blocking for the `transforms.avif` job). Tests: `MediaAvifTests`
  (hold the budget with `AvifBudget.TryEnter()` to force the fallback; run the job with `JobScheduler.RunPendingAsync`).
- The EF Core bridge ([10](docs/spec/10-platform.md#ef-core-beside-aronia)) is `src/Aronia.EntityFrameworkCore` (what both
  storages share; a storage's part is a `BridgeProvider`) with `.Postgres` and `.Sqlite`. It reads the read model and never
  writes Aronia's tables. On Postgres field expressions are defined by `Aronia.Postgres.DocumentSql` (the
  schema plan's indexes and `QuerySql` use it); `FieldTranslatorPlugin` builds the same SQL as an EF Core expression tree
  (it can't call `DocumentSql`), so a change to `DocumentSql.Scalar` or `DocumentSql.SortKey` is a change to the plugin too.
  On SQLite `AroniaSqlGenerator` writes `Aronia.Sqlite.DocumentSql`'s own text (and `NULLS LAST`/`FIRST` on orderings by
  content), and `AttachedContent` attaches Aronia's file to the app's connections, read-only and no other way (anew after a host
  takes that file again, `ProcessLock.Generation(path)`; per-open work is cached by Aronia's file, so keep it cheap).
  `BooleanGuard` makes a stored boolean a SQL boolean where SQL needs one (a plain equality in filters, so the index holds),
  and changes a node only when a stored boolean goes into it. `ContentTextGuard` refuses, on every statement of the
  translated SQL (`TranslatedStatements`: split collections' selects sit in the shaper) and by type mappings, a content
  instant, decimal, time or id meeting another text form (EF Core's own), or being cast or computed with, and it compares
  bool, date and string values, lists and the app's converters by what writes them. What is content is where a value comes
  from (unknown counts as content), never what a mapping writes, a statement that reads none is left alone, and two app
  values compare when the same converter, or none, writes both: never decide that from what a converter does to sample
  values. A new way for two expressions to meet in SQL gets a case in `Meet`'s callers, and a new kind of value
  SQLite holds as text of its own a `Kind`. Its tests are
  `EntityFrameworkBridgeTests` on both storages and `Aronia.Sqlite.Tests`' `EntityFrameworkTests`.
  A direct `OrderBy`/`ThenBy` (and descending forms) on `d.Field(x => x.SomeText)` of a `[Sortable]` text field is
  rewritten before translation (`FieldRewriter`) to `AroniaFunctions.SortKey`, the stored key column
  `nullif(sort_keys ->> 'key', '!!') COLLATE "C"` (`Published<T>` selects `sort_keys` internally); every other shape
  reads the value and the database's collation. Decimal fields are
  refused in ordering comparisons, sorts, `MIN`/`MAX`, sums, arithmetic and any function on the translated SQL
  (`DecimalGuard`, which wraps each provider's postprocessor), not on LINQ shapes. `Published<T>` refuses a context whose
  postprocessor or SQL generator was replaced (`BridgeProvider.CheckServices`): a new service the bridge needs joins it. `Published<T>` mirrors each storage's
  `QuerySql.From` in which documents it shows (site or shared, one per entry through the fallback chain, visibility after it):
  a change to that changes both. On Postgres the SQL is the same shape (`DISTINCT ON`). On SQLite they differ on purpose:
  the bridge's chain is an `OR` branch per locale and site with a `NOT EXISTS` of the earlier locales, one `SELECT` that
  SQLite merges into the app's statement, where `QuerySql.From` ranks with `row_number()`. Its `unlikely()` keeps SQLite
  seeking the branches; a change there is checked against plans for chains of two to five. `EntityFrameworkBridgeTests`
  check the SQL shape and, with `EXPLAIN`, the indexes;
  `d.Field(...)` is rewritten before compilation (`FieldRewriter`) and translated by `FieldTranslatorPlugin`, whose
  nested `JsonTraversal` calls must keep rendering as chained `->` (the test fails otherwise).
- Vector search (M10-A, `src/Aronia.Search.Vector`): the package makes its own tables at startup (`VectorStartup`, an
  `IAroniaStartupTask`), never in the system migrations; the SQL that ranks lives in `Aronia.Postgres`' `SearchSql`
  (`Nearest`, and the fusion in `Compile`) beside full text, so read sources and visibility stay in one place. The provider never gets
  `[PersonalData]` or a field with a visibility (`EmbeddedFields`, remembered in `vector_meta.fields`: a change removes chunks, then builds again). Its
  tests need pgvector: start hosts with `server: await AroniaPostgres.GetVectorAsync()` (a second container,
  `docker.io/pgvector/pgvector:pg18`, `ARONIA_TEST_PGVECTOR_IMAGE` overrides) and register a fake
  `IEmbeddingGenerator<string, Embedding<float>>` (`ConceptEmbeddings`); call `VectorIndexer.RunAsync` as you would
  `SearchIndexer.RunAsync`. After a change to the generator (or the SDL writer it links), run `dotnet build-server
  shutdown` before building the model projects: the compiler server keeps the old generator loaded and the committed
  `aronia.graphql` files would not change.
- Query API caps live in the engine and the endpoints, shared by REST, batch and GraphQL: `QueryOptions.MaxWhereTerms`
  (counted in `QueryParser.ParseWhere`) and `MaxRequestBytes` (POST bodies, `AuthoringEndpoints.ReadBodyAsync(context,
  limit)`).
- A regex that validates a whole value ends in `\z`, never `$`, which in .NET also matches before a final newline (`"main\n"`). A pattern written with `$` by
  others or for JavaScript too (`[Pattern]`, an input schema's `pattern`) is matched through `PatternEnd` (a text that ends with a newline must match with another after it too). `TrailingNewlineTests` check the surfaces.
- JSON from a request is parsed with `RequestJson.Parse` (`src/Aronia.Core/Json`), never `JsonNode.Parse`, which takes bytes that aren't UTF-8, half a surrogate
  pair and a property given twice and throws when they are first read (a 500). Stored JSON keeps `JsonNode.Parse`. `MalformedJsonTests` check the surfaces.
- A URL that a request or a visitor sends is parsed with `RequestUrl.TryParse` (`src/Aronia.Core/Content`), never `Uri.TryCreate`, which throws on a few malformed ones
  (or later, when their host is read). `RequestUrlTests` hold it.
- Query API reads go through `QueryEngine` (never straight to storage from an endpoint): the endpoint list in
  `QueryApi` maps routes and generates `docs/openapi/query.v1.json` (accept a change with `ARONIA_UPDATE_SNAPSHOTS=1`).
  Plans name their source (`ReadSource`: published, or a preview `StackSource`); only `QuerySql.Relation` (documents)
  and `RouteSql.Effective` (canonical routes) know what a source reads. A new read path takes the scope's source and
  reader (`Reader.Filter` for SQL, `Reader.Sees` for rows) and must work for a stack (join a stack's relation through
`LATERAL` with the correlation in its `WHERE`: a plain join isn't pushed into the union, see docs/perf/m4.md); `PreviewTests` and
  `QueryProperties` (stack versus publishing in order) are the checks.
- A listing has two shapes ([05](docs/spec/05-storage.md#read-model-query-api), [numbers](docs/perf/listing-ranges.md)): merged from index ranges (published,
  named types, sorted by something an index gives, within `MaxRanges` and `MaxRangeTerms`), or one statement over every match. `DocumentQuery.RangeTypes` chooses; each provider's `QuerySql` has one of each
  (`Merged`, `ReadRanges`). A change to how listings read is a change to both shapes on both providers: `ListingProperties` holds them to each other and to
  an in-memory reference, `ListingRangeTests` and the SQLite `ListingTests` count blocks and steps.
- Reads that don't need each other's answers go in one round trip: `IQueryStore.TogetherAsync` (one batch on one connection on Postgres, in order on
  SQLite), or `DocumentShaper.Alongside` for one that can go with the shaper's next read. Don't start tasks for them inside the engine: a read never
  holds a connection while it waits for another, and nothing it started may outlive it. What a session of `BeginQueryReadAsync` needs of the query store it
  asks its own `StackReads`, never `IStorage.Query` (#420). An operation may ask `Query` for what takes a read's connection, never for one of its own pool. `ConcurrentReadTests`
  hold this on pools of one and two connections, and count a page's and a list's round trips.
- Kept plans on Postgres ([02](docs/spec/02-architecture.md#kept-plans)): a published read that finds rows by key goes through `LookupAsync` or
  `KeptPlans.ReadAsync` (`PostgresQueryStore`), prepared with one plan for all values, if its text is always the same (a prepared statement stays on its connection). Anything with the reader's filter, sort, search or limit, and every
  preview stack, stays on `ListAsync`: a plan made without the values reads up to 1 500 times as much. In a batch (`ReadsTogether`) the
  lookups go last and are prepared alone. `KeptPlansTests` counts the statements and their scans; a new lookup joins it.
- Whether an address leads somewhere is answered one at a time by `QueryEngine.ResolveAsync` and for many together by `LeadsSomewhereAsync` (statistics'
  missing pages); they share the rules' helpers. A change to one is a change to both: `LeadsSomewhere.CompareAsync` (`tests/Aronia.TestStorage`) asks both ways after
  every step of the route programs, and in `SiteLocalePlanTests` and `StatisticsFixTests`.
- Field visibility (M20-B): `[Computed]` values have rules of their own (`[Visibility]`, `[RequiresPermission]`, `[PersonalData]`), so what decides who gets a
  value goes through `ContentTypeSchema.DocumentFields`, never `Fields` alone. A computed property with a `[Visibility]` is `partial`: the generator writes its getter, which asks
  the `ComputedAccess` that `ReadModel.Restrict` gives each instance it makes, so a new way to make instances for a reader does that too. A new path that builds documents for a reader goes through `DocumentShaper` (which drops
  fields `FieldSchema.Admits` refuses, references' stubs and aliases included), and a new way to filter or sort runs
  `QueryEngine.CheckHidden`; `FieldVisibilityTests` and `GraphQLProperties` (which fails on a hidden value in either
  answer) are the checks. `FieldSchema.Visibility` is the rule reads use: on a host running an older model than the applied one,
  `ContentSchema.Follow` joins the applied model's to it (on a copy, below); a schema plan compares `DeclaredVisibility` (and `DeclaredTitleFields`).
  It joins `[RequiresPermission]` and `[PersonalData]` the same way: ask `FieldSchema.MissingPermission`/`RequiredPermissions` and `PersonalData` (`ContentTypeSchema.IsPersonal`
  for a stored key), never `Manifest`'s, which only a plan compares; a new rule about who reads or changes a value is joined in `FieldSchema.FollowRules` (`OlderHostFieldRuleTests`).
  What only the applied model knows is left out by `DocumentShaper` (`PublishedReads.DropUnknown`, and `HideFields` for an unknown
  type). `OlderSiteHostTests` and `OlderModelTests` hold it. Nested fields only the applied
  model knows go along with writes by `UnknownFields`: a write that copies stored values passes them as `stored` to `EntryWrites.PatchAsync`
  (`OlderHostNestedFieldTests`). A new field kind or index that holds values must leave fields with a visibility out of search.
- The applied model while a host runs ([02](docs/spec/02-architecture.md#hosts-on-an-older-model)): `SchemaFollower` (`Hosting/`, driven by `SchemaFollowService` on every host
  over storage that `IsShared`; tests call `FollowAsync`) puts a new `SchemaView` in the `SchemaRegistry`. A view and the `ContentSchema` in it **never
  change** once they are there: attach a history or follow a model on a copy (`ContentSchema.With`), then swap. Whatever reads more than one thing of the
  registry takes `registry.View` once; a read's is pinned on its scope (`ReadScope.View`, `scope.Schema`), an operation's on its context (`ctx.Schema`),
  and a batch, a GraphQL request and a `SiteReader` give all their reads the same one. A cache of something worked out from a schema is keyed by it
  (`SiteReaders.ModelOf`). A new worker loop takes new work only while `SchemaRegistry.AcceptsWork`, and leaves what it holds for another host when that
  ends; what it makes for every host from documents goes by `SchemaView.StoredSchema`. `RunningHostTests` (two hosts with two models) and `OlderSiteHostTests` hold it.
- Visibility (M20-A): a stored visibility is `VisibilityRule`'s text form (`public`, or requirements joined by `&`, each
  names joined by `|`); `visibility_admits` in SQL (on SQLite `SqliteDb.Admits`) and `Reader.Sees` are the same rule, and a read path filters with
  `visibility_admits` (`SearchSql.VisibilityFilter` writes the clause) or `Reader.Sees`, never a plain `= ANY` alone. `entries.effective_visibility` is written by
  publishing (`Publisher`, `Visibilities.CascadeAsync` for the subtree after a visibility change or a move) and schema
  actions only; a new way to place or publish a tree page keeps it in step (the route programs' invariant fails
  otherwise). A direct read of something live the reader isn't admitted to answers `QueryResult.RestrictedRead`; every
  other read leaves it out. The visitor header's `public` is a visitor who isn't signed in: front ends that read with
  one token for every visitor send it (`withVisitor(null)`), or the token's groups reach them. Every client an adapter hands out is made so; a new export of
  an adapter joins its `visitor.test.ts`.
- Restricted files (M20-C, `Media/RestrictedAssets.cs`): a restricted asset's file is served only with `access`, which
  the engine appends where it makes an asset URL for a reader who sees the asset (`ReadScope.RestrictedAssets`, set by
  `ReadScopes` for any reader who sees more than public content; `ExpandOptions.RestrictedAssets` for stubs, with the
  stub's `ReferencedEntry.Visibility`; `EntryLoader` for authoring reads). A new place that makes an asset URL binds it
  there too. `AssetServer.ServeAsync` checks it before reading anything else (`GetPublishedFileAsync`'s `Restricted`);
  `RestrictedFileTests`, the visibility sweep and `SiteOnlyDatabaseTests` are the checks.
- Typed reads in process (M19-A, `src/Aronia.Core/Reading`, [07](docs/spec/07-frontend.md#reading)): `SiteReaders` →
  `SiteReader`/`SiteQuery` call `QueryEngine` and nothing else; `ReadModel` turns includes into the engine's `Selection` and
  its answers into model instances. `ReadScopes` is the one place that says what a token or a visitor's groups read; the
  Query API's endpoints use it too. The generated readers learn what a read included from an ambient `ReadLevel`
  (`FieldJson.Read`, thread-static, synchronous reads only): a new field kind that resolves something needs its case in
  `FieldJson`, in `ReadModel.Follow` and in `ResolvedValueTests`. What a read fills in stays out of equality and of what
  `ToFields` writes. While a schema plan is pending keys are translated both ways (`ReadModel.ReadKey`, `Upgrade`).
  `TypedReadTests` compares with REST for the same selection: extend it with any new read.
- A search's candidates on Postgres are chosen by one of two statements that must agree (`SearchSql.CutFirst` and `Joined`,
  [docs/perf/search-cut.md](docs/perf/search-cut.md)): a change to what counts goes into both, and `SearchCandidateTests` holds them.
  `CutFirst` leaves other types out by the search document's own `type`, so what renames a type key renames it there in the same transaction (`RenameTypeKeyAsync`, both providers).
- Search documents trail publishing: the `SearchIndexer` (worker role) reads the event log. Tests call
  `SearchIndexer.RunAsync` (or `RebuildAsync`) before searching. Since M11-C it keeps `draft_search_documents` (each
  layer's draft documents) from the same events for `entries.search`, so the same goes for authoring search after a
  draft write. `AdminReadsBenchmark` (`ARONIA_PERF=1`) measures `entries.search` and `sites.tree` at size,
  `EntryFindBenchmark` `entries.find` (`editedBy` included); numbers in docs/perf/v2.md.
  A published document's search document keeps the text its snippets are excerpted from ([10](docs/spec/10-platform.md#search)): `SearchSections.SourceOf`
  makes it, and `SearchSql.SnippetText` makes the same in SQL where none is kept (`SearchSnippetTests` compare them). A change to that text or its outline raises
  `SearchSections.Version` and has the index built again (a Postgres migration that deletes `search.fts`; SQLite's `SearchText.Version`). A kept text is read only with the etag and
  fields it was made by: a new read of it goes through `Kept` (both storages' `SearchSql`), and a write that changes a published document but not its texts carries `snippet_etag` along, as a move does.
- The tree (`GET /sites/{site}/tree`, [06](docs/spec/06-api.md#trees)) is a paged depth-first walk: one recursive
  statement per page (`TreeSql`, published and stack variants) over `published_documents`' own `parent_id` and
  `sort_key` (the tree index on `published_documents`). Every writer of a published document keeps those two in step with
  `placements` (publishing, moves, projecting again, schema actions). `Invariants.TreeColumnsSql` (every site and
  locale) checks it after every step of the route programs (`RouteRunner`: creates, renames, moves, unpublishes,
  republishes, deletes and restores, now and in changesets) and after each case of the stack properties
  (`TreeProperties`' stack case, and `QueryProperties`, which publishes a second locale's variant too); the note
  programs' `Invariants` leave tree pages out. A new writer of either table must keep it green. Siblings never share a
  sort key (`placements_sibling_key`, checked at commit): every placement goes through `SiblingPlacer` (`Publisher`,
  over the sibling keys `GetPublishInputsAsync` prefetches; `MoveEntryHandler`'s changeset view; `StackPlacements` for
  a preview stack, layer by layer), which moves a recorded key a sibling holds right after it. Since M14-A2 a page that
  isn't placed has a draft sort key and a drafted parent in the shared draft: its **drafted place**, since M14-A4 a row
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
  layers, with programs that tie keys on purpose), `TreeFixTests`, `NavigationTests` (paging under change, cursor tampering) and `TreeBenchmark` (`ARONIA_PERF=1`, the
  shapes in docs/perf/v1-readiness.md, finding 3). The routes listing pages by (locale, entry id) through one index
  range; don't sort routes by path there.
- `LatencyBenchmark` is the Query API latency harness: `ARONIA_PERF=1` (and `ARONIA_PERF_ENTRIES`, `ARONIA_PERF_SAMPLES`, `ARONIA_PERF_PADDING`,
  `ARONIA_PERF_OUT`) runs it against a seeded read model; otherwise it is skipped. Record new numbers in docs/perf.
- `AroniaTestHost.RestartAsync()` starts a new host over the same database (a deploy), and `RemoteAddress` sets the
  address requests come from (loopback by default; an unknown one isn't loopback).
- `AroniaTestHost` runs the `web` role only: call `ScheduledPublisher.RunDueAsync` after advancing the fake clock (and
  `RunProcessor.RunPendingAsync` for runs), or pass `Aronia:Roles = web,worker` to run the worker loops.
- The same goes for M6-A's loops: tests call `JobScheduler.RunPendingAsync` (or `RunDueAsync` after advancing the
  clock), `WebhookDispatcher.RunAsync` and `WebhookSender.RunAsync` (webhook tests poll, like event log tests, and use
  `FakeReceiver` on a loopback port). A host that takes uploads needs a blob store: `cms.UseFileSystemBlobs(dir)`, plus
  `UseNetVips()` for dimensions and transforms (the CLI integration tests' hosts share one temp folder
  per run). NetVips loads libvips from `NetVips.Native`; nothing needs installing.
- Files and rows ([10](docs/spec/10-platform.md#removing-files)): a storage key is never used twice (`BlobKeys.NewBlob`, `NewTransform`), and a file is found by its
  row's `storage_key`. Code that removes a row with a file writes the key to `removed_files` in the same transaction, and only `RemovedFiles` calls
  `IBlobStore.DeleteAsync`, outside any transaction. A new way to store a file makes a key of its own.
  A fall-through fetch puts under its row's key with no lock, so code that removes such a row's key records it pending (`AddPendingRemovedFileAsync`). `BlobCollectTests` holds the interleavings.
- Blob stores: `BlobStoreContract` (in `tests/Aronia.IntegrationTests/BlobStoreTests.cs`) is what every `IBlobStore`
  must do; it runs against the file system store, `S3BlobStore` on MinIO and `AzureBlobStore` on Azurite, which
  `BlobEmulators` starts once per run with Testcontainers (MinIO no longer publishes images: the default is
  `docker.io/coollabsio/minio`, a build of its last release; `ARONIA_TEST_MINIO_IMAGE`/`ARONIA_TEST_AZURITE_IMAGE`
  override). A change to the store contract changes the suite. `ContainerRuntime.Configure()` points other test
  containers at Podman.
- The CLI's browser sign-in (`src/Aronia.Cli/Host/BrowserSignIn.cs`) talks to `Aronia.Identity` as the first-party CLI
  client (`AuthorizationServer.CliClientId`); its tokens are the person's and may mint only the agent token (the rule is
  in `CreateTokenHandler`). Tests script the browser through `CliSession.Browser` (`CliContext.OpenBrowser`); never let
  a test open a real one. The device sign-in (`aronia login --device`, or when no browser opens) prints the link with
  the code: tests read it with `CliSession.ErrorSoFar()`, approve it with `SignInBrowser.ApproveDeviceAsync`, and set
  `CliSession.Delay` to advance the host's clock (polling waits use `CliContext.Delay`).
- New jobs: a class implementing `IJob` with a static `JobDefinition Definition` (name, schedule, `Destructive`), added
  with `cms.AddJob<T>()`. Maintenance that removes data is a destructive job; nothing runs it by hand without
  `allowDestructive`. A job with input (M18-A) is `IJob<TInput>` with a static `InputType` from a source-generated
  JSON context, added with `cms.AddJob<T, TInput>()`; code queues it through `IJobQueue` (`EventHandlerContext.Jobs`
  inside a handler, which joins its transaction; `ctx.Jobs` inside an operation, which joins the operation's and queues
  nothing on a dry run). A handler and a job can't share a name (both act as `system:{name}`), and a job queued by a
  handler carries the handler as its origin, so the handler's loop guard sees through it. A site's jobs change content only through `context.ExecuteAsync` or `context.ExecuteConfirmedAsync`
  (as `system:{name}`, `Actor.ForCode`); built-in jobs keep their direct storage access.
- Event handlers (M18-A, `src/Aronia.Core/Events/EventHandlers.cs`, ADR 0030): a consumer per handler
  (`handler:{name}`), one transaction per event with the cursor's move, failures in `handler_failures` (written in a
  transaction of their own after the rollback). Tests run them as they do
  the other loops (`host.RunEventHandlersAsync()`, which first waits for the events to pass the cluster-wide horizon, as a single run after a write would otherwise miss them under a parallel run), then `JobScheduler.RunPendingAsync` for what the handler queued; `EventHandlerTests` hold the crash,
  park, block, restored-mode and loop-guard cases. Test database templates carry no `handler:%` consumer rows, so a
  handler starts where its test does. A new outbound consumer joins `EventHandlers.OutboundConsumers` (adoption
  moves them to the end of the log), and the core's own consumers keep blocking. Only `Actor.IsAronia` (Aronia
  itself) is trusted as stored; `system:{name}` actors go through every rule (approvals, leases, confirmations).
- Documents in webhook deliveries (M18-B, `src/Aronia.Core/Webhooks/WebhookDocuments.cs`): every event type has a
  row in `EventCatalog` (its document source, whether it is an entry event, en/nb labels); add one with a new type.
  The dispatcher reads documents at dispatch in bulk (`WebhookDocumentReader`: entry heads once per batch, then one
  `QueryEngine.DeliveryDocumentsAsync` per webhook, source, layer, site and locale); keep reads out of the per-event
  loop. A webhook's reader is a stored actor rechecked per batch (`StoredActors.RecheckAsync`); fields whose
  `[RequiresPermission]` it lacks are stripped from bodies (`DocumentGate`, by the type of each object and by every key a
  field is read from, `FieldSchema.IsReadFrom`; `WebhookFieldRuleTests`), and anything that withholds the document still delivers
  the event with ids only. Each send strips a document again by its reader's rights then (`WebhookDocumentReader.AsReadNowAsync`, in the
  sender's claim, once per webhook), retries and redeliveries included, and a `visibility: public` webhook's by what the public reads then (the entries' visibilities read once per claim). Tests: `WebhookDocumentTests` (deliveries read through `webhooks/{id}/deliveries?payloads=true`
  after running `WebhookDispatcher.RunAsync`; advance the fake clock after setup, since a webhook gets events at its
  own creation instant).
- If `dotnet test Aronia.slnx` hangs at the end on such a setup, MSBuild nodes it left behind (orphaned, parent
  `conmon`) hold the output pipe: run the test projects one by one, and kill only those nodes by PID.
- An event's `tx_id` is its server's. After a restore on another one, `MovedEventLog` (in the migrator, at startup) numbers the log again
  ([ADR 0022](docs/adr/0022-event-consumers-read-in-transaction-order.md#another-servers-ids-413)). A new column that stores a transaction id or an event cursor joins its statement, and a
  cursor given to someone outside is checked with `IEventLog.KnowsAsync` when it comes back. `MovedServerTests` move a real dump between two servers.
- Event log tests poll: the consumer horizon is cluster-wide, so other tests' transactions on the shared Postgres
  container can hold events back for a moment (they are delayed, never skipped).
- `scripts/e2e-m1.sh` is the M1 end-to-end proof (extended with M2-A's references, components and a second locale,
  M2-D's redirects, M3's tokens, confirm tokens and runs, M4-A's listings, M4-B's preview, batch and search, and M6-A's
  hero image uploaded through the seed's `$asset`, a WebP preset and a signed revalidation webhook, and G-A's
  `GET /resolve?url=` by the site's origin, an alias's redirect and `GET /sites`; since M5-B it seeds the site with `aronia login` and `aronia seed` in its own `ARONIA_CONFIG_DIR`): Postgres in Podman, the sample host, content over HTTP, codegen,
  the built front end over HTTP, and a C# model change flowing into the TS types. It stops and removes everything it
  starts (only by PID, in a uniquely named container; `ARONIA_E2E_*` variables override ports and the name) and
  changes no tracked file. The batch's full gate runs it; run it by itself on a branch only for a change to the path from the model to the page.

- Docs as tests: a fenced block whose info string has `aronia-test` (` ```sh aronia-test `, `http`, `graphql`, `yaml`)
  in the README or under `docs/` runs in `DocExampleTests` (Aronia.Cli.IntegrationTests) against a fresh, seeded sample
  host per document; the formats are in [11](docs/spec/11-dx-testing.md#docs-as-tested-artifacts). Mark an example
  `aronia-test` only when it runs against the sample model; a changed CLI verb or Query API shape fails them.
- The local developer is development-only, completely: no token it has, made or made through its credentials (stamped
  `localDeveloper`), nor a service client it registered, signs in outside development, and `StoredActors` refuses its
  stored work there (`LocalDeveloperCredentials`; `LocalDeveloperSweep` voids its approvals at startup). A test on a
  host outside development makes its credentials as a user granted in `Aronia:Access:Grants` (`Actor.ForUser`, or
  `AroniaBootstrap.IssueUserTokenAsync`); `host.ExecuteAsync` (the local developer passed straight to the executor) still
  works for setup, but its tokens don't.
- `scripts/stress/stress.sh load|soak` is the load and soak harness: Postgres in Podman on the host's network (capped
  at `STRESS_PG_MEMORY`, 3g) and the Release sample host in Production (a user token from `bootstrap-token`, rate
  limits off, `web,worker`, events and revalidate webhooks to the driver), `STRESS_ENTRIES` pages seeded in bulk
  (`seed.sql`, as `LatencyBenchmark` does), then `driver.mjs` (Node, `node:http` only: Node's `fetch` stalls about
  500 ms per request after short gaps on some Linux setups) runs an open-model read mix, shared-draft writers and a
  500-change changeset publish per minute, samples every 10 s (RSS, `dotnet-counters` into `artifacts/stress/tools`,
  server time from ASP.NET Core's request duration, Postgres, consumer lag, deliveries) and prints PASS/FAIL per bar
  into `artifacts/stress/<mode>-<time>/summary.md`. Defaults: load 10 min at 200 reads/s on 100 000 pages, soak 30 min
  at 50 reads/s on 10 000; `STRESS_DURATION` and the rest are in the script's header. Ports 55450, 5200 and 5201
  (`STRESS_*_PORT`).
- `scripts/perf/perf.sh` measures everyday work on small machines (`run [profiles]`, `compare a.json b.json`, `trend`; what each
  action is and how to read it: [docs/perf/actions.md](docs/perf/actions.md)): seeding with the CLI, export, the admin's reads, autosave, publishing, the Razor
  site's pages, images, starting and idling, as time, host CPU, bytes allocated, SQL statements and memory. The sample's Razor host runs in containers: `tiny`
  (SQLite, 256 MB, may fail), `small` (SQLite, 384 MB), `vps` (Postgres, 1 GB in all), `desktop`; `-slow` gives any 40 % of its CPU. For a change
  meant to make something faster or smaller, run the profile before and after and `compare`: allocations and statements are steady, times only on
  one quiet machine. `--save "label"` writes `docs/perf/history/` and `trend.md`; commit them with the change. `--project <folder>` measures a real site,
  whose results are never saved in the repository. The numbers inside .NET come from a startup hook (`scripts/perf/probe`). Ports 5217 to 5219
  (`PERF_PORT`), results in `artifacts/perf/<time>/`. A new everyday action joins `roundOf` in `perf.mjs` and the table in actions.md.
- **Before every release, measure it on benchy** (`scripts/perf/release.sh <version>`; the `benchy` skill, `.claude/skills/benchy/SKILL.md`, says how and what
  counts as worse): `perf.sh` on a small old machine kept for that, compared with the release before. Commit `docs/perf/releases`; `nuget.yml` publishes no
  version without it, and tags the commit `v<version>` afterwards. `--try <commit>` measures a branch the same way.
- `scripts/stress/upgrade.sh` is the upgrade-path harness: it checks out `UPGRADE_FROM` (default `v0.1.0-preview.19`, the last
  release before the migrations were squashed into the baselines, so no earlier commit works as a starting point; before a
  release, run it from the last release's tag too) into a git worktree under `artifacts/upgrade/`, fills a database with the old
  host and CLI (the seed, then content `upgrade.mjs` makes itself, since the seed's keys change between versions:
  `ownContent`; shared drafts, an open and two scheduled changesets, versions, an asset, two uploads
  nobody titled, a moved page's redirect, tokens, an invitation where the version has them), then starts HEAD over it
  in Development and in Production and compares reads, drafts, tokens, redirects, the asset, the untitled uploads'
  titles (published, `entries.find`, `entries.search`) and the scheduled publishes, and last runs expand/contract on
  scratch copies of the sample model (`artifacts/upgrade/expand-v2..v4`: add a field with a default, `[RenamedFrom]`,
  prune the old field) under a steady read load across restarts. A value that changed or went since the old version
  fails, unless `CHANGED` in `upgrade.mjs` names it with the commit that changed it on purpose (then only versions
  without that commit may differ): add one only for a change the spec describes, never for an upgrade bug. A key an
  answer gained fails too, unless `ADDED` names it with the value it must have. Trees are compared as pre-order
  lists and routes in path order. Results in `artifacts/upgrade/<from>-<time>/summary.md`. Ports 55470 and 5220.
- `scripts/stress/large.sh` is the large-content harness (`large.mjs`): 100 000 pages in bulk under 10 sections, then
  10 000 children (listings, deep pages, tree pages and the whole site's walk with a 15 ms bar per page, the routes
  listing, moves), a 5 000-change changeset (get, validate, diff, dry run,
  publish), one entry with thousands of versions and checkpoints (history pages, `id@version`, restore, `versions.prune`),
  rich text at and over each limit, overlapping preview stacks against publishing in order, and listings, cursors and
  batch at their maximum; every limit must be a typed problem, and it records host RSS per case. `LARGE_CASES=1,3`
  runs some cases; the sizes are in its header. Results in `artifacts/large/<time>/summary.md`. Ports 55470 and 5220
  (it and the upgrade harness don't run together).
- `scripts/stress/crash.sh` is the crash and failure injection harness (kill -9 during publish, runs, webhook deliveries,
  uploads and sync pull; Postgres restart and stop; a read-only blob store; a receiver outage; a scheduled publish coming
  due while the host is down): Postgres on 55460 (host network, 2 GB), hosts on 5210–5212, receiver on 5213
  (`ARONIA_CRASH_*`), artifacts in `artifacts/stress/crash`; `CrashFixTests` holds its fixes.
- `scripts/stress/security.sh` is the security fuzzing harness (Schemathesis on both OpenAPI documents with admin,
  `content:read`, read and preview credentials; ports 55480 and 5230; `artifacts/security/`). The other security checks
  are `AuthorizationMatrixTests`, `VisibilitySweepTests`, `ForwardedHeaderRateLimitTests`, `HostileImageTests` and
  `SecuritySweepFixTests`; extend the matrix's expectations when an operation's permissions change.
- `scripts/stress/rehearsal.sh` is the local production rehearsal (`rehearsal.mjs` runs the checks): the published
  sample host in Production with environment-only configuration behind Caddy's TLS (`https://aronia.localhost:8443`,
  the one known proxy through `Aronia:ForwardedHeaders:KnownProxies`), Dex as the OIDC provider (`dex.localhost`), MinIO for
  S3 blobs (`Aronia:Blobs:S3`), Mailpit as SMTP and passkeys in headless Chromium (Playwright in
  `ARONIA_REHEARSAL_PLAYWRIGHT`, default `~/.cache/aronia/playwright`): startup and doctor, an invitation by email,
  Dex sign-in rules, the CLI's device and browser sign-ins and seed over TLS, approvals with step-up and four-eyes, S3
  originals and transforms, signed webhooks, a restart with a publish due during the downtime, rate limits behind the
  proxy against spoofed `X-Forwarded-For`, `pg_dump` into a restored staging host and adopt, and security headers.
  Containers are `aronia-rehearsal-<role>-<pid>` on the host network, each capped; ports 55490 (Postgres), 5240/5241
  (host, staging), 5242–5248 (MinIO, Mailpit, Dex, receiver, Caddy's http) and 8443 (`ARONIA_REHEARSAL_*_PORT`);
  `ARONIA_REHEARSAL_CHECKS=2,5` runs some checks, `ARONIA_REHEARSAL_SKIP_BUILD=1` reuses the publish in
  `artifacts/rehearsal/host`. Results in `artifacts/rehearsal/<time>/summary.md`; `RehearsalFixTests` holds its fixes.
- `scripts/e2e-cli-dist.sh` is the M10-C2 proof of the CLI's distribution on Linux x64: the native AOT publish, an
  archive with its SHA-256, `npx aronia-cms` from the packed wrapper and platform package, and the Homebrew and winget
  manifests (`scripts/packaging.mjs`). The other RIDs build only in `.github/workflows/release.yml` (manual; a draft
  release, nothing published). It writes under `artifacts/e2e-cli-dist` only.
- A headless host publishes as native AOT, as an opt-in ([02](docs/spec/02-architecture.md#native-aot)): its packages set `IsAotCompatible`
  (a new one does too), so write `jsonArray.Add((JsonNode)value)`, bind configuration with `EnableConfigurationBindingGenerator`
  and map endpoints with a `RequestDelegate` (route values from `HttpContext`). The analyzers miss a `JsonArray` collection
  expression (`[obj.ToJson()]`; use `new JsonArray(…)`); the `AotJsonTests` find that in the compiled assemblies, and the publish does. `scripts/e2e-aot.sh` is the proof: the sample host
  published with `-p:ExampleAot=true` (`PublishAot` can't be global in this repository), checked on its own (ports 55451 and 5202,
  `ARONIA_E2E_AOT_*`), then under `e2e-mcp.sh` and `e2e-admin.sh`, which run a published host named by `ARONIA_E2E_HOST_BINARY`
  (`ARONIA_E2E_AOT_ADMIN=0` skips the browser, as `--full` and `--all` do; the gate's nightly run has it). `Aronia.Razor` and `Aronia.EntityFrameworkCore` are left out on purpose.
- `scripts/e2e-pack.sh` packs what `e2e-template.sh` and `e2e-efcore.sh` test (the NuGet packages and npm tarballs, at one
  `0.1.0-e2e.*` version) into a folder; `ARONIA_E2E_PACKED=<folder>` makes them use it instead of packing, and refuses one from
  another commit or tree, a half-finished one or a changed one (`--check`). It packs a copy of the tree in one parallel
  `dotnet pack` (`artifacts/e2e-pack` by default), so nothing lands in the tree's `bin/` and `obj/`. `ARONIA_E2E_PREBUILT=1`
  (the tree is built) also leaves out `pnpm install` and `pnpm build`. A new project under `src/` is packed with no change here.
- `scripts/e2e-efcore.sh` is the EF Core bridge's proof, on Postgres and, with `ARONIA_E2E_STORAGE=sqlite`, on SQLite
  (`artifacts/e2e-efcore-sqlite`, no container, port 5261 by `ARONIA_E2E_EF_SQLITE_CMS_PORT`; the app differs only in
  `Storage.Postgres.cs`/`Storage.Sqlite.cs`, and the two can run at once, and beside the template's parts): it takes the packages
  from `e2e-pack.sh`, runs `dotnet new aronia --frontend none` and writes the app in
  `scripts/e2e-efcore/` over the starter (a model with localized articles, a shared author and a product allowed in one
  of two sites; the host with `ShopDb` and a pooled `ReadDb`; the app's endpoints; the seed), then `dotnet ef migrations
  add` and `database update` (the migration holds the app's table only; the snapshot lists the published-document types
  mapped to no table), seeds with the CLI, and checks the app's endpoints over HTTP: joins, the fallback chain, fields,
  JSON nulls, `Entry` after its context, decimals, `[AllowedIn]`, a sorted `[Sortable]` text field, the refusals, an edit, a changeset and an unpublish
  under the running app, a field rename plus a new content type (no pending EF model changes), and `dotnet ef dbcontext
  optimize`. It needs nuget.org (dotnet-ef, EF Core's design package) and ports 55496 and 5260 (`ARONIA_E2E_EF_*`). A
  change to the bridge's surface changes the app's endpoints there. Both runs also publish while the app writes; the SQLite
  one checks that `dotnet ef` neither makes nor takes Aronia's file.
- `scripts/e2e-template.sh` is the M6 proof: it takes the packages from `e2e-pack.sh` (packing them into its work folder
  unless `ARONIA_E2E_PACKED` names one), runs `dotnet new aronia` from the packed template (a
  private template hive), wires the project to the feed and tarballs (a `nuget.config` with the user's package cache as
  a read-only fallback, npm `overrides`; packages land in `artifacts/e2e-template/nuget-packages`), builds and tests it,
  starts the AppHost (`aspire run --detach` with `ARONIA_E2E_ASPIRE=<aspire CLI>`; install one into a scratch path with
  `dotnet tool install Aspire.Cli --version 13.6.5 --tool-path <dir>`, never globally), and checks the seeded page,
  preview, revalidation and `aronia dev`. It needs ports 5180, 5181, 15180, 19180, 20180 and 25432 to 25435
  (`aronia dev`'s Postgres servers; below 32768, so no outgoing connection takes one) free (`ARONIA_E2E_TPL_*` move them) and removes its containers, the data volume and its user secrets at the end. Aspire itself writes
  `~/.aspire` (dashboard runs, CLI state).
- The template E2E's last pass is the Astro starter (`--frontend astro`, the template's `web-astro/` renamed to `web/`):
  built, `astro check`ed and `astro build`ed, then run under `aronia dev` (page, 404, preview with an `Origin` header on
  the handshake's form post, no page cache under the dev server, a publish seen on the next request). Its AppHost is built, not run. Astro 7
  starts `astro dev` in the background when it detects a coding agent (`CLAUDECODE` and friends), which looks like a
  crash to Aspire and `aronia dev`: the starter's `dev` script is `astro dev --ignore-lock`, which stays in the
  foreground. Under load a source-built SDK sometimes crashes a build ("Internal CLR error"); the scripts that build source
  `scripts/build-retry.sh`, which runs a build again only for that crash, at most three retries.
- The Razor front end (`src/Aronia.Razor`, M19-B, [07](docs/spec/07-frontend.md#the-razor-front-end-m19)): a site in static
  Razor components in the host. It only renders: reading is `Aronia.Reading` in the core, and what a template needs and the
  engine can't do is added to the engine for every API. `TemplateMap` finds templates and views by what they inherit,
  `SitePages` answers requests, `SiteEndpoints` maps them after every other endpoint. Its tests are `tests/Aronia.Razor.Tests`,
  with a site of their own (`Site/`); a project in this repository with Razor templates sets `AroniaRazorProject=true`, which
  references the package and its analyzer (`src/Aronia.Razor.Analyzers`, `ARN0034` and `ARN0035`, packed into `Aronia.Razor`; its
  tests are `SiteAnalyzerTests` in the generator tests).
- The Razor page cache ([07](docs/spec/07-frontend.md#the-page-cache), [design](docs/plans/razor-page-cache.md); `PageCache`, `PageCacheFollower`; off unless
  `Aronia:PageCache:Megabytes` is set): it keeps what `Cache-Control` lets any shared cache keep and has no rule about content. What a page reads must be in
  `SiteReader.CacheTags`, and what a write changes in its event's tags, or a kept page goes stale. A page takes its ticket (`Begin`) before its first read. The follower
  only reads (`IEventLog.ReadTagsAsync`, both providers), so it is a site-only host's second loop. `PageCacheTests` call `FollowAsync` after a publish.
  Requests that arrive while a page renders wait for it (`PageCache.Turn`; `createTagCache`'s renders in `packages/client/src/cache.ts`), and are only
  ever given what the cache kept, never the render's answer: keep it so. `PageCacheRenderTests` and `cache-renders.test.ts` hold them with barriers
  (`RenderGate`), without sleeps.
- `samples/Example.Razor` is the sample site in Razor: the CMS, the admin and the site in one host, over `samples/Example.Cms`'
  model, database and blobs (`dotnet run --project samples/Example.Razor`, http://localhost:5190). A change to what
  `samples/web` shows is a change to both: `scripts/e2e-razor.sh` (checks in `scripts/razor-e2e.mjs`) fails on any difference in
  status, headers, head, structured data, text, links or images that it doesn't name. It also drives the admin's preview pane on
  the Razor site, on the site's origin and another, and runs the published site in Production and without its database. Ports
  55447, 5197 and 3197 (`ARONIA_E2E_RAZOR_{PG_PORT,PORT,WEB_PORT}`); `ARONIA_E2E_RAZOR_ONLY=compare` (`docs`, `look`, `preview`,
  `refused`, `siteonly`, `production`) runs one part (`compare` holds the help centre at `http://docs.localhost:5197` too, `docs` its
  preview with a token of its own site); pictures of both sites in `artifacts/e2e-razor/shots`. The site-only host runs on
  5198 (`ARONIA_E2E_RAZOR_SITE_PORT`).
- Host names (M19-C, [02](docs/spec/02-architecture.md#one-process-two-host-names-m19)): `HostNames` (`Aronia.AspNetCore`) decides from configuration
  whether a site, in one locale, and the CMS (`Aronia:Admin:Origin` and the issuer) share an address, and `On(HttpContext)` what answers
  at a request's host; the core asks it through `ISharedAddresses`. Compare host names in ASCII only (`SiteOrigins.Parse`, `IdnHost`):
  `Request.Host` has them decoded. An endpoint of the CMS carries
  `CmsSurface`, one of the rendered site `SiteSurface` (`HostNamesPolicy` takes the others out of routing); what a module maps
  through `IAroniaEndpoints` is the CMS's. An app's own endpoint answers on every name, so what renders the site from one
  (`SitePages.ComponentAsync`) asks `On` itself. `ReservedAddresses` refuses a page at the CMS's addresses, from route planning in
  `Routing`: a new top-level path the host serves joins `ReservedAddresses.Cms`.
- A site-only host (`Aronia:Roles=site`) writes nothing: `SchemaFollower` replaces migration and schema plans, and
  `SchemaFollowService` is its only loop, beside the page cache's follower where that is on (it only reads). A new background loop must not run there, and a startup task that readers need overrides
  `RunSiteOnlyAsync` without writing. Its database user may have `SELECT` alone: a read path that records something skips that there
  (`HostInfo.SiteOnly`, as `AssetServer` and `TokenAuthenticator` do), and a system key readers need joins `SystemKeys.Shared`, which the
  CMS's host makes at startup. `SiteOnlyDatabaseTests` run one as such a user; add a new read path there. Tests start one with
  `host.StartReplicaAsync(...)`; the local developer signs in at `localhost` only, so tests with two host names give the CMS that one.
- 07's examples of visitors who sign in and forms are the code in `tests/Aronia.Razor.Tests/Examples` (`DocsExampleTests` compares them, by the
  fences' `example=…`): change both.
- The Razor starter is in the template's `AroniaStarter.Cms` (`App.razor`, `Layouts`, `Templates`, `wwwroot`; left out of the other front ends).
  `ARONIA_E2E_TPL_ONLY=razor scripts/e2e-template.sh` proves it alone, in about a minute.
- The template E2E's parts: `ARONIA_E2E_TPL_ONLY` is `tanstack` (with the dotted name and the skills), `astro`, `razor`,
  `blog-razor`, `blog-tanstack`, `blog-astro`, `blog-none` or `blog` (the four). Parts run at the same time as each other and as
  the EF Core runs, each with its own work folder (`artifacts/e2e-template-parts/<part>`), ports (blocks of 10 from 6180 and
  15180, 100 higher on SQLite), volumes and containers. `PARTS` in the script is the table: a `pass_*` function, or a front end
  of the template's, that is in no part fails the script.
- The blog starter (`--starter blog`, with any front end) is the template's `starters/blog/`, laid over the rest by a second source in `template.json`:
  it holds only files that differ, and a base file it replaces must be in the base source's `(blog)` excludes. Shared files differ by `//#if (blog)`.
  The same site is written three times (`AroniaStarter.Cms`, `web`, `web-astro`): a change to what it shows is a change to all three. `web-shared/` (the
  generated types) goes to both JavaScript front ends, and the stylesheet and font they use are the Razor host's (`wwwroot/`), copied to `web/src/styles/`.
  Its model is `AroniaStarter.Model` with a manifest, GraphQL schema and skill of its own. After a change there, `ARONIA_E2E_UPDATE=1
  ARONIA_E2E_TPL_ONLY=blog scripts/e2e-template.sh` writes them back; without `ARONIA_E2E_UPDATE` it is the proof, and
  `ARONIA_E2E_TPL_ONLY=blog-razor` (`-tanstack`, `-astro`, `-none`) runs one front end, and `ARONIA_E2E_TPL_HOLD=<file>` keeps
  the seeded blog running while the file exists. No model type is called `Blog`: it would clash with the namespace of a project named
  `Acme.Blog`, which is what those passes make.
- The HTML walk that leaves stega marks in a page's text only exists twice, on purpose: `Aronia.Razor`'s `Markup.WithMarksInTextOnly`
  and `@aronia-cms/preview`'s `withMarksInTextOnly` (`markup.ts`, used by Astro's middleware with `astro-island` kept whole). A change
  to one is a change to both and to `tests/fixtures/stega/markup.json` (`FixtureTests`, `markup.test.ts`).
- Four rules of the Razor front end exist twice, on purpose: `PreviewRules` (with `HostRules`) and `@aronia-cms/preview`'s routes,
  `ImageRules` (with the core's `ImagePlan`, which the image processor renders by) and `SeoRules` and `@aronia-cms/client`'s image and head helpers, `RichTextView` and `toHtml`. A change to one is a
  change to both and to `tests/fixtures/{preview,images,seo}/cases.json` and `tests/fixtures/richtext`, which both suites run
  (`FixtureTests` and `RichTextFixtureTests`; `server-fixtures.test.ts`, `page-fixtures.test.ts` and `fixtures.test.ts`).
- The overlay's script that `Aronia.Razor` serves is the build of `packages/razor` (private) over `@aronia-cms/preview`, made and
  embedded by the .NET build as the admin's is. `packages/razor/test` runs the built file, so it needs `pnpm build` first.
- `@aronia-cms/astro` (`packages/astro`): TS in `src/` (built to `dist/`), the `.astro` components in `components/`
  (shipped as source; they import `../dist/…`, so build before testing). Its tests run a static Astro build of
  `test/fixture` over `test/fake-cms.ts` in a child process (`test/build-fixture.mjs`; spawn it asynchronously, the
  fake answers from the test's process) twice, the second from the change feed. `@astrojs/check` needs TypeScript 5 or
  6, so the starter pins TypeScript 6 for `astro check`; the workspace stays on TypeScript 7.
- `@aronia-cms/testing` (`packages/testing`): `definePlan` and the session in `src/` (framework-free, unit-tested against a
  fake Authoring API), the Playwright fixtures in `src/playwright.ts` (`@aronia-cms/testing/playwright`). The sample's suite
  is `samples/web/e2e` (`playwright.config.ts`; vitest only reads `test/`). `scripts/e2e-testing.sh` runs it: Postgres
  in Podman, the sample host seeded, the built front end, `playwright test` with two workers (Chromium's headless shell
  in `ARONIA_E2E_TESTING_PLAYWRIGHT`, default `~/.cache/aronia/playwright`, never in the repo), then checks the workers'
  changesets were abandoned and the sandboxes deleted. Ports 55445, 5195 and 3195 (`ARONIA_E2E_TESTING_*`).
- `scripts/e2e-sync.sh` is the M10-B proof: Postgres in Podman with three databases and three sample hosts (prod,
  dev with prod as its sync source, staging stamped by a development start): `aronia sync pull --scrub`, a conflict and
  `--theirs`, blob fall-through, restored mode (`aronia env status`, doctor, `aronia env adopt`) and `aronia sync push`
  waiting for approval. Ports 55441, 5191, 5192 and 5193 (`ARONIA_E2E_SYNC_*`).
- `scripts/e2e-mcp.sh` is the M7 proof: Postgres in Podman, a fake OIDC provider and a Node "Claude"
  (`scripts/mcp-claude.mjs`), and the sample host with `AddMcp()`; Claude signs in over OAuth (CIMD on loopback, PKCE,
  the consent page), edits through `/mcp` into its per-client changeset, and the user publishes. Ports 55433, 5183 and
  3290 (`ARONIA_E2E_MCP_*`); `ARONIA_E2E_MCP_KEEP=1` leaves it running for a real MCP host. Its in-process twin is
  `RemoteMcpTests` (on `FakeOidcProvider` and the official C# MCP client).
- `scripts/e2e-m1.sh`'s GraphQL step (M9) starts a second sample host in `Production` over the same database
  (`ARONIA_E2E_PROD_PORT`, default 5186) and a second front end against it (`ARONIA_E2E_PROD_WEB_PORT`, 3186): the
  article page's GraphQL author card renders there only through the registered trusted document. The front ends run
  with `NODE_ENV=production`, so the client sends ids.
  The same pair proves the statistics (issue 254): the front end sends counts with a service token the CLI made as a user (`bootstrap-token`), headless Chromium
  (playwright-core in `ARONIA_E2E_PLAYWRIGHT`, default `~/.cache/aronia/playwright`) reads a page and searches, and GPTBot fetches it twice.
- `scripts/e2e-admin.sh` is the M8-C proof: the review UI in headless Chromium (`playwright-core` and its headless
  shell installed once into `ARONIA_E2E_ADMIN_PLAYWRIGHT`, default `~/.cache/aronia/playwright`, never into the repo or
  globally), driven by `scripts/admin-e2e.mjs` with the virtual WebAuthn authenticator: passkey sign-in from an
  invitation, the approval URL from `request_review`, the rendered diff, step-up, approve, publish, the drop after an
  edit, connections, passkeys, sign-out. The host runs on `http://localhost` (WebAuthn takes no IP address). Ports
  55434, 5184 and 3291 (`ARONIA_E2E_ADMIN_*`); screenshots in `artifacts/e2e-admin/shots`. Since M14-A it restarts the
  host after the main pass with its preview site on `http://127.0.0.1` (another site) for `crossSiteFlow`;
  `ARONIA_E2E_ADMIN_SHARD=<part>` runs one of six parts (`node scripts/admin-shots.mjs --parts`), each with its own host,
  database and `artifacts/e2e-admin/<part>/`, side by side when each gets its own `ARONIA_E2E_ADMIN_*_PORT`s;
  `ARONIA_E2E_PREBUILT=1` skips the builds. The table is `E2E_FLOWS`/`E2E_PARTS` in `admin-shots.mjs`: a new flow goes in
  exactly one part (the run fails otherwise), with what it needs from earlier flows (its comment says how).
  `E2E_ONLY=m14a` (or `m14b`, M14-B's media library, focal point, where used, palette and delete warning
  into `artifacts/admin-shots/m14-b/`, `m15b`, or `m17a`/`m17b`/`m17c`: stega marks, the page following the form and editing on the page, into `artifacts/admin-shots/m17-*/`, `m18c`: the System section into `artifacts/admin-shots/m18-c/`, or `m22a`/`m22b`/`m22`: the full screen, the assistant's panel and the assistant in full screen on the scripted model on port 3293, into `artifacts/admin-shots/m22-*/`, or `m23`: fields opened over the full screen, on a desktop and an emulated phone, into `artifacts/admin-shots/m23/`, or `stage`: links, bold, undo and pasting in rich text with a mouse, keys and touch, into `artifacts/admin-shots/stage/`, or `multisite`: the sample's two sites (the switcher, types and previews by site, the Changesets list by site, a guide published in Docs, whose preview address is `127.0.0.1`), into `artifacts/admin-shots/multisite/`) skips the other milestones' flows while iterating (never as the gate).
  The host runs with the sample's demonstration reactions (`Example__Reactions__Enabled=true`: the `demo.published` handler,
  which fails while `Example:Reactions:FailWhile`'s file exists, and the `demo.report` job with input); `m18cFlow` starts
  its own webhook receiver on loopback.
  Since M15-B its last phase restarts the host with `Aronia:Approvals:FourEyes` (`E2E_PHASE=four-eyes`,
  `fourEyesFlow`, reusing Ola's and Nora's passkeys saved under the run's work folder), and `m15bFlow` covers People,
  an editor invited in Norwegian going the whole way, a keyboard-only pass (`tabStops`: every stop must show a ring),
  reflow at 320 and 640 px (`noSidewaysScroll`) and reduced motion; new flows build on `flowKit` (`open` with
  passkeys, `check` with axe's `target-size`, a failure only with `strict`, `approve`, `publish`). The fake OIDC
  "Claude" signs in as kari@example.com, so Kari is already a user there. Since M11-B it lands on
  Home, seeds realistic content and runs `scripts/admin-shots.mjs` (axe in Chromium, failing on serious and critical
  violations, and any CSP violation, on every page in English and Norwegian, light and dark, desktop and phone; the
  tour's screenshots in `artifacts/admin-shots/m11-c/`, and since M11-D the host's sign-in, invitation and step-up
  pages and an invitation email in `artifacts/admin-shots/m11-d/`); `ARONIA_E2E_ADMIN_KEEP=1` keeps the host for running the tour
  alone. Admin strings go in `src/i18n/en.ts` and `nb.ts` (the types make a missing key a build error). Since M13-B
  it also builds the sample front end and serves it on `http://localhost:3292` (`ARONIA_E2E_ADMIN_WEB_PORT`) as the
  host's preview site, so the editor's preview pane shows at desktop width in every flow (run `pnpm build` first). The
  preview protocol (`aronia:ready`/`focus`/`highlight`/`patch`, version 2 since M17-B; `aronia:fields`/`edit` since M17-C, the
  editing in place in `edit.ts`; `aronia:opened`/`region` since M23) is in `@aronia-cms/preview`'s `bridge.ts` and the admin's
  `editor/preview/link.ts`: a change to one is a change to both and to 07. An edit from the page goes through the form's
  `set` (`editFromPage` in `EntryEditor.tsx`), never a write of its own; the fields it may take are `onPage` editors in
  `builtins.ts` (`onPageFields`). A rich-text block's stega mark is written before its text (`Stega.MarkBefore`), a plain
  value's after it: the overlay tells them apart by that (`opensWithMark`). The overlay trusts only the admin origin the
  host confirms (`IPreviewAdminOrigin`, `Aronia:Admin:Origin`); never fall back to the referrer. Every request a preview frame makes
  names its slot (M14-A2: `aronia-preview-slot` on fetches, `aronia_slot` on full-page loads, `?slot=` on the stream;
  `installSlotTransport`, `requestedPreviewSlot`); an adapter reads the session with `previewSessionOfRequest` (or
  passes the slot to `previewSessionOf`), never from the selector cookie alone, which is only the fallback.
- A person's own passkeys change only through `passkeys.*` from a session-bound token (`PasskeyRules`); the WebAuthn
  part is `IPasskeyCeremonies`, which `Aronia.Identity` implements on the current request. A changeset's content
  changing as a side effect (a rebase, a schema rewrite) calls `ctx.RecordContentChange`, so `FlushWritesAsync` drops
  its approval without making anyone an author; run chunks pass their input to `RunInTransactionAsync`, which
  authorizes it again.
- The remote MCP server and the stdio one share their tool definitions: a curated tool is `[McpTool(name, Title =,
  Description =)]` on its core operation, and both servers read it (with `McpToolRules`' annotations) from the catalog.
  Add a tool there, not in `src/Aronia.Cli/Mcp/McpTools.cs` or `src/Aronia.Mcp/McpToolset.cs` (those hold only the
  composite and developer tools). The agent rules live in `AgentRules` (core) and `SkillGenerator.Rules` (CLI), kept
  equal by a test.
- The SDK keeps the MCP sessions; what bounds them is ours ([08](docs/spec/08-agents.md#sessions)): `McpMessages` (how large a message may be,
  before the SDK reads it) and `McpSessions` (how many a person has; it ends one through the SDK's own `DELETE`). Anything new a session keeps
  of what a client sends needs a bound there. Tests: `RemoteMcpTests.Sessions.cs`.
- OAuth (`Aronia.Identity`) is our own server over the token store (ADR 0023, kept for v1): access tokens are `api_tokens` of
  kind `oauth`, bound to a resource by `details.audience`; the MCP server accepts only those issued for it.
- Users (M8-A): the rules (linking by verified email, provisioning, role mapping, links, throttles, lockout, disabled
  users, sessions) live in the core's `UserAccounts`; `Aronia.Identity` only does WebAuthn (`Passkeys`), password
  hashing and the pages. A user's access is `AccessGrants.LoadAsync` (configuration grants plus stored ones); roles are
  defined in configuration only. Passkey tests use `SoftwarePasskey` and `SignInBrowser` (Aronia.Testing) against a
  host started with `listen: true`, and read invitation and recovery links from `DevelopmentEmailSender.Sent`
  (`UserIdentityTests`). Recovery emails go out from the `users.recovery` job, never the request: tests call
  `JobScheduler.RunPendingAsync` after asking. An identity provider's sign-in finds an existing user only by a linked
  login or a trusted email, never by a bare subject; keep it that way (M8-A2). Built-in users are on by default, so an
  authorization goes to `/oauth/signin` first: a scripted
  browser follows the provider's `data-provider` link there (the test browsers and `scripts/mcp-claude.mjs` do). Read
  events in tests from `aronia.events` (there is no `GET /events` yet). Tokens made
  with them carry their connection (`details.authorization`) and are revoked with it. Whether a connection is the
  CLI's (first-party) is decided at authorize time and stored on it; never derive it from a token request. Outside
  development `Aronia:Identity:Issuer` is required.
- M8-B1's OAuth additions live beside the code flow: `AuthorizationServer.Flows.cs` (registration, the device flow,
  client credentials), `ClientMetadataResolver` (resolves `dcr_` ids from `clients` as it does CIMD URLs; the
  redirect-host allow-list), and `ConnectionOperations.cs` in the core (`connections.*`, `clients.*`). A device
  sign-in is an authorization request without a redirect URI that names its device grant, so it reuses the sign-in and
  consent pages. Remembered consent is a live connection that covers the request (https redirects only). A user's
  writes take the user's access lock shared in the executor (`LockUserAccessAsync`) before anything else; keep new
  identity writes that create tokens for a user behind it (or the user row's `FOR KEY SHARE`, as the authorization
  server does). A provider's trusted email finds a user who already signs in another way only with `LinkByEmail`
  (`IdentityFixTests`, `OAuthServerTests`).
- Approvals (M8-B2): the gate is `ChangesetReviews.EnsureApprovedAsync`, called from `ChangesetPublishing.PublishAsync`
  (every changeset publish: the operation, scheduled publishes, plans) and the schedule handler; direct publishes go
  through `ChangesetReviews.EnsureDirectAllowed` in `Publisher.RunAsync` (and restore). Don't add a publish path that
  skips them. Whether the approvals given are enough is `ApprovalCoverage`'s to say, wherever it is asked (the gate, what a view shows, unschedule). A write into a changeset goes through `ChangesetRules.ForWriteAsync` (via `WriteTargets.ResolveAsync`,
  `AgentChangesetAsync`, add/remove entry) before its entry locks: it records the author and, for an approved
  changeset, takes its lock exclusively so `ChangesetReviews.FlushWritesAsync` (run by the executor after the handler)
  can drop the approval. Review steps are ordered by `changeset_reviews.seq` (times can be equal under a fake clock).
  Approving needs `ctx.Actor.SessionId` (a session-bound token) and a stepped-up session: tests get one with
  `SignInBrowser.RegisterPasskeyAsync` (or a provider sign-in at `/auth/signin?return=`), `SignInBrowser.SessionTokenAsync`
  and `SignInBrowser.StepUpAsync` (`ApprovalTests`), or insert a stepped-up `user_sessions` row and run the operation
  with `Actor.LocalDeveloper(...) with { SessionId = … }` (`SchemaPlanTests`). Nothing acts through a stored actor
  without `StoredActors.RecheckAsync` (runs' chunks, due changesets, counted approvals and schema approvals); lock order
  is in ADR 0022's last section.
- The template's content (`templates/Aronia.Templates/content/aronia`) is a real project named `AroniaStarter` (the
  template's `sourceName`) with Aronia versions written as `0.0.0-aronia`, which packing replaces with the package's
  version. After a change to the starter model, regenerate its committed `aronia.schema.json` and `web/src/aronia.gen.ts`
  (build a generated project, or `aronia codegen --manifest … --out …`; `CodegenTests` and the E2E fail while they are
  stale), and rewrite its skill with `ARONIA_E2E_UPDATE=1 scripts/e2e-template.sh`.
- npm package changes that the starter uses need the template E2E, which the batch's full gate runs (the sample front end uses the workspace packages,
  the starter the packed tarballs).
- Deploy v0 as a single replica: remote MCP sessions are stateful and the token cache is per replica. The Data
  Protection key ring lives in Postgres (`data_protection_keys`), so sign-ins survive restarts. Persist the blob directory (see
  [02](docs/spec/02-architecture.md#processes-and-roles)).

## The CLI and codegen

- `src/Aronia.Cli` is the `aronia` .NET tool. It references no other Aronia assembly ("protocol only"; it has its
  own copy of the manifest's wire shape). It must stay trim-safe: `IsAotCompatible` turns the trim, AOT and
  single-file analyzers on, warnings are errors, and JSON goes through `CliJsonContext` only.
- A native AOT publish (`dotnet publish src/Aronia.Cli -c Release -r linux-x64 -p:PublishAot=true`, the v1
  distribution) restores against its own `packages.aot.lock.json`, which covers every RID the CLI ships for. After
  a dependency change, refresh it with that publish (not `dotnet restore -r`) and commit it.
- Run it from the repository with `dotnet run --project src/Aronia.Cli -- <args>`. It finds `aronia.json` in the
  working directory or a parent; the sample's is `samples/aronia.json`.
- Every command prints through `CliOutput` (the envelope and exit codes in
  [08 Agents](docs/spec/08-agents.md#output-contract)) and fails by throwing `CliProblemException`.
- Commands live in `src/Aronia.Cli/Commands` (one file per area), each a thin layer over an operation run through
  `Exec.RunAsync` (sign-in, the catalog from `GET /operations`, confirmations, the envelope's meta). Never hand-write an
  operation's input shape: bind it from the catalog. `Host/` is the HTTP side (`Connection`, `OperationCaller`,
  credentials), `Plans/` the YAML reader and writer, plan files and export, `Mcp/` the stdio MCP server, `Skill/` the
  skill and the CLI reference generators.
- `tests/Aronia.Cli.IntegrationTests` runs the CLI in process against a `AroniaTestHost` of the sample model
  (`CliSession`: its own config folder and environment variables, none of the machine's), and `aronia mcp` as a process
  against a host started with `listen: true`. After changing commands, options or descriptions, regenerate
  `docs/reference/cli.md` and the sample's skill (`samples/.claude/skills/aronia/`) with `ARONIA_UPDATE_SNAPSHOTS=1`
  and commit them; tests fail while they are stale.
- Commands the CLI prints for someone to run (fixes, the confirm flow's command line, hints) go through `Invocation`
  (`Invocation.Fix("login")`, `{Invocation.Prefix} login` in prose), never a literal `aronia …`: it prints `dotnet
  aronia` under the `dotnet` host, `npx aronia-cms` from the npm wrapper, `ARONIA_COMMAND` when set. Test contexts set
  `ProcessPath` to a native binary, so tests see `aronia …`.
- The CLI keeps credentials in `$ARONIA_CONFIG_DIR` (else `$XDG_CONFIG_HOME/aronia`); tests and scripts set
  `ARONIA_CONFIG_DIR` so they never touch yours (a named config folder also keeps token secrets out of the OS
  keychain unless `ARONIA_KEYCHAIN=1`; tests replace `CliContext.OpenKeychain` with one in memory, never the machine's). Under Claude Code `CLAUDECODE` is set, so the CLI acts as an agent
  (agent token, per-client changeset, no prompts); `ARONIA_AGENT=0` turns that off.
- To use the stdio MCP from Claude Code in a project (the sample: `samples/`), put a `.mcp.json` beside `aronia.json`
  and sign in once (`aronia login`); the server signs in with the agent token itself:

  ```json
  { "mcpServers": { "aronia": { "command": "aronia", "args": ["mcp", "--env", "local"] } } }
  ```

  From this repository without installing the tool, use `"command": "dotnet"` with
  `"args": ["run", "--project", "../src/Aronia.Cli", "--", "mcp", "--env", "local"]`. Don't add it to anyone's own
  configuration for them.
- After a change to the sample model, regenerate the front end's types:
  `cd samples && dotnet run --project ../src/Aronia.Cli -- codegen`, and commit `samples/web/src/aronia.gen.ts`
  with the manifest. A test fails while it is stale. After an intended change to codegen output, accept the new
  snapshots with `ARONIA_UPDATE_SNAPSHOTS=1` as for the generator.

## Running the sample site

```sh
podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 docker.io/library/postgres:18
dotnet run --project samples/Example.Cms        # http://localhost:5180, Development environment
ConnectionStrings__aronia="Data Source=data/aronia.db" dotnet run --project samples/Example.Cms   # or on a SQLite file, without the first line
```

The host also serves the review and approval UI at `/admin` (`AddAdmin()`) and the remote MCP server at `/mcp` (`AddMcp()`): without an identity provider its sign-in page offers
the local developer over loopback in development, beside passkeys (`scripts/e2e-mcp.sh` shows a run with a fake OIDC
provider). `aronia users invite` sends the invitation email to the host's log in development (the development sender).
Startup migrates the system schema and applies the model's schema plan. Uploads go to
`samples/Example.Cms/data/blobs` (ignored by git; `Blobs:Root` moves them). The Authoring API takes
`Authorization: Bearer aru_dev_local_example_token` (from `appsettings.Development.json`); the Query API needs no
token. Remove the container afterwards (`podman rm -f aronia-pg`).

`deploy/kitchensink/` runs the sample as the public demo (Docker Compose behind Dokploy's Traefik, a test environment;
its README has the steps). `cms.Dockerfile` pins the SDK image whose runtime the lock files follow: move its tag when they
move. A new project the host references outside `src/`, or a file a build reads from elsewhere in the repository, needs a
`COPY` there.

The front end (`samples/web`, TanStack Start) reads the host from `ARONIA_URL` (default `http://localhost:5180` in development; a production build doesn't start without it):

```sh
pnpm install && pnpm build                       # at the repository root
pnpm --filter example-web dev                    # Vite dev server (port 3000, or the next free one)
cd samples/web && ARONIA_URL=http://localhost:5180 pnpm start   # the production build, served with srvx on :3000
```

It renders whatever is published. Seed the sample content from `samples/`:
`dotnet run --project ../src/Aronia.Cli -- login` then `dotnet run --project ../src/Aronia.Cli -- seed` (pages, articles,
authors, tags, the site settings, the `main` and `footer` menus and redirects; applying it again changes nothing). The
first page is the site root `/`.

The sample model has two sites: `main`, the shop's journal, and `docs`, its help centre (`DocsSite`: guides as `docPage`, a type
only it allows, as `article`, `newsPage` and `siteSettings` are main's alone; both use the shared authors and tags). The seed fills
both. Both front ends pick the site by host name: the TanStack site serves main at http://localhost:3000 and the help centre at
http://docs.localhost:3000, the Razor host at http://localhost:5190 and http://docs.localhost:5190 (`*.localhost` is loopback in
browsers and curl; the origins are in each host's `appsettings.Development.json`). With two sites served, Query API reads, GraphQL
root fields and creates of pages, singletons and redirects name their site (`site=main`); the harnesses do.

## Pull requests

Every pull request shows its change; prose alone isn't enough. Put both of these in the description:

- **An overview, in every pull request.** Open with the smallest visual that makes the change clear: a `diff` sketch of a
  call tree, component tree or file layout, pseudocode, or a Mermaid diagram, with a sentence or two beside it. Use
  the `show-me` skill ([.claude/skills/show-me](.claude/skills/show-me/SKILL.md); read the file if your tool doesn't load skills
  from there). GitHub doesn't render HTML files, so use its Markdown forms, or attach a screenshot of the HTML.
- **Screenshots, when anything a person sees changes** (the admin, the host's pages and emails, the preview overlay, the
  sample sites, the starters, the CLI's output): before and after, of the same state at the same size, or only after for something new.
  Add dark mode, a phone or Norwegian where the change differs there. Attach a short video when a still can't show it: motion,
  dragging, a flow over several steps. Take them from the running change, never a mock-up, and look at each one before you attach it.

Good sources for the pictures are Storybook, the admin demonstration's scenes (`?scene=`), and the shots the E2E scripts leave in
`artifacts/`. Never commit them: upload them with `--attach` (`gh pr create`, `gh pr edit` and `gh pr comment` take it, in recent
versions of `gh`), which rewrites the body's references to local files:

```sh
gh pr create --title "…" --body-file body.md --attach before.png --attach after.png   # body.md has ![Before: …](before.png)
```

The repository is public, so pictures show sample content only: no real sites, names, email addresses or tokens. When a
later push changes what a picture or the overview shows, replace it.

## Ground rules

- **The spec is the source of truth until code exists.** Once code exists, the spec describes intent and the code
  describes behaviour, and the two must agree. A change that alters behaviour updates the spec page in the same
  change.
- **Use the glossary's words.** [GLOSSARY.md](GLOSSARY.md) defines the domain language: entry, variant, version,
  changeset, component, reference and so on. Don't introduce synonyms ("document", "block", "page" as a storage
  concept, "project", "release"). If a new concept is needed, add it to the glossary first.
- **Keep [docs/overview.html](docs/overview.html) in step.** It is a visual summary of the spec. A spec change that
  affects what it shows updates it in the same change.
- **Know which cut you are building.** v0 is the dogfood cut and v1 the production cut. The
  [roadmap](docs/spec/12-roadmap.md) lists what v0 leaves out. Don't build v1-only surfaces during v0.
- **Record hard-to-reverse decisions** as an ADR in [docs/adr/](docs/adr/). Write one only when the decision is
  hard to reverse, surprising without context, and the result of a real trade-off.
- **Rules live in the domain core.** Never enforce a content rule only in an API endpoint, the CLI, the MCP layer
  or the admin. If a rule must hold for one surface, it must hold for all of them.
- **One definition per operation.** Operations are defined once in the operation catalog. HTTP routes,
  CLI commands, MCP tools and SDK methods are generated from it or are thin wrappers over it. Don't hand-write a
  second shape.
- **Keep examples generic.** Use made-up hosts (`example.com`, `docs.example.org`) and generic content (articles,
  authors, landing pages). Never name a client or real site.
- **Out of scope unless the spec changes:** commerce, GraphQL mutations, conversations stored by the host (the admin
  assistant, M22, keeps them in the browser tab), web analytics beyond the statistics module's totals, admin-authored scripts, runtime-defined content
  types, and hard multi-tenant isolation. See [01 Vision and scope](docs/spec/01-vision-scope.md#non-goals).
