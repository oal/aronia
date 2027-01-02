# The admin

The preview protocol, which `src/editor/preview/link.ts` speaks, has its notes in [preview](../preview/AGENTS.md).

- The review UI is `packages/admin` (private). Its tests are Vitest with Testing Library
  on happy-dom against a fake host (`packages/admin/test/harness.tsx`); keep it free of `any`, and of rules (it calls
  the Authoring API only). The page's CSP allows no inline script or style: host settings go in the
  `aronia-config` meta tag `Aronia.Admin` fills in. Storybook (M16-A, local only): `pnpm --filter @aronia-cms/admin
  storybook` (port 6006) or `build-storybook` (CI builds it); every component in `src` (every page and dialog too)
  gets stories in a `*.stories.tsx` in its own folder (`tags: ["autodocs"]`, no `any`), on the
  fake host in `packages/admin/testing/fakeHost.tsx` that `test/harness.tsx` re-exports and the fixtures in
  `packages/admin/testing/fixtures.ts` (a page's host: `changesetHost`, `assetHost`, `peopleHost`, `settingsHost`,
  `schemaHost`). `test/story-coverage.test.ts` fails on a `.tsx` exporting a component that no stories file beside it
  imports or names in a `// Covers: a.tsx, b.tsx` line (its allow-list says why for the few exceptions), and
  the `test/stories*.test.tsx` files (shares of `test/stories.tsx`, run beside each other) render every story in English/light and Norwegian/dark with axe (a story can't fix its own
  language: `<html lang>` follows the run). Tokens live on `:root` in `styles.css` with the dark values twice
  (`data-theme` and the media query); `test/tokens.test.ts` checks them, `pages.css` and AA contrast. The design system as built (tokens, the named rules, the frame and layouts, how to add a component) is
  [packages/admin/DESIGN.md](DESIGN.md) (sidecar `packages/admin/.impeccable/design.json`); keep it in step with `styles.css`. Its hashed files are served under `/admin/static/` (Vite's
  `assetsDir`); every other `/admin/…` path is the router's (`/admin/assets` is the media library). A page loaded when opened is `lazyPage(() => import(…))` in `router.tsx`, never React's `lazy` ([13](../../docs/spec/13-admin.md#pages-that-load-when-opened)). The page stays drawn while the next page's script loads: its effects must check the router is still on its path before navigating (the entry editor's `leaving`), or it takes the address back (`test/scheduled-never-live.test.tsx`). The host's own pages (`Aronia.Identity`) are styled only by
  `src/Aronia.Identity/Assets/pages.css` (the admin's tokens, embedded, `style-src 'self'`); keep both token sets in step.
  An admin call that writes the draft outside autosave (restore, resolving a marker) goes through
  `EditorSession.serverWrite`, so typed changes are flushed first and rebased after; a dry run's confirm token comes
  from the typed client's `onConfirmToken`.
- The entry editor (`packages/admin/src/editor`): every field editor is registered in `builtins.ts` (`{ kind,
  format?, component, labelling }`), and the form looks each field up there; add an editor there, never a branch on a
  kind in `Form.tsx`. Editors hold no content rules: they send values as patches through the editor session (`set`,
  `unset`, `ops` by item key, never `replacePart`) and show the core's warnings and refusals. `editorFlow` in
  `scripts/admin-shots.mjs` is its browser proof (two browsers, leases, uploads), run by `e2e-admin.sh`.
- Admin extensions (`src/extensions`, [ADR 0047](../../docs/adr/0047-admin-extensions-run-in-the-admins-page.md)): the host's `AdminConfig.extensions` knows each extension before code loads; `EditorRegistry.find(field)` resolves a field's `{extension}/{editor}` to `ExtensionFieldEditor`, which imports once on first show, waits for stylesheets, keeps its last height meanwhile (`heights.ts`), and falls back to the built-in editor with `form.extensionFallback` on any failure. Extension fields are never patched to the page or edited in place (`pageFields.ts`). An extension's one section is served by the `/$section/$` route (`src/extensions/sections/SectionHost.tsx`); it has no built-in fallback, and `ADMIN_OWN_ADDRESSES` (`components/sections.ts`) must match the host's `AdminExtensionRegistry.ReservedNames` through `tests/fixtures/admin-sections/addresses.json` and `router.tsx`. The public API and Vite helper live in `packages/admin-extensions` (README there); `src/extensions/runtime.tsx` is what the admin's import map serves as `@aronia-cms/admin-extensions`. `useChangeCount` counts whatever invalidates `["content"]`; only typing is left out (`isChangeCount`). Leave out nothing else. What it takes from `components/` is public API: a changed prop is a new `ADMIN_EXTENSIONS_API_VERSION`. See one at work: `samples/Example.OpeningHoursEditor`, `E2E_ONLY=extensions`. `CreateDialogs` holds a section's create dialogs; `RedirectDialog` loads lazily there.
- The editor's saving (`packages/admin/src/model/patch.ts`'s `EditBuffer`, `src/editor/session.ts`) has a fast-check
  model test, `test/session.properties.test.ts`: a simulated host with the core's patch semantics and a second writer,
  and a second property for Undo in a field open over the page (it never changes what the other writer wrote, and nothing it writes is refused).
  Both hold the lists to their order, and the form's operations to items the draft they are based on has (`placedWithout`
  moves them beside the nearest one left when an unsent or refused item goes).
  A change to `entries.update`'s patch rules (ops, paths, refusals, conflicts) changes its host too; extend its
  commands when the editor gains a way to change content. `ARONIA_PROPERTY_ITERATIONS`/`ARONIA_PROPERTY_SEED` work
  there as in the .NET suites.
- `LONGEST_WAIT` and `FIRST_WAIT` (`session.ts`) say when a write must have gone. A takeover (`useLeased`) waits for the other form's
  `wroteLast`, and by these where no write comes: change them together.
- Never set state from a native `input` listener below React's root: a waiting redraw puts the old text back before React sees the key, and the letter
  is lost. Listen on `document`.
- Never lock the field a person is writing in because the lease went: `EditorSession.goesOn` keeps it open until they leave it, or their
  keys are dropped with no word said. Whatever turns an editor read-only asks it (`editor/TakenOver.tsx`).
- **Claims are per top-level field ([13](../../docs/spec/13-admin.md#field-claims)).** One starts at the first change in the field, and is released after the
  save when focus leaves it or the form closes. A field someone else has claimed is read-only, except the one the person is typing in (`goesOn`).
- The live stream is in `src/live`: one tab leads and holds the browser's stream, and passes hints to the others. A hint only says what to read
  again: never take content or a right from it, and keep every screen working without it.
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
- **The assistant ([08](../../docs/spec/08-agents.md#the-admin-assistant-m22), [13](../../docs/spec/13-admin.md#the-assistant-m22)).**
  `src/assistant/wire.ts` is the only module that knows the endpoint, and the conversation is sent back exactly as the host returned it. Stories and tests script turns
  with `testing/assistantScript.ts` and `assistantFixtures.ts`. The flows `m22a`, `m22b` and `m22` run on `scripts/assistant-model.mjs`, a scripted model on
  loopback port 3293. `ARONIA_E2E_ADMIN_ASSISTANT_{ENDPOINT,MODEL,KEY}` point them at a real one: keep those in the environment, never in a file.
- On a phone the bar is one line: what a page adds to it goes in the "…" menu (`useCompactBar`), and what is fixed at the
  window's foot stands on `var(--bar-top)`, over the keyboard. Under a finger targets are 44 px and inputs 16 px. Flow: `E2E_ONLY=phone`.
- **A field over the page ([13](../../docs/spec/13-admin.md#fields-over-the-page), [07](../../docs/spec/07-frontend.md#fields-opened-over-the-page)).**
  `src/editor/surface` draws the form's own rows on the editor's own session: it holds no rule and never writes another way. Which surface it is (popover, dialog, drawer) never
  changes once something is typed. Flow: `m23`.
  - Undo is the session's (`EditorSession.trackUndo`), one three-way merge (`model/undo.ts`) that keeps others' changes. Never compute it in the surface.
  - An editor whose text can be something that isn't a value yet says so with `useUnfinished`, or closing loses it unasked. One that takes Escape for
    something of its own prevents the event's default, or the surface asks its question. ProseMirror prevents every Escape, so its text is the exception there.
  - The form stays mounted, so a field's rows exist twice: scope a test's queries to `form.editor-form` or the surface. Mark a rich-text transaction
    that comes from outside with `TAKEN_IN`, or both editors open their menus.
  - A picture's text (`PictureText.tsx`) holds a lease and claims of its own, shared by every row showing that picture. The
    form's copy beneath an open surface is inert (`OpenFieldSurfaceContext`): it must not hold a second lease or show a second notice,
    but its path stays registered (`FormSaving.showPicture`) so `usedPictures` keeps the picture's publish state.
  - A press's second press (500 ms, `secondPress.ts`) must reach nothing of the admin's.
- **The overlay's features are asked for by name** (`editor/preview/link.ts`, `support.ts`). An older overlay on a site must keep working: send nothing it hasn't named,
  and load a second frame of a site only once a first has said `compare`, since an older one keeps one slot per tab.
- **The review ([13](../../docs/spec/13-admin.md#comparing-on-the-pages-m24), ADR 0037).** `pages/review` draws it, with frames, ticks and published sides from `pages/compare`
  and the actions from `pages/changeset`. `reviewMain` (`model/review.ts`) alone decides the bar's main action. `model/changes.ts` lists an entry's changes in reading order. Diffs are bounded by
  `DIFF_LIMITS` (`model/diff.ts`): keep `test/diff.test.ts`'s large cases. A frame behind the text stays loaded and as wide. Flow: `m24`.
- **Write mode ([13](../../docs/spec/13-admin.md#write-mode), ADR 0038).** The layout comes from the model alone (`model/writeMode.ts`). `editor/write/WriteDocument.tsx` draws the form's
  own `FieldRow`s with an `appearance`, so conflicts, leases and refusals hold there: never write a second row. A field's place in the `/` menu is `editor/elsewhere.ts`'s.
  `@tiptap/suggestion` is MIT and pinned exactly. Flow: `writemode`.
- **The entry on the stage ([13](../../docs/spec/13-admin.md#layout)).** `EditorLayout` (`editor/EditorStage.tsx`) outlives the open entry. Never remount the page's
  iframe or the one form element, whatever the mode, drawer, tab, width or language (`test/stage.test.tsx`). Open the drawer for the person with
  `drawer.show`; `drawer.choose` is their own choice and is remembered. The frame's parts (`components/Shell.tsx`, `Bar.tsx`, `FramePanel.tsx`) take what a page adds through `BarSlot`
  and `PanelSlot`. An earlier version (`editor/versions`) covers the stage and never replaces it. In the browser flows `watch` reads a model without write mode;
  `writeMode(context)` gives a flow the real one.
- **"This person, in the admin" is one rule**: `isPerson` (`model/review.ts`), as `useIsMe()` in a component. Never compare an actor's `id` alone, or its `client` with null: a person's own acts here carry the
  client `aronia-admin`, and an agent acting for them has their id. The fixtures give people that real client (`ADMIN_CLIENT` in `testing/fakeHost.tsx`): keep it in new ones. Name an actor with
  `actorWithClient`, which leaves the admin's client out.
- **The text's tools** are drawn in the stage's slot (`richtext/toolsSlot.tsx`). Whatever covers the strip wraps its fields in `ToolsInField`, or their tools are out of reach.
- **The caret** goes to the writing only through `askForCaret` (`editor/caret.ts`), which the person's next act ends. Never focus a text from something that loads. Flow: `stage`.
- **A list on the stage** draws its filters with `ListPanel` (`components/ListPanel.tsx`), its search with `PanelSearch`, `ListFiltersButton` in its header and `NewInBar` in the bar.
  Lists of entries are `EntryList` (`pages/content`), with `listFilters` for what the address says. In a test, `sizeWindow(1440, 900)` has the panel open. An extension gets these as `ListPage`.
- **A page about something else than content** (People, Statistics, System, the settings) is a `DocumentPage` (`components/DocumentPage.tsx`): give it its title, trail, main action and
  what was `said`, and put what it reads in `Read`. Don't draw a heading, a back link or a loading line of its own.
  Statistics' pages use `StatisticsPage` around it, which has the period; System's take their steps from `useSystemTrail`.
- **An asset field's picker** (`editor/AssetPicker.tsx`) is the library's `AssetList` in a dialog with a `ShellContext` of its own, so the editor behind it stays mounted. An asset's file goes to the stage through `FileStageContext`.
- **The Redirects view ([13](../../docs/spec/13-admin.md#redirects), [06](../../docs/spec/06-api.md#redirects)).** `redirects.list` and `redirects.check`
  (`Operations/Entries/Redirects.cs`) read redirect entries and route history together, and follow an address by the query engine's own answer
  (`QueryEngine.AnswerAsync`, which `ResolveAsync` shares): never work out a redirect a second time, here or in the admin. `pages/content/Redirects.tsx` takes the type list's place where the type has `redirects`,
  with `AddressTrace.tsx` and `RedirectForm.tsx`. Tests: `RedirectReadTests`, `test/redirects.test.tsx` on `testing/redirectFixtures.ts` (the stories', the demonstration's
  scene `redirects`); `E2E_ONLY=redirects` runs its flow.
- **The Forms section ([13](../../docs/spec/13-admin.md#forms)).** It is the admin extension in `packages/forms-admin`, declared by `Aronia.Forms`, and shows when `forms.list` is among `access.mine`'s
  operations. Who may open an inbox, export or change recipients comes from each form's `access` (`none`, `locales`, `whole`),
  never a rule of the admin's own. Answers are strangers' text: draw them as text only, never as HTML or links, and never put
  them in the address, browser storage, a log or the assistant's context. Its tests, stories and the demo stay here and load its source through `testing/formsExtension.ts` in the real `SectionHost`, with `testing/formsFixtures.ts` (`demo/forms.ts`; scene `forms`). Flow: `forms`.
- **Comments** ([15](../../docs/spec/15-comments.md#in-the-admin)): `src/comments`, whose provider stands in the frame, above the page, so a thread outlives a change of entry. Host for tests, stories and the demonstration: `testing/commentsHost.ts`. Flow: `comments`.
