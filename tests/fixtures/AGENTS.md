# Rules written more than once

Each rule below has two or three implementations on purpose, held together by the cases here, which every suite runs. Change the cases first, then every copy.

- The title rule exists twice, on purpose: `EntryLoader.Title` with `ContentTypeSchema.TitleFields` (core: the `[Title]`
  field, else the first text field with a value that every reader gets) and `packages/admin/src/model/title.ts` (the
  editor's heading follows the fields per keystroke). A change to one is a change to both and to
  `tests/fixtures/titles/cases.json`, which both suites run (`TitleFixtureTests`, `title.test.ts`).
- The slug rule exists twice, on purpose: `Routing.Slugify` (core) and `packages/admin/src/model/slug.ts` (the form's
  slug follows the title per keystroke). A change to one is a change to both and to `tests/fixtures/slugs/cases.json`,
  which both suites run (`SlugFixtureTests`, `slug.test.ts`).
- The UI language rule exists twice, on purpose: `UiLanguages.Negotiate` (core, from the `Accept-Language` header)
  and `pickLanguage` (`packages/admin/src/i18n/language.ts`, from `navigator.languages`). Both count `no` and `nn` as
  `nb` in the browser's order. A change to one is a change to both and to `tests/fixtures/languages/cases.json`, which
  both suites run (`LanguageFixtureTests`, `language.test.ts`).
- What a visibility group can be called is written twice, on purpose: `CreateToken.Validate` and `visitorHeader` in `@aronia-cms/client`.
  A change to one is a change to both and to `tests/fixtures/visibility/groups.json`, which both suites run (`VisibilityGroupFixtureTests`,
  `visibility.test.ts`). What a model may declare is stricter (`ARN0036`).
- The text filter fold (`NFC(simple case fold(NFC(x)))` for `startsWith` and `containsText`) exists in the core as `TextFold` (used by
  SQLite's functions) and in Postgres SQL (`normalize` and `casefold`). Its cases are `tests/fixtures/text-filter/cases.json`, which
  `TextFoldTests` and `TextFilterTests` (both storages, and the Postgres SQL fold equivalence) run.
- The link rule exists twice, on purpose: `Markdown.IsSafeHref` (core) and `isSafeHref` in `@aronia-cms/richtext`. A change to one is a
  change to both and to `tests/fixtures/links/cases.json`, which both suites run (`LinkFixtureTests`, `richtext.test.ts`).
- Markdown is parsed twice, on purpose: `fromMarkdown` in `@aronia-cms/richtext` and `Aronia.Content.Markdown` (server-side
  `{ "$markdown" }` input). A change to one is a change to both and to `tests/fixtures/richtext/markdown`, which both
  test suites run. Both must stay linear in their input: no recursion input can deepen past `MaxNesting`, no rescan
  per character (use the bracket stack, `TextIndex` and the delimiter stack), no regex that backtracks, whitespace
  only through `IsSpace`/`isMarkdownSpace`. `markdown/adversarial/cases.json` times both; add a case for any new
  construct's worst input. The scratch parity harness idea (feed the same inputs to both and diff) is cheap to redo.
- The stega codec is written three times, on purpose: `Aronia.Content.Stega` (the engine's marking, and `Unmark` on
  writes), `@aronia-cms/preview`'s `stega.ts` (the overlay; re-exported by the adapters) and the clean rule
  `withoutMarks` in `packages/client/src/marks.ts` (the client can't import the preview package, which depends on it).
  A change to the mark's form or the clean rule is a change to all three and to `tests/fixtures/stega/cases.json`,
  which every suite runs (`StegaFixtureTests`, `stega.test.ts`, `marks.test.ts`).
- The HTML walk that leaves stega marks in a page's text only exists twice, on purpose: `Aronia.Razor`'s `Markup.WithMarksInTextOnly`
  and `@aronia-cms/preview`'s `withMarksInTextOnly` (`markup.ts`, used by Astro's middleware with `astro-island` kept whole). A change
  to one is a change to both and to `tests/fixtures/stega/markup.json` (`FixtureTests`, `markup.test.ts`).
- Where a component's fields are addressed for editing on the page is written three times, on purpose: `StegaMarker` (the engine's
  marks), `ViewOf.ScopeOf` (`Aronia.Razor`) and `componentScope` in `@aronia-cms/preview`'s `editable.ts`. A change to one is a
  change to all three and to `tests/fixtures/addresses/cases.json`, which every suite runs (`AddressFixtureTests`,
  `FixtureTests`, `addresses.test.ts`). React's and Astro's component lists get theirs from `componentEdit`
  (`packages/preview/src/views.ts`), so a view never builds an address: give it `edit`, in the samples and starters too.
- Structured data (`packages/client/src/jsonld.ts` and `JsonLdGraph` in `src/Aronia.Core/Reading`,
  [07](../../docs/spec/07-frontend.md#structured-data)): the graph is defined by `tests/fixtures/jsonld/cases.json`, which both run
  (`jsonld.test.ts`; `FixtureTests` in the Razor tests). A change to a node, an id or what is left out is a change to the cases
  first. Nothing about schema.org goes in the content model, the API or the admin.
- The page cache limit's rule ([07](../../docs/spec/07-frontend.md#cache-limits)) is written twice, on purpose: `applyCacheLimit` in `@aronia-cms/client`'s `cacheLimit.ts` and
  `CacheLimitRules` in `Aronia.Razor`. A change to one is a change to both and to `tests/fixtures/cache/cases.json` (`cache-limit.test.ts`, `FixtureTests.CacheLimits`).
  The adapters mark a limited page `Aronia-Limited` for `createTagCache` and take it off the answer.
- A site's protective headers ([09](../../docs/spec/09-security.md#a-sites-pages)) are written twice, on purpose: `packages/client/src/security.ts` (the TanStack Start and Astro adapters) and
  `Aronia.Razor`'s `SiteHeaders`. A change to one is a change to both and to `tests/fixtures/security/cases.json` (`security.test.ts`, `FixtureTests.Security`). The policy is opt-in (`contentSecurity`; who may frame the site is `frameAncestors`, with or without it), and
  every starter and sample opts in, so nothing they show may need an inline script; no nonce may reach a visitor (pages are cached). `scripts/site-browser.mjs` (`checkSite`) is the browser's proof:
  `e2e-template.sh` and `e2e-razor.sh` run it on each front end, in development and built; a new starter page joins its list there.
- Four rules of the Razor front end exist twice, on purpose: `PreviewRules` (with `HostRules`) and `@aronia-cms/preview`'s routes,
  `ImageRules` (with the core's `ImagePlan`, which the image processor renders by) and `SeoRules` and `@aronia-cms/client`'s image and head helpers, `RichTextView` and `toHtml`. A change to one is a
  change to both and to `tests/fixtures/{preview,images,seo}/cases.json` and `tests/fixtures/richtext`, which both suites run
  (`FixtureTests` and `RichTextFixtureTests`; `server-fixtures.test.ts`, `page-fixtures.test.ts` and `fixtures.test.ts`).
- What looks automated is written twice, on purpose: `looksAutomated` in `packages/client/src/collector.ts` and `KnownBots.LooksAutomated` in the core. A change to one is a
  change to both and to `statistics/bots.json`, which both suites run. The other files in `statistics` have one implementation, in the CMS.
- `agent-tools/cases.json` has one implementation, `AgentTools.Contract.cs` in `Aronia.AspNetCore`, that `Aronia.Cli` compiles too. `AgentToolContractTests` is compiled into both
  suites and runs the cases on each build.
- Forms: `tests/fixtures/forms` holds how a posted body becomes answers (`bodies.json`), the same-origin rule (`origin.json`), the answers and the sent cookie
  (`answers.json`), the error summary's item text (`summary.json`) and the visitor message texts (`messages.json`). `Aronia.Forms`'s `FormSubmissionBodies`, `Aronia.Razor`'s `PreviewRules` and `FormMessages`, and `Aronia.Forms.Razor`'s `FormView` run
  them in `FormsFixtureTests`; `@aronia-cms/forms` runs them in `packages/forms/test/fixtures.test.ts`. Change the cases before any copy.
- Admin sections: tests/fixtures/admin-sections/*.json (AdminExtensionsTests, sections.test.tsx, icons.test.ts).
