# The admin

The preview protocol, which `src/editor/preview/link.ts` speaks, has its notes in [preview](../preview/AGENTS.md).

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
  [packages/admin/DESIGN.md](DESIGN.md) (sidecar `packages/admin/.impeccable/design.json`); keep it in step with `styles.css`. Its hashed files are served under `/admin/static/` (Vite's
  `assetsDir`); every other `/admin/…` path is the router's (`/admin/assets` is the media library). A page loaded when opened is `lazyPage(() => import(…))` in `router.tsx`, never React's `lazy` ([13](../../docs/spec/13-admin.md#pages-that-load-when-opened)). The host's own pages (`Aronia.Identity`) are styled only by
  `src/Aronia.Identity/Assets/pages.css` (the admin's tokens, embedded, `style-src 'self'`); keep both token sets in step.
  An admin call that writes the draft outside autosave (restore, resolving a marker) goes through
  `EditorSession.serverWrite`, so typed changes are flushed first and rebased after; a dry run's confirm token comes
  from the typed client's `onConfirmToken`.
- The entry editor (`packages/admin/src/editor`, M12-A): every field editor is registered in `builtins.ts` (`{ kind,
  format?, component, labelling }`), and the form looks each field up there; add an editor there, never a branch on a
  kind in `Form.tsx`. Editors hold no content rules: they send values as patches through the editor session (`set`,
  `unset`, `ops` by item key, never `replacePart`) and show the core's warnings and refusals. `editorFlow` in
  `scripts/admin-shots.mjs` is its browser proof (two browsers, leases, uploads), run by `e2e-admin.sh`.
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
- **The full-screen preview and the admin assistant (M22, [08](../../docs/spec/08-agents.md#the-admin-assistant-m22),
  [13](../../docs/spec/13-admin.md#the-assistant-m22), ADRs 0034 and 0035, done).** The full screen is `/admin/preview`
  (`pages/preview`), with the frame shared with the pane (`editor/preview/frame.ts`), editing on the page through
  `usePageEdits` (`pageEdits.ts`), its sessions in `PageSessions.tsx` (one per entry, locale and layer, kept past their page
  while something isn't saved, handed to the editor through `editor/handOver.ts`; no conflict UI of its own), and
  `aronia:point` in the overlay.
  The admin's side is `packages/admin/src/assistant`: `wire.ts` is the only module
  that knows the endpoint, the conversation is kept as the host returned it and sent back unchanged, it is a tab of the frame's
  panel and is a window over the full screen (`variant="window"`), `pointing.ts`'s `usePointing` offers it a `Pointer` from
  the full screen and the editor's pane, and **Work in** a chosen changeset is `Conversation.chosen`. Stories and tests
  script turns with `testing/assistantScript.ts` and `assistantFixtures.ts` (`assistantHost()`; the full screen's in
  `test/assistant-full-screen.test.tsx`). In `e2e-admin.sh`, `E2E_ONLY=m22a` runs the full screen's flow, `m22b` the panel's
  and `m22` the full screen's assistant, on `scripts/assistant-model.mjs`, a scripted OpenAI-compatible model on loopback
  port 3293 (`ARONIA_E2E_ADMIN_MODEL_PORT`); `ARONIA_E2E_ADMIN_ASSISTANT_{ENDPOINT,MODEL,KEY}` point it at a real model
  instead (keep those in the environment, never in a file).
- On a phone the bar is one line: what a page adds to it goes in the "…" menu (`useCompactBar`), and what is fixed at the
  window's foot stands on `var(--bar-top)`, over the keyboard. Flow: `E2E_ONLY=phone`.
- **Any field in full screen (M23, [13](../../docs/spec/13-admin.md#editing-fields-in-full-screen),
  [07](../../docs/spec/07-frontend.md#fields-opened-over-the-page), done).** `pages/preview/FieldSurface.tsx` opens a field of the page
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
  The form stays mounted while a field is open over the page, so its rows exist twice: scope a test's queries to `form.editor-form` or the
  surface, and mark a rich-text transaction that comes from outside with `TAKEN_IN`, or both editors open their menus.
- **Comparing a changeset on its pages (M24, [13](../../docs/spec/13-admin.md#comparing-on-the-pages-m24),
  [07](../../docs/spec/07-frontend.md#comparing-two-frames-m24), ADR 0037, done).** The route is `/admin/changesets/$id/compare`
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
- **Write mode, placeholders and the `/` menu ([13](../../docs/spec/13-admin.md#write-mode),
  [04](../../docs/spec/04-schema.md#editor-and-query-metadata), ADR 0038, done).** `[WriteMode]` on an entry or page type opens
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
  returns the caret to where it was. Browse shows the entry's page; Translate and assets never use write mode. `[Display(Placeholder = …)]`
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
- **The entry on the stage ([13](../../docs/spec/13-admin.md#layout)).** `EditorLayout` (`editor/EditorStage.tsx`) outlives the open entry. Never remount the page's
  iframe or the one form element, whatever the mode, drawer, tab, width or language (`test/stage.test.tsx`). Open the drawer for the person with
  `drawer.show`; `drawer.choose` is their own choice and is remembered. In the browser flows `watch` reads a model without write mode;
  `writeMode(context)` gives a flow the real one.
- **The Redirects view ([13](../../docs/spec/13-admin.md#redirects), [06](../../docs/spec/06-api.md#redirects), issue 525, done).** `redirects.list` and `redirects.check`
  (`Operations/Entries/Redirects.cs`) read redirect entries and route history together, and follow an address by the query engine's own answer
  (`QueryEngine.AnswerAsync`, which `ResolveAsync` shares): never work out a redirect a second time, here or in the admin. `pages/content/Redirects.tsx` takes the type list's place where the type has `redirects`,
  with `AddressTrace.tsx` and `RedirectForm.tsx`. Tests: `RedirectReadTests`, `test/redirects.test.tsx` on `testing/redirectFixtures.ts` (the stories', the demonstration's
  scene `redirects`); `E2E_ONLY=redirects` runs its flow.
