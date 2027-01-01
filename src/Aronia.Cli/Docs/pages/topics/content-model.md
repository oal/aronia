# The content model

Entries, pages, variants, components, and references: how Aronia models structured content.

> **At a glance**
>
> Content types are C# records in your model project, and their attributes enforce the same validation rules across the admin UI, Authoring API, CLI, and MCP. Building the model writes `aronia.schema.json`, which the host compares against the database on startup.
>
> - Every [entry](/docs/topics/content-model#entries) keeps a permanent ID, and [references](/docs/topics/content-model#references) store IDs rather than paths so moving or renaming a page never breaks links.
> - Fields are invariant by default unless the type or the field is marked `[Localized]` (`[Invariant]` opts a field of a localized type out); an entry's invariant part and each locale [variant](/docs/topics/content-model#variants) have their own drafts and published versions (a variant can't go live before the invariant part).
> - Use [components](/docs/topics/content-model#components) for embedded blocks (addressed by a stable key across reorders) and references to link separate entries; required references block unpublishing or deleting their target, unless the same publish also updates those references.
> - Attributes like `required`, `[Unique]`, and `[MaxLength]` are [enforced at publish time](/docs/ref/field-types#validation-rules) rather than in drafts; destructive model changes pause writes in `schemaPending` until applied.

Aronia relies on a small, strict vocabulary: **entry**, **page**, **variant**, **component**, and **reference**. This guide explains each concept, how they fit together, and the design decisions behind them.

## Entries

An **entry** is a content item with one permanent ID. Entries created through the admin UI, [CLI](/docs/ref/cli), or [Authoring API](/docs/topics/apis) get a UUIDv7. Entries created by a [plan](/docs/topics/plans) whose step names a `key` (and gives no explicit `Id`) get a deterministic UUIDv5 derived from the plan's namespace and that key, so re-applying the plan always finds the same entry; an explicit `Id` wins over the derivation, and a keyless step gets a generated ID.

An entry's ID never changes and stays the same across every environment populated by a plan or sync. Operations accept paths and URLs as shorthand, but references always store the ID, so moving or renaming a page does not break links pointing to it.

Every entry belongs to a single **content type**, fixed at creation time. Content types are declared as C# records:

```csharp
[Entry("person"), Display("Person")]
public sealed partial record Person : IEntry
{
    [Title, MaxLength(80)]
    public required string Name { get; init; }

    public Asset<Aronia.Assets.Image>? Photo { get; init; }
}
```

`[Title]` marks the text field that names the entry everywhere: `sys.title`, the admin, pickers, search, and sorting by `title`. If a type has no `[Title]` field, Aronia uses its first non-blank text field that isn't retired and that every reader gets (no `[Visibility]` or `[RequiresPermission]`). An asset whose title is blank uses its blob's file name.

Titles and `[Sortable]` text fields sort by the [language's alphabet](/docs/ref/field-types#sorting-text) of the document's own locale. In the Query API, missing or empty text sorts last ascending and first descending. `entries.find` sorted by `title` keeps untitled entries last in either direction. `where` still compares values as before.

Deleting an entry unpublishes it and marks it as deleted in place. Nothing is moved to a separate table, so restoring a deleted entry puts it right back where it belonged.

Attributes on your C# records define the validation rules, and the domain core enforces them identically across the admin UI, Authoring API, CLI, and MCP. See [Validation rules](/docs/ref/field-types#validation-rules) for every attribute and what it enforces.

### Starting content

A content type can declare **starting content**: one set of initial field values for new entries of that type. Declare it once per type as a static `StartingContent<T>` property (similar to `Route`). Each type has at most one starting set rather than a menu of templates.

`entries.create` applies starting content to top-level fields omitted from its input. Starting content is not a field default: a field default defines the empty value everywhere, while starting content runs only at creation time. Invalid content is `ARN0042`.

See [Starting content](/docs/ref/field-types#starting-content) for the builder, when it applies, permissions, locales, keys, and the full list of validation rules.

### Singletons, taxonomies, and plain objects

A **singleton** (`[Singleton]`) allows one entry per site, such as `SiteSettings`. Passing `Key` (`[Singleton(Key = "key")]`) creates a keyed singleton with one entry per site and key value, such as navigation menus. The key must be a required, invariant text field. An unkeyed singleton cannot be deleted. A keyed singleton can be deleted, freeing its key for a new entry.

> **Note: A singleton key is fixed at creation**
>
> Because a singleton's key cannot be changed later, Aronia checks its validation rules (such as `[Pattern]` or `[MaxLength]`) on create rather than waiting for publish.

Every model with pages automatically includes the built-in `Menu` (a keyed singleton) and `Redirect` types from `Aronia.Navigation`, unless the model declares a type with the same key. A `Redirect` maps a path on its site (optionally ending in `/*`) to a `Link` target and status code; with status `410` it has no target and declares the path gone for good. See [Pages and routes](/docs/topics/routes) and [Redirects](/docs/topics/redirects).

A **taxonomy** type implements `ITerm<T>` (such as `ITerm<Tag>`) instead of `IEntry`. It adds an optional built-in `parent` reference to another term of the same type for hierarchical taxonomies.

A **plain object** is a regular C# record without `[Component]`, such as `SeoMeta` or `CallToAction`. It embeds structured, non-polymorphic fields directly inside an entry or component without needing its own type key.

### Sharing fields between types

Content types are plain C# records, so three ordinary C# tools let several types share fields or be treated alike. The manifest still lists every content type with all of its fields, wherever they were declared.

#### Abstract base records

An abstract base record shares fields across types. A content type inherits every field property of its base records at any depth, along with their attributes (`[Title]`, `[MaxLength]`, `[Localized]`, and so on). Base fields come first in manifest order, followed by the derived type's own fields. The base record has no `[Page]`, `[Entry]`, or `[Component]` attribute and is not a content type itself.

A derived record can override or redeclare a base field. The field keeps its position in the order and is read from the most derived declaration:

- **`override`:** inherits base attributes that are not repeated. A repeated attribute replaces the base's, except `[RenamedFrom]`, which appends earlier keys.
- **`new`:** uses only its own attributes and warns (`ARN0050`) if it drops `[Visibility]`, `[RequiresPermission<…>]`, or `[PersonalData]`.
- **Non-field hiding:** a derived declaration that is not a stored field cannot hide or override a base field (`ARN0051`).

Defaults for inherited and redeclared fields follow the field's getter. See [Default rules by getter](/docs/ref/field-types#default-rules-by-getter).

```csharp
public abstract record Content : IEntry
{
    [Title, MaxLength(120)] public required string Heading { get; init; }
    public string? Summary { get; init; }
}

[Page("article")]
public sealed partial record Article : Content, IPage<Article> { /* heading, summary, then its own fields */ }

[Entry("author")]
public sealed partial record Author : Content { /* heading, summary, then its own fields */ }
```

#### Plain objects

A plain object groups related fields, such as `SeoMeta` or an address, into one field that any type can hold and address by name (`seo.title`). Prefer a plain object over a base record when the fields belong together as one unit, or when only some types need them.

#### Interfaces with properties

An interface with properties lets you treat several types alike. An interface extending `IEntry` defines the allowed targets of a reference (`Refs<ITeaser>` accepts every content type that implements `ITeaser`) and of a typed query in C# (`site.Query<ITeaser>()` lists entries of every matching type, each as its own C# type). An interface extending `IComponent` defines the allowed types of a components field (`Components<ISection>`). Each implementing type still declares the fields itself or inherits them from a base record.

```csharp
public interface ITeaser : IEntry
{
    string Heading { get; }
    string? Summary { get; }
}

// Declare the base above as `Content : ITeaser`, and Article and Author both implement it.
```

## Content types from packages

A NuGet package can bring entry and component types into a site's model. The package marks its assembly with a prefix:

```csharp
[assembly: ContentPackage("form")]
```

The site names the package in its model, can limit its entry types to some sites, and can leave component types out:

```csharp
[ContentModel(Include = typeof(IFormInput), Except = [typeof(EmailInput)])]
[AllowedIn(typeof(FormEntry), typeof(MainSite), typeof(DocsSite))]
public sealed partial class SiteModel : IContentModel;
```

- `Include` names any public type of the package. The generator reads the named assemblies' content types, and the plain objects and enums they use, from metadata together with the site's own types. It writes one manifest for the whole model, so schema plans, GraphQL, typed reads, and generated TypeScript treat package types as any other.
- `Except` leaves package component types out. A field naming a left-out type directly is an error (`ARN0048`), and an interface field loses it from its list.
- `[AllowedIn(typeof(T), typeof(Site)…)]` on the model class limits a package entry type to the named sites; without it every site allows it. (A site's own type uses `[AllowedIn<TSite>]` instead.) Existing entries in another site stay stored and served until they are unpublished or deleted.
- A package can ship labels in `Labels.{language}.resx` files, and sets `<AroniaContentPackage>true</AroniaContentPackage>` in its project so they are packed (`ARN0049` warns when it has labels and does not). The site's own label for a key wins, key by key and language by language.
- A package's own build accepts only public entry and component types (no page types), public auto-property fields with constant or `= []` defaults, and no declared constructors. Its type keys start with the prefix it declares, or the prefix followed by an uppercase letter. The [field types reference](/docs/ref/field-types) lists the rules and diagnostics.
- A package update is an ordinary schema plan: renames, retirements, and removals follow the same rules as the site's own types, and what removes stored content is refused until it is allowed. `Aronia.Testing`'s `ContentPackageReleases.Compare` plans a released manifest against the current one and reports changes a site plan cannot safely apply.

## Pages

A **page** is an entry with a URL route. Page types implement `IPage<T>` and use the `[Page]` attribute:

- Without a route pattern, a page is a **tree page**: its URL is its parent's path plus its own slug, arranged by editors in the site's page tree. A slug is lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit.
- With a route pattern, a page belongs to a **collection**, such as blog posts mounted under a blog landing page by year.

See [Pages and routes](/docs/topics/routes) for slug rules, tree URLs, and collection route patterns.

Use `[ChildTypes<…>]` and `[ParentTypes<…>]` to constrain where page types can live in the tree, and `[LeafPage]` to forbid child pages. Without those attributes, any page type can nest under any other.

## Variants

Every field on a content type is either **localized** (one value per locale) or **invariant** (one shared value across all locales). Fields are invariant unless the type or the field is marked `[Localized]`, and `[Invariant]` opts a field of a localized type out.

An entry has one **invariant part** and one **variant** for each locale in which it has been written. Each part has its own published version, shared draft, and [changeset drafts](/docs/topics/changesets), so publishing the Norwegian variant of a page does not touch the English one. An entry is live in a locale when its invariant part is published and, if the type has localized fields, its variant in that locale is also published. Sites declare fallback chains with `[Fallback]`, which apply when content is read.

[Localization](/docs/topics/localization) covers localized fields, variants, and fallback. [Translate an entry](/docs/how-to/translate-content) shows how to add a locale, translate in the admin, and publish a variant.

### Publish until

You can schedule an entry or specific languages to unpublish automatically. Unlike a scheduled changeset, the end time attaches to the published state, is approved with it, and persists across subsequent publishes. The operations are `entries.publish` and `entries.setPublishUntil` in the [Authoring API](/docs/ref/authoring-api).

- **Setting and clearing:** pass `publishUntil` to `entries.publish`, or call `entries.setPublishUntil` (MCP `set_publish_until`, or `dotnet aronia op entries.setPublishUntil`). Pass `publishUntil: null` to clear it. `entries.publish` applies the time to the published languages unless `publishUntilLocales` specifies them (`[]` targets the invariant part / whole entry). `entries.setPublishUntil` uses `locales` (omitted targets the whole entry).
- **Precedence:** an entry-level end time belongs to the invariant part; each language unpublishes at the earlier of its own end time and the entry's. Later publishes keep the end time, unpublishing clears it, and version snapshots do not store it.
- **Permissions and changesets:** requires `content.publish` and standard publish approvals, and creates no new version. Inside a changeset, it records a `publishUntil` change (included in the content hash when set) applied on publish; outside a changeset, it applies immediately.
- **Validation:** refused with `referenced`, `liveChildren`, or `mountInUse` if unpublishing would fail at that time. A later publish that breaks an end time fails with `publishUntilConflict`, and an already-past end time fails with `publishUntilPassed` (reported before unpublish refusals). Scheduled changesets that would break fail with `breaksScheduled`. An end time on a part that isn't live takes nothing down and is not checked against references: while another part of the entry stays live, it is kept for that part's next publish; a changeset publish that leaves nothing live stores no end time.
- **Execution and inspection:** when due, the host unpublishes the part as the system actor without a changeset. Changes emit `entry.publishUntilChanged` and failed takedowns emit `entry.publishUntilFailed`. `entries.get` returns `sys.publishUntil` (effective time), `sys.publishUntilEntry`, `sys.publishUntilLocale`, `sys.publishUntilFailed`, and `sys.publishUntilChanged`; `entries.find` exposes the same fields and filters by `publishUntilFailed=true|false`.
- **Scope and sync:** child pages are not unpublished automatically; give each page its own end time. Environment sync carries end times with published state, and restored databases follow scheduled-changeset rules.

> **Note: Unpublishing one language**
>
> Unpublishing one language that leaves the entry live in another is refused with `publishUntilConflict` if something that requires the entry would then outlive it through language fallback.

The full rules are in Aronia's [content model specification](https://github.com/oal/aronia/blob/main/docs/spec/03-content-model.md#publish-until).

## Components

Aronia gives you two ways to compose content: **components**, which are embedded inside an entry, and **references**, which link to separate entries.

A `Component<T>` field holds a single embedded component, and `Components<T>` holds an ordered list. `T` can be a concrete component record or an interface implemented by multiple component types:

```csharp
public interface ISection : IComponent;

[Component("hero")]
public sealed partial record Hero : ISection
{
    [Title, MaxLength(60)]
    public required string Headline { get; init; }

    public CallToAction? PrimaryAction { get; init; }
}
```

Codegen emits a TypeScript discriminated union on `type`, so a front end's `switch` over sections is exhaustively type-checked (see [Front ends](/docs/topics/front-ends)).

Each component instance has a stable **key**, which is a short ID preserved across reorders and versions. Edits, diffs, plans, and preview markers address components by key (`sections[k:hero].headline`) instead of array index, so they stay pointed at the right item even when the list is reordered. Concurrent edits to the same list field still conflict at the field level. Per-component merging is not supported yet.

### Matched lists

A localized component list can keep the same items in every language while their texts are translated, such as a form's inputs or a list of questions and answers. Mark the localized `Components<T>` field with `[Matched]`, and mark item fields that stay the same in every language with `[Invariant]`:

```csharp
[Page("form"), Localized]
public sealed partial record Form : IPage<Form>
{
    [Title] public required string Heading { get; init; }

    [Matched]
    public Components<IFormInput> Inputs { get; init; } = [];
}

public interface IFormInput : IComponent;

public sealed partial record EmailInput : IFormInput
{
    [Invariant] public string Key { get; init; } = "email";
    public string Label { get; init; } = "";
}
```

- **Syncing across languages:** item keys and order stay identical across all languages, though each language stores and publishes its own variant independently.
- **Invariant item fields:** marking an item field `[Invariant]` keeps its value identical across languages (including an entire nested list, component, or plain object). Nested component and plain-object lists inside a matched item are also matched; components inside rich text are not.
- **Cross-language writes and undo:** changing item structure or an `[Invariant]` field writes a draft to every language (`entry.draftSaved` per language, with `otherLocales` in the result) and requires write permission for all of them. Locale-scoped grants can edit text only. Removing an item checkpoints and deletes its text in all languages; Undo restores the item, position, and texts in one write while preserving later edits (and populates newly added languages). See [Matched lists and translator grants](/docs/how-to/translate-content#matched-lists-and-translator-grants).
- **Changesets and publishing:** adding the entry to a [changeset](/docs/topics/changesets) brings all languages with a shared draft along (`languagesEntered`). If the changeset already has a different order or `[Invariant]` value, the changeset wins and emits a `textsLost` warning. Publishing a subset of languages propagates structural changes to other languages' shared drafts; incomplete languages can be excluded or moved back to the shared draft via `changesets.removeEntry` with `parts` and `move`.
- **Schema rules:** enabling `[Matched]` on a field in use needs every entry to have the same items in every language. The schema plan refuses it until they do, and `entries.alignList` aligns one entry at a time. See [Matching a list in use](/docs/topics/schema-migrations#matching-a-list-in-use). Disabling it is a normal schema change. `[Matched]` applies only to localized `Components<T>` fields (`ARN0046`), and `[Invariant]` on an item type never used in a matched list warns (`ARN0047`).

Rich text fields can embed components as well: `RichText<T>` permits components matching `T` between paragraphs. These docs use `RichText<IDocEmbed>` to embed callout blocks.

> **Note: Shared components**
>
> Mark a component type with `[Component("banner", Standalone = true)]` to let it also live as its own reusable entry (such as a site-wide banner edited in one place). Use `components.extract` and `components.inline` to convert between embedded and shared components.

Place a shared component through a `Component<T>` or `Components<T>` field, not a `Ref<T>`. References only point to entry and page types. In C#, `Component<T>.Shared<Banner>(id)` places a shared component (setting `IsShared` and `SharedEntryId`), and reading it returns the entry's fields as its `Value`. A shared component can be read by ID and listed by type, but it has no route, so it has no URL and `resolve` does not return it. Content that needs its own URL or direct references (such as an author or a downloadable report) belongs in an entry or page type referenced with `Ref<T>`.

A shared component can contain other shared components where its fields allow them, but it cannot reference itself directly or indirectly. Publishing refuses cycles with `fieldInvalid` on the field that closes the loop. Reads resolve nested shared components up to 5 levels deep (see [Query API](/docs/ref/query-api)).

A components list holds components only. To place an entry among a page's sections, such as a featured article, give the list a component that references it: a teaser with a `Ref<Article>` and the fields that frame it (a heading, a layout).

```csharp
[Component("articleTeaser")]
public sealed partial record ArticleTeaser : ISection
{
    public string? Heading { get; init; }
    public required Ref<Article> Article { get; init; }
}
```

## References

`Ref<T>` points to one entry and `Refs<T>` points to an ordered list. `T` can be a specific content type, an interface, or `IEntry` to accept any entry. A `Link` holds either an internal reference (with an optional anchor and an optional query) or an external URL, so navigation menus and CTAs survive page moves and slug changes.

References, links, assets, shared components, and breadcrumbs resolve in the requested locale's reading chain, even inside a document served from a fallback locale. Each target uses its first live document in that chain, while the served document's own fields stay in the locale it was served from. See [Localization](/docs/topics/localization).

### Reference rules

A required reference cannot target an entry that is not live. Aronia blocks unpublishing or deleting an entry referenced by published required fields unless the same publish updates those referring entries too. A reference in a [retired](/docs/topics/schema-migrations) field (or nested inside one) is not treated as required, except for a shared component, which is always required, and it can resolve to `null` even though its generated type is not nullable. Optional references pointing to unpublished entries resolve to `null`, and their generated TypeScript types reflect that.

A shared entry is served on every site, so a required reference on it (`Ref<T>`, `Refs<T>` or an internal `Link`) must target a shared entry. Pointing a required reference from a shared entry to a site's entry is refused with `crossSite`. Create the entry in the target's site (set `site`), or make the reference optional. See [Site entries and shared entries](/docs/topics/sites#site-entries-and-shared-entries).

A reference marked `[RequiresTargetLanguage]` requires each target to have a variant in every language the entry is published in. The target may be a draft, unpublished, or past its end time; fallback doesn't count. The check runs when the referrer is published, in the published layer plus the shared drafts, and a refusal is `targetLanguageMissing`, naming each field, target and language. Adding the attribute stores nothing and checks nothing until the next publish.

Aronia tracks references across published versions and each draft's changed fields, so it can answer "where is this used?" lookups, guard deletes and unpublishes, and determine which cached pages to invalidate on publish.

## Assets

An asset is an entry of a built-in asset type (`Image`, `Video`, `Audio`, or `File`) or a custom asset type. A custom asset type is marked with `[Asset("key")]`, implements `IImage`, `IVideo`, `IAudio`, or `IFile`, and has one `[Invariant] AssetBlob? Blob` property.

An asset's binary file is stored as an immutable **blob**, identified by its SHA-256 hash. Uploading a replacement file creates a new version pointing to a new blob. Typically the file itself, and an image's decorative mark, are invariant while alt text and captions are localized. Assets follow the same draft-and-publish lifecycle as any other entry, so newly uploaded files stay private until published. See [Media and image transforms](/docs/topics/media) for presets, focal points, and blob storage.

## Editors of your own

The admin picks an input from a field's type. A field can name another editor with `[Editor("extension/editor")]`, which comes from an **admin extension**: a script that your host, or a NuGet package it uses, registers. Opening hours can then be a week to fill in instead of fourteen time fields.

- **It changes the input, not the field.** The value is still a number, a text, or a plain object, so storage, validation, the APIs, and the generated types don't depend on the extension. Extensions can't add new kinds of fields.
- **Content stays editable without it.** The admin uses the built-in editor when an extension is missing, fails, or was built for another version.
- **Some fields keep their own editors.** Rich text, references, files, and lists of components carry rules about translation and access that an extension can't replace.
- **Its script can do everything the signed-in person may**, including approving and publishing. Use only extensions you trust, as with any package that runs in your host. Nothing can be installed from the admin.

Extensions are experimental. They can't add pages or sections to the admin yet, or call other origins. See [Give a field its own editor](/docs/how-to/field-editor).

## Publish checks in code

A content type can also have checks that run when it is published. Write a class implementing `IValidator<T>` for an entry type (or an interface it has) and register it with `cms.AddValidator<TEntry, TValidator>()`:

- The check runs synchronously in the publish's transaction, on the typed values that are about to go live, once per language being published (or once with `ValidationContext.Locale` null for a type without variants).
- It returns `ValidationProblem` items: a JSON pointer into the entry's fields, a `LocalizedText` title in English and Norwegian, and optional `Detail` and `Hint`. A refusal has reason `checkFailed`; at most 100 problems per check and language are reported.
- Keep checks quick and make no network calls. A check that throws refuses the publish with an internal error.
- Checks run on every publish, and whenever publishing is validated ahead: `changesets.validate`, `entries.validate`, scheduling, and dry runs.

See [Field types and attributes](/docs/ref/field-types) for the model's other rules, and [Problems and reasons](/docs/ref/problems#validation) for how a `checkFailed` problem is shaped.

## Schema changes

Building your model project writes `aronia.schema.json`. On startup, the host compares that manifest with the last applied schema and generates a schema plan. Non-destructive steps, such as adding types or fields, renaming with `[RenamedFrom]`, or retiring with `[Retired]`, apply automatically at startup. A destructive step holds the whole plan until it is applied. Until it is applied, writes are refused with `unavailable`/`schemaPending`.

See [Schema migrations](/docs/topics/schema-migrations) for the full rules and [Apply a schema change](/docs/how-to/apply-a-schema-change) for the rollout steps.

Source: https://getaronia.com/docs/topics/content-model
