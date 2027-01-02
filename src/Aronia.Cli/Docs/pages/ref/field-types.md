# Field types and attributes

Every supported C# field type and its schema kind, model attributes, and build-time diagnostics.

> **At a glance**
>
> A field is a public instance property with a getter and a public or internal `init` or `set` accessor, keyed in camelCase. Unsupported C# types such as `DateTime`, `float`, `Guid`, or `IReadOnlyList<Ref<T>>` fail the build with `ARN0001`; use `DateTimeOffset` or `DateOnly` for `DateTime`, `double` for `float`, and `Refs<T>` or `Components<T>` for lists of references or components instead. `Guid` has no field type.
>
> - Field types, allowed components, reference targets, and `[RichText]` features are checked on every write, while `required` and value constraints are enforced on publish (draft writes return warnings).
> - Non-nullable optional fields need a recordable [default](/docs/ref/field-types#required-optional-and-defaults) or the build fails with `ARN0012`. Allowed defaults are `= []`, `= RichText.Empty`, `= new()` for a plain object whose fields all have defaults, and constants for string, number, decimal, bool, enum, and slug fields. Numbers, `bool`, and enums default implicitly to `0`, `false`, and the member with value `0`.
> - Dates, times, instants, `GeoPoint`, `JsonElement`, links, references, assets, and components have no recordable default, so declare them `required` or nullable. Lists are never `null`.
> - [Plain objects](/docs/ref/field-types#plain-objects) need a parameterless constructor; a bare positional record has no parameterless constructor, so add one (delegating to the positional constructor) or use a non-positional record/class, and fields inside plain objects or components cannot carry `[Filterable]`, `[Sortable]`, `[Unique]`, `[PersonalData]`, or `[Visibility]`; `[Searchable]` is allowed on their text, slug, rich-text, and reference fields.
> - Because `[Display]`, `[MaxLength]`, and `[Range]` collide with `System.ComponentModel.DataAnnotations` names and `[ReadOnly]` collides with `System.ComponentModel`, alias Aronia's [field attributes](/docs/ref/field-types#field-attributes) whenever both namespaces are in scope.

This page lists every C# type a content model can use for a field, every attribute the model reads, and every build diagnostic reported for the model. For how these pieces fit together, read [The content model](/docs/topics/content-model). For model changes over time, see [Schema migrations](/docs/topics/schema-migrations).

A field is a public instance property with a getter and a public or internal `init` or `set` accessor. Its key is the property name in camelCase (`ReleasedOn` becomes `releasedOn`). Field keys, type keys, and enum member keys start with a lowercase letter, contain only letters and digits, and are at most 64 characters (`ARN0008`).

## Field types

The kind column shows the field's `kind` in `aronia.schema.json`. The JSON column shows the value accepted by the Authoring API and returned by the Query API.

| C# type | Kind | JSON | Notes |
| --- | --- | --- | --- |
| `string` | `text` | `"…"` | `[Format]` adds `email`, `url`, or `color` as the field's `format`. Cannot contain U+0000. |
| `int` | `number`, format `int32` | `42` | Whole number from -2147483648 to 2147483647. |
| `long` | `number`, format `int64` | `42` | Whole number within ±9007199254740991 so JavaScript reads it without precision loss. |
| `double` | `number`, format `float64` | `4.5` | Finite floating-point number. |
| `decimal` | `decimal` | `"19.99"` | Returned as a string to preserve precision; JSON numbers are accepted on write. At most 28 significant digits. Filters accept `eq`, `ne`, `in`, `nin`, and `exists`. The Query API cannot sort on decimals. |
| `bool` | `boolean` | `true` | — |
| `DateOnly` | `date` | `"2027-03-01"` | — |
| `TimeOnly` | `time` | `"09:30:00"` | `HH:mm`, `HH:mm:ss`, and fractional seconds are accepted on write. Reads preserve fractional seconds when present. |
| `DateTimeOffset` | `instant` | `"2027-03-01T09:30:00Z"` | Accepts RFC 3339 with an offset on write; stored and returned in UTC. `DateTime` is refused (`ARN0001`): use `DateTimeOffset` for instants or `DateOnly` for dates. |
| An enum | `enum` | `"draft"` | Serializes as the member's camelCase name or `[EnumKey]`. The manifest lists enums under `enums`. Must not use `[Flags]`, must have at least one member, and cannot assign two members the same value (`ARN0024`). |
| `Slug` | `slug` | `"hello-world"` | Lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit. Repeated hyphens and underscores are allowed; `.` and upper case are not. Checked on publish validation. Every page has a built-in `slug` field. |
| `GeoPoint` | `geo` | `{ "lat": 59.9, "lng": 10.7 }` | Latitude -90 to 90, longitude -180 to 180. |
| `JsonElement` | `json` | Any JSON | Untyped JSON with no schema, validation, or generated front-end type. Triggers warning `ARN0023`; prefer a plain record. |
| `RichText` | `richText` | `{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ … ] }` | ProseMirror-shaped document under an Aronia schema, validated on every write. Embeds components only when `[AllowComponents<…>]` specifies them. Links carry optional `newTab` and `title` attributes; internal links also carry `anchor` and `query`, and reads add a resolved `url` beside `ref`. See [Rich-text links](/docs/ref/field-types#rich-text-links). |
| `RichText<T>` | `richText` with `components` | The same | Also embeds components matching `T` (a component type or an interface implemented by multiple components). |
| `Link` | `link` | `{ "kind": "internal", "ref": { "id": … }, "anchor", "query" }` or `{ "kind": "external", "href": … }` | External `href` values require a safe scheme (`https`, `http`, `mailto`, `tel`), a relative path, or a protocol-relative `//host/…` address. Internal `anchor` and `query` follow [rich-text links](/docs/ref/field-types#rich-text-links). Reads add `url` (and `locale` for internal links) and return a reference stub in `ref`. |
| `Ref<T>` | `ref` with `targets` | `{ "id": … }` on write (or the ID alone) | `T` is a content type, an interface, or `IEntry` for any entry; component types are refused (`ARN0020`). Reads return a stub (`id`, `type`, `sys` with `title`, `url`, and `locale`), or the expanded entry when requested by `select`. A required reference on a shared entry cannot target a site entry; see [Site entries and shared entries](/docs/topics/sites#site-entries-and-shared-entries). |
| `Refs<T>` | `refs` with `targets` | `[ … ]` of references | Ordered list of references. |
| `Asset<T>` | `asset` with `targets` | A reference | `T` is an asset type (`Aronia.Assets.Image`) or interface (`IImage`). Reads return an asset stub: the reference stub plus `url`, `mediaType`, `width`, `height`, `duration` (seconds), `createdAt` (upload time, UTC), `alt`, `decorative`, `focalPoint`, and `placeholder` (always `null`, reserved for a future ThumbHash). `decorative` is a boolean, `false` when unset or not live. See [Media and image transforms](/docs/topics/media). |
| `Component<T>` | `component` with `components` | `{ "key", "type", "fields": { … } }` (embedded, on write) or `{ "key", "type", "ref": <id> }` (shared, on write) | Reads add `sys` to both: an embedded component gets `sys.ref: null`, and a shared component gets `sys.ref` naming its entry, with the entry's `fields`. `T` is a component type or an interface extending `IComponent`. |
| `Components<T>` | `components` with `components` | `[ … ]` of components | Ordered list. Components nest at most 4 levels deep. |
| `IReadOnlyList<T>` of a primitive | `list` with `item` | `[ … ]` | `T` is `string`, a number type, `decimal`, `bool`, `DateOnly`, `TimeOnly`, `DateTimeOffset`, an enum, `Slug`, or `GeoPoint`. Items cannot be `null`. |
| A plain record | `object` with `object` | `{ … }` | Fields keyed by property name. See [Plain objects](/docs/ref/field-types#plain-objects). |
| `IReadOnlyList<T>` of a plain record | `objects` with `object` | `[ { "key", "fields": { … } } ]` | Each item gets a key, like a component, so it keeps its identity across reorders. |
| `AssetBlob` | `blob` | `{ "sha256", "name", "focalPoint", … }` | Allowed only on an asset type as its single `Blob` property. The server populates media type, size, dimensions, duration, and upload time. |

Any other property type triggers `ARN0001`, including `float`, `Guid`, `DateTime`, and unsupported collection types. Use `Refs<T>` or `Components<T>` for lists of references or components instead of `IReadOnlyList<Ref<T>>`.

For `Link` reads, `url` holds the target's current URL with query and anchor for internal links, or the `href` value for external links. In C#, a read `Link` exposes `Kind`, `EntryId`, `Anchor`, `Query`, `Href`, `Url`, `Title`, and `UrlLocale`.

### Required, optional, and defaults

A `required` field must have a value before the entry can be published. Drafts can leave it empty, though draft writes return a validation warning. Empty means `null`, an empty string, an empty rich-text document, or an empty list. A required reference or link must point to a live entry.

A shared entry is served on every site, so a required reference on it must target a shared entry. Otherwise the write is refused with `crossSite`: create the entry in the target's site (set `site`), or make it optional. See [Sites](/docs/topics/sites#site-entries-and-shared-entries).

Nullable types (`string?`, `int?`, `Ref<T>?`) are optional and default to `null`.

Non-nullable optional fields need a default that the manifest can record, or the build fails with `ARN0012`. Numbers default to `0`, `bool` defaults to `false`, and enums default to the member with value `0`. Other types require a constant initializer (`= "draft"`, `= 10`, `= string.Empty`), `= RichText.Empty` for rich text, `= []` for a list, or `= new()` for a plain object whose fields all have defaults. Dates, times, instants, `GeoPoint`, `JsonElement`, links, references, assets, and components have no recordable default, so declare them `required` or nullable. Only text, numbers, booleans, enums, and lists of these take `[Default(…)]`.

### Default rules by getter

A field's default follows its getter:

| Field kind | Backing field (`get;`, `get => field;`, positional) | Only `base.X` | Any other getter |
| --- | --- | --- | --- |
| Takes `[Default(…)]` (text, numbers, booleans, enums, lists of these) | Records its initializer, else the C# default; its own or inherited `[Default(…)]` must agree (`ARN0045`). | Records the base declaration's default through every level and ignores this initializer; its own `[Default(…)]` must agree when the base default is read (`ARN0045`), is accepted unchecked when it can't be read, and without one `ARN0012` asks for it. | Records only its own `[Default(…)]` unchecked; `ARN0045` without one. |
| List of plain objects, `Refs<T>`, `Components<T>` | Records `= []` (otherwise `ARN0012`); `[Default(…)]` is `ARN0045`: remove it and write `= []`. | Records the base default by the same rules; `[Default(…)]` is `ARN0045`: remove it and write an auto-property with `= []`; an unreadable base default asks for an auto-property with `= []`. | Refused (`ARN0045`, with or without a base or initializer): write an auto-property with `= []`, or return `base.X` only when the nearest base field is concrete, has the same type, and its default is readable. |
| Other kinds without `[Default(…)]` (plain object, rich text, date, ref, component, asset) | Records its initializer or the C# default where recordable; otherwise `ARN0012`. | Records the base default by the same rules; `ARN0012` when it can't be read. | Keeps the base's default; without a base, records its initializer where recordable, otherwise `ARN0012`. |
| Required or nullable | No default recorded. | No default recorded. | No default recorded. |

A positional scalar `[Default(…)]` is accepted only when it matches the C# default; a mismatch is `ARN0045` asking for an ordinary property with an initializer. `[Default(…)]` on a positional list is always `ARN0045`. It asks for an ordinary property, with `= []` for plain objects, `Refs<T>`, and `Components<T>`, and with an initializer for other lists.

- **Libraries, positional parameters, and partials:** compiled library fields keep their effective `[Default(…)]` or C# default (empty list for lists). Positional record parameters use their backing field. Partial properties take their getter from the implementation part and their initializer from either part.
- **Constructors:** assignments to stored fields in constructors are not recorded in the manifest; site constructors (including base constructors in the same compilation and positional base arguments) warn with `ARN0052`.

Lists are never `null`. Declare `Refs<T>`, `Components<T>`, primitive lists, and lists of plain objects as non-nullable with `= []`, or mark them `required` to require at least one item.

Field types are checked on every write, so a number field never accepts a string. Required fields and constraints are validated on publish, and draft writes return violations as warnings. Allowed component types, reference targets, and rich-text nodes and marks are checked on both: a write is refused if it sends a value the field does not allow, and publishing is refused if a stored value is no longer allowed after a model change.

Starting content is separate from field defaults. A static `StartingContent<T>` property provides initial values that `entries.create` writes into omitted fields, whereas a field default defines the empty value everywhere (old versions, replaced parts, new locales, and added fields in schema plans). See [Starting content](/docs/ref/field-types#starting-content) and [The content model](/docs/topics/content-model#starting-content).

> **Note: Retired fields are checked only for indexed text**
>
> A [retired](/docs/topics/schema-migrations) field and everything inside it are never checked for required values, constraints, or allowed values, even on publish, because nobody can change them. On publish, a retired text or slug with a value index (`[Filterable]`, or a `[Sortable]` slug) is still refused when it exceeds 2,048 UTF-8 bytes, unless the part is published with that same value.

### Plain objects

A plain object is a non-generic class or record declared in the model's source that is not a content or component type. It groups fields under one key (such as `seo.title`) without its own type key. Plain objects follow these rules:

- They need an accessible parameterless constructor (`ARN0022`), so positional records cannot be used. Each field needs an `init` or `set` accessor; properties without one are ignored.
- They cannot contain themselves, directly or through another object (`ARN0022`).
- Each plain object name must be unique in the model because generated front-end types use that name (`ARN0022`).
- The class itself cannot carry `[Display]` (`ARN0030`). Place `[Display]` on the parent field and on the object's own fields.
- Their fields cannot carry `[Localized]` or `[Invariant]` (`ARN0021`). Place localization attributes on the parent field holding the object.

Fields inside a plain object or component cannot use `[Filterable]`, `[Sortable]`, `[Unique]`, `[PersonalData]`, or `[Visibility]`. `[Searchable]` is allowed on their text, slug, rich-text, and reference fields; text and referenced titles are indexed into the parent entry, while shared components remain separate entries and are not followed. On the `IReadOnlyList<T>` property of a list of plain objects itself, the build reads `[MaxItems]`, editor attributes, `[Stega]`, `[RenamedFrom]`, `[Retired]`, and localization attributes, and ignores other attributes without a diagnostic. Fields inside the items are checked exactly as fields inside a single plain object.

### Rich-text links

An internal rich-text link stores its target in `ref`, with optional `anchor` and `query` strings. Neither may contain `#`, whitespace, control characters, `(`, `)`, `<`, or `>`. A leading `#` on `anchor` or `?` on `query` is stripped, and empty values are omitted rather than stored as `null`. A write with a disallowed character fails with `fieldInvalid` at the attribute. On reads, the host adds `url` beside `ref` with the target's current URL plus the link's query and anchor (or `null` if the target has no URL). `ref.sys.url` remains the target's bare URL, and `url` is ignored on writes.

Older hosts do not return `url` and reject links with `anchor` or `query`, so upgrade the host before writing them. Renderers prefer `url` when present and fall back to `ref.sys.url`. External links keep their query and anchor in `href`.

A link has an optional boolean `newTab` attribute. Setting `newTab: true` renders `target="_blank" rel="noopener"`; omitting it or passing `false` means the same, and stored links omit `newTab: false`. Links do not accept arbitrary `target` or `rel` attributes. Because Markdown has no syntax for `newTab`, `toMarkdown` omits it and adds it to `warnings` when requested.

## Type attributes

Content types are classes or records with a public or internal parameterless constructor (`ARN0016`). Each carries exactly one of `[Page]`, `[Entry]`, `[Component]`, or `[Asset]` and implements the matching interface (`ARN0011`).

| Attribute | On | Behavior |
| --- | --- | --- |
| `[Page("key", Plural = …)]` | A type implementing `IPage<Self>` | Declares a routable content type. `Plural` sets its GraphQL listing field name (`people` for `person`); defaults to an English plural of the key. |
| `[Entry("key", Plural = …)]` | A type implementing `IEntry`, not `IPage` or an asset interface | Declares a content type without a route. Implement `ITerm<Self>` instead of `IEntry` for a taxonomy term with a built-in `parent` reference. |
| `[Component("key", Standalone = …, Plural = …)]` | A type implementing `IComponent`, not `IEntry` | Declares a component type. Setting `Standalone = true` allows it to exist as a shared entry as well. |
| `[Asset("key", Plural = …)]` | A type implementing exactly one of `IImage`, `IVideo`, `IAudio`, or `IFile` | Declares an asset type whose content is a file. It has one `AssetBlob` field named `Blob`, conventionally `[Invariant] public AssetBlob? Blob { get; init; }`. The built-in `Image`, `Video`, `Audio`, and `File` types cover common cases. |
| `[Singleton]`, `[Singleton(Key = "…")]` | Entry and page types | Allows one entry per site; without `Key`, it cannot be deleted. With `Key`, allows one entry per site and key value, and deleting frees the key for a new entry. The key field must be a required, invariant text field (`ARN0026`), and its validation rules run on create rather than publish. |
| `[Localized]` | Entry, page, asset, and standalone component types | Marks the type's fields as localized unless overridden with `[Invariant]`. Not allowed on embedded component types (`ARN0021`). |
| `[Display("Name", Description = …)]` | Content, component, and asset types | Sets the label and help text in the admin. `Group`, `Order`, and `Placeholder` belong on fields (`ARN0030`). |
| `[ChildTypes<T1, …>]` | Tree pages | Restricts child page types (up to 4 per attribute; repeatable). A marker interface expands to every implementing page type. Without tree rules, any page type can be a child. |
| `[ParentTypes<T1, …>]` | Tree pages | Restricts parent page types (up to 4 per attribute; repeatable), using the same expansion rules as `[ChildTypes]`. |
| `[LeafPage]` | Pages | Disallows child pages. Cannot be combined with `[ChildTypes<…>]` (`ARN0010`). |
| `[AllowedIn<TSite, …>]` | Entry, page, and asset types | Restricts which sites can contain entries of this type. Without it, all sites are allowed. |
| `[Visibility("group", …)]` | Entry, page, and asset types | Sets the least restricted visibility entries of this type can have: `Visibility.SignedIn` or declared visibility groups. Individual entries can narrow visibility, never widen it. Not allowed on component types (`ARN0036`). |
| `[WriteMode]` | Entry and page types | Edits entries in write mode in the admin, laying fields out in order as one document with grouped fields shown as chips under the title. Does not change storage, APIs, or plans. Requires a text, rich-text, or component-list field outside any group (`ARN0039`). See [Turn on write mode](/docs/how-to/write-mode). |
| `StartingContent<T>` (static property, like `Route`) | Entry, page, asset, and standalone component types | Declares initial field values for new entries created with `entries.create`, recorded in the manifest as `types[].startingContent`. Invalid declarations fail the build with `ARN0042`. See [Starting content](/docs/ref/field-types#starting-content). |
| `[RenamedFrom("oldKey")]` | Content, component, and asset types | Records the type's previous key for migrations. See [Schema migrations](/docs/topics/schema-migrations). |
| `[Retired]` | Content, component, and asset types | Marks the type as retired. Existing data stays read-only and deprecated until the type is removed. The build warns if a route pattern [still needs the type](/docs/topics/schema-migrations/edge-cases#retired-fields-that-are-still-needed) (`ARN0040`). |

Tree rules reference tree pages only, and only pages with a tree route accept them (`ARN0005`, `ARN0010`). See [Pages and routes](/docs/topics/routes).

### Starting content

Starting content is one set of initial field values for new entries of a type. Declare it on an entry, page, asset, or standalone component type as a static `StartingContent<T>` property (like `Route`) initialized with `StartingContent.For<T>()`. Each type has at most one starting set rather than a menu of templates. `StartingContent<T>` lives in `Aronia.Abstractions`. The source generator records it in the manifest as `types[].startingContent`, in `entries.create` wire format.

```csharp
[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    public static StartingContent<Article> StartingContent { get; } = StartingContent.For<Article>()
        .Set(a => a.Summary, "What this story is about, in a sentence or two.")
        .Markdown(a => a.Body, """
            ## Overview
            Start with what the reader will learn.
            """)
        .Set(a => a.Sections, [new Hero { Headline = "A banner" }]);

    [Title] public required string Heading { get; init; }
    public string? Summary { get; init; }
    public RichText Body { get; init; } = RichText.Empty;
    public Components<ISection> Sections { get; init; } = [];
}
```

`.Set(field, value)` and `.Markdown(field, markdown)` are statically typed, so unknown fields and incompatible value types fail C# compilation. The source generator reads the builder chain from syntax through the semantic model, so no model code runs at build time. A partial type can declare its fields and `StartingContent` in separate files.

Accepted expressions:

- `.Set` accepts constants, decimals, collection expressions without spread elements, and nested `new T { … }` (or `new() { … }`) initializers for components and plain objects.
- Each selector must name a direct property on the lambda parameter (`a => a.Summary`), and each value must convert implicitly to the field's type.
- Use `.Markdown(…)` for rich text at the type level and `StartingMarkdown.From("…")` inside a component or plain object initializer (for both `RichText` and `RichText<T>`).
- `.Markdown` (and `StartingMarkdown.From`) emits `{ "$markdown": "…" }`, which the core converts on create.

#### When it applies

`entries.create` applies starting content across every surface, filling only top-level fields omitted from its `fields` input. Passing `null`, `""`, `[]`, or an empty rich-text document counts as providing a value, so that field stays as sent. The normal write path validates and normalizes the result, meaning `entry.fields`, `draft.changedFields`, `changes`, and dry runs all reflect the filled values. Starting content can satisfy a `required` field, while `required` fields without starting content still need values before publishing.

Starting content is not a field default. A property initializer (`fields[].default` in the manifest) defines what an empty value is everywhere: old versions, replaced parts, new locales, and added fields in schema plans. Starting content runs only at creation time, and if a top-level field is present in the create input, that value replaces the starting value completely without merging inside components or plain objects.

#### Permissions, locales, and keys

Starting content fills only fields the caller is permitted to write, checking permissions only for the fields and nested fields the starting value actually uses. An unused component type with a restricted field does not block the rest of the starting value. If the caller lacks permission for a field, starting content skips it rather than granting a value or failing creation (though passing that field explicitly in the input is still refused). Fields renamed by the applied model on an older host are skipped the same way.

Localized starting values go into the variant for the entry's creation locale, and invariant values go into the invariant part. Adding a locale later (`entries.addLocale`) does not apply starting content, because a new locale starts as a translation; per-locale starting content is not supported.

Any component keys written inside a starting component list, plain-object list, or rich-text component node (including Markdown directives) are stripped. Each new entry receives freshly generated keys so keys are never shared across entries.

#### What never applies it

Existing entries never change when you add or edit starting content. Plan creates and upserts, environment sync, restores, duplicates, component extraction, and schema plans never apply starting content either. A seed or import that omits a field leaves it empty, keeping repeated plan runs idempotent and exported entries identical across environments. Updating starting content changes the manifest hash without creating a schema plan step.

#### Validation

The build reports `ARN0042` if any of the following occur:

- The `StartingContent` member is not a `StartingContent<T>` property on the declaring type initialized with `StartingContent.For<T>()`, uses methods other than `.Set` and `.Markdown`, or is placed on a non-standalone component or plain object.
- A selector is not a direct member on the lambda parameter (nested or static selectors), a collection contains a spread element, or a value does not convert implicitly to the field's type.
- A value is non-constant (method call, `DateTime.Now`, variable) or is a reference.
- The chain targets a computed, `[Retired]`, unknown, duplicate, or `[Unique]` field, a page's `slug`, or a singleton's `Key`.
- A value has the wrong kind, is a `char`, overflows an integer range, or violates `[MaxLength]`, `[MinLength]`, `[Range]`, `[Pattern]`, `[Format]`, or `[MaxItems]`.
- A component type is disallowed, nesting exceeds 16 levels, or Markdown exceeds 200,000 characters.

At startup, the host validates its own compiled model's `startingContent` once (including Markdown nodes, marks, internal links, and the configured rich-text node limit) and throws `InvalidManifestException` on error. It never runs this check against stored or applied manifests, so older hosts continue running even if the database holds starting content they do not support.

### Model and site attributes

| Attribute | On | Behavior |
| --- | --- | --- |
| `[Site("id", "en", …, UrlStrategy = …, FallbackRouting = …, FieldFallback = …)]` | A top-level partial class implementing `ISite` | Declares a site and its locales, with the first locale as the default (`ARN0017`). The site ID never changes. Hostnames and preview addresses come from [configuration](/docs/ref/configuration). See [Sites](/docs/topics/sites). |
| `[Display("Name")]` | A site class | Sets the site label shown in the admin site switcher and **System → Sites**. Supports only `Name` (`ARN0030`). Translate it in `Labels.{language}.resx` under `site:{id}`. When omitted, the admin falls back to the site's origin host or ID. |
| `[Fallback("nb-NO", "nb", "en")]` | A site class | Declares a locale's fallback chain. Without it, locales fall back to the site's default locale. |
| `[ImagePreset("name", Width = …, Height = …, Fit = …, Formats = […])]` | The `IContentModel` class | Defines a named image preset requested in `select` as `hero:card`. See [Media and image transforms](/docs/topics/media). |
| `[ContentModel(Include = typeof(T), Except = [typeof(C)])]` | The `IContentModel` class | Names package assemblies and types to bring into the model, and package component types to leave out. See [Content types from packages](/docs/topics/content-model#content-types-from-packages). |
| `[AllowedIn(typeof(T), typeof(Site)…)]` | The `IContentModel` class | Limits a package entry type `T` to the named sites. Invalid uses are `ARN0048`. |
| `[assembly: VisibilityGroup("members", Label = …, Description = …, RenamedFrom = […])]` | The model assembly | Declares a visibility group for `[Visibility]` and read tokens. Names must be 1 to 64 ASCII characters, starting with a lowercase letter followed by ASCII letters, digits, or hyphens. `public`, `signedIn`, and `nobody` are reserved (`ARN0036`). |
| `[assembly: ContentPackage("prefix")]` | A package assembly | Marks the assembly as a package of entry and component types. Its type keys start with the prefix or the prefix followed by an uppercase letter. The package writes no manifest and gets no `ARN0018`; set `<AroniaContentPackage>true</AroniaContentPackage>` in its project to pack its `Labels.*.resx` files. |
| `[EnumKey("csharp")]` | An enum member | Overrides the stored member key when camelCase is not wanted. |
| `[RenamedFrom("oldKey")]`, `[Display("Name")]` | An enum member | Records the member's previous key, and sets its label (`Name` only; `ARN0030`). |

## Field attributes

"Build" means the source generator reports misuse as a compile error. "Publish" means the rule is validated on publish: draft writes return a warning, and publishing is refused.

| Attribute | Applies to | Enforced | Misuse |
| --- | --- | --- | --- |
| `required` (C# keyword) | Any field | Publish | — |
| `[Title]` | One text field per type | Sets the entry title (`sys.title`, pickers, search with weight A, sorting by `title`) | `ARN0014` |
| `[MaxLength(n)]`, `[MinLength(n)]` | Text, and lists of text (each item) | Publish, counted in text elements | `ARN0013` |
| `[Pattern("regex")]` | Text, and lists of text (each item) | Publish; `$` matches only at the end of the text, with a 250 ms timeout (retried once at 1 s). See [Pattern matching](/docs/ref/field-types#pattern-matching). | `ARN0013`, including invalid expressions |
| `[Range(min, max)]` | Numbers, decimals, and lists of them (each item), inclusive | Publish | `ARN0013` |
| `[MaxItems(n)]` | `Refs<T>`, `Components<T>`, primitive lists, and plain-object lists | Publish | `ARN0013` |
| `[Format(TextFormats.Email)]` (`Url`, `Color`) | Text, and lists of text | Publish; selects the matching admin input | `ARN0030` |
| `[Unique]` | Text, number, date, decimal, enum, and slug fields directly on an entry type | Publish, checked per site, type, and locale among live entries under the publish lock | `ARN0013` |
| `[RichText(Allow = RichTextFeatures.…)]` | Rich text | Every write: nodes and marks outside the set are refused | `ARN0013` |
| `[AllowComponents<T1, …>]` | `Component<T>`, `Components<T>`, rich text | Every write: explicit set of up to 6 component types assignable to the field's type, whether that type is an interface or a concrete component type | `ARN0006` |
| `[Localized]` | Fields of entry, page, asset, and standalone component types | Storage: one value per locale | `ARN0021` |
| `[Invariant]` | Fields of a localized type, or fields of a component or plain object used as an item of a [matched list](/docs/topics/content-model#matched-lists) | Storage: one value shared across all locales, or one value shared by every language of a matched list for an item field | `ARN0021`; `ARN0047` (warning) when an item field is outside any matched list |
| `[Matched]` | A localized `Components<T>` field of a page, entry, asset, or standalone component | Matched list: the same item keys in the same order in every language, carrying item and `[Invariant]` field changes into the other languages' drafts | `ARN0046` |
| `[RequiresTargetLanguage]` | `Ref<T>`, `Refs<T>` | Publish: each target needs a variant in every language the entry is published in (`targetLanguageMissing`) | `ARN0053` |
| `[Filterable]` | Text, number, boolean, date, time, instant, slug, decimal, enum, `Ref<T>`, `Refs<T>`, asset, and list fields directly on an entry type | [Schema plan](/docs/topics/schema-migrations) creates an index; [queries](/docs/ref/query-api) can filter on it. Text and slug values hold at most 2,048 bytes (UTF-8); publishing refuses longer values (`fieldInvalid`). List items may be longer. | `ARN0007` |
| `[Sortable]` | Text, number, boolean, date, time, instant, slug, decimal, and enum fields directly on an entry type | Schema plan creates an index; queries can sort on it (except decimals). Text sorts by the language's alphabet (see [Sorting text](/docs/ref/field-types#sorting-text)); a `[Sortable]` text field is indexed by its stored key, so it may exceed 2,048 bytes unless also `[Filterable]`. | `ARN0007` |
| `[Searchable(SearchWeight.B)]` | Text, slug, rich-text, and reference fields (`Ref<T>`, `Refs<T>`) on an entry type or inside its embedded components and plain objects (at any depth, including components in rich text, where the outer rich text stops at embedded components; a shared component is not followed) | Added to the entry's [full-text search](/docs/topics/search) document with weight A to D (default B), up to 100,000 characters of nested text per entry. On a reference it indexes the published title of the target (one level only), refused for assets. See [Search indexing](/docs/ref/field-types#search-indexing). | `ARN0007` for other kinds, including assets |
| `[Computed]` | Public get-only property of an entry, page, or asset type: text, number, `bool`, `decimal`, date, time, instant, enum, `Slug`, or a list of those or of `GeoPoint` (a single `GeoPoint` is refused) | Computed from fields on publish, stored with the entry, and returned as a public field. Source visibility, personal-data, and permission rules do not follow it. See [Computed properties](/docs/ref/field-types#computed-properties). | `ARN0025` |
| `[RenamedFrom("oldKey")]` | Any field | Schema plan: renames the field and keeps the old key as a deprecated alias | — |
| `[Retired]` | Any field | Schema plan: keeps the field readable and makes it read-only until removed | — |
| `[Visibility("group", …)]` | Nullable fields and lists directly on an entry type (except the title and route fields) | Query API reads: omitted for unpermitted readers and excluded from search indexing. `Visibility.Nobody` restricts the field to authoring only. A computed property with a visibility must be `partial`, and nullable or a list (`ARN0025`, `ARN0036`). | `ARN0036` |
| `[RequiresPermission<T>]` | Any field | Every write: modifying the field requires permission `T` (an `IPermission` type). If a caller lacks the permission and omits a nested protected field from an object, the field keeps its existing value. See [Permissions](/docs/ref/permissions). | — |
| `[PersonalData(Placeholder = …)]` | Fields directly on an entry type | `aronia sync pull --scrub` replaces the values; see [Environment sync](/docs/topics/sync). The values are also never sent to the [embedding provider](/docs/how-to/semantic-search). | `ARN0028`, `ARN0029` |
| `[Display("Label", Description = …, Group = …, Order = …, Placeholder = …)]` | Any field, and a computed property (without `Placeholder`) | Admin only: sets label, help text, form section (chip in write mode), order, and empty-field placeholder. Translate texts in `Labels.{language}.resx` (placeholders use `{type}.{field}:placeholder`; a computed value uses `{type}.{computed}` and `{type}.{computed}:description`). `Placeholder` also supplies preview field hints when a preview read asks for them and the template renders them ([Placeholders in empty fields](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page)). | `ARN0030`, `ARN0031`, `ARN0032` |
| `[MultiLine]` | Text | Admin only: renders a textarea | `ARN0030` |
| `[Editor("extension/editor")]` | Text, slug, number, decimal, `bool`, date, time, instant, enum, lists of simple values, `GeoPoint`, JSON, `Link`, and plain objects that hold only those. Not with `[MultiLine]`. | Admin only: uses an [extension's editor](/docs/how-to/field-editor), or the built-in one where the admin can't | `ARN0030` |
| `[Hidden]` | Any field, and a computed property | Admin only: hidden from the UI, still read and written via the API (every API still returns a computed value) | — |
| `[ReadOnly]` | Any field | Admin only: shown read-only in the UI, still writable via the API | `ARN0030` on a computed property |
| `[Stega(false)]` | Text, rich text, and lists of text | Preview only: omits stega markers from values compared or computed by the front end | `ARN0033` |

> **Warning: Alias Aronia's attributes when both namespaces are imported**
>
> `[Display]`, `[MaxLength]`, `[Range]`, and `[ReadOnly]` share names with attributes in `System.ComponentModel` and `System.ComponentModel.DataAnnotations`. The generator reads only Aronia's attributes. In a file importing both namespaces, alias Aronia's attribute (`using DisplayAttribute = Aronia.DisplayAttribute;`).

### Pattern matching

Unlike standard .NET, `$` in `[Pattern("regex")]` matches only at the end of the text, not before a trailing newline. In multiline mode (`(?m)` or `(?m:...)` for a single group), `$` matches line ends. When a value ends with a newline, patterns containing `$` are tested both as-is and with an extra newline appended, but only if the first test succeeds, so `$` matches only at the end of the text. Use `\z` to match strictly at the end of the string.

Matching is limited to 250 ms per value and retried once with a 1 s limit (values checked together against the same pattern share that budget). Values hitting both limits are rejected as taking too long. Text exceeding `[MaxLength]` is skipped before matching, so pair `[MaxLength]` with any potentially slow pattern.

### Search indexing

`[Searchable]` adds a field to the entry's [full-text search](/docs/topics/search) document with weight A to D (default B), collecting at most 100,000 characters of nested text per entry in document order.

On a `Ref<T>` or `Refs<T>`, `[Searchable]` indexes the target's published title, in the reader's locale by its fallback chain, one level only. Self-references are skipped, shared components are not followed, and `Asset<T>` or a reference to an asset interface is refused at build. Each entry keeps at most 1,000 referenced titles and 10,000 characters of them, in document order. Titles go into the full-text index and word list only: never into `Parts`, snippets, or embedding text.

A field with a visibility rule stays out of the index, as do nested fields inside a component or plain object that require an edit permission, and everything below such a field. An entry's own searchable field that requires an edit permission is indexed. A referenced title is indexed only when the referrer's effective visibility implies the target's, so a restricted target is left out for every reader. Personal data is indexed too; only a snippet read as an actor that withholds personal data leaves it out.

### Computed properties

A `[Computed]` property is not validated as input or localized, and is never rich text or a component field. It is computed from fields on publish, stored with the entry, and returned as a public field. If its getter throws, publishing is refused (`fieldInvalid`), and validation reports the same problem. The message names the fields whose getters threw. A required value missing inside a retired field reads as `null` in the getter, or as the default of a value type.

A [schema plan](/docs/topics/schema-migrations) that builds published documents again runs the getters too. If they can't compute some entries, the plan is refused once and nothing is applied. The refusal names the fields and counts the entries for every failing type, and lists up to five entry IDs (and the first exception) for the first five types only. Correct and publish those entries on a host with the model that is applied now, or make the getter handle the value.

The visibility, personal-data, and permission rules of the source fields do not follow a computed value. Give it its own `[Visibility]`, `[PersonalData]`, or `[RequiresPermission]` if it needs one. With `[Visibility]`, declare the property `partial` (see [Members-only content](/docs/topics/visibility)). The build warns (`ARN0041`) when a computed property reads a field with a visibility or personal-data rule and has none of its own.

Put validation and localization rules on the source fields. `[Searchable]`, `[Filterable]`, `[Sortable]`, `[Retired]`, `[RenamedFrom]`, `[MaxLength]`, `[MinLength]`, `[MaxItems]`, `[Range]`, `[Pattern]`, `[Unique]`, `[Localized]`, `[Invariant]`, `[RichText]`, and `[AllowComponents<…>]` are refused on computed properties (`ARN0025`).

A computed property takes `[Display]` with `Name`, `Description`, `Group`, and `Order`, and `[Hidden]`. Its label and description are translated like a field's, under `{type}.{computed}` and `{type}.{computed}:description`. `[Hidden]` hides the value in the admin only: every API still returns it. `Placeholder`, `[ReadOnly]`, `[MultiLine]`, `[Format]`, and `[Editor]` are refused with `ARN0030`, because the value is shown in the form as a calculated value and never typed. Changing only this display metadata plans no document reprojection.

## Sorting text

`title` and `[Sortable]` text fields sort by the language's alphabet of each document's own locale, the same on PostgreSQL and SQLite. Norwegian Bokmål, Nynorsk, Danish, Swedish and Finnish have rules of their own; German, English and other locales use the general order. Numbers in text sort by value, and `aa` sorts as `å` in Norwegian and Danish. Missing, null, and empty text sort last ascending and first descending. `where` still compares stored values as before, so a range filter and a sort can disagree (for example, on `Å`).

A text field that is only `[Sortable]` is indexed by its stored language key and may be longer than 2,048 bytes. A text or slug with a value index (`[Filterable]`, or a `[Sortable]` slug) is limited to 2,048 bytes (UTF-8); longer values are refused on publish.

## Validation rules

Attributes on your C# records define the validation rules, and the domain core enforces them identically across the admin UI, Authoring API, CLI, and MCP:

| In C# | Behavior |
| --- | --- |
| `required` | Required to publish; drafts can remain incomplete. On a shared entry, a required reference must target a shared entry (see [Sites](/docs/topics/sites#site-entries-and-shared-entries)). |
| `string?`, `Ref<T>?` | Optional. |
| `[MinLength]`, `[MaxLength]`, `[Range]`, `[Pattern]`, `[MaxItems]`, `[Format]` | Enforced at publish time (warnings only in drafts). `[Format]` accepts `TextFormats.Email`, `Url`, or `Color`. |
| `[Unique]` | Enforces uniqueness across live entries of the same type, site, and locale at publish time. |
| `[Filterable]`, `[Sortable]` | Creates expression indexes and enables filtering and sorting by the field in the [Query API](/docs/ref/query-api). Value-indexed text and slug values (`[Filterable]`, or `[Sortable]` on slug and non-text fields) hold at most 2,048 bytes (UTF-8); `[Sortable]`\-only text fields are sorted by their language sort key instead. See [Sorting text](/docs/ref/field-types#sorting-text) for language-aware sorting. |
| `[Searchable(SearchWeight)]` | Indexes text, slug, rich-text, or reference (`Ref<T>`, `Refs<T>`) fields anywhere on an entry type or in its embedded components and plain objects (including components in rich text) for [full-text and vector search](/docs/topics/search) (`[Title]` is always weight `A`). References index the target's published title. Vector search is the opt-in `AddVectorSearch()` package (Postgres with pgvector), not core. |
| `[Computed]` | A read-only get-only property evaluated at publish time and stored with the entry. It does not inherit the visibility of its inputs, but can have [rules of its own](/docs/topics/visibility). |
| `[RichText(Allow = …)]` | Restricts allowed rich-text nodes and marks (e.g. `RichTextFeatures.Basic`). |
| `[AllowComponents<…>]`, `[AllowedIn<…>]` | Declares an explicit union of component types without a shared interface, or restricts an entry type to specific sites. |
| `[RequiresPermission<T>]` | Restricts editing a field to roles holding the `IPermission` type `T` (see [Identity, access, and security](/docs/topics/security)). |
| `[PersonalData(Placeholder = …)]` | Marks PII fields scrubbed during [`dotnet aronia sync pull --scrub`](/docs/topics/sync) and never sent to the embedding provider. |
| `StartingContent<T>` (static property) | Values a new entry of this type starts with, applied by `entries.create` to fields its input leaves out; see [Starting content](/docs/ref/field-types#starting-content). Invalid content is `ARN0042`. |
| `[RenamedFrom]`, `[Retired]` | Enables zero-downtime expand/contract [schema migrations](/docs/topics/schema-migrations). |
| `[RequiresTargetLanguage]` | A `Ref<T>` or `Refs<T>` field whose targets must have a variant in every language the entry is published in (`targetLanguageMissing`; `ARN0053` on any other field). See [References](/docs/topics/content-model#references). |
| `[Display]`, `[MultiLine]`, `[Editor]`, `[ReadOnly]`, `[Hidden]`, `[Stega(false)]` | Controls [admin](/docs/editor-guide) labels, form groups/order, inputs, and click-to-edit stega marking without affecting storage (`Labels.{lang}.resx` translates labels). A computed property takes `[Display]` (without `Placeholder`) and `[Hidden]` too. |

## Diagnostics

Model diagnostics come from the source generator in `Aronia.Abstractions` and run when the model project builds.

| ID | Severity | Meaning |
| --- | --- | --- |
| `ARN0001` | Error | Unsupported property type, nullable list, or list with nullable items. |
| `ARN0002` | Error | Two content types or two sites share a key. |
| `ARN0005` | Error | A tree rule (`[ChildTypes<…>]`, `[ParentTypes<…>]`, `[LeafPage]`) is on a non-page type or names a non-tree page. |
| `ARN0006` | Error | A component field allows no component types: no component type implements its interface, or `[AllowComponents<…>]` names a type that is not a component assignable to the field's type. |
| `ARN0007` | Error | `[Filterable]` or `[Sortable]` is on a field whose kind has no index (or inside a component or plain object), or `[Searchable]` is on a field that can't hold text or a reference. Searchable fields are text, slug, rich-text, `Ref<T>` and `Refs<T>`; asset references are refused because an asset's title is often its file name. |
| `ARN0008` | Error | Invalid key (type, field, enum member, or `Plural`): must start with a lowercase letter and contain only letters and digits. |
| `ARN0009` | Error | Unsupported page route pattern. See [Pages and routes](/docs/topics/routes). |
| `ARN0010` | Error | `[LeafPage]` also declares `[ChildTypes<…>]`, or a non-tree page declares tree rules. |
| `ARN0011` | Error | Type does not implement its attribute's interface, has more than one of `[Page]`, `[Entry]`, `[Component]`, and `[Asset]`, implements `ITerm<T>` without `[Entry]`, or declares `AssetBlob` incorrectly. |
| `ARN0012` | Error | Optional field has no recordable default: mark it `required`, make it nullable, give it a constant initializer, add `[Default(…)]` if its getter returns only `base.X`, or write `= []` as an auto-property for a list of plain objects, `Refs<T>`, or `Components<T>`. |
| `ARN0013` | Error | Constraint does not apply to the field's kind, `[Unique]` is inside a component or plain object, or `[Pattern]` has an invalid regular expression. |
| `ARN0014` | Error | `[Title]` is on a non-text field, on more than one field, or on a property that is not a field (computed or get-only). |
| `ARN0015` | Error | Field uses a reserved key: `slug` on a page, `id` on an entry type or standalone component, or `parent` on a term type. |
| `ARN0016` | Error | Content type lacks an accessible parameterless constructor, or is abstract, static, or generic. |
| `ARN0017` | Error | Invalid site declaration (ID, locales, URL strategy, or fallbacks), or the class is not a top-level partial `ISite`. |
| `ARN0018` | Warning | The assembly declares content types without a content model class, so no manifest is written. |
| `ARN0019` | Error | The assembly declares more than one content model class. |
| `ARN0020` | Error | Reference target is a component type, or no type in the model matches or implements it. |
| `ARN0021` | Error | Invalid `[Localized]` or `[Invariant]`: placed on an embedded component type or its fields, on a plain object's fields, or both on one field. |
| `ARN0022` | Error | Plain object type contains itself, cannot be constructed, or shares its name with another plain object. |
| `ARN0023` | Warning | A field uses `JsonElement`. |
| `ARN0024` | Error | Enum cannot be used as a field: uses `[Flags]`, has no members, assigns two members the same value, or shares its name with another enum in the model. |
| `ARN0025` | Error | `[Computed]` property is not public and get-only, has `[Visibility]` without being `partial` with a `Compute…` method, is not on an entry type, is not a primitive or primitive list, collides with a field key, or carries a disallowed attribute (see [Computed properties](/docs/ref/field-types#computed-properties)); put rules on the source fields. |
| `ARN0026` | Error | `[Singleton]` is on a non-entry/non-page type, or its `Key` does not name a required, invariant text field. |
| `ARN0027` | Error | Generated name collision: two interfaces share a C# name, a derived GraphQL name collides with another type or field, or an enum member is stored as `true`, `false` or `null`, or a page, entry or asset type is keyed one of them, which GraphQL takes for no enum value. See [GraphQL](/docs/ref/graphql). |
| `ARN0028` | Error | `[PersonalData]` is on a field inside a component or plain object. |
| `ARN0029` | Error | Scrubbing cannot assign a `[PersonalData]` field a publishable value. |
| `ARN0030` | Error | An editor attribute (`[Display]`, `[MultiLine]`, `[Format]`, `[Editor]`, `[Hidden]`, `[ReadOnly]`) does not apply in its location, an `[Editor]` key is malformed, or a `[Display]` text is empty. On a site class, `[Display]` accepts only `Name`; on a computed property, only `[Display]` without `Placeholder` and `[Hidden]` apply. |
| `ARN0031` | Error | Invalid `Labels.{language}.resx` file: unknown key, duplicate key, empty text, entry without a name or string value, two files for one language, non-language-code filename, or invalid `.resx` XML. |
| `ARN0032` | Warning | A labels file does not translate every `[Display]` text of your own types; the default text is used instead. Aronia's built-in types are left out. |
| `ARN0033` | Error | `[Stega]` is placed on a field that is never marked. |
| `ARN0036` | Error | Invalid `[Visibility]` or `[assembly: VisibilityGroup]`: undeclared group, `public`, combining `signedIn` or `nobody` with other names, placement on a component, nested field, non-nullable field, title, or route field, duplicate group declaration, or renaming from a group that is still declared. |
| `ARN0037` | Info | A page, entry, or standalone component type has no `[Title]` field. Built-in types, singletons, assets, and embedded components are not reported. |
| `ARN0039` | Error | `[WriteMode]` cannot be placed on a component, asset, or plain object type, or on a type whose text, rich-text, and component-list fields are all grouped, hidden, or retired. |
| `ARN0040` | Warning | New content depends on a `[Retired]` field nobody can set (route pattern field on the page or referenced entry, collection mount reference, or singleton `Key`) or retired type nobody can create (mount settings type, or every target type of a mount or route-segment reference). See [Retired fields that are still needed](/docs/topics/schema-migrations#retired-fields-that-are-still-needed). |
| `ARN0041` | Warning | A `[Computed]` property reads a field with `[Visibility]` or `[PersonalData]` and doesn't have that attribute itself. Only direct reads in the getter are checked. If the value is meant for everyone, suppress it with `#pragma warning disable ARN0041`. |
| `ARN0042` | Error | Invalid `StartingContent<T>` declaration: unsupported expression or selector, disallowed or duplicate field, constraint violation, disallowed component type, nesting over 16 levels, Markdown over 200,000 characters, or placement on a non-standalone component or plain object. See [Starting content](/docs/ref/field-types#starting-content). |
| `ARN0043` | Error | `[ContentModel]` has no `Include`, `Include` isn't a named type such as `typeof(T[])`, the included type or a containing type isn't public, its assembly has no `[assembly: ContentPackage]` attribute, or that package declares an invalid prefix. |
| `ARN0044` | Error | Invalid content package declaration: non-public type/member/constructor, disallowed type kind (page, generic, `IContentModel`, starting content, `[Visibility]` on computed, `[VisibilityGroup]`, `[Site]`, `[AllowedIn<T>]`), missing package prefix, invalid stored field or initializer, explicit/primary constructor on a checked type, non-property positional parameter, struct field, or a site redeclaring/hiding a package property or using an out-of-scope package type. |
| `ARN0045` | Error | Invalid `[Default]` on a field: wrong type, null/required/nullable field, `[Default]` or non-backing getter on a list of objects/`Refs<T>`/`Components<T>`, positional value mismatch, constant initializer or C# default mismatching `[Default]`, `base.X` getter mismatching base default, or custom getter missing `[Default]`. |
| `ARN0046` | Error | `[Matched]` doesn't apply: placed on a non-localized or non-`Components<T>` field, a non-localized type, or an embedded-only component/plain object. |
| `ARN0047` | Warning | `[Invariant]` on a component or plain object field has no effect because the type is never used in a matched list. Ignored inside content package builds and on package types. |
| `ARN0048` | Error | Invalid content package setting on `[ContentModel]` or `[AllowedIn]`: missing/invalid site or component type, non-public or non-package type, type from an unincluded package, referencing an excluded component type, leaving an interface field with zero component types, or non-generic `[AllowedIn]` placed off the model class. |
| `ARN0049` | Warning | A package with `Labels.*.resx` files does not set `<AroniaContentPackage>true</AroniaContentPackage>` in its project, so its labels are not packed. |
| `ARN0050` | Warning | A `new` field hides a base field's `[Visibility]`, `[RequiresPermission<…>]`, or `[PersonalData]` without repeating it. Repeat the attribute, or add `ARN0050` to `NoWarn` if intentional. |
| `ARN0051` | Error | A derived non-field declaration (get-only `override`, `new`, non-public, or `static new`) hides or overrides a base field. Fields must be public properties with a getter and an `init` or `set` accessor. |
| `ARN0052` | Warning | A site type's constructor (including base constructors and positional arguments) assigns a stored field to a value different from its manifest default, or via an accessor that mutates it. Move defaults to property initializers, or add `ARN0052` to `NoWarn` if intentional. |
| `ARN0053` | Error | `[RequiresTargetLanguage]` on a field that isn't a `Ref<T>` or `Refs<T>`. |
| `ARN0101` | Error | An operation has no handler. |
| `ARN0102` | Error | An operation has more than one handler. |
| `ARN0103` | Error | Two operations share a name. |
| `ARN0104` | Error | An `[Operation]` class does not implement `IOperation<TResult>`. |
| `ARN0105` | Error | An operation does not name its effect and scope. |
| `ARN0106` | Warning | An operation writes but asks for no permission. |

### Additional diagnostic details

- **`ARN0044` (content packages):** Also catches stored fields that are inherited from another assembly, redeclared, abstract, partial, or have accessor bodies; lists missing `= []` or values matching `[Default]`; and package errors/warnings propagating to the site (package warnings keep their severity).
- **`ARN0045` (`[Default]`):** Also catches null arrays, backing-field getters whose own or inherited `[Default]` disagrees with their initializer or C# default, and any positional list of plain objects, `Refs<T>`, or `Components<T>`.
- **`ARN0048` (package settings):** Covers both `[AllowedIn(typeof(T), typeof(Site)…)]` and `[ContentModel(Except = […])]` on the model class.
- **`ARN0052` (constructor assignments):** Does not warn on required fields (which have no manifest default) or assignments indistinguishable from a list or plain object's default.

The same generator reports `ARN0101`–`ARN0106` for hosts declaring custom operations; see [APIs](/docs/topics/apis).

Three additional diagnostics come from packages that read the model:

| ID | Severity | Package | Meaning |
| --- | --- | --- | --- |
| `ARN0034` | Warning | `Aronia.Razor` | No `PageTemplate<T>` renders a page type, or no `ComponentView<T>` renders a component type. `[assembly: WithoutView(typeof(T))]` suppresses this warning. |
| `ARN0035` | Error | `Aronia.Razor` | A path in `[Include]` on a template or component view names an unknown reference or goes deeper than three references. |
| `ARN0038` | Error | `Aronia.Abstractions` (`Aronia.Reading`) | `Site.Query<T>()` invalid field or operator: filtering a non-`[Filterable]` field; sorting a decimal or non-`[Sortable]` field; `CountByAsync` on a non-`[Filterable]` field or kind other than `ref`, `refs`, a list except a `GeoPoint` list, enum, or boolean (`asset` is not countable); or an unsupported operator. System names like `OrderBy("publishedAt")` and calls after `Select` are checked too. |

Source: https://getaronia.com/docs/ref/field-types
