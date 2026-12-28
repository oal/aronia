# 03 Content model

The words used here are defined in [GLOSSARY.md](../../GLOSSARY.md). This page defines how the concepts fit
together and which rules hold between them.

## Overview

```
Site ──routes──▶ Pages (by route pattern; some placed in the site's tree) ──each is an──▶ Entry
                                                                                        │
                                   ┌────────────────────────────────────────────────────┼────────────────┐
                              Invariant part                                       Variant (en)     Variant (nb)
                                   │                                                    │                │
                published version ─┤  shared draft (0..1)  ·  changeset drafts (0..n, one per changeset)
                (immutable)        │  everyone edits it       forked, planned changes ("Spring campaign")
                                   └─ every publish creates an immutable version
```

## Entries

- An entry has one stable **id** (UUIDv7). It never changes and it is the same in every environment that received
  the entry through a plan or sync. There are no secondary ids, no database-local integer ids and no "version id
  inside the id".
- An entry has exactly one **content type**, fixed at creation. Changing the type is a schema migration concern,
  not an edit.
- An entry is either **site-scoped** (belongs to one site) or **shared** (usable from every site). Pages are always
  site-scoped. Content types can restrict which they allow: `[AllowedIn<TSite…>]` limits entries of a type to those
  sites (so they can't be shared either), checked at create. For a package's type the site's model says it instead
  with `[AllowedIn(typeof(T), typeof(Site)…)]` ([04](04-schema.md#content-types-from-packages)).
- An entry's **lifecycle** is `active` or `deleted`. Deleting unpublishes every part and sets `deleted`, and
  restoring reverses it. Deleting never moves the entry anywhere, so restoring needs no "original parent"
  bookkeeping (a recycle bin that is a tree move makes restoring painful).
- **Placement:**
  - a tree page (one whose route pattern uses `.Parent()`) has a parent page, or is the site's root, and a sort key
    among its siblings;
  - any other entry may have a folder in the library, which only organises entries and scopes grants.

  Placement is an invariant field. Moves and reorders are drafted, previewed and published like any other change.
  As built, `entries.move` moves a tree page to another parent (or `root: true`) and/or between siblings (`after`,
  `before`): a published page moves now, through the publishing pipeline, or the move is recorded in a changeset as a
  `move` change and happens when it publishes; a page that isn't placed (never published, or unpublished) gets a new
  drafted parent and **draft sort key** (its **drafted place**, which lives apart from its drafts until it is placed; M14-A2, M14-A4). Moving a published
  page in the shared draft changes the site at once, so it needs a confirmation (`needs_confirmation`/
  `confirmTokenRequired` without the dry run's token; the result's `moved` lists the addresses that change and how many,
  the first 100); a move of an unplaced page or in a changeset doesn't. A move recorded in a changeset places the page among the siblings as the changeset
  leaves them: its earlier recorded moves count, so `after`/`before` can name a page it moved there, and a chain of
  reorders in one changeset publishes in the order they describe. The tree rules and cycles (`treeCycle`) are checked when the move is made (through the drafted places of
  pages that aren't placed, as the shared draft's tree shows them) and again against the future state when it publishes.
  A move recorded in a changeset walks up from its new parent as the changeset has the tree: its own earlier moves and
  creates first, then the shared draft's places and the published tree. So in one changeset `a` under `b` and then `b`
  under `a` (or under any page the changeset has put below `a`) is refused with `treeCycle` (#211); two such moves at once
  take turns on the changeset's draft-routes lock (ADR 0022), so the second sees the first. A loop can still form across
  layers: a changeset moves `a` under `b`, then `b` is published under `a`. Each move was fine where it was made; the
  changeset then can't publish as it stands (`treeCycle`, from `changesets.validate`, its publish and a scheduled
  publish), as with other changes made after a changeset's, until a move in it takes a page out of the loop. The refusal
  names the loop's pages and has a hint of its own for it ([06](06-api.md#errors), #222). Its pages
  have no place in that changeset's tree, and every walk of it is bounded: `sites.tree` and the Query API's tree step
  over a page already on the walk's path, and walks up stop at a page met twice.
- **Sort keys** are fractional indexes. Reordering one page changes that page's key only, not its siblings'. A key
  between two siblings is a midpoint; a key after the last sibling (or before the first) is a step from it, the key read
  as a base-62 number of at least three digits plus (minus) one, so appending or prepending pages one at a time keeps
  keys at three digits for about 119 000 pages (halving made them grow a digit per six appends). Aronia
  never writes a key ending in `0` (a stored one still orders: an upper neighbour's trailing zeros are dropped).
  **Siblings never share a key.** A key a changeset recorded (a move or a create after or before a sibling) can be
  taken by the time it publishes: "after the last sibling" is the same key for every changeset that records it, and a
  page appended when another publish ran gets it too. Publishing then moves the page right after the sibling holding
  the key, to the key between it and the next one (`Between(key, next)`); pages of one publish that recorded one key
  keep their order (each goes after the one before). A publish places its pages in that order: those keeping their
  key first, then those at recorded keys, then those going after their siblings, each group by its create's order and
  id. A changeset's own view of the siblings (what `after`/`before` name) places its recorded keys the same way, and a
  preview stack places each layer's pages as publishing that layer would ([06](06-api.md#trees)). Storage backs it
  with a unique constraint ([05](05-storage.md)). Where no key fits between two stored ones (equal keys, or `b` and
  `b0`, which Aronia doesn't write), a move or a positioned create is `conflict`/`noRoomBetween`: move one of the
  neighbours first. *M14-A3*: whoever chooses a key under a parent (a create, a move, a restore) takes that parent's
  **placement lock** in its layer first ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)), so two
  creates at once never choose one key. Keys can still meet across layers (a changeset's and the shared draft's) or
  where a placed key meets a draft key; a move or positioned create naming a neighbour that shares its key re-keys the
  siblings sharing it first, in the tree's order, where its layer may write them (unplaced pages' draft keys in the
  shared draft, the changeset's own creates and moves in a changeset); only two keys it may not change (two shared
  draft pages seen from a changeset) stay `noRoomBetween`. A tie on the other side of the gap is no obstacle (the page
  goes before, or after, all the tied pages).
- **Order of new pages.** Every tree page has a place among its siblings from the moment it exists (M14-A2). A page
  that isn't placed has a **drafted place**: its drafted parent and a **draft sort key** in the shared draft.
  `entries.create` gives it one (after the last sibling, or between the neighbours `after`/`before` name), a move gives
  it a new one, and unpublishing (also only its last locale, while its invariant part stays published) or deleting
  keeps the key the placement had. *M14-A4*: the place is not part of the page's drafts, so it outlives whatever happens
  to them (an edit undone, a discard, a changeset publishing an invariant change that rebases the shared draft away); it
  lasts while the page is unplaced and goes once publishing places it ([05](05-storage.md#drafted-places)). A
  restored page goes back to its draft key, or right after the sibling that took that key while it was deleted. Unplaced pages count as siblings: `after`/`before` may name one, the
  shared draft's tree lists them among the placed pages by key (a placed page first at an equal key), and publishing
  takes the draft key as the page's recorded key, through the same rule as a changeset's (moved on past a sibling
  holding it). In a changeset, a create or a move without a position records a key after the last sibling of the
  changeset's view (placed pages, unplaced ones and its own creates and moves), and `after`/`before` record one between
  the neighbours. So a page goes where the tree showed it, published or not. A move to where the page already is (the
  same parent, between the same neighbours) is `unchanged` and records nothing.

### System fields

Every entry exposes these read-only fields. They are not part of the content type. On the wire they sit at the top
level and under `sys`, beside `fields`, never inside it, so they can't collide with content field names (see
[06 API](06-api.md#entries-components-and-references-on-the-wire)).

| Field | Meaning |
|---|---|
| `id`, `type`, `site` | Identity, content type, owning site (null when shared) |
| `locale` | The locale this read is for (null for an invariant-only read) |
| `version` | The published version read, or for a draft read the published version it is based on (null when never published) |
| `revision` | Authoring reads only: the part's draft revision, sent back as `baseRevision` |
| `status` | `published`, `changed` (published, with a shared draft or changeset drafts) or `unpublished` |
| `createdAt`, `updatedAt`, `publishedAt`, `firstPublishedAt` | Timestamps, per part. `publishedAt` is when the part last published and `firstPublishedAt` when it first did, both the moment of that publish unless the entry came with an [original publish time](#original-publish-time) |
| `title` | The display title: the text of the field marked `[Title]` as it is written, unless it is blank (only spaces, tabs and line breaks), in which case there is no title (`null`) and no other field stands in. A type without one (typically a component type used as a shared component) is named by its first text field with a value that isn't blank, among the text fields that aren't retired and that every reader gets (no `[Visibility]`, no `[RequiresPermission]`), in the type's order; null when none has one (the admin then shows the entry as untitled). An asset type's other text fields never name it (it goes by its file's name, below). The generator suggests a `[Title]` for such a type (`ARN0037`, [04](04-schema.md)). The admin follows the same rule while a person types (tests/fixtures/titles holds both to it). A computed title isn't supported: the admin names entries from their fields as they are typed, which a `[Computed]` value can't follow. *M14-B2*: an asset whose title field is empty or blank goes by its blob's file name, so every surface names an upload alike before anyone describes it; the name is never written into a field (an image's alt text stays empty) |
| `parent`, `folder`, `path` | Placement |
| `visibility` | *As built (M20-A):* who may read the entry on the Query API (`["public"]`, `["signedIn"]` or group names), drafted and published like placement, and `effectiveVisibility`, its effective visibility down the tree as requirements that must all hold ([09](09-security.md#visibility-m20)) |
| `url`, `alternates` | Canonical URL and other locales' URLs (pages only) |

### Original publish time

*As built (issue 72):* content brought in from elsewhere (an import, a seed, a copy of another environment) may keep
the time it was first published there. `entries.create` and a plan's `create` step take `publishedAt`, stored on the
entry (`entries.original_published_at`), and the entry's **first publish** records it as its parts' `firstPublishedAt`
and `publishedAt` instead of the moment of that publish. So listings sorted or filtered by `publishedAt` put imported
content where it belongs, without a modelled date field every listing must remember.

- **Only the first publish.** It applies while no part of the entry was ever published, whichever way that first
  publish comes (a direct publish, or any changeset that publishes it). Later publishes record their own moment (`firstPublishedAt` keeps the
  original), and a variant first published later records its own `firstPublishedAt`.
- **Not in preview.** A part never published has no publish times in its draft document, so a preview (a stack, the
  admin's) lists an imported entry as new; the publish places it.
- **Never later than now.** A time to come would be a schedule that listings hide, not a publish time: it is
  `usage`/`badInput` (schedule a changeset instead).
- **The event log keeps the truth.** Nothing that orders or delivers changes reads it: the event log, the change feed,
  webhooks, event handlers, cache tags and sync cursors record the moment the entry really published, and history read
  at a time follows versions' own times. A front end that polls with `where[publishedAt][gt]=<last run>` would miss
  backdated content; follow the change feed instead.
- **A permission of its own.** It needs `content.backdate` ([09](09-security.md#permissions)), which `*` doesn't stand
  for: making content look older than it is should be a deliberate grant, not something every admin or agent can do.
- **Plans upsert it.** A `create` step's `publishedAt` for an entry the plan's changeset created and that was never
  published replaces the stored one; for one published already it must equal the time it first published (applying the
  plan again changes nothing), or the step is refused; an entry outside the changeset that was never published (a
  shared draft) is refused, since it would change outside the changeset's review. Times are kept to the microsecond, as
  the database stores them. A content migration's steps need the permission too. `aronia export --published-at` writes each entry's `firstPublishedAt` into its
  create step ([08](08-agents.md#plans)).
- **Environment sync carries it.** An entry new to the target keeps the time it was first published at the source when
  the actor syncing holds `content.backdate` without grant limits; otherwise it records the moment it publishes there
  ([11](11-dx-testing.md#environment-sync)).

### Starting content

A content type may declare **starting content**: one set of field values a new entry of it begins with (issue 242), such
as an article's usual headings. It is declared once per type in the C# model as a static property in the style of
`Route` ([04](04-schema.md#editor-and-query-metadata)):

```csharp
public static StartingContent<Article> StartingContent { get; } = StartingContent.For<Article>()
    .Set(a => a.Summary, "What this story is about, in a sentence or two.")
    .Markdown(a => a.Body, """
        ## Overview
        Start with what the reader will learn.
        """)
    .Set(a => a.Sections, [new Hero { Headline = "A banner" }]);
```

`StartingContent<T>` lives in `Aronia.Abstractions`; its `Set` and `Markdown` are typed so a wrong value type or a field
the type doesn't have is a C# compiler error. The generator reads the builder chain's syntax through the semantic model,
as it reads `Route`; no model code runs at build time. The generator writes the value into the manifest as the type's
`startingContent` (input wire form: constants as values, components as `{ "type": "…", "fields": { … } }`, plain objects
as objects), which is the one source every host reads it from. There is exactly one starting set per type; there is no
choice between templates.

- **Applied only by `entries.create`**, on every surface (admin, CLI, MCP, REST, code), to every top-level field the
  call's `fields` leaves out. A field given as `null`, `""`, `[]` or an empty document was given and stays as sent. The
  merged values go through the ordinary write path: `draft.changedFields`, `changes` and `entry.fields` in the result
  show the starting fields as written, so an agent can see what was filled in. The dry run runs the same code and
  reports the same fields. A `required` field with no starting content still has to be filled in before publishing;
  starting content may satisfy one.
- **What the declaration accepts.** Constants (strings, raw strings, constant string interpolation, numbers, booleans,
  enum members and `const` fields), decimals, collection expressions without spread elements, and `new T { … }` /
  `new() { … }` of components and plain objects, nested; a field is selected by a member directly on the lambda's own
  parameter (`a => a.Summary`; `a => a.Seo.Title` and `a => Defaults.Summary` are `ARN0042`). The value must convert
  implicitly to the field's own C# type (`ClassifyConversion`), never only to an inferred `TValue` (a `double` or
  `decimal` is not rounded into an `int`). `StartingContent.For<T>()` must name the type it is declared on. Rich text is
  written with `.Markdown(field, "…")` at the type level, and with `StartingMarkdown.From("…")` (or
  `new StartingMarkdown("…")`) inside a component or plain object initializer, for `RichText` and `RichText<T>` alike.
  A partial type may declare its fields and the static property in different files, and a model project needs no
  implicit usings. Everything else (method calls, `DateTime.Now`, variables, references, spread elements) is `ARN0042` on
  the offending expression, saying what may be written. Dates and times have no constant form the model accepts as a
  default, so they can't be set by starting content.
- **The type's starting content is not a field default.** `fields[].default` (from a property initializer) is what
  every empty value is: old versions, `entries.replacePart`, a new locale, and `schema.plan`'s default for a field
  added later. Starting content is only for creation. The two are separate mechanisms.
- **Field permissions.** Starting content is applied only to fields the actor may write (`[RequiresPermission]`, and
  what a limited grant allows), looked at only for the fields and nested fields the starting value actually uses: an
  unused component type with a restricted field does not take the value away. It never gives an actor a value in a
  field they may not write, never makes a create fail because of one, and naming such a field in the call is refused
  (or checked) as any write is. If a top-level field holds a nested field the actor may not write (including a field
  the applied model renamed on an older host, `EntryWrites.ReadOnly`), that whole top-level field's starting value is
  left out.
- **Locales.** Localized starting fields go into the variant of the locale the entry is created in
  (`entries.create`'s `locale`, else the site's default); invariant fields go into the invariant part. Adding a locale
  later (`entries.addLocale`) does not apply starting content: a new locale starts as a translation. Per-locale starting
  values are not declared; a locale created directly gets the declared starting value in that locale.
- **Component keys are always fresh.** The generator writes no component or item keys, and the core strips any keys from starting component lists, plain-object lists and rich-text component nodes (Markdown directives included) after normalization, before `ComponentKeys.Assign` makes new ones. Every new entry gets fresh keys and no key is shared between entries.
- **Nothing else applies it.** An existing entry never gets it. Plan steps (`create` or `upsert`), environment sync,
  restores and version restores, duplicates, `components.extract` and schema plans do not apply it: a plan creating an
  entry with an omitted field leaves it at its default, so applying a plan twice changes nothing and `aronia export`
  followed by apply elsewhere gives the same entry (a seed or import never silently gains text). Changing a type's
  starting content changes the manifest hash and produces no schema plan step.
- **Refused fields.** Starting content may not set a reference field (`ref`, `refs`, `asset`), a `link`, a blob, a
  `[Unique]` field, a page's built-in `slug` or a singleton's `Key`, a computed, `[Retired]` or unknown field, or a
  field twice. C# already makes a field that isn't on the type, a wrong value type and a failed `required` member of a
  component compile errors. Starting content on an inline component type or a plain object is `ARN0042`.
- **Markdown and build checks.** The manifest holds `{ "$markdown": "…" }` for Markdown (the form the core already
  converts as input). Compiling the core's Markdown reader into the generator wasn't possible without changing it for
  `netstandard2.0` (it uses `[GeneratedRegex]`, `System.Text.Json.Nodes` and `net10` string overloads), so `.Markdown`
  and `StartingMarkdown.From` write `$markdown` and the core converts it on create. The build (`ARN0042`) therefore
  refuses non-constant Markdown, Markdown over 200 000 characters, and every other invalid typed value (non-field or
  nested/static selector, spread element, value that doesn't convert implicitly to the field's type, unknown/computed/
  retired field, reference, `[Unique]` field, page `slug`, singleton `Key`, wrong kind, `MaxLength`/`MinLength`/
  `Range`/`Pattern`/`Format`/`MaxItems`, integer outside its range or ±2^53 for `long`, disallowed component type,
  more than 16 levels of nesting, or a value on a non-standalone component type). It no longer checks Markdown's nodes
  and marks against `[RichText(Allow = …)]`, internal Markdown links, or components a directive embeds; those are
  checked by the host's startup check and in the model tests.
- **Startup check and older/newer manifests.** When a host starts, it runs the core's own normalisation and field check
  once over **its own compiled model's** starting content, using its configured `Aronia:RichText:MaxNodes` limit, and
  refuses to start (`AroniaStartupException` from `InvalidManifestException`, naming the type and field) on anything a
  create would refuse, so a gap shows at startup and never in somebody's create. It never runs that check on a stored or
  applied manifest (in `SchemaFollower`, `schema.plan` or `schema.apply`): a running host, a restarted host and a
  site-only host keep running and reading when the database holds starting content this version doesn't support. A
  create goes by the host's own model. The manifest member is optional: a host on an older manifest reads no starting
  content, and a host that doesn't know the member ignores it. An older or newer host never changes an existing entry.
  If a type declares a member named `StartingContent`, it is either the declaration's static property (the one the
  generator reads) or an ordinary content field when it is an instance member; nothing generated collides with it, and
  a static member of another shape is a clear `ARN0042`.

## Invariant part and variants

Per-locale variants were chosen in [ADR 0003](../adr/0003-per-locale-variants.md).

- A content type's fields are either **localized** (one value per locale) or **invariant** (one value shared by
  all locales). The default is set per type, and a field can override it.
- An entry has one **invariant part** and one **variant** per locale it has been written in. Each part has its own
  published version, its own shared draft and its own changeset drafts.
- A type with no localized fields has only an invariant part. It is served in every locale of the sites that use
  it.
- **An entry is live in locale L** when its invariant part is published and, if the type has localized fields,
  its L variant is published.
- **Publishing order is checked when the publish is validated, not when it runs.** A variant can't go live while
  the invariant part has never been published. Validation reports `invariantNotPublished` with a fix (include the
  invariant draft), so the problem shows up when a changeset is scheduled, not when it comes due. Refusing
  only when the scheduled time arrives is the failure to avoid. See [scheduled changesets](#scheduled-changesets-are-future-published-state).
- **Fallback.** A site defines a fallback chain per locale (`nb-NO → nb → en`). Fallback is applied when content is read, and
  nothing is copied:
  - **The reading chain.** A read that resolves something by reference (a reference, link, asset, shared component,
    breadcrumb, or a count by a reference) uses the **reading chain** of the locale being read: its fallback chain, then the
    fallback chain of each locale in it in turn, until no locale is new, each locale once in first-seen order (with
    `nn → nb` and `nb → en`, `nn`'s reading chain is `nn, nb, en`; a cycle ends when every locale it reaches is in the
    chain). The schema works the chains out once per site and locale. The ordinary fallback chain still decides which
    document is read by id, in a listing, by a route or as a singleton, and what publish and unpublish validation
    accepts (a required reference or a route). The first document in the reading chain decides; one the reader may not
    see is left out as if it weren't live, never replaced by a later fallback's document.
  - **Entry fallback (the default):** wherever an entry is returned by id, in a listing, by a route or as a singleton,
    the first live variant in the reading locale's fallback chain is served. The response reports the locale actually
    served (`locale` vs `requestedLocale`). References inside a document served from a fallback locale follow the
    locale being read too, not the document's: its own fields stay in the served locale, while every reference, link
    (field or rich text), asset, shared component, menu item and breadcrumb resolves in the reading chain, nested
    levels included ([06](06-api.md#entries-components-and-references-on-the-wire)).
  - **Field fallback (opt-in per site):** a live variant whose optional localized field is null shows the fallback
    locale's value. This suits partially translated sites. Storyblok, Contentful and Umbraco offer field-level
    fallback.
  - **Routes don't fall back by default.** See [Fallback and routes](#fallback-and-routes).
- **Working with variants (as built):**
  - Reads and writes of a type with localized fields work in one locale, the site's default unless one is named (a
    shared entry uses the first site's). A read combines the invariant part and that locale's variant; `sys.locales`
    lists the variants the entry has. A write routes each field to the part that holds it, so one patch can change
    both parts.
  - A variant is created by the first write in its locale, or with `entries.addLocale` (empty, or copied from another
    locale with `from`). The locale must be one of the entry's site locales. Copying sets the fields: a field the actor
    doesn't have the permission to set, and one nobody can (computed, retired), isn't copied, at any depth, and stays as a
    new variant has it. A `fieldNotCopied` warning names each field that lost a value for want of a permission.
  - Revisions come from one sequence per entry, so a combined read has one `sys.revision` (the newer of its two
    parts) and field revisions compare across parts. A changeset's view has its own: its draft's, or the published view's
    for a part it doesn't draft ([06](06-api.md#concurrency-and-idempotency)).
  - `entries.publish` publishes the invariant part and, by default, every variant with unpublished changes;
    `locales` picks variants (`[]` for the invariant part alone) and `invariant: false` leaves the invariant draft out.
  - Unpublishing a part keeps its values: its drafts stay based on the version it was last published as (their
    changed fields, bases and views don't change), and a part without a shared draft gets an empty one, so publishing
    again brings it back.
  - A site's fallback chain is declared per locale with `[Fallback]`; without one, a locale falls back to the
    default locale. The fallback-routing mode is declared on the site (`[Site(…, FallbackRouting = …)]`) and routes
    follow it ([Fallback and routes](#fallback-and-routes)). Field fallback is declared per site
    (`FieldFallback = true`, `sites[].fieldFallback` in the manifest); as built (M4-A), Query API reads in such a site
    fill each optional localized field that is null in the served locale with the first non-null value along the
    locale's fallback chain (one lookup per expansion level), for listed and expanded entries alike.

## Drafts, changesets and versions

[ADR 0015](../adr/0015-shared-drafts-and-changesets.md) records why this model was chosen, after comparing how
established CMSs (Sanity, Contentful, Storyblok, Payload, Strapi, WordPress, Umbraco, Craft, Drupal, Optimizely) handle drafts.

### Three kinds of state per part

| State | How many | Mutable | What it's for |
|---|---|---|---|
| **Published version** | 0..1 current, all past ones kept | No | What the Query API serves |
| **Shared draft** | 0..1 | Yes | The everyday working copy that every editor and the default flow edit. "The page's draft." |
| **Changeset drafts** | 0..1 per changeset | Yes | Forked, planned changes that go live together: a campaign, a migration, an agent's proposal |

- **A version** is an immutable snapshot of one part, created every time the part is published and at draft
  checkpoints (explicit saves, review requests, and a time-bucketed autosave history). Versions record the actor,
  time, schema hash and parents.
- **A draft records which fields it changed.** It is stored as a full snapshot plus the list of top-level fields
  that differ from its base, computed by comparison on every write, and for each of those fields the published
  version it was based on. Reading a draft overlays its changed fields on whatever is published *now*.
  - Changes published elsewhere show up in every draft that didn't touch those fields. The drafts of an
    unpublished part are based on the version it was last published as. Craft CMS merges canonical
    changes into drafts the same way. Sanity's release versions and Contentful's Timeline versions don't, so
    their scheduled versions go stale.
  - A field changed on both sides becomes a **conflict marker** on that field ("published value changed since you
    edited it"), shown to editors and returned by the API. It is resolved by keeping the draft's value, taking the
    published one, or entering a new one. A publish with unresolved conflicts fails validation (`fieldConflict`).
  - **Identical values are never a conflict.** If the newly published value equals the draft's value (for example
    after forking from the shared draft without discarding it, then publishing one of the two), the field is dropped
    from the draft's changed fields instead.
- **v0 and v1 merge at the level of top-level fields.** A component list counts as one field: two drafts that both change
  `sections` conflict, even if they touched different components. Merging inside lists by component key is a later
  refinement; the stored changed fields stay the same, so it can be added without breaking clients. Addressing
  components by key in patches, plans and visual editing is part of v1 regardless.
- **Diffs are per component.** What changed is reported by key even though merging isn't: `changesets.diff`, write
  results and publish results share one differ in the core (`FieldChanges`). A keyed list (components, lists of plain
  objects) is compared by key: an inserted item is `sections[k:7Hq2]` with `before` null, a removed one the same path
  with `after` null, an item on both sides is compared field by field (`sections[k:7Hq2].headline`, as deep as it goes:
  `sections[k:faq].items[k:q1].answer`), and unless the list after is the list before with its removed items dropped
  and its new items appended at the end, `sections#order` carries the list's items (`{ key, type }`) before and after:
  items moved, or one inserted anywhere but the end, report the order, so where an inserted item lands is always known. A single component or plain object is compared field by
  field too (`seo.title`). A component whose type changed, a shared component, and everything else (scalars,
  references, rich text, assets, lists without keys) is one change of the whole value. Each change names the
  `component` (type) it is of or in: the innermost keyed item or component its path names, null for a plain object or
  a field of the entry itself.
- **Publishing applies changed fields.** The result is a new published version whose parents are the previous
  published version and the draft's last checkpoint. Nothing else rides along. A "publishing your
  version puts a colleague's unsaved edits live" accident can't happen, because only the fields in the publish are applied.

### The shared draft: the everyday flow

- A write that names no changeset goes to the part's **shared draft**, which is created on first write. This is how
  Sanity, Contentful, Storyblok, Payload, Strapi, WordPress and Umbraco all work, and it is what editors expect: one
  draft per page that the whole team sees.
- `entries.publish(id, locales?)` publishes the entry's shared drafts (the invariant part plus the chosen
  variants) atomically, after validation.
- **Concurrent editing:**
  - **API and agent writes are patches.** They carry the draft revision the caller last saw. A patch applies even
    if the draft moved on, as long as none of the top-level fields it touches changed since that revision. Otherwise
    it is a `conflict` naming the fields and both values. Full replacement (`PUT`) needs the exact current
    revision.
  - **Edit leases.** An interactive editor (the admin, v2: [13](13-admin.md#edit-leases)) holds a short, heartbeat-renewed lease on the parts
    they have open. Others see who is editing. A write by someone else returns a `leasedBy` warning, or a `refused`
    when the site's policy makes leases blocking. Taking over a lease is possible and is recorded. Payload locks
    documents by default, and WordPress has post locking.
  - **Real-time co-editing** is a later admin feature, layered on top of patches (a CRDT per rich-text field
    while a session is open). The storage model doesn't rule it out. WordPress pulled real-time collaboration from
    7.0 as not robust enough, which is a sign to build it carefully rather than early.

### Changesets: planned and reviewable changes

[ADR 0004](../adr/0004-changesets-for-every-write.md) (superseded by 0015).

- A changeset is named ("Spring campaign", "Migrate author names"). It holds:
  - **forked drafts**, at most one per part;
  - **structural changes:** `create` (the entry exists only inside the changeset until it publishes), `move`,
    `unpublish`, `delete` and `restore`;
  - **metadata:** title, description, owner, an optional `publishAt`, approvals and comments.
- **Adding an entry to a changeset forks it** from the published version, or from the shared draft
  (`changesets.addEntry(…, from: "shared")`). Moving the shared draft into a changeset (fork, then discard the
  shared draft) handles "I've been editing this; put it in the Spring campaign after all".
- Changeset drafts are independent of the shared draft and of other changesets. They converge only through
  publishing, using the field-level rules above. Drupal's Workspaces avoid conflicts by locking content to one
  workspace, which leaves Live uneditable. Aronia merges by field instead and flags only real conflicts.
- **Who uses changesets:**
  - **People**, for anything planned, grouped, reviewed or scheduled.
  - **Agents, by default.** Writes from agent clients go into the actor's per-client changeset ("Claude's changes
    for Kari") unless a changeset or `target: "shared"` is named. An agent's work is then a reviewable proposal
    rather than edits mixed into a colleague's draft. The environment policy can change the default.
  - **Plans and content migrations**, which always apply as one changeset.
  - **Tests**, for isolation ([11 DX](11-dx-testing.md#front-end-aronia-cmstesting)).

### Changeset lifecycle

```
open ──request review──▶ in_review ──approve──▶ approved ──schedule──▶ scheduled
  │                         │ reject                 │                     │ due
  │◀────────────────────────┘                        ▼                     ▼
  └──────────────publish (if policy allows)──────▶ publishing ──▶ published | failed
open/in_review/approved ──abandon──▶ abandoned
failed ──reopen──▶ open
```

As built (M8-B2): `changesets.requestReview` (`POST …/request-review`, optional `comment`) validates the changeset as
publishing would, writes a checkpoint (reason `review`) of each of its drafts through the same function as a save, moves
it from `open` to `in_review` (again from `in_review` or `approved` changes nothing) and emits
`changeset.reviewRequested`. `changesets.approve` (`contentHash` required, optional `comment`) moves `in_review` (or
`approved`) to `approved`; only a person can (see [09 Security](09-security.md#approvals)): it is bound to the content
hash the approver sent, refused when the content changed since (`contentChanged`), runs validation first, and records
the approver (the whole actor), the time, how they stepped up (`passkey`, `oidc:{provider}`, `local`) and the comment
(`changeset.approved`, the approver as the actor). `changesets.reject` (a `comment` of 1 to 2000 characters, needs
`changesets.approve`) sends `in_review` or `approved` back to `open` (`changeset.rejected`); approvals before a rejection
stop counting. **Any edit after approval drops it**: a write into an approved changeset (drafts, structural changes,
added or removed entries, from any surface) takes the changeset's lock exclusively before its entry locks, and when the
operation ends, if the content hash no longer matches an approval, the changeset goes back to `in_review`, a `dropped`
step is recorded and `changeset.approvalDropped` is emitted; publishing it then answers `conflict`/`approvalStale` until
someone approves it again. A change to its content that isn't a write into it drops an approval the same way (M8-C):
another publish rebasing its drafts (a field the publish set to the draft's value leaves the draft) and a schema plan
rewriting them; nobody becomes an author by it. Direct writes to the shared state publishing applies for an entry in
an approved changeset (its lifecycle, published base versions, own or effective visibility, placement/drafted place, or
a parent's route and visibility) drop the approval the same way, including descendants reached by a cascade. A
checkpoint (`drafts.checkpoint`) writes no content, meets no edit lease and drops nothing. An approval counts
for its changeset's current content hash only, after the last rejection or drop, and only while its approver can still
approve: when a publish counts it, the stored approver is checked again (the same user row, enabled, still holding
what approving it asks for every entry in it, and not an author with four-eyes on), so an approver deleted, disabled or demoted since gives no
approval, and neither does an approval given with a token revoked since (revoking a session-bound token voids the
approvals given with it, on purpose: the credential may have been stolen; signing out only expires it and voids nothing; see [09](09-security.md#approvals)). The review view counts approvals the same way (an approval is current only while a publish would count it), and shows `in_review` for an `approved` changeset none of whose approvals counts any more. Unscheduling returns a changeset to `approved` when an approval of its content still counts, else to `open`.
**Authors** are everyone who wrote to the changeset (its drafts or structural changes), recorded once per actor in
`changeset_authors` when a write ends; an agent acts with its user's id, so an agent's writes count for that user; a
checkpoint doesn't make anyone an author. `changesets.get` and `changesets.diff` carry the `review`: the last request,
the approvals since the last rejection (each with its content hash and whether it is current), the last rejection,
`approved`, `approvalStale`, and `approvalPath` (`/admin/changesets/{id}`, the approval page `AddAdmin()` serves since
M8-C), and since M8-C the whole `history` (every request, approval, rejection and drop) and the `authors`; a listed
changeset carries its `authors` and `reviewRequestedAt`. The **content
hash** an approval binds to is the one publishing checks: each draft's changed fields with their values (by entry and
locale, with the drafted parent) and each structural change, so it covers everything publishing would apply; the
schedule is a separate state, and scheduling needs a valid approval when the policy requires one (checked again when it
comes due). When the environment policy requires an approval (see
[09](09-security.md#environments-and-policies)), `changesets.publish`, `changesets.schedule`, a due scheduled publish and
a plan that publishes refuse a changeset without a valid approval (`refused`/`approvalRequired`, with `approvalPath` and a
fix that requests a review) or with only stale ones (`conflict`/`approvalStale`), checked in `ChangesetPublishing` before
any entry is locked; a change to published state made now without a changeset (an entry's publish, unpublish, delete or
restore with `target: "shared"`) is refused where an approval would be needed, since there is nothing to approve.

- **Validation** (`changesets.validate`, and the equivalent for an entry publish) runs automatically before review,
  approval, scheduling and publishing. It checks the resulting published state as a whole:
  - field validation on every merged result (required fields, constraints, and the component types, reference targets, and
    rich-text nodes and marks each field allows now), apart from retired fields and everything in them
    ([04](04-schema.md#schema-migrations));
  - required references pointing to entries that will be live;
  - computed values, of every document an entry will have ([Computed values](#computed-values));
  - publishing order (`invariantNotPublished`);
  - route uniqueness;
  - unpublishes and deletes of referenced entries (`referenced`);
  - field conflicts;
  - the actor's publish rights on every change;
  - whether approval is needed.

  Validation is in phases: entries first, then routes, then scheduled changesets; a phase runs only when the one
  before it found nothing (an entry that can't publish would make its children and referrers report faults that aren't
  theirs). `changesets.validate` returns `valid`, the first problem as `problem`, every problem as `problems` (each
  with the `entry` it belongs to, or null; at most 100) and `problemCount`, the full count. Inside one entry its field
  problems are listed together; route problems are collected for every page and redirect, though a path that can't be
  planned at all and the moves check after the route checks stop at the first, and scheduled changesets report the
  first scheduled changeset the change breaks, as publishing does. Publishing (its dry run included) still refuses
  with one problem, whose hint points a changeset of more than one entry at `changesets.validate`. `aronia cs validate`
  prints one line per problem with the entry's id and type, and the count when the list stops at 100.
  `EntryLoader.Withhold` withholds personal data in every problem of the list.
- **Approval** binds to a hash of the changeset's contents. Editing a changeset after approval drops the approval.
  The policy decides when approval is required, for example for production, for changesets written by agents, or
  for some sites or types (see [09 Security](09-security.md#approvals)).
- **Publishing is one transaction.** It writes the new published versions, routes, published documents, the
  reference index, conflict markers on other drafts, the affected draft documents, and the events. It publishes
  everything or nothing. A scheduled changeset is picked up by an idempotent worker. Scheduling is state, not a job
  that might be switched off (a scheduler that has to be disabled on a developer's machine means nothing scheduled ever
  publishes there).
- **Publishes are serialised.** Every operation that changes published state (publish, unpublish, delete, restore
  outside a changeset, and scheduled publishes) takes one global lock before it validates, so two publishes can't each pass validation
  and together break a rule that spans entries ([ADR 0019](../adr/0019-global-publish-lock.md)). Draft writes don't
  take it.
- **Embargo** is a scheduled changeset: an unpublish change with `publishAt` in the future. **Publish until** is not: the
  end time belongs to the published entry ([Publish until](#publish-until)).

### Scheduled changesets are future published state

Validation at scheduling time isn't enough on its own, because published content keeps changing until the changeset
comes due. So scheduled changesets count as part of the **future published state**:

- Validating any publish, unpublish or delete also checks the scheduled changesets it would affect. If it would
  break one (by removing the target of a required reference the changeset relies on, or taking a route it will
  claim), it is refused with `breaksScheduled`, naming the changeset. The `fix` offers to unschedule that changeset
  or to include the change in it.
- Scheduled changesets are validated against each other in `publishAt` order. Scheduling one that conflicts with an
  earlier one fails validation.
- Scheduling asks the rights that publishing asks, there and then: `content.publish` for every entry where the publish leaves it,
  `content.delete` for one it deletes, and `content.visibility` for one it makes more public than the state it comes due over
  ([09](09-security.md#grant-limits-m21)). Taking it off the schedule and rejecting it ask only that
  the actor's grants reach every entry: they stop a publish, so nobody needs `content.delete` everywhere to hold back a delete.
- A due changeset is validated again when it runs, under the publish lock. It runs as the actor who scheduled it,
  and that actor's publish rights are checked again at that time. As built (M8-B2), the stored actor itself is checked
  again too (`StoredActors`): a scheduler who was deleted (or deleted and invited again), disabled, or whose token was
  revoked can't act, so the changeset fails when due (`changeset.failed`, `unauthenticated`/`tokenRevoked`) instead of
  publishing; their rights are read from their grants now, narrowed by the scopes they scheduled with.
- Some failures can't be prevented this way: a schema change, the scheduling actor losing their rights, or a
  database constraint. Then the changeset moves to `failed` with the problem recorded, emits `changeset.failed`
  (which webhooks can deliver), and keeps its drafts, so it can be fixed and scheduled again. **Overlapping scheduled
  changesets on the same entry** also fail the second this way: an approval binds to the entry's published base version
  as well as its draft, so the earlier publish makes the later changeset's approval stale (`approvalStale`); unschedule
  the failed changeset, approve it as it stands now and publish (or schedule) it again.
- **Approvals drop however shared state changes:** a publish (direct, changeset, scheduled, plan or sync), a schema
  action (reroute, visibility or group rewrite) or a direct draft/shared-state write marks the affected entries, and
  after the operation each approved changeset holding one or a tree descendant is checked under its row lock; stale
  approvals move back to `in_review` with `changeset.approvalDropped`.

Content operations therefore can't break a scheduled changeset. Only the failures above can make one fail when it
comes due.
- **Unpublish and delete outside a changeset** are direct operations with the same validation, dry run and
  events. Like draft writes, an agent's unpublish, delete and restore go to its per-client changeset unless it names
  a changeset or `target: "shared"`.

### Publish until

An entry can stop being published at a time, for the whole entry or for chosen languages, beside a publish
([ADR 0044](../adr/0044-publish-until-belongs-to-the-entry.md)). The end time belongs to the published entry, not to a
changeset.

- **Time and languages.** An entry's end time is the invariant part's; a language ends at the earlier of its own end
  time and the entry's. Later publishes keep it, taking a part down clears it, and versions don't hold it.
- **Setting it.** `entries.publish` takes `publishUntil`; `entries.setPublishUntil` sets or cancels it for the whole
  entry or chosen languages, now or in a changeset as a structural change applied when the changeset publishes.
  Changing or cancelling it needs `content.publish` and the approval a publish needs, and makes no version.
- **Approval and confirmation.** An entry's end time is part of a changeset's content hash and of a confirm token's
  state only when it is set, so changing it drops an approval or makes a token stale and entries without one keep their
  hashes.
- **Both times before the first publish.** A draft, its publish time and its end time are one scheduled changeset: the
  end must be after `publishAt` (`usage`/`badInput`), and one approval covers the drafts, the end-time change and their
  hash.
- **One timeline.** Scheduled changesets and end times form one future timeline: an end time goes first, except that a
  scheduled changeset at or before a part's old end time that sets or clears that time is the later will. The part stays
  up until that changeset publishes or fails, including while it waits to retry after an unexpected fault. An end-time
  change due after the old end doesn't hold the part and doesn't bring it back. Where approval is required, a
  changeset can't be scheduled at or after the end time of an entry it holds, because its approval would be stale by
  then, unless it is scheduled at that exact end time and sets or clears the end time that ends the entry; setting a
  time that would make a scheduled changeset stale is refused with `breaksScheduled`, naming the changeset, with
  `approvalStale` as the cause. Change the time or unschedule it.
- **A passed end time.** Content whose effective end time would already have passed at the moment it is published is
  refused (`publishUntilPassed`): a direct publish fails at now, an open changeset's publish and `changesets.validate`
  report it, and a failed changeset is validated at now rather than its old `publishAt`. A scheduled changeset is judged
  at its own `publishAt`, so one that runs late after downtime still publishes and its end time then falls due in the
  same run. Sync carries a time through its own path and is not refused.
- **Refused when set.** A time is refused if the unpublish would be refused then: live content requires the entry (a
  required reference; optional references don't count), through each reader's locale fallback chain, it has live pages
  below it, or something is mounted on it (a mount's page, or its settings singleton). Content that ends no later
  doesn't count. The refusal names what is in the way (`referenced`, `liveChildren`, `mountInUse`).
- **Later publishes.** A publish is refused (`publishUntilConflict`) if it would make an end time impossible: a new
  required reference to an entry that ends sooner, a required reference, parent, child or mount relation whose times
  leave something needing an entry after it ends (a mounted page can't outlive its mount page or the settings singleton
  that makes its mount).
- **At its time.** One due-work loop processes scheduled changesets and end times together, in time order. After
  downtime it goes through the moments one by one, each as it would have been then. At a moment T everything whose end
  time is at or before T comes down together, judged on the state after all of it is down. Each changeset due at T
  tries to publish in the same transaction as the takedowns due by then, validated on the state after both. The
  takedown is Aronia's own act: its events have the system actor and no changeset, and the changeset's author,
  approvals and grants neither cover it nor are asked about it. The takedowns that can validate beside the changeset
  are kept, leaving out what is refused and what live content still needs; the changeset's own changes are never left
  out. If they cannot validate together, what can comes down and the changeset is judged on what is stored, failing as
  before if still refused, and another changeset due at T still gets its own attempt. An unexpected database fault is
  isolated to the failing entry, recorded without database text, and the rest go on. A failure is recorded only for
  what is still refused at the end of the run, with a wait before retry and one event; a refused entry never holds up
  another entry, language or changeset. Entries that need one another in one moment come down in later passes of the
  same run.
- **Pages below.** A page is not taken down with its children; each needs a time of its own.
- **Sync.** A change feed's item carries the time with published state, and its three-way hash includes the time only
  when set. A carried time that has already passed at the target publishes with it and the worker takes the entry down
  on its next run. When the entry is already down and the source's time has passed, sync settles it unchanged, so
  repeating neither brings it up nor takes it down again. A site-only host does nothing.
- **Restored mode.** It takes entries down, as it publishes scheduled changesets.

Validation of scheduled changesets simulates the timeline under the same-moment rule above; required references and
approval checks see it. When due work runs, a scheduled changeset is validated on the stored state after the takedowns
that came down, never assuming an end time not written. A publish's own validation checks a new end time against current state, ignores content whose end is no later,
and refuses a time already past at its moment (`publishUntilPassed`). Rule 8's checks cover the times related to the
publish: targets of its required references, entries that require it, its tree ancestors and descendants, and mount
relations.

### Preview

- A **layer** is the shared drafts, or one changeset. A preview token names a **stack** of layers, applied in order
  over published content:
  - one or more changesets, optionally including the shared drafts;
  - a site;
  - an expiry.

  The Query API then answers as if that stack were published, with routes, references, fallbacks and listings
  included. Sanity's perspectives stack releases the same way.
- **Preview reads materialised draft documents** ([ADR 0013](../adr/0013-projected-published-documents.md)). Every
  draft write projects that entry's draft document and draft routes for its layer in the same transaction. An
  unpublish or delete in a changeset writes a tombstone. A stack is read as published documents plus the stack's
  layers, taking the highest-priority layer per entry, except where layers overlap: an entry drafted in more than one
  layer, or a page whose parent another layer moves, is merged per request (field by field, bottom layer first, as
  publishing the layers in order merges them) and those merged documents and routes win. Listings, filters, sorting,
  paging and draft-only routes therefore go through the same query engine code as published reads.
- Preview responses are never cached publicly. Previewing "as of time T" (every changeset scheduled before T) is
  planned, and is a stack of the scheduled changesets in `publishAt` order.
- **Two more read sources** (M24; the first built in M24-A1, the second in M24-B1), for comparing a
  changeset on its pages ([13](13-admin.md#comparing-on-the-pages-m24)):
  - **published only**: what is live now, read as a preview: the published source itself (not a stack with no layers, which reads
    the same but costs a stack's statement), with a preview's behaviour on the read (`private, no-store`, a reader admitted to every
    visibility, stega marks); the before side of an open changeset;
  - a **version overlay**: what is published now, except a published changeset's entries, read at the versions that changeset
    published (its after side) or at the versions those replaced (its before side). It holds no drafts and nobody edits it: it is
    built per changeset, side, site and applied schema hash by the preview token that reads it (each new token builds it again),
    stored, and read as a layer is ([05](05-storage.md#read-model-query-api), ADR 0037). Which version of each part was live on
    each side is replayed from the entry's publication events in log order (published, unpublished, deleted, restored), so a part
    taken down before the changeset published it again, or an entry deleted before it restored it, reads as not live before it. Its documents are projected as publishing projects them, with `sys.updatedAt` the
    version's publish time. It overlays content, not addresses: every overlaid page answers at today's path on both sides, so a page
    the changeset moved shows at today's address; a page the changeset took down answers at its last path in the route history; an
    entry it created has no route before (it answers 404 there). Tree pages keep their published places, and a page the changeset
    unpublished takes its drafted place. A part published again since still reads at the changeset's version. Versions never
    change, so an overlay is exact for a recent publish of a changeset that renames or moves no page, and drifts only as the rest
    of the site changes. A replaced version that isn't in the database (a sync, a restore) reads as published now.
  - **What neither undoes.** Visibility is today's effective visibility on both sides (a visibility change the changeset made isn't
    undone before it); both read as previews do, so members-only content shows; vector search leaves a version overlay's entries
    out (full-text search has them).
- As built (M4-B, overlay M5-A, M5-A2): the stack is the shared drafts (when the token names them) under the token's
  changesets, in the token's order. An entry drafted in one layer reads as that layer has it (its draft over what is
  published now). An entry drafted in several layers reads merged: each field as the highest layer that changed it has
  it, the others as published. Taking an entry down reads as publishing in order: a delete in any layer holds unless a
  higher layer restores the entry; an unpublish holds in a locale unless a higher layer restores the entry or the
  higher layers draft every part it needs to be live there (the invariant part and that locale's variant after a
  whole-entry unpublish, the variant after a variant's), since publishing a part's draft publishes that part and
  nothing else (the page comes back after its siblings). Drafts of a layer where the entry is still deleted don't
  count (a shared draft left over on a deleted entry, or drafts below a lower layer's delete, don't publish): the merge
  starts at the layer that restores it (M10-C2), and a changeset's recorded restore shows nothing of its own once the
  entry is active again and it holds no draft. A page drafted in one layer under a parent another layer renames,
  moves or creates takes its path under the parent's path in the stack, and so does everything below a merged page,
  however deep, along the stack's own tree: a page that has an address only once the layers are read together gives the
  pages below it theirs. A renamed tree page also moves the pages its own layer drafts below it. A reference prefix's source (a
  category whose slug changes) drafted in a layer moves the pages below it in that layer. A mount is at the path, in the
  stack, of the page the merged settings point to, whichever layers point the settings there and rename or move that page,
  and the mounted pages, published or drafted in any layer, are below it. Reference prefixes of a merged
  entry take their anchor from its highest layer. Above `Aronia:Query:OverlayLimit` overlapping entries (default 200)
  the rest read as their highest layer has them and the response carries an `overlayLimited` warning
  ([06](06-api.md#as-built-m4-b-preview-stacks-batch-and-search), ADR 0013). `preview.createToken`
  needs `content.read` and an open (not published or abandoned) changeset for each layer it names, takes at most ten
  changesets, lasts an hour by default and at most 24 hours, and never outlives the token that created it. See
  [06](06-api.md#as-built-m4-b-preview-stacks-batch-and-search).

### As built (M2-B)

- **Where a write goes.** `entries.create`, `entries.update` and `entries.addLocale` take `changeset` (an id) or
  `target: "shared"`. With neither, the environment policy decides (`IChangesetPolicy`): agent clients write to their
  per-client changeset (kind `agent`, titled "{client}'s changes for {user}", one open per actor and client, created on
  first use), people to the shared draft. An agent changeset's id is UUIDv5 of its owner key and how many agent
  changesets that key has had, so a dry run of the write that creates it reports the id the real call will use. Every write result says which target it used. Writing into a changeset
  needs it `open` (or `in_review`/`approved`); otherwise the write is `conflict`/`changesetNotOpen`.
- **Forking.** The first write to a part in a changeset forks it from the published version; a part that was never
  published (or isn't any more) forks from the shared draft, since there is nothing published to start from.
  - **What a changeset shows.** A part it has no draft of shows what is published, else the version it was last published
    as, else its defaults. `entries.get` with `changeset` never lays the shared draft over it. The one exception is an
    entry's summary: in lists, the tree and pickers, an entry that was never published and that the changeset holds no
    draft of is summarized from its shared draft, marked `layer: "shared"` ([06](06-api.md#finding-entries),
    [13](13-admin.md)).
  - **What a write is compared with.** Every write into a changeset, the first included, is compared with what the
    changeset shows. A write equal to that is `unchanged` and saves nothing. Any other value is a change, also when the
    shared draft has the same one: it forks the part, and publishing the changeset publishes it. `changes` and `undo` are
    relative to that view. A part the write names but leaves as shown isn't forked.
  - **What a fork of the shared draft holds.** The fields the write gives whole (`set` of a top-level field, or `unset`)
    are as it gives them; where the changeset shows nothing for such a field, items without keys take those of the shared
    draft's items, and read-only values the write leaves out are kept. A list operation or a nested path starts from the shared draft's field, so an agent that read
    the shared draft can address its items by key, and is a change when the result differs from what the changeset
    shows. The other fields are the shared draft's.
  - **Protected values inside an object.** A nested field with `[RequiresPermission]` that a whole value leaves out, and the
    writer may not change, is the shared draft's too ([09](09-security.md#permissions)), so publishing the changeset doesn't
    drop it; where the shared draft has none (its object is null, or the item gone) it is the default, whatever the changeset
    showed. A writer who may change it resets it by leaving it out. One the write names is compared with what the changeset
    shows, like any field: the shown value needs no permission and is written as given, any other does, the shared draft's
    included.
  - **Read-only values.** Retired fields and a keyed singleton's own key are always the shared draft's in such a fork. A
    write may send them back, as the shared draft or as the changeset has them, without being refused as read-only.
  - The comparison is the core's, so patches, whole-part replacements, `entries.restoreVersion` and plan steps share it.

  `changesets.addEntry` forks
  explicitly (`parts`: `invariant` and locale codes; `from`: `published` or `shared`), and `discardShared: true` moves
  the shared draft into the changeset. A changeset draft stays in the changeset even when it changes nothing, until
  `changesets.removeEntry` takes it out.
- **Entries created in a changeset** exist only there until it publishes: other layers don't find them, and only drafts
  in the same changeset can reference them. Removing one from its changeset (or abandoning the changeset) removes it:
  abandoning removes every entry created in the changeset, whether or not a `create` change still names it, so no
  entry is ever left existing only in a published or abandoned changeset (the property suite checks it). Removing one
  with `changesets.removeEntry` is refused while other drafts in the changeset refer to it (`referenced`) or while pages
  created in the changeset are under it there (`draftedChildren`, naming them in `children` and `errors`): those pages
  would be left under nothing, so they are removed (or moved under another page) first, never along with it. A page
  the changeset moved elsewhere no longer counts, though its draft was written under it. The removal takes the placement lock under the
  page in the changeset first, as a create under it does before it reads its parent, so the two take turns: a create
  that waited finds its parent gone (`not_found`). Only pages created in the
  changeset can be under one, since moving an existing page there is refused (`notAllowedChild`). A page already under
  it can be put in another order there (`after`, `before`), since its parent stays. In that changeset
  the refusal says the new parent was created there and isn't published yet, and gives the way forward: publish it
  first, or create the page under it in this changeset. A move in another changeset, or without one, answers as a
  parent id that doesn't exist does, so it doesn't say which changeset holds the page.
- **Structural changes** are recorded with `entries.unpublish`, `entries.delete` and `entries.restore` given a
  `changeset`, and take effect when it publishes (an unpublish may be scheduled with `publishAt`). With neither a
  changeset nor `target: "shared"`, the same `IChangesetPolicy` as for draft writes decides: an agent client's
  structural change is recorded in its per-client changeset, a person's applies now. A changeset can't both
  draft a part and take it down (a write that would create a variant in a changeset that deletes or unpublishes the
  entry is refused too). A changeset that records a deleted entry's `restore` may draft it, while other layers still
  don't find it: its first draft of a part copies the part's leftover shared draft (deleting leaves one, based on the
  last published version, as forking any unpublished part does); publishing the changeset restores the entry and
  publishes those drafts in one step, and abandoning it leaves the entry deleted. `entries.move` with a changeset
  records a `move` change (the new parent and sort key), applied when the changeset publishes.
- **Conflict markers** live on the draft (`conflicts`: `field`, `base` (the version the draft's value was based on),
  `published` (the version that changed it), `theirs`, `mine`, `at`) and come back in write results as
  `draft.conflicts`. What is stored in a marker is the plain field value; `entries.get`, write results' `draft.conflicts`
  and (for a marker's `base` version) `entries.getVersion` expand references in a marker's sides to the same stubs as the
  entry's own fields, with the lookup the read or write result makes anyway; all of an entry's markers share one allowance
  of shared components and size. The expanded stubs are never stored, so resolving a marker writes the plain reference.
  Every publish rebases the other drafts of each part it changes, in the same transaction: a field
  set to the draft's value leaves the draft, a field changed to something else gets a marker (`entry.draftRebased`).
  An entry publish or changeset publish with markers on its drafts fails with `conflict`/`fieldConflict`, naming the
  fields with both values. `drafts.resolveConflicts` resolves them: `mine` (keep the draft's value, now based on the
  version that changed it), `theirs` (take the published value; the field leaves the draft) or `value` (a new value).
  A patch keeps a field's marker unless the field leaves the draft.
- **Publishing a changeset** takes the publish lock, locks the changeset, then its entries in id order (advisory
  locks, all before the first write; see [05 Storage](05-storage.md#transactions-and-concurrency)), and runs
  the same pipeline as an entry publish over every entry it changes: after-states first, validated together (field
  rules on merged results, conflicts, publishing order, `[Unique]`, required references in both directions, routes,
  live children, a deleted entry needs a restore (`entryDeleted`)), then every write, or none. Routes are written in
  two phases (every moved or removed canonical route first, then the new ones), so pages published together can swap
  paths. Its drafts are consumed;
  its structural changes stay as its record. The `publishing` state isn't used, because the publish is one
  transaction.
- **Lifecycle in v0:** `open` → `scheduled` (`changesets.schedule`) → `published` or `failed`; `open` → `published`
  (`changesets.publish`); `open` or `failed` → `abandoned` (drafts discarded, created entries removed; nothing is kept to restore, so it is
  confirmed with a dry run's token, [06](06-api.md)). Unscheduling a
  `scheduled` or `failed` changeset reopens it. A scheduled changeset takes no writes and can't be published directly.
  Its title and description are held to the same (`changesets.update`): they say what was scheduled, published or
  abandoned.
  Scheduling or publishing a changeset with no changes is allowed, with a `nothingToPublish` warning in the result
  (`{ changeset, warnings }` for a schedule; the publish result's `warnings`).
- **Scheduled changesets.** `publishAt` must be in the future. Scheduling validates the changeset against the state
  every valid changeset due before it produces, following the timeline above, and refuses with its own problem if that
  fails. A publishUntil change it holds must end after `publishAt` (`usage`/`badInput`). Where approval is required it
  also refuses (`conflict`/`approvalStale`) a changeset scheduled at or after the end time of an entry it holds, unless
  it is scheduled at that exact end time and sets or clears the end time that ends the entry. Any publish,
  unpublish, delete, schedule or unschedule then simulates each scheduled changeset in order, with and without the
  change; one that fails only with the change refuses it with `breaksScheduled` (naming the changeset, with the cause
  and a fix to unschedule it). One already failing without the change doesn't block unrelated work. A publish that
  would put a conflict marker on a scheduled changeset's draft counts as breaking it: the editor is told the field is
  scheduled to change, instead of the changeset failing when due. The simulation rebases each scheduled draft with
  the same function a publish uses to rebase other drafts, so it predicts exactly the markers the write would set.
  The worker publishes due changesets as the actor who scheduled them, after checking that actor's rights again. Only
  a typed problem or the database refusing the data fails a changeset at once; a database refusal records a generic
  problem with no database text. A deadlock or a serialization failure
  leaves it scheduled for the next tick. Any other error is treated as a bug that may repeat: the worker counts the
  attempt (`attempts`), waits before trying it again (`retry_at`: 30 s, doubling, at most an hour) and moves on to the
  next due changeset in the same tick, so one broken changeset never blocks the ones due after it. After five such
  attempts the changeset fails with the error recorded. Scheduling or unscheduling resets the count.
- **Revisions.** Every write to an entry takes the next number of the entry's sequence, publishes included. The
  shared view's revisions live on the part; a changeset draft carries its own view revisions; a part a changeset
  hasn't forked reads with the published view's revisions (`parts.published_revision`, `published_field_revisions`),
  so a stale patch into a changeset is checked against publishes too. A publish that changes the view under any draft
  bumps that view's revisions. A write to a draft takes a number for one layer only (moving a shared draft into a
  changeset takes two), and its event records which; a publish's number belongs to every view
  ([06](06-api.md#concurrency-and-idempotency)).
- **Content hash:** SHA-256 over each draft's changed fields with their values (by entry and locale, with the drafted
  parent), each structural change, and the shared state publishing applies for each entry in its layer: its lifecycle,
  published base versions (the content of fields the draft doesn't change), own and effective visibility, the parts'
  end times when set, placement or drafted/created place, its published routes, the route anchors its type actually uses (its own mount or reference
  anchor key, and for a reference prefix the referenced entry's anchor; a type the running schema doesn't know binds
  every anchor of its sites conservatively), and its parent's published placement, routes and visibility facts. Titles,
  descriptions and conflict markers don't count. A direct write, schema action or another publish that changes any of
  that shared state changes the hash of an entry drafted in an approved changeset and drops its approval. It is computed
  when read and stored at schedule and publish; `changesets.publish` and `changesets.schedule` take `contentHash` to
  refuse a changed changeset (`conflict`/`contentChanged`). An approval stored with an older hash that didn't bind that
  shared state doesn't count: the changeset shows `in_review` and is stale until approved again, and a changeset
  scheduled under an old approval fails when due and must be unscheduled and approved again. The row `version` changes
  with every change to the changeset row (title, state, schedule); operations that take `version` refuse a stale one
  (`revisionMismatch`). When two scheduled changesets change the same entry, the first to publish changes that entry's
  published base version, so the second fails when due with `approvalStale` instead of publishing under its old
  approval; unschedule it, approve it as it now is and publish it (or schedule it again).
- **Draft documents** are written by every draft write (preview stacks read them since M4-B): every draft write projects the entry in its layer, a
  publish reprojects every layer with a draft of the entry, and unpublish or delete changes write tombstones. The shared
  drafts' layer id is the nil UUID. A draft document has the published document's shape, with `sys.status` of the
  layer's view and `sys.version`/`publishedAt` null for a part never published. Draft routes are recomputed for
  subtrees and mounts ([As built (M2-D)](#as-built-m2-d)).
- **Not built yet:** preview-as-of-time. Review states and approvals came with M8-B2 ([Changeset lifecycle](#changeset-lifecycle)).

### History

- Published versions are kept forever by default. Draft checkpoints are kept for a retention period.
- Restoring an old version writes its values into a draft (shared or in a changeset). Nothing is ever restored in
  place.
- Versions written under an older schema are read through the schema's upgrade rules (see
  [04 Schema](04-schema.md#reading-old-versions)). They are never rewritten in place.
- **As built (the v0 gap phase):**
  - **Checkpoints** are versions with `kind = checkpoint`: a full snapshot of a draft's view (its changed fields over
    what is published), with the draft's layer in `changeset_id` (null for the shared draft) and a `reason`. An
    explicit save (`drafts.checkpoint`, `POST /entries/{id}/checkpoints`, with an optional `note` of up to 500
    characters) checkpoints the parts of a locale that have a draft in the target layer (the agent's per-client
    changeset by default, like any write), and is refused with `not_found`/`draft` when there is none. The
    **autosave history** is time-bucketed: the first write to a draft in a new bucket of
    `Aronia:History:AutosaveInterval` (default 10 minutes; zero turns it off) first copies the draft as it stood, with
    the actor and time of its last write, so every bucket a draft was written in keeps its final state (the current
    state is the draft itself). It copies nothing when the latest checkpoint is at or after the draft's last write and holds the
    same contents, or when the draft changes nothing. Schema actions don't autosave. On a host on an older model the writer's
    checkpoint keeps top-level fields only the newer model knows. A review request (`changesets.requestReview`, M8-B2)
    writes a checkpoint with reason `review` of each of the changeset's drafts through the same function.
  - Checkpoints and published versions share one number sequence per part, so numbers never repeat. A checkpoint's
    parent is the layer's previous checkpoint since that layer last published (and the draft's base too, when the
    draft was rebased onto another layer's publish since), else the draft's base. A publish names the published
    draft's last checkpoint since its layer last published as the new version's second parent (after the previous
    published version). "Since its layer last published" is measured against the layer's own publishes, not the
    part's: the shared draft saved as #2, a changeset published #3 (rebasing the shared draft), and the shared draft's
    publish (#4) still names #2.
  - **Retention:** the destructive job `versions.prune` (daily, 03:15) removes checkpoints older than
    `Aronia:Retention:DraftCheckpoints` (90 days), except one a published version names as its parent, a part's
    newest version, and each layer's newest checkpoint while that layer still has a draft of the part. It locks its
    candidates first (skipping any a publish has locked to name as its parent) and deletes them in a second statement
    that checks again on a fresh snapshot, so a publish that committed in between keeps its parent. Published
    versions are never pruned. An entry removed with the changeset it was created in goes with its checkpoints.
  - **Reading:** `entries.versions` (`GET /entries/{id}/versions?locale=&kind=&changeset=&limit=&cursor=`) lists an
    entry's versions newest first (by time, then number), each with its part (`locale`, null for the invariant part;
    `locale=invariant` filters to it), kind, reason, note, layer, actor, time, parents and whether it is what the part
    publishes now. Checkpoints of a changeset the actor doesn't see are left out before paging, and a published version is
    never left out ([09](09-security.md#changesets-and-sites)). With `changeset`, `entries.versions` reads the entry in that changeset's layer, so an entry created
    there is found. `entries.getVersion` (`GET /entries/{id}/versions/{version}`) returns one with the part's fields
    read through the key history into the current shape, references expanded to stubs as `entries.get`'s fields are
    (a conflict marker's base side reads this way), and reads the entry in the layer of the version. Both check the
    entry first: an entry the actor may not read, or one created in a changeset the read doesn't reach
    (`entries.versions` without that changeset, or `entries.getVersion` without a version of it in that changeset), is
    `not_found`/`entry` whatever version is asked for. `entries.versions` with an unknown changeset is
    `not_found`/`changeset`. A checkpoint of a changeset the actor doesn't see answers as an unknown version does in
    `entries.getVersion`, `entries.get` with `id@version`, `entries.restoreVersion` and `entries.diff`.
    `entries.get` with `id@version` still reads published versions only, as the whole entry at the time.
  - **Restore:** `entries.restoreVersion` (`POST /entries/{id}/versions/{version}/restore`, optional `fields`,
    `baseRevision`, `changeset`/`target`) writes the version's values for its part as one patch through
    `entries.update`'s path, so forking, field permissions, validation, conflict checks and the undo call are the
    same as for any edit. Fields the version doesn't hold (added since) and placement stay as they are; a singleton's
    key never changes. Restoring is a draft write: nothing is published or changed in place. It checks the entry and
    the actor's site in the layer the write goes to first, answering `not_found`/`entry` for any failure there as
    for an id that doesn't exist, whatever version or fields are named; then the version (`not_found`/`version`), then
    the fields (`usage`/`unknownField`). `entries.diff`, `entries.replacePart` and `entries.update` keep the same
    order, and a dry run answers as the call does.

## Sharing fields between types

Content types are C# records, and three plain C# tools let several of them share fields or be treated alike. None of
them is a concept of its own: the manifest lists each content type with all of its fields, wherever they were declared.

- **An abstract base record** shares fields. A content type takes every public field property of its base records, at
  any depth, with their attributes (`[Title]`, `[MaxLength]`, `[Localized]`, …), the root of the chain's first and its
  own last. The base itself carries no `[Page]`, `[Entry]` or `[Component]` attribute and isn't a content type (an
  attributed abstract type is `ARN0016`, since Aronia can't construct it). A field keeps the place its base chain first
  declares it, and its most derived declaration supplies its type, nullability, `required` modifier, default and
  attributes. An `override` inherits the attributes it doesn't repeat; a repeated attribute replaces the base's, except
  `[RenamedFrom]`, which adds earlier keys. A `new` field is another property of the same key that contributes only its
  own attributes, and warns when it drops `[Visibility]`, `[RequiresPermission<…>]` or `[PersonalData]`. A derived
  declaration that isn't a field can't hide or override a base field. A redeclared field's default follows its getter:
  one returning its own backing field (`get;`, `get => field;`, `get { return field; }`, a positional record parameter)
  records its initializer, else the C# default, and its own or an inherited `[Default(…)]` must agree (`ARN0045`); one
  returning only `base.X` records the base declaration's default by these rules through every level, ignores its
  initializer, and compares its own `[Default(…)]` with that default (`ARN0045` on a difference), accepted unchecked
  when the base's default wasn't read; any other getter ignores its initializer and an inherited `[Default(…)]`, records
  its own `[Default(…)]` unchecked, and is `ARN0045` without one. A plain object, `Refs`, `Components` or rich text keeps
  the base's default, and a required or nullable field records none, without a message. A declaration without source (a
  library or another project) keeps its effective `[Default(…)]`, else what a non-redeclared field records, with no new
  message; a partial property has its getter in the implementation part and its initializer in either. A base's default is read only from its
  `[Default(…)]`, backing-field initializer or C# default: a source-less declaration without `[Default(…)]`, a non-backing
  getter or an unevaluable initializer leaves it unread. A constructor's assignment to a stored field isn't recorded in
  the manifest, and a site type's constructor that assigns one warns, including a base record's constructor in the same
  compilation and base arguments passed to positional primary-constructor fields.

  ```csharp
  public abstract record Content : IEntry
  {
      [Title, MaxLength(120)] public required string Heading { get; init; }
      public string? Summary { get; init; }
  }

  public abstract record PageBase : Content { public SeoMeta Seo { get; init; } = new(); }

  [Page("article")]
  public sealed partial record Article : PageBase, IPage<Article> { /* heading, summary, seo, then its own fields */ }

  [Entry("author")]
  public sealed partial record Author : Content { /* heading, summary, then its own fields */ }
  ```

- **A plain object** groups fields that belong together (`SeoMeta`, an address) as one field: the group has one key,
  its fields are addressed by name (`seo.title`), and any type can hold one. Prefer it to a base record when the
  fields read as one thing, or when only some types need them.
- **An interface with properties** treats several types alike. It names the allowed set of a reference
  (`Refs<ITeaser>` accepts every content type that implements `ITeaser`), of a components field
  (`Components<ISection>`), and of a typed read in C# (`site.Query<ITeaser>()` lists entries of every such type,
  each as its own C# type). Its properties let code read what the types share without knowing which one it has; the
  types still declare the fields (a base record can do that for them).

## Components

Some CMSs have several overlapping block concepts (shared, local, inline, lists). Aronia has
exactly two: **components**, embedded in an entry, and **references**, to other entries.

- A field of type `Component<T>` holds one component, and `Components<T>` holds an ordered list. `T` is a
  component type, or an interface several component types implement, which defines the allowed set.
- Every component has a `key`, a short random id that is stable for its whole life, across reorders and versions.
  Visual-editing paths, draft paths, plan operations and CLI commands address components by key, never by
  position.
- Components can nest, up to a configurable depth (default 4).
- **Standalone component types** can also exist as their own entries (a "shared hero"). A `Components<T>` list
  may hold either embedded instances or references to standalone entries of an allowed type. The Query API
  returns both in the same shape. A shared one carries `ref` (the source entry id) in its metadata.
  A standalone component is shared through a `Component<T>` or `Components<T>` field, never a `Ref<T>`: references
  point to entries of entry and page types, and `Ref<T>` to a component type is `ARN0020`. In C#,
  `Component<T>.Shared<THero>(id)` is a shared one (`IsShared`, `SharedEntryId`), and reading it gives the entry's
  fields as `Value`. A standalone component entry can be read by id and listed by its type, but it has no route
  pattern, so it has no URL and `resolve` never returns it. Content that pages reference and that should have its own
  URL, or be a reference target of its own (an author, a product, a downloadable report), belongs in an entry or page
  type, referenced with `Ref<T>`.
- **Shared components in shared components.** A standalone component can hold others, where its fields allow them. Reads
  expand them five levels deep, and at most 1,000 (or 4 000 000 characters of them) in one entry ([06](06-api.md#paging-selection-filtering)). In published content
  **a shared component can't hold itself**, directly or through others, in any locale: publishing refuses it
  (`validation`/`fieldInvalid`, naming the field that leads back to it). It is checked against the whole future
  published state, so two changesets that are each fine alone can't make a circle together, scheduled ones included. A
  draft may hold one until it is published. Content published before this rule is still served, to the same depth, and is
  refused when one of its components is published again with the circle in it.
- **A components list holds components only.** To place an entry in one (an article among a page's sections), give
  the list a component that references it, such as a teaser with a `Ref<Article>` and the fields that frame it
  (a heading, a layout); the reference index sees it like any other reference.
- **Converting** an embedded component into a standalone entry, or the reverse, is an operation
  (`components.extract`, `components.inline`; built in M3), not a manual copy.
- **As built:** a key is 1–16 letters, digits, `-` and `_`, starting with a letter or digit (`hero-code`); Aronia generates four-character keys for components saved without
  one and keeps any valid key a client sends. A whole field written again without keys (a Markdown body's directives,
  a seed's list) keeps the keys it has place by place: a keyless component takes the key of the component of the same
  type at the same position, unless the input names that key elsewhere, so applying the same input twice changes
  nothing. Keys are unique within a part (`fieldInvalid` on a duplicate). A shared
  component counts as a required reference: it is part of the entry, so its entry can't be unpublished while
  published content uses it. Patches address a component's fields by key (`sections[k:7Hq2].headline`), an item of a
  list of plain objects the same way (`links[k:l1].url`), and plain objects' fields by name (`seo.title`), so every
  path a diff reports can be written back; inserting, moving and removing single components goes through a patch's
  `ops` (built in M3, [06](06-api.md#field-patches)), and setting the field sends the whole list.
- **Plain objects** (records without a type key, such as SEO metadata) are embedded like a component but aren't
  polymorphic and have no key (an item of a list of plain objects has one, `{ "key", "fields" }`, so it keeps its
  identity across reorders). A patch path into a plain object or a single component that is `null` is
  `usage`/`badPath` ("'seo' is null; set the whole object").
- **Localization of components.** A component embedded in an entry belongs to the part of the field that holds it;
  its own fields' localization doesn't apply there. A standalone component type follows `[Localized]`/`[Invariant]`
  like an entry type, so a shared component entry has an invariant part and variants, and an entry that uses it gets
  the first live variant in the reading chain of the locale being read.
- **Matched lists.** A localized `Components<T>` field marked `[Matched]` is a **matched list**: its items have the same
  keys in the same order in every language an entry has, while each language keeps its whole list in its own variant.
  A field of a component or of a plain object in a list, or of a plain object reachable from a component type, marked
  `[Invariant]` is an **invariant item field**, the same value in every language and carried like a move
  (`fields[].matchedInvariant` in the manifest, distinct from `localized: false` on a standalone component's field).
  Every other item field is per language. Component lists and lists of plain objects inside a matched item are matched
  too, and a single component or plain object inside one stays in that item; components inside rich text are not
  matched. Which entry a shared component refers to is the same in every language. The core's schema answers both
  questions in one place, carrying one of four contexts through the walk: the entry's own fields, embedded (an ordinary
  list, a single component or rich text), inside a matched item, and inside an invariant value. A field is a matched
  list when it is `[Matched]` on the entry's own fields or sits, without `[Invariant]`, inside a matched item. An item
  field is invariant only inside a matched item (so outside a matched list `[Invariant]` on an item's field does nothing). `[Invariant]` on a nested list,
  single component or plain object inside a matched item makes the whole value the same in every language, everything in
  it included, texts too: inside an invariant value every field is invariant, and `[Matched]` or `[Invariant]` further
  in adds nothing.

  ```csharp
  [Component("input")]
  public sealed partial record Input : IComponent
  {
      [Invariant] public IReadOnlyList<Choice> Choices { get; init; } = [];
      public string? Label { get; init; }
  }

  public sealed record Choice
  {
      public string? Text { get; init; }
  }
  ```

  In a matched item, `Choices` is the same whole list in every language, each `Choice.Text` included, even though
  `Text` has no `[Invariant]`; `Label` is per language. `[Matched]` is allowed on a localized `Components<T>` field of
  a type whose entries have languages: a page, an entry, an asset with such a field, or a localized standalone component.
  On a component type or plain object that is only ever embedded it is `ARN0046`: a list inside a matched item is
  matched already, and a list inside an ordinary item has no counterpart in the other languages, so there is nothing to
  pair. A standalone component that is also embedded keeps `[Matched]`, which then counts for its own entries.
  `[Matched]` on a field that isn't a localized `Components<T>` field or on a type whose entries have no languages is
  also `ARN0046`. A component or plain object type used in a matched item anywhere in the model is used correctly, so
  it is not warned about when it is also used in an ordinary list; a site's own component or plain object type reachable from a component or
  in a list and never used in a matched item is warned about with `ARN0047`. A plain object field held only directly
  by an entry, page or asset, in no list and reachable from no component type, is still `ARN0021`. A package's own
  build never reports `ARN0047`, and a site never reports it about a type that comes from a package, since neither can
  change the other's model. Turning `[Matched]` on for a field in an applied manifest is an `unsupported` schema plan
  step, because existing languages may differ and `entries.alignList` is not built yet; the plan refuses it rather than
  treating the lists as aligned (a field that becomes localized and matched in one deploy is refused with `unsupported`
  and a hint to leave it invariant or put `[Matched]` on a new field). Turning an item field's `[Invariant]` on is refused only when matched
  lists in both the applied and new model reach it, directly or through nested lists: only then may its languages
  already differ. A new matched field, a component type newly allowed in a matched list, and an `[Invariant]` added to
  a component held only by ordinary lists are allowed; replacing a plain object's field with a new one that holds the
  same class starts that field empty, and a matched list replaced by a new matched field has no stored items. Turning
  either off is an `alterField` step that changes no stored data. The step says to take the attribute away again, or
  put it on a new field and move the content there; when the attribute comes from a package, it says to go back to the
  package's earlier version.
- **Matched lists on write.** A matched-list write carries the difference between the written language's list before
  and after into the entry's other languages. Added items keep the same key, type, shared component reference and
  invariant values, with every other field at its default, except that when the other language's list before the write
  already holds an item with the same key and type anywhere in that field, nested lists included, the new item takes
  that item's texts and invariant values follow the writer. Removed items, moves within and between lists of matched
  items, reorders, changed invariant values, and the same changes inside nested matched lists, single components and
  plain objects carry too, including a single component or plain object set, cleared or changed in type. A single
  component or plain object missing in another language stays missing when the write changes its fields without setting
  or clearing it; setting it gives it the writer's shape with every per-language field at its default and invariant
  values copied. Unknown item fields are kept in each existing language, and copied to a new item only when the applied
  model marks them invariant in the matched item. A write that changes no item and no invariant value, such as editing
  one language's texts, carries nothing; it still warns `textsLost` for texts lost and `matchedListKeys` as below.
  It never copies one language's texts into another except as the reuse rule above says, leaves the other language's
  own fields and texts alone, and keeps an ordinary reference per language unless it is invariant. A shared component
  in a matched item always refers to the same entry in every language; its own fields stay per language. Every write
  path that changes a matched list carries the change: `entries.update` and `entries.replacePart` (including a write
  that creates a variant), `entries.addLocale` when the new language gives values that change items, restoring a
  version, resolving conflicts, discarding one language's draft, `components.extract` and `components.inline`, plan
  steps, and the paths that copy an entry's content. `entries.create`, `entries.duplicate` and `entries.addLocale` with `from` report no other
  language changed. A new language without `from` starts each matched list from the entry's default language, or the
  first language it has when the default is missing, keeping each item's key, type, shared component reference and
  invariant values and putting every other field at its default. Its source skips languages the layer's changeset takes
  down, by the same rule carrying uses. A write into an entry with only one language asks for no other language. A write
  compares the list its patch was applied to, including a changeset write that forks a language only in the shared
  drafts, not the defaults the changeset shows before the write. A carry that would use a key twice in another
  language's part is refused whole with `validation`/`fieldInvalid`, naming the language and the key.
  - **Lists sent without keys.** Items of a matched list sent whole without keys take the stored keys by position when
    the list has the same length and the same type at every position, each named key is the stored one there, and the
    write names none of the keys to take elsewhere. The write then warns `matchedListKeys` at the field's pointer.
    Otherwise named keys stay and the other items get new ones, with the same warning when an item is gone from the
    field afterwards. The same rule applies at every nested matched list: a list inside an item is compared with the list the item with the same key, or the same position when
    the outer list was paired so, held before, wherever in the field that item stood. A single component or plain
    object without a key keeps the stored key when its type is the same. Lists that aren't matched keep the rule of
    reusing keys by position without a warning. Stored lists always have unique keys.
  - **Layers and revisions.** In the shared draft layer, the carried change goes to the shared drafts of the entry's
    other languages. In a changeset, another language that is live comes into the changeset forked from its published
    version; one the changeset unpublishes or deletes is skipped, and one that exists only in the shared drafts is
    skipped until the changeset publishes. A carried change counts as one edit of the changeset: it shares the
    operation's one revision, and a change to an approved changeset's content drops its approval once. Carrying into
    shared drafts drops no approval.
  - **Parts and results.** Every part changed by the carry is a draft edit in its own right. Each emits its own
    `entry.draftSaved` event in the same layer, and the write result's `otherLocales` names each changed language, its
    revision and the fields that language's draft changes. A carried change leaves an existing conflict marker on the
    field in place. A stale edit of another language based on a revision before the carry is refused with
    `conflict`/`fieldConflict` naming the field.
  - **Removal wins, with a checkpoint.** Removing or replacing an item or component discards another language's texts
    in it, unless an added or moved item takes them by key and type above. Replacing a component or plain object loses
    its texts even same type. Replacing a shared reference with an embedded value
    or clearing it also loses texts; removing a whole item holding one does not, as the shared entry keeps them.
    Before texts are lost, a checkpoint of each losing language (the write's or another's) is written, even in the
    same autosave interval, unless the latest already holds them; a part with no draft before a changeset fork has no
    checkpoint, as its published version holds the texts. Its reason is `autosave`, with the draft's author and time,
    for `entries.restoreVersion`. The result warns `textsLost` at the field's pointer, naming each losing language.
  - **Leases and grants.** A lease on another language warns `leasedBy` or, with blocking leases, refuses the whole
    write with `draftLeased`. A grant limited to some languages may edit texts in a covered language; a change that
    alters another language outside the grant is refused whole with `missingPermission` before any part is saved, and
    the refusal names every language the actor may not change and the operation's dry run gives the same answer.
  - **Publishing.** Each language still publishes by itself. A new item's required text is empty in the other
    languages, so those languages cannot publish until the text is written, and what they have live stays as it is.
    A changeset that contains an untranslated language stops at validation with `requiredMissing` until it is
    translated or taken out of the changeset.
  - **Restore and discard.** Restoring one language's version brings back its texts: its items in order, then items
    added since in current order with current values. Items match by key over the matched field, so
    one moved to another nested list or into an added item returns to its version's place without duplication. A
    restored item gone now carries elsewhere like an added item; added items stay in every language, without nested
    items the version had. Resolving a conflict carries like any write, leaving another language's marker. Discarding
    one language's draft puts back its published texts (defaults when never published) with its items as the other
    languages in the layer have them, sharing their references and invariant values: published texts for previously
    published items, defaults for added ones. Discarding every part discards to published.
  - **Extracting and inlining a shared component.** A shared component in a matched item is the same entry in every
    language, so `components.extract` and `components.inline` act in every language the layer has. Extracting makes
    one shared entry with each language's fields in its variant (or its invariant fields when unlocalized), each
    language replacing its embedded copy with the same reference. If an invariant field of the shared type differs
    between languages, the texts can't share one value: refuse with `usage`/`notSupported` naming the fields, fixing
    by keeping the component embedded or localizing the field. Inlining reads the shared entry in each language's
    locale from the layer written and embeds those fields; each language keeps its own texts.
  - **Plan steps.** Each plan step is an `entries.update` and carries its change; an exported plan applied in both
    languages pairs items by key and adds none twice.
- **Components in rich text.** A rich-text field of type `RichText<T>` (or `RichText` with `[AllowComponents<…>]`)
  may hold `component` nodes at the top level of its document: `{ "type": "component", "attrs": { "key",
  "componentType", "fields" } }`. They are embedded components like any other: keys are generated and unique within
  the part, their fields are validated (required ones when publishing), and references in them are in the reference
  index with paths by key (`content[k:Q81m].callToAction`) and expanded when read. They are never shared, and they
  can't be nested inside other nodes. A component node may also be **shared**: `{ "type": "component", "attrs": {
  "key", "componentType", "ref" } }` names a standalone component entry, exactly like a shared component in a list. It
  is a required reference in the reference index, and reads resolve it to its entry's fields (`attrs.fields`, with
  `attrs.sys.ref`); one whose entry isn't live drops out of the document in Query API reads.

## References

- `Ref<T>` points to one entry, and `Refs<T>` to an ordered list. `T` is a content type or an interface, and
  `Ref<IEntry>` accepts any entry.
- `Link` is either an internal reference (with an optional anchor and query) or an external URL. Menus, calls to
  action and rich-text links all use `Link`, so internal links survive moves and renames.
- **The reference index** records every reference from every published version and every draft, with its field
  path. It is maintained in the same transaction as the write. It serves:
  - where-used;
  - delete and unpublish safety;
  - cache tags;
  - route recomputation (patterns that use a referenced entry's path);
  - the reference closure of plan exports;
  - preview overlays.
- **Required means required, in published content too.** A required reference can't point to an entry that isn't live. The
  validation refuses an unpublish or delete of an entry that published required references point to, unless the
  same publish also changes those referrers. There is no force flag for required references. Optional references
  to an entry that isn't live, or that the caller isn't allowed to see (its visibility), are returned as `null`, and their
  generated TS type says `| null`.
- *As built (M20-A):* **a required reference's target is readable by everyone who can read the referrer.** Publishing
  refuses a required reference to an entry with a narrower effective visibility than the referrer's
  (`validation`/`referenceRestricted`), so a reader never gets `null` where the type promises a value
  ([09](09-security.md#visibility-m20)). It is checked both ways: publishing the referrer, and narrowing a target that
  live referrers require (the problem names them). A type's new minimum visibility in a schema plan is the exception: it
  narrows at once, and the referrers meet the rule when they are next published ([04](04-schema.md)). A step that makes
  a reference required (or a retired field holding one writable again) lists the published entries whose reference
  publishing would then refuse, judging the visibilities as the plan leaves them.
- **As built:** a reference is *required* when its field is required (each item of a required `Refs<T>`, the internal
  target of a required `Link`), but never inside a retired field, and always for a shared component, in a retired field too. That is as the model has it now:
  a field retired, made writable again or made required counts so for what was published before, without publishing it again (such a plan
  lists the published entries whose required reference publishing would then refuse: its target isn't live, or has fewer readers
  than the entry that holds it, [04](04-schema.md#schema-migrations); the
  index's own `required` is as of when its row was written, [05](05-storage.md#tables-sketch)). A value stored under a key that is one
  field's own and another's earlier one counts for both, where nothing says whose it is. While hosts on two models run beside each other, one
  on the older model keeps live what either model requires; one on the applied model goes by its own. A required reference from a document in locale L
  is satisfied when its target is live somewhere in L's ordinary fallback chain (not its wider reading chain); a manual redirect's `to` is checked against
  the locale its from-path is among and that locale's fallback chain while the redirect isn't 410 (gone). Rich-text links and optional references are
  never required; one whose target isn't live comes back `null` (dropped from lists), and a rich-text link keeps its
  text with a `null` URL. References are checked when written: the target must exist, not be deleted, and have an
  allowed type. **Sites:** a site-scoped entry may point to entries of its own site and to shared entries; a shared
  entry is served in every site, so it may point to a site-scoped entry only with an optional reference or a link
  (which resolves only where that site is read), never a required one (a required field's reference or a shared
  component). Anything else is refused when written (`validation`/`crossSite`); the hint for a shared entry names the target's site and says to set `site`, and suggests pointing to a shared entry only when the target's type can be shared. The reference index (`reference_index`) holds rows for every version and for each shared draft's
  changed fields; `entries.whereUsed` reads it in both directions. A tree page with live children can't stop being
  live in their locale (`liveChildren`).

## Terms

A taxonomy is an entry type that implements `ITerm<T>` (tags, categories). It gets a built-in, invariant, optional
`parent` reference to another term of its type, so taxonomies can be nested. A term can't be its own parent or
ancestor (`fieldInvalid`). Writes check it early (ancestors are found through the reference index in every layer, so
the check is conservative while drafts disagree), and every publish checks the published ancestry again against the
future state under the publish lock, so two concurrent writes (A under B, B under A) can't both go live.

## Computed values

A `[Computed]` get-only property of an entry type (`public int ReadingMinutes => Body.WordCount() / 220;`) is
evaluated by the model's generated code from the entry's complete fields when it is published, stored in its
published documents beside the fields, and returned and typed with them. A value that can't be computed fails the
publish (`fieldInvalid`). Authoring reads and draft documents compute it too, as `null` when the draft can't be read
as the C# type yet (a required field is missing). A required value missing inside a retired field holds back neither, as it holds
back nothing else ([04](04-schema.md#schema-migrations)): a getter that reads it gets `null` there, or a value type's default,
and one that fails on that fails the publish as any other failure in it does.
An enum member the model no longer has is no value to a getter either ([04](04-schema.md#reading-old-versions)). When a schema plan
projects published entries again and a getter fails on one whose values the model refuses or can't read any more, its computed values are
`null` until it is published again, and the plan goes on; a getter that fails on values the model takes refuses the plan, and nothing is
applied ([04](04-schema.md#getters-that-throw)).

Validating a publish computes the values of every document it will write, so whatever validates (`changesets.validate`, a review
request, an approval, scheduling, a dry run, and the check of scheduled changesets, over what is published when each comes due)
reports the same problem as the publish: `fieldInvalid` naming the entry, the locale for a type with variants, and the computed
fields whose getters threw, with the exception's message in its detail (withheld as [08](08-agents.md#personal-data) says). It is the last check of
an entry, so a field that breaks a rule is reported as that. A publish writes all of an entry's documents again, so a value that can't
be computed in a live locale it doesn't change refuses it too; a draft it doesn't publish never does. The publish stores the values
validation computed, and so runs the code once for each document. Sync sets such an entry aside
([11](11-dx-testing.md#environment-sync)). Computed values in input are ignored. Until a schema change's
documents are rebuilt, they keep their previous values.

A computed value has **rules of its own**: `[Visibility]`, `[RequiresPermission]` and `[PersonalData]` on the property hold for it as for a
stored field ([04](04-schema.md#computed-values-rules)). It doesn't take them from the fields it is computed from, which would hide a word
count because the text is for members. The build warns (`ARN0041`) of a getter that reads a field with a visibility or personal data when the
value doesn't declare the same.

## Assets

- An asset is an entry whose content type derives from a built-in asset type (`Image`, `Video`, `Audio`, `File`).
  Projects can derive their own (`ProductImage : Image` with extra fields).
- An asset version references one **blob**, which is content-addressed (SHA-256) and immutable. Replacing the file
  creates a new version with a new blob. The old blob stays while any version references it.
- Typical split: the blob, focal point and dimensions are invariant; alt text and caption are localized.
- Assets are drafted and published like everything else. An uploaded image isn't public until it is published.
- **As built:** asset types (built-in `Image`, `Video`, `Audio`, `File`, or a project's `[Asset("…")]` type) are
  entries with editorial fields and an invariant `blob` field (M6-A) that names an uploaded blob by its SHA-256, with
  the file name its URL uses and a focal point; dimensions and media type come from the blob. A project's asset type
  declares the same `[Invariant] public AssetBlob? Blob { get; init; }` (ARN0011 otherwise). An unpublished asset's file
  isn't served.
- *As built (M20-C):* an asset's visibility covers its file: a restricted asset's file (and every transform of it) is
  served only on a signed URL (`access=`) that expires at the end of the hour after it was given, given to readers who can
  see the asset ([09](09-security.md#visibility-m20)).

## Sites and routing

Routing follows the CMSs that have handled it longest:

- **Craft CMS:** a URI format per section, with `{parent.uri}/{slug}` for structures.
- **Prismic:** route resolvers per type, including segments taken from related documents.
- **Drupal Pathauto:** URL patterns per content type.
- **WordPress:** hierarchical pages, plus permalink patterns for posts.

The headless CMSs that leave routing to the front end (Sanity, Contentful, Strapi) make every front end rebuild link
resolution, sitemaps, redirects and the URL-to-document mapping that visual editing needs. Sanity's Presentation
tool needs resolvers in both directions for exactly this reason. Aronia owns routing and materialises routes on the
server.

### Sites

A site is declared in code, with:

- an id;
- locales;
- fallback chains;
- a URL strategy:
  - a locale prefix (`/en/…`, optionally with no prefix for the default locale);
  - a host per locale (`UrlStrategy.HostPerLocale`, `hostPerLocale` in the manifest: each locale on its own origin,
    no locale in its paths, below);
  - or one locale only;
- a fallback-routing mode (below).

Where a site is public comes from the environment's configuration, never from the database or the site's code
([ADR 0029](../adr/0029-site-host-names-in-configuration.md)): a production database restored into staging, or pulled
by environment sync, keeps the environment's own addresses.

| Setting | Used for |
|---|---|
| `Aronia:Sites:{site}:Origin` | The site's **origin**: a scheme, a host and an optional port, no path (`https://www.example.com`). Front ends build absolute URLs from it (canonical links, `hreflang`, sitemaps, `robots.txt`) through `GET /sites` ([06](06-api.md#sites)); `GET /resolve?url=` picks the site by its host. An empty value is none (a deploy's template that leaves a site without one). |
| `Aronia:Sites:{site}:Aliases` | Other host names the site answers on (`example.com`, `www.example.org:8443`): a URL on one resolves to a redirect (308) to the same path and query on the origin (`GET /resolve?url=`, which the adapters ask for a request on a host that isn't the origin, [07](07-frontend.md#which-site-and-locale)). Aliases need an origin. |
| `Aronia:Sites:{site}:Indexable` | Whether search engines may index the site (front ends write `robots.txt` and `noindex` from it). Unset, it is true only when `Aronia:Environment` is `production`, so a staging copy is never indexed. |
| `Aronia:Sites:{site}:PreviewUrl` | Where the site is **previewed**: the admin's preview pane and full screen, `preview.createToken`'s `url`, MCP's `preview_link`, `aronia cs preview` and the assistant open it. An origin (`https://preview.example.com`), to which the standard preview route `/__aronia/preview?path=/#token={token}` is added, or an http(s) URL with `{token}` where the preview token goes (`https://preview.example.com/preview#token={token}`). Unset, the site previews at its origin with the standard route; a site the host renders itself (`AddRazorSite`) without an origin previews on the CMS's address; any other site without an origin has no preview, and the admin says so. Empty or blank is unset, as for `Origin`. `sites.list` gives the result ([06](06-api.md#sites)). |

With a host per locale, each locale has its own origin and aliases instead, and the site's own `Origin` and `Aliases`
are refused:

| Setting | Used for |
|---|---|
| `Aronia:Sites:{site}:Locales:{locale}:Origin` | The locale's origin (`https://www.example.no`): its pages' absolute URLs, and the host `GET /resolve?url=` picks the site and the locale by. Required for every locale outside development and test. |
| `Aronia:Sites:{site}:Locales:{locale}:Aliases` | The locale's other host names: a URL on one redirects to the same path on the locale's origin. |
| `Aronia:Sites:{site}:Locales:{locale}:PreviewUrl` | Where the locale is previewed, in place of the site's `PreviewUrl` (the same forms). Unset: the site's, else the locale's origin with the standard route. |

A site with another URL strategy refuses `Locales`. In development and test a locale may go without an origin: its
pages resolve by path with the locale (`resolve?path=/&locale=nb`) but no URL names them, and `aronia doctor` reports
it. `GET /sites` answers with every configured locale's origin in `origins`, and the default locale's as `origin`
([06](06-api.md#sites)).

A host name without a port matches its host on any port; one with a port only that port (the scheme's default when
the URL has none); a name with a port wins over the same name without one. Startup stops with a clear message on an
origin that isn't one (or has a path, a query or a user), an alias that isn't a host name, aliases without an origin,
an alias that is the origin's host on the port the origin is on (it would redirect to itself; a port-less alias beside
an origin on another port, such as `https://example.com:8443`, is fine and redirects there; beside a port-less origin
it is refused), a host given to two sites (or two locales; a name without a port overlaps the same name with the
scheme's default port, `example.com` with `example.com:443` beside `https://`, `:80` or `:443` as an alias), a site the host doesn't serve, the old `Hosts` key (renamed to `Origin` and
`Aliases`), a `PreviewUrl` that is neither an origin nor an http(s) URL with `{token}` (or has a user), the removed
`Aronia:Admin:PreviewUrl` and `Aronia:Mcp:PreviewUrl` (one preview address for every site, replaced by each site's), a key a site or a locale doesn't take (a typo such as `Orgin`), a locale the site doesn't have, or the keys
of the other URL strategies (above). The checks are the same for a locale's origin and aliases as for a site's.

Outside development, a host that serves several sites logs one startup warning naming each site (or locale) whose origin
is missing (`Aronia:Sites:{site}:Origin`, or `Aronia:Sites:{site}:Locales:{locale}:Origin` for a host-per-locale site):
without one a front end serving several sites can't pick the site by host name, and absolute URLs (canonical links,
sitemaps) are missing. It warns rather than refuses, since a host that serves only the APIs works without origins. A
host-per-locale site named under `Aronia:Sites` without every locale's origin is still refused at startup as above; one
not named there at all gets the warning.

**A host per locale, as built.** The locale prefix is empty, so the root page is at `/` in every locale and two locales
may share a path. A path alone doesn't say which locale it is in, so everything that takes a path takes the locale with
it: resolving by path needs `locale` (`missingLocale` without one, [06](06-api.md#endpoints)), a URL's host names it, a
redirect's result carries the locale its path is in, and a canonical link names its locale (`route.canonicalLocale`)
so a front end puts it on that locale's origin. Route history is per locale as everywhere. A manual redirect (the
built-in `redirect` type) names the locale its `from` path is in with `fromLocale`, required on such a site (on a site
with prefixes it must agree with the prefix, and may be left out). A reference, a link or a breadcrumb resolves in the
reading chain of the locale being read ([06](06-api.md#entries-components-and-references-on-the-wire)): its document is the
first live one there, whose title, fields and expanded content are shown, and its URL stays on the reading locale's
host — the canonical route there when that document is the reading locale's, else its fallback route there, with that
locale (`sys.locale`, a link's `locale`), or without one its own canonical URL with its document's locale. An expanded
reference or a listing's item carries the same URL in `sys.url`, its own URL among `sys.alternates`. A target whose
first document in the chain the reader may not see (the reading locale's variant may be for a group only) is left out,
never replaced by a later fallback's document. Breadcrumbs read the ancestors in the reading chain the same way,
leaving out those the reader can't see. A preview stack doesn't plan fallback routes of its own: it serves the published ones, so a stack that unpublishes
a page's nb variant shows a 404 at nb's path where publishing it would serve the fallback route (the stack-versus-publishing
property, `QueryProperties`, leaves that case out on purpose). An entry named by path (`--parent`, `entries.get`
with a path, plans) takes `site:locale:/path` or a URL; a bare `site:/path` works when every locale with that path has
the same page there, and is refused as ambiguous otherwise.

**Adding and removing a site** goes through the schema plan ([04](04-schema.md#schema-migrations)). A new site needs
nothing stored; when it brings a locale no other site had, shared entries without variants get their documents there.
A site removed from the code is removed only once nothing of it is live or scheduled and nothing outside it refers to
its entries; then the destructive step deletes its entries with all their history, revokes its tokens, removes grants
limited to it and stops webhooks filtering on it ([Removing a site](04-schema.md#removing-a-site)). Shared entries stay:
they belong to no site.

Not built yet: a **media** host per site (today `Aronia:Media:BaseUrl` puts every asset URL on another origin,
recommended so uploads never run on the site's origin, [09 Security](09-security.md#content-and-upload-safety)).

### Route patterns

Every routable content type (an `IPage<T>`) has a **route pattern**, declared in C# with a typed builder, so a
renamed property or type updates its routes and the compiler checks them:

```csharp
// A tree page: the default when a page declares no Route
public static RoutePattern<LandingPage> Route { get; } = RoutePattern.For<LandingPage>().Parent().Slug();

// A collection mounted under the page that site settings point to
public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>()
    .MountedAt<SiteSettings>(s => s.NewsPage).Segment(a => a.PublishedOn, "yyyy").Slug();

// A segment taken from a referenced entry
public static RoutePattern<Product> Route { get; } = RoutePattern.For<Product>()
    .Literal("products").Segment(p => p.Category, c => c.Slug).Slug();
```

| Builder step | Meaning |
|---|---|
| `.Slug()` | The entry's localized slug |
| `.Parent()` | The path of the tree parent. A pattern that uses it makes the type a **tree page**. |
| `.Segment(x => x.Field, format)` | A field value. Dates take a format. The field must be required, and shouldn't be `[Retired]`: a new page can't have a value there, so it can't be published (`ARN0040`, [04](04-schema.md#retired-fields-that-are-still-needed)). |
| `.Segment(x => x.Ref, r => r.Slug)` | The slug of an entry a required reference points to. The build warns when the reference, that slug or every type it can point to is `[Retired]` (`ARN0040`) |
| `.MountedAt<TSettings>(s => s.Page)` | Mount the collection under a page referenced from a site singleton, so editors decide where it lives. The build warns when the settings type, the reference or every type it can point to is `[Retired]` (`ARN0040`) |
| `.Literal("…")` | A fixed segment. The site's locale prefix is added automatically. |

A **slug** is lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit
(`hello-world`, `reports_2023_q4`, `a--b`). Repeated hyphens and underscores are allowed; `.` and upper case are refused.
A literal segment follows the same rule (and may hold `/` between segments). A slug made from text (by an editor's
title, a text field in a route, or `Routing.Slugify`) still has single hyphens.

A pattern that uses `.MountedAt` or a segment from a referenced entry has an **anchor**: the mount page, or the
pattern up to that segment (`products/{category.slug}`). A pattern has at most one anchor, so it can't combine
`.MountedAt` with a reference segment, or use two reference segments (analyzer `ARN0009`). Routes are stored relative to
their anchor ([Routes](#routes)).

- **Tree pages** live in a site's tree. A site has one root page (a tree page with no parent), whose path is the
  locale prefix (`/`, or `/en` with a locale prefix); its slug isn't part of any path. Every other tree page appends
  its slug to its parent's path, so it is published in a locale only when its parent has a canonical route (is live)
  in that locale; a fallback route doesn't count:
  publishing a page's `nb` variant under a parent that is live in `en` only is `parentNotLive` (publish the parent's
  `nb` variant first, or in the same changeset). In a site that serves fallback routes, the parent's fallback route
  places the page's own fallback route, never a canonical one ([Fallback and routes](#fallback-and-routes)). A second root page
  fails the publish on route uniqueness (`routeTaken`). Use the tree for hierarchical, navigation-shaped content. The tree rules
  (`[ChildTypes<…>]`, `[ParentTypes<…>]`, `[LeafPage]`) are checked by the analyzer and by moves. As built, they are
  in the manifest and checked when a page is created with a parent and when it moves (`notAllowedChild`): the
  parent's child types and leaf flag, and the child's parent types (a page with parent types can't be a root). Only
  tree pages have parents; a collection declaring tree rules is `ARN0010`.
- **Collections** (articles, products, people) are routable without being in the tree, so 50,000 articles don't
  become children of one page. Their URLs can still follow a page: moving the news page moves every article's URL.
  Because their routes are stored relative to their anchor (below), that is a single-row change.

### Routes

- **Routes are derived from published state only.** Deriving live URLs from the latest draft would let an unpublished
  slug rename change the live URL.
  - They are stored in a routes table, unique per (site, locale, path) for canonical routes.
  - **Tree pages store full paths.** A publish recomputes the entry and its subtree. Subtree moves are rare and
    usually small.
  - **A path has at most 2 048 bytes (UTF-8), and a page is at most 64 levels below its site's root page.** A change that
    puts a page beyond either (its own publish, a slug or a move above it, a mount, a category's slug) is `validation`/`pathTooLong` or
    `treeTooDeep`, on every storage. Creating a page or moving one, with the pages below it, is `treeTooDeep` in the shared draft and in a
    changeset too; a draft whose path is too long is kept, without a URL in its layer, as those below it are. **A page that is beyond a
    limit already stays editable**: only a change that takes it further (deeper than it is, a longer path than it has, or had last
    when it is taken down) is refused, so its text can be published, it can be moved up (in a changeset also back, no deeper than it is published) or taken down, and a slug above it can change to one no longer. A
    schema plan that recomputes routes never refuses either, so an update of the model can't be stopped by a page that is there. Environment
    sync's steps aren't refused for depth: its publish checks, and sets aside what is too deep ([11](11-dx-testing.md#environment-sync)).
  - **Anchored routes are stored relative to their anchor:** the anchor plus the rest of the path (`2027/hello`).
    An anchor is a mount page, or a prefix taken from a referenced entry, stored as a non-resolving `anchor` route
    keyed by that entry (`/en/products/bikes`). Resolving a path finds the longest anchor prefix, then looks up the
    rest. Moving or renaming the mount page, or changing the category's slug, updates one row and adds one
    **prefix redirect** (`/en/blog/*` → `/en/news/*`). It doesn't rewrite 50,000 rows in the publish transaction
    ([ADR 0016](../adr/0016-route-patterns.md)).
  - A published change of path keeps the old route as a **redirect** (301) for a retention period.
  - Each layer keeps its own draft routes, written with its draft documents. Preview resolves paths through the
    stack's layers first.
- **Exact matching, then one lower-case retry.** Paths are matched as they are; a miss with an upper-case letter (or a
  locale prefix in another case) is looked up once folded, with a locale prefix written as the site does, and a page's
  address there answers a 301 to its canonical address ([06](06-api.md#endpoints)). Exact routes, manual redirects (410
  included) and earlier addresses win before it. A retry whose answer leads back to the path asked is a miss, as is a
  prefix redirect whose target is at or below its own prefix and at or below the path asked as written (own-origin URLs
  included), so a retry does not loop through itself. Publishing a chain of live redirects back to its own path is refused
  as `redirectLoop`; unpublishing a redirect can leave a loop among the remaining redirects.
- **Some addresses belong to the CMS.** A site that shares a host name with it can't publish a page there
  ([Reserved addresses](#reserved-addresses-m19)).
- **Both directions are first-class.** URL → entry is `resolve`. Entry → URL is `sys.url` plus `sys.alternates`,
  and every `Link` and reference stub is resolved on the server. Front ends never rebuild URLs.
- **Manual redirects** are entries of the built-in `Redirect` type (a from-path or pattern, a `Link` target unless
  the status is 410, and a status code). They are drafted and published like anything else; `from` is a path (no query
  or fragment), and a redirect only meets other redirects of its own site.
- **Singletons** (`[Singleton]`) have exactly one entry per site, such as site settings, a menu, the header or the
  footer.
  They are created on demand and can't be deleted (keyed ones, such as menus, can).

### Reserved addresses (M19)

When a site and the CMS share a host name, some addresses belong to the CMS: a page at `/admin` would
publish and visitors would get the admin. It happens with a Razor front end in the host
([07](07-frontend.md#where-it-runs)) and with any front end behind a proxy that sends `/admin`, `/api` and the rest to the
CMS. Publishing there is refused.

- **The reserved addresses** are `/admin`, `/api`, `/auth`, `/oauth`, `/mcp` and `/.well-known`, and everything
  below them; also `/health` where the host renders the site itself (a proxy in front of another front end needn't send that one to the CMS). The path is compared as it is served, so `/nb/admin` is free. `/__aronia` is the front end's
  ([07](07-frontend.md#preview)), and reserved on every site. The comparison ignores case.
- **They follow from configuration**, never from the model: a site has them in the locales whose origin
  (`Aronia:Sites:{site}`) is one of the CMS's (`Aronia:Admin:Origin` and `Aronia:Identity:Issuer`, so both must name the CMS's own host
  name to free the site's), and in every locale when the host renders the site itself and either origin isn't set, as in development. With another host name for the CMS, nothing but
  `/__aronia` is reserved. The same page can therefore be refused in one environment and allowed in another; the refusal
  says which host name is shared.
- A publish that would put a page or a manual redirect at one of them is `validation`/`addressReserved`, with the path, the
  entry, the site and locale, and the shared host name. It is checked with route uniqueness when a publish is validated, so the admin, the CLI, MCP, plans,
  moves, restores, environment sync, dry runs and scheduled changesets all get it (a changeset scheduled before the host name
  was shared fails when it comes due). Moving a page that has published pages below it checks theirs too, and so does a
  schema plan whose new pattern moves live pages or a scheduled changeset's pages ([04](04-schema.md#applying-plans)).
- A page already at such an address stays published. `system.status` (`addresses`, for sites the actor may read) and `aronia doctor` list it. It can be
  unpublished or moved, and its next publish is refused until it has another address.
- The Query API of a headless site on a host name of its own isn't affected, as its pages never share one with the CMS.
- Not covered: the app's own endpoints and static files. They go before pages, as in any ASP.NET Core app.

### Fallback and routes

A page has a route in locale L only when it is live in L. This is Umbraco's behaviour, and it matches Google's
guidance that untranslated duplicates shouldn't compete as separate pages. Links and alternates never point to a
locale where the page isn't live. A link from an `nb` page to an entry with no `nb` variant resolves to the fallback
locale's URL, with `hreflang` set to that locale (as built, a resolved link carries only its `url`; the
locale it resolved to isn't on the wire yet, so `hreflang` on links comes with the rich-text renderers' link hooks in M6). (As built, a resolved link carries only the URL; front ends set `hreflang` on page
alternates, which are per locale.)

A site can choose a different **fallback-routing mode**:

As built, a site in `redirect` or `canonical` mode gets a `fallback` route in each of its locales where a page isn't
live but a locale of the chain is: its path is the one the page's pattern gives in that locale, from the fallback
locale's values (under the parent's route, or fallback route, in that locale; under the mount there). A canonical
route always wins over a fallback route at the same path, and of several pages with the same fallback route (below a
parent whose own fallback route another page hides) the oldest entry is served. Resolve answers a `redirect`-mode fallback route with
`{ kind: "redirect", status: 302 }` to the fallback locale's URL, and a `canonical`-mode one with the fallback
locale's document and `route.canonical` (that URL); `route.locale` is the requested locale.

| Mode | `/nb/x` when only `en` is live |
|---|---|
| `none` (default) | 404. Links and alternates use the `en` URL. |
| `redirect` | A 302 to the `en` URL. Useful when old `nb` links exist. |
| `canonical` | Serves the `en` content at `/nb/x` with the `nb` site chrome and `rel=canonical` to the `en` URL. Left out of `hreflang` alternates and the sitemap. This follows Google's documented approach for template-only localization. |

### As built (M2-D)

- **Route patterns** are read from the `Route` builder chain by the generator and written to the manifest as tokens
  ([04 Schema](04-schema.md#manifest-format-version-1)). A pattern ends with `.Slug()`; a tree page's is exactly
  `.Parent().Slug()`; `.MountedAt` comes first; only literals come before a reference segment; a field segment's field
  is required (text, slug, number, enum, or a date with a format of `yyyy`, `MM` and `dd`). Text values become slugs
  (`Routing.Slugify`, with single hyphens); a slug field's value is kept as it is, underscores and repeated hyphens
  included.
  A pattern without an anchor (`.Literal("people").Slug()`) gives full paths.
  An enum member's segment is its key, so renaming the member (`[RenamedFrom]`) moves the URLs of the pages that have it
  when the schema plan is applied, with redirects from the old paths ([04](04-schema.md#schema-migrations)).
- **Mounts.** A mount is the site's singleton of the settings type, live in the locale's fallback chain, whose reference
  field points to a tree page live in the locale; the mount's path is that page's path. Without one, a mounted page can't
  publish in the locale (`mountNotLive`). The mount row is kept in line after every publish that changes a tree page or
  a singleton: pointing the setting at another page, renaming or moving the page (or an ancestor) updates the one row and
  adds one prefix redirect. A change that would leave pages mounted under nothing is refused (`mountInUse`).
- **Reference prefixes.** The anchor row of `products/{category.slug}` is keyed by the anchor key and the category, and
  is created with the first route below it. Publishing the category with a new slug updates the row (one prefix
  redirect; a row and a prefix redirect per page type with pages below the category, however many pages there are); an anchor nothing is below any more is removed, and its prefix redirects become fixed ones to its last
  path (where each route that was below it left a redirect of its own), so old URLs keep working for the retention
  period. Two prefixes of one key can't share a path (two categories with one slug would share their products' URLs):
  a publish that would move an anchor onto another's path, or publish a route below a prefix another category holds,
  is `routeTaken` naming the other entry, and the database refuses it at commit too. A prefix that a changeset scheduled before brings
  to a path, or takes away from it, counts where that leaves it, and so does one that only a scheduled page has (#395). A prefix goes
  with its last page, one that is there only as a fallback included: another category can take the path in the same publish, or in a
  changeset scheduled after the one that leaves nothing below it (#398). A category that is published without the value its prefix is
  made from (an optional field, emptied) keeps the prefix and its pages' URLs where they were as long as a page is below it, so no other
  category or page can take them (#409); publishing one of those pages again needs the value, and a fallback route goes. Responses for pages below an
  anchor, and pages showing their URLs, carry the anchor's cache tag `a:{anchorRouteId}`, which a publish that moves
  the anchor emits ([06](06-api.md#caching)); drafted pages below a moved anchor are locked before the publish writes.
- **Prefix redirects** don't apply to a path already below their target: after a mount moves from `/news` to
  `/news/archive`, `/news/2027/x` redirects but a miss at `/news/archive/2027/missing` is a 404, not an endless chain.
- **Collisions** are checked against the future state with the moves a publish causes: a stored route that moves with
  an ancestor or an anchor doesn't hold its old path, and the stored descendants of a page whose path changes are checked
  at their new paths, so whole subtrees can swap in one changeset. A collision is `conflict`/`routeTaken` with the
  `path`, `entry` and `conflictingEntry`. That goes for pages below two anchors too (#311): two mounts, or a mount and a
  reference prefix, can be at one path or one below the other as long as no two pages below them get one URL. A publish that moves an
  anchor compares its stored routes with those of the anchors at, above or below its new path, from the one with fewer, and nothing
  when there is none; anchors that move together aren't compared. The database enforces uniqueness at commit among tree pages and
  below one anchor only: the rest is the publish's validation, so a database from before that check can have two pages at one URL.
  Other publishes go on there; publishing one of the two is refused until its slug or place, or an anchor's path, changes.
  Over the changes of changesets scheduled before (and, for those, of the publish made now), the pages below everything those move
  count at their new paths too, whichever of the two moves the section, the mount or the prefix (#327): a page, a prefix or a manual
  redirect that comes to the new URL of a page below a scheduled section is refused, and a page that one change publishes goes along with what a
  later one moves above it. The pages below a section are read when its own changeset is checked, not again for what is checked after it.
  A manual redirect is held against the pages that come along with a scheduled prefix or mount, or with anything its own changeset moves,
  in the same way (#344), once those moves are checked.
- **Route history.** When a canonical path changes or goes away, or a page's fallback path in a locale where it isn't
  live changes or goes away, the old path becomes a redirect to the entry for three years (05). Resolve follows it to
  the entry's current URL in the same locale with a 301 (its canonical path, else its fallback route there), or answers
  404 with reason `gone` while the entry isn't live there. A route-history redirect carries only the entry and its
  current address, not its document: it shows the new address to a reader who can't read the entry, also from the old
  address of a restricted fallback page that later gets a variant of its own in that locale, as for any page with its
  own variant; following it to the page then says `restricted` ([09](09-security.md#visibility-m20)). A fallback route,
  by contrast, serves the fallback's document, so a reader who can't read it gets `restricted` at that address itself.
  When routes of two pages leave one path together (a canonical route and a fallback route hidden behind it, or two
  fallback routes), the old address keeps belonging to the page that was served there: a canonical route over a
  fallback route, and among fallback routes the oldest entry, as in resolve. A page published at a path supersedes the redirect there,
  and so does one that comes to it because its mount or reference prefix moves, or a fallback route that lands there; a
  page that later gets a variant of its own in that locale keeps the redirect from its old fallback path, and moving
  back takes it again and keeps one redirect at the path it left. A page that leaves its path below a mount or a
  reference prefix that has moved since the page got that path leaves a redirect below each of the prefix's earlier paths
  too, unless another page is there or was there later, or a manual prefix redirect covers it from that prefix's path or
  below (one row per move, dated and expiring as that move's prefix
  redirect): a prefix redirect only leads below the prefix's present path, where the page's old path is unknown once the
  prefix moves again. A path's prefix redirects from history lead to one place, so another mount or reference prefix that comes to the
  path, or leaves it, takes the place of the earlier one's: each page still below the earlier prefix that was there with it then
  gets the same kind of redirect of its own. Prefixes that are at one path and move together (two page types with the same pattern up to the
  reference segment, below one category, or two mounts at one page) don't take each other's place: each keeps a prefix redirect of its own from there, and none of
  their pages needs one. When a schema plan or a setting parts them, the pages of the one that moves get redirects of their own
  from the paths they shared, and the other's prefix redirects stay. A URL so leads to the page that had it last, whichever prefixes have been at
  its path since. A publish works these out once for all its pages, and a schema plan does the same. A preview leads each old URL
  to the page that publishing the preview's changes would.
- **Manual redirects** are entries of the built-in `Redirect` type (in every model with pages): `from` (a path with the
  locale prefix, or a prefix ending in `/*` whose rest is kept; a path only, with no query or fragment), `to` (a `Link`:
  a page's current URL, or an external or relative URL; one from a prefix leads to a full URL or a path from the root, as a relative one would mean
  another address at each depth: `fieldInvalid` on `/fields/to`; required unless `status` is 410, and refused with 410) and
  `status` (301 by default, 302, 307 or 308, or 410 for gone with no target). A `from` accepts any path, including
  dots and upper case (`/v1.2/Old-Page`): an old site's URLs that a slug refuses are kept with a manual redirect. They belong to a
  site: its redirects collide and loop only with its own, so two sites can each redirect one path, and a `from` with a
  query or fragment (`fieldInvalid` on `/fields/from`), a missing `to` when the status isn't 410 (`requiredMissing` on
  `/fields/to`), or a `to` set for 410 (`fieldInvalid` on `/fields/to`) is warned about on a draft write (as publishing
  would enforce) and refused when its draft is published (`validation` with that code on that field, while a redirect
  whose route is only worked out again, as by a schema plan, keeps its route). Published redirects stored with one keep their routes and are listed by `system.status` (`redirects`, up to 50: entry, site and `from`, for sites the actor may read) and by `aronia doctor` (`redirectFrom`; when there are more than 50, it says only the first 50 are shown). Publishing one writes its route;
  one from the path of a page that is live once the publish is done is `routeTaken`, so is a second one from the same path (or prefix), and one that leads
  back to its own path, directly or through other manual redirects, is `redirectLoop`; a 410 is where a chain ends, not a step in it. A
  redirect whose target differs only in letter case from its own path is allowed (a static file or another app may answer
  it, and resolve treats a retry that returns to the path asked as a miss); a chain through another redirect back to its
  own path is a loop. A `from` is from **the path a request
  for it is matched on** ([06](06-api.md#endpoints)): decoded once, with `%2F` and bytes that aren't UTF-8 left encoded and no change of
  Unicode form. So `/bl%C3%A5b%C3%A6r` and `/blåbær` are one path, which every front end finds, and `%3F`, `%23` and `%25` write a `?`, a `#`
  and a `%` of the path. One with a dot segment or `%00` in it is no path (`fieldInvalid`). The entry keeps what the editor wrote. All the
  rules here go by the decoded path, and for loops a path in `to` is read the same way (its query and fragment left out),
  resolved against `from` as a browser does it: from `/x`, `x`, `?page=2` and `/a/../x` all lead back to `/x`. The
  other manual redirects are followed in the order they are served: an exact one before one from a prefix, the longest prefix first, with the rest of the path kept,
  and one from a prefix only where no page is (redirects from history and pages shown by a locale's fallback aren't looked at). A redirect from a prefix never leads below that prefix, whatever is there, and is followed for a path below it that no
  other redirect is from. So one that sends only some of its paths back isn't found when the prefix's is published last: with `/q/a` to `/p/a`
  published, `/p/*` to `/q` is taken and `/p/a` loops, while in the other order `/q/a` is refused. Visitors are sent to it as it
  was written, without control characters (a line break at its end) and the spaces around it. Only the publish of the redirect is refused, an edit of a live one included: a
  page can come to a path that is redirected or gone already, by itself or along with what moves above it, and is served there, while the redirect
  waits until the page leaves. One from a prefix is for what no page is at, so pages can be below it. A manual redirect wins over one
  from history at the same path. A path in another letter case is matched only when nothing exact matches, as `resolve`
  does ([06](06-api.md#endpoints)), so a manual redirect from `/About` still wins over the page at `/about`. A redirect's `to` is checked against the locale its `from` path is among and that
  locale's fallback chain, not the site's default locale: a target live only in that locale (or a fallback) publishes,
  goes to its URL there at publish and at resolve alike, and is required while the redirect is live unless it is 410.
  A 410 route answers `resolve` with `{ kind: "gone", locale }` and a front end with HTTP 410 and its not-found page; it
  is not a 404 from route history, and it isn't listed by the routes listing or a sitemap.
- `redirects.list` gives a site's manual redirects and those from history together, and `redirects.check` follows one address to
  where it ends ([06](06-api.md#redirects)); the admin's Redirects view is on both ([13](13-admin.md#redirects)).
- **Singletons** belong to a site; creating a second one is `conflict`/`singletonExists`, enforced by a unique index
  too. `[Singleton(Key = "key")]` makes one per site and value of an invariant required text field, set when created
  and fixed after (the built-in `Menu`, with `Components<MenuItem>` items that nest). The key is checked against its
  field's rules when it is created (`validation`/`fieldInvalid` on `/fields/{key}`, also from a plan): unlike every
  other field, whose rules wait for publishing, a key that breaks its pattern or length could never be corrected.
  `entries.singleton` finds one by
  type (and key). Deleting a singleton is refused (`validation`/`singleton`), also in a changeset; a keyed singleton
  (a menu) can be deleted: its key is freed for a new entry, and restoring it takes the key back unless another entry
  has it (`singletonExists`).
- **Draft routes per layer.** A drafted page's draft route is its path in the layer (under its parent's path there,
  under the layer's mount). A tree page below another, without a slug in a layer (cleared there, or a page nobody published whose draft
  was discarded), has a route without a path: it has no address there, nor has any page below it, or a mount at it (the site's root
  page keeps its own). A page a preview leaves without an address has no `sys.url` there, whatever its published one is. A tree page whose path in a layer differs from its published one writes derived routes for
  its descendants in that layer (drafted descendants are projected again, and so are pages drafted below a descendant
  it moves; when a descendant is published, moved or taken out of the layer, its own route and those of the pages that
  moved with it are derived again, from the nearest page above each that the layer drafts; the rest of the section
  isn't touched). A page has one derived route in a layer, site and locale. Where a layer has both a page's own route and one derived for it (a draft write and a mount move in the layer at once can leave both for a moment), preview takes its own. Pages a layer drafts (creates, moves or
  edits) below a page take that page's path in the layer as it is now: they are projected again when it stops being
  drafted there (discarded, undone, taken out of the changeset), and when a publish elsewhere moves it or one above it, or
  makes it live. A layer that moves a mount (the
  singleton's reference, also to another page at the published mount's path, or the mount page's path) records its own
  `mount` row, with the page it is at (a publish that moves that page, also by a derived route that follows a renamed
  page above it, moves the row too, and one that moves the published mount away from a path they share doesn't), so
  preview (M4) can resolve draft-only paths and pages below a moved mount; the published pages below the published mount
  that the layer doesn't draft get
  derived routes below the layer's mount, one per page and locale, written again each time the layer's mount path changes
  (in a fixed number of round trips: about 50 for 1,000 pages, under 40 ms). A draft write whose document or route derives from routes (a tree page, a page routed by a
  reference prefix or a mount, a reference prefix source, or a mount's settings) holds the shared side of the global draft-routes
  lock and of its layer's own lock before reading them, and its layer's exclusive lock too when it moves a page, changes a path
  (a slug or route field, a move, a new locale), drafts a reference prefix or mount settings, or removes its drafts; that is
  chosen before the lock from the entry's own rows in the layer (its draft route's last segment against its slug, routes derived
  from it or for it, any unpublished locale with no own route there yet, a first path where the layer has a mount) and its
  drafts, so ordinary writes never upgrade a shared layer lock. Moving an unpublished page to another parent in the shared
  draft takes every layer drafting it exclusively, since its path changes there. A plan naming an existing changeset takes
  its lock exclusively before its entry locks and before its first step, in a run's chunk too. A publish
  holds the global exclusive lock when its changes can move other entries' drafted documents or routes (a path, place,
  visibility, anchor, reference prefix or mount), and then projects the late drafts again without their entry locks, so neither
  misses what the other writes. When publishing drops an entry's own draft in a layer (its drafts were published or spent), it
  takes that layer's exclusive lock too before writing draft documents, since the pages it derives routes for there follow the
  nearest page above them the layer drafts again. A heading-only publish holds no global exclusive lock, but takes each layer's
  shared lock before projecting a drafted page there: it waits for a plan or other operation holding one of those layers
  exclusively, just as for a first rename there, and one that spends a shared draft takes the shared layer's lock, as a rename
  there does (ADR 0022). A layer that clears the reference, or
  whose mount page has no address there, records a `mount` row without a path where a mount is published (else there is none to hide): the
  pages below the mount have no address in that layer, as publishing it would leave them. The row lasts as long as the
  layer moves or clears the mount: once the settings, or the
  page the mount is at or one above it, aren't drafted there any more (discarded, undone, taken out of the changeset,
  published), it goes with the routes derived from it, and the pages the layer drafts below it are projected again under
  the published mount. In every case a layer's preview shows the addresses publishing the layer would give.

## Invariants (summary)

1. An entry's id and type never change. (A type renamed with `[RenamedFrom]` is the same type under a new key: the schema
   plan moves stored entries to the new key.)
2. Versions are immutable. Drafts record which fields they changed relative to the published version.
3. Published content changes only through a publish (of an entry's shared drafts, or of a changeset), each one validated
   and atomic.
4. Publishing applies changed paths. It never overwrites changes published since a draft's base without flagging a
   conflict.
5. Routes and published documents reflect published state only. Preview reads an explicit stack of layers.
6. Required references always resolve in published content.
7. Components are addressed by key, entries by id. Positions are never identities.
8. Changes to published state are serialised, and content operations can't break a scheduled changeset.
9. Every rule above is enforced in the domain core, whatever the surface.
