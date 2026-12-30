# 04 Schema

Content types are C# code in the project's repository ([ADR 0001](../adr/0001-code-first-content-types.md)). A source
generator turns them into a registry, serializers, validators and typed field paths. The build emits a **schema
manifest** that is committed, so every change to the model shows up as a reviewable diff. The database records which
manifest it has applied. It never stores the model itself.

**No string references between model elements.** The only strings in a model are its own persistent keys: a type's
key (`[Page("article")]`) and rename hints (`[RenamedFrom("oldName")]`). Those must survive refactoring, so they
can't be symbol names. Everything that points at another type, field, permission or route segment is a C# symbol,
so renaming in the IDE updates it and the compiler checks it.

## Defining content types

```csharp
namespace Example.Model;

[Page("article"), Localized]                     // fields are localized unless marked [Invariant]
public sealed partial record Article : IPage<Article>
{
    // A collection: mounted under the page site settings point to, not placed in the tree
    public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>()
        .MountedAt<SiteSettings>(s => s.NewsPage)
        .Segment(a => a.PublishedOn, "yyyy")
        .Slug();

    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(300), Searchable(SearchWeight.B)]
    public string? Summary { get; init; }

    public RichText Body { get; init; } = RichText.Empty;

    public Asset<Image>? Hero { get; init; }

    [Invariant, Filterable, Sortable]
    public required DateOnly PublishedOn { get; init; }

    [Invariant] public Ref<Author>? Author { get; init; }

    [Invariant, Filterable] public Refs<Tag> Tags { get; init; } = [];

    [Invariant, MaxItems(5)] public Refs<Article> Related { get; init; } = [];

    public Components<ISection> Sections { get; init; } = [];

    [AllowComponents<CallToAction, Quote>]       // an explicit union when the types share no interface
    public Components<IComponent> Sidebar { get; init; } = [];

    [RequiresPermission<SeoPermission>]
    public SeoMeta Seo { get; init; } = new();

    [Computed]                                   // computed at publish time, returned and typed
    public int ReadingMinutes => Body.WordCount() / 220;
}

[Page("newsPage")]
[ChildTypes<LandingPage>]                        // tree children; articles are a mounted collection instead
public sealed partial record NewsPage : IPage<NewsPage>   // default route: RoutePattern.For<T>().Parent().Slug()
{
    [Title] public required string Heading { get; init; }
}

[Entry("author")]
public sealed partial record Author : IEntry
{
    [Title] public required string Name { get; init; }
    [Localized] public string? Bio { get; init; }
    public Asset<Image>? Portrait { get; init; }
}

[Entry("tag")]                                   // a taxonomy is just an entry type implementing ITerm
public sealed partial record Tag : ITerm<Tag>    // ITerm<T> adds an optional parent term (hierarchical taxonomies)
{
    [Title, Localized] public required string Label { get; init; }
}

public interface ISection : IComponent;

[Component("hero", Standalone = true)]           // may be embedded, or exist as a shared entry
public sealed partial record Hero : ISection
{
    public required string Headline { get; init; }
    public Link? CallToAction { get; init; }
    public Asset<Image>? Background { get; init; }
}

[Component("faq")]
public sealed partial record Faq : ISection
{
    public Components<FaqItem> Items { get; init; } = [];
}

[Component("faqItem")]
public sealed partial record FaqItem : IComponent
{
    public required string Question { get; init; }
    public required RichText Answer { get; init; }
}

public sealed partial record SeoMeta            // a plain object: embedded, not polymorphic, no own type name
{
    [MaxLength(60)] public string? Title { get; init; }
    [MaxLength(160)] public string? Description { get; init; }
    public bool NoIndex { get; init; }
}

[Entry("siteSettings"), Singleton]
public sealed partial record SiteSettings : IEntry
{
    public Ref<IPage>? NotFoundPage { get; init; }            // IPage is the non-generic base of IPage<T>
    public required Ref<NewsPage> NewsPage { get; init; }     // where articles are mounted
}

public sealed class SeoPermission : IPermission;  // permissions are types, not strings
```

### Rules the generator derives from the code

- **Nullability is optionality.**
  - `string` with `required` is a required field.
  - `string?` is optional.
  - A non-nullable property with an initializer is optional and has that default.

  The generated TypeScript follows this exactly, so published types aren't optional everywhere. A wire schema that declares nothing as
  required gives generated types that are optional everywhere.
- **The attribute and interface decide the kind:**

  | Declaration | Kind |
  |---|---|
  | `[Page("…")]` on an `IPage<T>` (which extends the non-generic `IPage`) | Routable. Its static `Route` decides its URL ([route patterns](03-content-model.md#route-patterns)). The default is a tree page under its parent. |
  | `[Entry("…")]` on an `IEntry` | Not routable. Every page is also an entry. `[Entry]` declares one that isn't a page. |
  | `[Component("…")]` on an `IComponent` | A component type. `Standalone = true` lets it also exist as a shared entry. |
  | `[Asset("…")]` on `IImage`, `IVideo`, `IAudio` or `IFile` | An asset type with extra fields (built-in `Image`, `Video`, `Audio` and `File` cover the common case) |
  | An entry type implementing `ITerm<T>` | A taxonomy term type (tags, categories). It can be hierarchical. |
  | `[Singleton]` on an entry type | Exactly one entry per site |
- **Tree rules are generic attributes:**
  - `[ChildTypes<…>]` on the parent;
  - `[ParentTypes<…>]` on the child;
  - `[LeafPage]` for pages that take no children.

  Marker interfaces expand to every type implementing them. With no rule, any page may be a child. Modules add
  rules to types they don't own with a typed host builder:
  `cms.ConfigureModel<NewsPage>(m => m.AllowChild<PodcastEpisode>())`. Not built yet
  ([12](12-roadmap.md#after-v1)): today the tree rules are the attributes on the model's own types.
- **Component unions** come from the interface in `Components<T>`, or from `[AllowComponents<…>]` when the types
  share no interface.
- **Keys** are stable identifiers. A type's key comes from its attribute (`"article"`). A field's key comes from its
  property in camelCase. Renaming a C# property needs `[RenamedFrom("oldName")]` (see
  [Migrations](#schema-migrations)), so a refactor can never silently drop data.
- **Drafts may be incomplete.** Required fields and constraints are enforced when a publish is validated. Saving a
  draft only warns. The component types, reference targets, and rich-text nodes and marks a field allows are enforced on both:
  a write is refused for the values it sends, and a publish for values stored before the field allowed fewer (saving something
  else on the entry warns about them; an answer names the first few of a field and counts the rest). A retired
  field is never checked, whatever the rule, and nor is anything inside one: nobody can change its value. So the generated authoring types are partial (`Draft<Article>`), while published types
  are complete (`Article`).

## Field types

| C# | Kind | Returned as (TS) | Notes |
|---|---|---|---|
| `string` | `text` | `string` | `[MultiLine]` and `[Format("email")]` etc. are editing hints (v2, [Editor and query metadata](#editor-and-query-metadata)) |
| `int`, `long`, `double` | `number` | `number` | `long` is accepted within ±2^53; use `decimal` or `string` beyond |
| `decimal` | `decimal` | `string` | Precision-safe |
| `bool` | `boolean` | `boolean` | |
| `DateOnly`, `TimeOnly`, `DateTimeOffset` | `date`, `time`, `instant` | `string` (branded `IsoDate` etc.) | Instants are UTC (`…Z`) |
| `enum` | `enum` | string literal union | Enum member names in camelCase; `[RenamedFrom]` works on members |
| `Slug` | `slug` | `string` | Pages have a built-in localized `slug` |
| `Link` | `link` | `Link` (internal with resolved `url`, or external) | Safe schemes only (`https`, `http`, `mailto`, `tel`, relative) |
| `RichText` | `richText` | ProseMirror-shaped JSON, typed with the nodes, marks and components it allows | See [07 Frontend](07-frontend.md#rich-text) |
| `Ref<T>` / `Refs<T>` | `ref` / `refs` | A stub `{ id, type, sys: { title, url } }`, or the full entry when selected | `T` can be an interface |
| `Asset<T>` | `asset` | An asset stub with `url`, dimensions, focal point, `alt`, placeholder and any requested preset URLs | A `Ref` to an asset type |
| `Component<T>` / `Components<T>` | `component` / `components` | A discriminated union on `type`, each item with `key` | |
| A plain record | `object` | An object type | Lists of objects get keys automatically |
| `IReadOnlyList<primitive>` | `list` | `T[]` | Empty lists are `[]`, never `null`. Items are never null. Constraints other than `[MaxItems]` apply to each item. |
| `GeoPoint` | `geo` | `{ lat, lng }` | |
| `JsonElement` | `json` | `JsonValue` | An escape hatch. The analyzer warns and agents are told to avoid it. |

Custom field types can be added by modules ([10 Platform](10-platform.md#modules)). Each provides a C# type, a
JSON shape, a TS type, a validator and, from v2, an editor in the admin's editor registry ([13](13-admin.md#field-editors)). Not built
yet ([12](12-roadmap.md#after-v1)): today a field has one of the kinds above, and any other type is `ARN0001`.

### What references carry when read (M19)

Built in M19-A ([ADR 0031](../adr/0031-razor-front-end-reads-in-process.md)). The value types a C# template reads are the
ones the model declares. When the query engine reads an entry, they carry what it resolved:

| Type | Carries |
|---|---|
| `Ref<T>`, and each item of `Refs<T>` | `Title` and `Url` of a live target, and `Entry`, the target itself, when the read included it |
| `Asset<T>` | The file: URL, dimensions, focal point, `alt`, placeholder |
| `Link` | `Url`, and `Title` for a link to an entry |

- On a value being authored (a typed plan, a migration, a test) they are empty. They are never written back and don't take part
  in equality, which stays by id.
- `Entry` is `null` when the target was included and isn't live. When it wasn't included, reading it throws an error that names
  the missing `[Include]`. The two are never confused, so the reader knows the selection.
- A component read as a shared reference (`Components<T>` with a standalone component) keeps its fields.

**As built (M19-A).** `Asset<T>.File` is an `AssetFile` (`Url`, `MediaType`, `Width`, `Height`, `Alt`, `FocalPoint`,
`Placeholder`); `Ref<T>` and `Link` also have `UrlLocale`, the locale the URL is in, for a host per locale. An external link's
`Url` is its `Href`.

- The error is `NotIncludedException`. It names the reference from the entry or component that declares it, where the include
  goes and what to write: `Essay.Author.Company wasn't included in this read, so its Entry isn't here: add
  [Include("Author", "Company")] to the template of Essay (EssayTemplate), …`. The class in brackets is the template or
  component view that renders the type (its own, else the one for the nearest interface or base type, as the Razor front
  end picks it), when the read's includes came from those classes (`ReadIncludes.From`, as the Razor front end's do). Only
  a resolved page takes its template's includes, so only its message names the template: a read by id or a singleton's
  says to name it in the read (`include: ["Author.Company"]`), and a query's to add `.Include(…)` to the query. A
  component view's includes apply in every read.
- An *optional* reference to an entry that isn't live, or is hidden from the reader, is `null` itself, and such an item of a
  list is left out, as in the Query API. A *required* one can't be `null` in C#, so it is a reference to nothing: an empty
  `Id`, no `Title` and no `Url`, and `Entry` is `null` when it was included. The same goes for a required `Asset<T>` (no `File`) and
  `Link` (no `Url`).
- A preview shows drafts that aren't complete. A required field without a value is empty in a typed read (`""`, empty rich
  text, the value type's default), never an error. Reading the same fields any other way still is one.
- Only a typed read ([07](07-frontend.md#reading)) fills these members. What a migration, an event handler or the EF Core
  bridge reads has them empty.
- `Component<T>.Value` of a shared component is its entry's fields as read, outside equality; written back it is still only
  the reference.

**As built (M19-B, the M19-A review's findings).**

- **What the model no longer has doesn't fail a page.** Content can hold a component type, an enum member or an entry type the
  code dropped, and the Query API goes on serving it. A typed read can't make an instance of it, so:
  - a component of a type its field no longer allows is left out of a list, and a single one is as if it weren't set
    (`null`, or the component without a value below when the field is required);
  - a removed enum member is no value: `null` for a nullable field, the field's default, the enum's member whose value is
    0 for a required one; such an item of a list is left out;
  - a reference to an entry of a removed type keeps its `Title` and `Url`, and its `Entry` is `null`; a page of one is nothing
    (a 404), as over HTTP.

  The host logs a warning once for each. Computed values are worked out from a removed enum member in the same way (#407), and
  where a getter fails on a value the model's rules refuse since, a plan that projects the entry again stores null for the
  type's computed values until the entry is published again. Reading the same fields any other way (a write, a migration, an
  event handler) is still an error.
- **Required fields that lost their target** are never `null` where the type says they can't be: a required `Component<T>`
  (shared, and not live or hidden) is one whose `Value` is `null`, which renders nothing; a required plain object has every
  field empty; a required file (`AssetBlob`) has an empty `Sha256`. `Value` is nullable, so the compiler asks a template for
  the check.
- **Rich text** is equal to, and writes back as, what was written: where its links go, its shared components' fields and
  the references resolved in its components are for rendering only.
- **As JSON** (`JsonSerializer.Serialize` of an instance) a reference has its id, title and URL and never its `Entry`, and rich
  text is its document. `EntryRead<T>.Document` is the whole entry as the Query API returns it.

### Content types from packages

A NuGet package can bring entry types and component types to a site's model ([ADR 0042](../adr/0042-packages-bring-types-to-the-sites-one-model.md)). The
package marks its assembly with its prefix, and the site names the package in its model:

```csharp
// In the package
[assembly: ContentPackage("form")]

// In the site
[ContentModel(Include = typeof(IFormInput), Except = [typeof(EmailInput)])]
[AllowedIn(typeof(FormEntry), typeof(MainSite), typeof(DocsSite))]
public sealed partial class SiteModel : IContentModel;
```

- **Which types are checked.** One rule decides the package types that its own build and a site check: a content type
  of any kind, a type that implements `IEntry` or `IComponent`, every base of those, and every plain object and enum
  reachable from a stored field or computed property of those. Generic definitions, types nested in generic types and types nested in
  interfaces count too. Whatever can't be supported is refused with a diagnostic, never skipped. Every other public type
  in the package is out of scope: an options class, an event record, a DTO with a dictionary or a `JsonObject`, an
  attribute, a subclass of `List<string>` and an exception all build without a diagnostic. A package named `Aronia.*` is
  a package like any other: what is Aronia's own is decided by the assemblies that declare the content contracts
  (`IEntry` and the others), found by symbol, and never by the assembly name.
- **The package's side.** `[assembly: ContentPackage("prefix")]` declares that the assembly is a package of content types
  and the prefix its type keys start with: the prefix itself, or the prefix followed by an uppercase letter (`form` or
  `formEmailInput`). It writes no manifest and doesn't get `ARN0018`. Its own build refuses what a compiled assembly
  can't express: page types, starting content, computed values with a `[Visibility]`; types, properties, setters and
  constructors that aren't public, including a public type inside a non-public containing type; a type key without the
  prefix; a generic content type or one nested in a generic type; and a class that implements `IContentModel`. A stored
  field is a public auto-property declared in the package. It can't be inherited from another assembly (except Aronia's
  own), redeclared with `override` or `new`, abstract, implemented with an accessor body or as a partial property;
  computed members, get-only helpers and explicit interface properties are not stored fields. A new C# instance must
  have the value the site records for each field. The build accepts only these initializers, or none where the site can
  record a default: a constant of the field's own type as the compiler folds it; `null` or `default`; `default(X)` where
  X is exactly the field's own type; `RichText.Empty` and `string.Empty`, which are exact; `= []`, or a collection
  expression of constants that `[Default]` names with the same values; or `new()` or `new X()` where X is exactly the
  field's plain-object type, with no arguments and no object or collection initializer, and X passes the same rules
  itself. Everything else is refused, including `new List<string>()`, a subclass, a static field or a method call; a
  refused list says to write `= []`. A nullable field's initializer is the literal `null` or `default`, or `default(X)`
  where X is exactly the field's own type: `default(int)` on an `int?` field holds 0, not null, and is refused. A `Slug`
  without an initializer is `""` on both sides. `[Default(…)]` must agree with the initializer or with the value a new
  instance has without one, and on a site's own type it must agree with a constant initializer (constant collections
  included) or with the C# default when there is no initializer. A field whose getter returns its own backing
  field also compares an inherited `[Default]`; one whose getter returns only `base.X` takes the base declaration's default
  by the same rules, ignores its initializer, and compares its own `[Default]` with that default when the base's was read;
  any other getter takes only its own `[Default]` unchecked, is `ARN0045` without one, and keeps the base's default for a
  kind that can't have `[Default]`, except a list of plain objects, `Refs` or `Components`: any `[Default]` on it is `ARN0045`
  asking to remove the attribute and write `= []`, and any getter other than its own backing field or `base.X` is `ARN0045`
  asking for an auto-property with `= []`, or return `base.X` only when the nearest base field is concrete, has the same type
  and its default is readable. A positional scalar `[Default]` reports `ARN0045` only when it differs from the C# default,
  asking for an ordinary property with an initializer. A field without source keeps its effective `[Default]`, else
  the C# default or an empty list. An enum
  with no member of value 0 must be required, nullable or marked `[Default]`. For each type that holds fields and each
  of its bases from the package, the build requires only the parameterless constructor the compiler makes, judged by
  `IsImplicitlyDeclared` (a record's compiler-made copy constructor aside). Every declared instance constructor and
  primary constructor is refused, whatever its accessibility, with a message that suggests an initializer or a static
  factory method. A public base record is checked by the same rules whether or not a type in the package derives from
  it. Whatever the package's build accepts, the value the site records is the value a new C# instance has. The generator
  reads `[Default]` for a site's own types too. A site's own list field with a constant collection initializer such as
  `= ["b", "c"]` records that collection as its default, without `[Default]`. A package that declares a visibility
  group (`[assembly: VisibilityGroup]`), a site (`[Site]`) or a type's `[AllowedIn<T>]` is refused (`ARN0044`): groups
  and sites belong to the site's model assembly, and the site's model limits a package's type with
  `[AllowedIn(typeof(T), typeof(Site)…)]`. A site reading such a package is refused the same way.
- **The site's side.** `[ContentModel(Include = typeof(T))]` on the class that implements `IContentModel` names any
  public type of the package's assembly; a site with several packages repeats the attribute. The generator reads the
  named assemblies' content types, and the plain object types and enums they use, from metadata together with the
  site's own, and reads no other assembly, taking the metadata path for a package even when its reference is a
  compilation reference that still carries syntax. A package's `Components<IFormInput>` holds component types from the
  package and the site in the same list. `[ContentModel]` without `Include`, an `Include` that isn't a named type, an
  `Include` whose assembly has no `[assembly: ContentPackage]`, and a non-public included type are `ARN0043`; an error
  in a package's type is reported in the site's build as `ARN0044` with the type's and the assembly's name. A warning
  from a package keeps its warning severity and names the package where the diagnostic needs it, such as `ARN0023`; a
  package's own build reports its warnings too. A site that uses a package's type outside the checked scope as a base
  or a field's type is `ARN0044`, naming the type and the package. That holds for a content type's base, a site type's
  own base chain and a plain object's base. A site type can't override or hide a field of a package base either: it is
  `ARN0044`. A field declared on a type outside the scope is refused before its kind or default is read, nullable
  fields and lists of plain objects included, so it cannot record a value even if a new way to reach it is added. A
  struct used as a field is `ARN0044` saying structs
  aren't supported, and a type parameter used as a field's type is `ARN0001` saying so.
- **Sites and leaving types out.** `[AllowedIn(typeof(T), typeof(Site)…)]` on the model class limits a package's entry
  type `T` to those sites; without it every site allows the type. `T` must be an entry type of an included package, and
  each site is declared with `[Site]`. Naming a type twice unions its sites; invalid uses are `ARN0048`. Creating an
  entry of the type in another site is refused (by `entries.create` as by plans, duplicates and sync), and the admin
  offers the type only in its sites. Existing entries there stay stored and served there until someone unpublishes or
  deletes them; a query naming the type for another site treats it as unknown there, while a listing that doesn't name
  a type still includes them. `[AllowedIn<T>]` on a site's own type works the same way. A package's singleton can be
  limited to sites the same way. `[ContentModel(Except = [typeof(C)])]` leaves package component types out: only
  component types can be left out, and invalid uses are `ARN0048`. A field naming a left-out type directly (in
  `Component<T>`, `Components<T>`, `RichText<T>` or `[AllowComponents<T>]`, wherever it is declared, plain objects
  included) is `ARN0048`. An interface field loses the left-out type from its list, and if no component type implements
  it the build names the field and asks for a component type or the site's own (`ARN0048`). Leaving a type out with
  stored content is a schema plan removal of that type.
- **Labels.** A content package ships `Labels.{language}.resx` files beside its types; a site's own label for a key
  wins, key by key and language by language. Two packages translating the same key differently in a language are
  `ARN0031` unless the site gives its own label. A language the package has no file for gets no package translations;
  labels of packages the model doesn't include are ignored. A package's own build refuses a key it doesn't have
  (`ARN0031`) and reads only its own label files, not a dependency's. At a site, keys of left-out types and unknown keys
  are ignored. See [10](10-platform.md#writing-a-content-package).
- **One model.** Package types go through the same path as types the site declares, into one manifest alongside the
  site's own. Schema plans, GraphQL, typed reads and the generated TypeScript treat them as any other type. Updating a
  package can change the model, which is an ordinary schema plan: renaming a field with `[RenamedFrom]`, retiring one
  with `[Retired]`, and removing a field or type are the same steps as for the site's own, and what removes stored
  content is refused until it is allowed. Removing a package whose content is stored is refused as removing the
  site's own type is. Packages declare entry and component types only, with no sites or visibility groups; a site can't
  change a package's type. A left-out or removed component type that returns with the manifest of an older revision is
  refused as an older model when the changes since it aren't safe to run beside; make another model change or bring it
  back under a new key with `[RenamedFrom]`.

### Built-in content types

Common editorial structures are ordinary entry types that ship with Aronia, not separate subsystems with their own
tables. Dedicated taxonomy and navigation tables would be a second model to maintain; Aronia has none.

| Built-in | What it is |
|---|---|
| `Image`, `Video`, `Audio`, `File` | Asset types |
| `ITerm<T>` | The interface for taxonomy term types (`Tag`, `Category`, …), with an optional parent term |
| `Menu` | A site singleton per menu key, holding `Components<MenuItem>` (a `Link`, a label and nested items). Labels are localized like any field. |
| `Redirect` | A manual redirect: a from-path or pattern, a `Link` target (unless the status is 410) and a status code (301, 302, 307, 308 or 410) |

## Validation

All three layers are in the domain core, so every surface enforces them; layers 1 and 2 are built, 3 is not
([12](12-roadmap.md#after-v1)).

1. **Declarative attributes:**
   - `[MaxLength]`, `[MinLength]`, `[Range]`, `[Pattern]`, `[MaxItems]`;
   - `[Unique]` (unique per site, type and locale among live entries);
   - the tree rules (`[ChildTypes<…>]`, `[ParentTypes<…>]`, `[LeafPage]`) and `[AllowedIn<…>]` (which sites);
   - the nullability rules above.
2. **Type validators:** `IValidator<Article>`, registered with `cms.AddValidator<TEntry, TValidator>()` and resolved
   from a DI scope per publish validation. A check runs synchronously in the publish's transaction, without a
   database session, on typed live values after the core's checks: per live language, or once with
   `ValidationContext.Locale` null without localized fields. Cancellation stops it. Problems have a pointer (else
   `/entry`), a `LocalizedText` title, optional detail and hint, reason `checkFailed`, entry and language (none without
   variants); invariant pointers (the invariant part or an `[Invariant]` item field) have no language and later
   languages skip them once that check reported them; at most 100 per check and language. Error text is English;
   `title` has both languages. Each error carries its detail and hint; the problem fills them from one error, or builds
   detail from titles with several. A throw refuses internally, logged without values or exception text; a scheduled
   changeset retries it, then fails after five attempts.
   - Typed values omit retired fields, and what is inside them, at every level; anything unreadable is internal,
     logged without content. Repeating a validator for the same entry type does nothing; one class registered for
     several matching entry types runs once per concrete type, by the first registration.
   - A check runs on direct, changeset, scheduled, plan and sync publishes and whenever publishing is validated ahead
     (`changesets.validate`, scheduling, dry runs, simulation), not on save, unpublish, end-time changes or another
     entry. Languages not made live aren't checked; no-variant types are checked once. Checks across entries need
     `IChangesetValidator`.
3. **Changeset validators:** `IChangesetValidator`, for rules that span entries ("a campaign's landing page and
   its teaser publish together").

Until layer 3 is built, a rule that spans entries goes into a module operation
([06](06-api.md#the-operation-catalog), [10](10-platform.md#modules)) that checks it and writes through the
executor, but nothing stops other writes from skipping that operation.

Validation problems are structured (`path`, `code`, `message`, `severity`). They are the same in the CLI, MCP, the
API and the admin. There is no admin-authored JavaScript validation (an embedded script engine is a lasting
DoS and security liability).

### Editor and query metadata

These attributes don't change the data shape:

| Attribute | Purpose |
|---|---|
| `[Display(Name, Description, Group, Order, Placeholder)]` | *v2 (M11)*: labels, help text and grouping for the admin, on types, fields and enum members, as the default labels. A group is named by its `Group` string (also its label), and groups are ordered by their first field. Translations are `.resx` files in the model project (`Labels.nb.resx`); the generator writes them into the manifest, an unknown key is an error and a missing translation a warning ([13](13-admin.md#languages)). *As built (M11-A)*: `[Display("Heading")]` is `[Display(Name = "Heading")]`. A type takes `Name` and `Description`, a field all five (on a plain object's fields too, and on a list of objects), an enum member and a site only `Name`; anything else is `ARN0030` (a type's `Group`, `Order` or `Placeholder`, a site's `Description`, `Group`, `Order` or `Placeholder`, a plain object class's `[Display]`, an empty text). *Computed values* (#705): a computed property takes `Name`, `Description`, `Group` and `Order`, not `Placeholder`. A site's `Name` is its **label**, the name people see (the admin's site switcher; `"label"` on the manifest's site and `sites.list`'s `label`, with `labels` from the translations); its id never changes with it, and a site without one is named by its id. *Write mode*: `Placeholder` is a hint the admin shows in an empty field (an input, a textarea, rich text's empty paragraph, write mode's places; `"placeholder"` on the manifest's field), admin metadata like a description: it reaches no API, no GraphQL schema and no generated type, and changes no plan. *Preview hints* ([06](06-api.md#field-hints)): a preview read that sends `Aronia-Hints: 1` gets a field's label and declared placeholder in `sys.hints` (the manifest's `label` and `placeholder`, or the label files' `:placeholder`); fields marked `[ReadOnly]` are left out of hints. The keys are `{type}` and `{type}:description`, `{type}.{field}`, `{type}.{field}:description` and `{type}.{field}:placeholder` (a computed value's `{type}.{computed}` and `{type}.{computed}:description`, never a placeholder), `{object}.{field}` (and `:description`, `:placeholder`) for a plain object's fields wherever it is used, `{type}.{field}.{field}` for one use of them (the admin looks it up before `{object}.{field}`), `group:{name}`, `{enum}.{member}` (the enum's C# name, the member's key) and `site:{id}` (a site's label). Descriptions and groups are marked with `:`, which no key holds, so a field keyed `description` (or a type keyed `group`) has a label of its own. Every manifest type and field has keys, built-in ones (`article.slug`, `image.alt`) included. The files are named `Labels.{language}.resx` (a language code such as `nb` or `pt-BR`); a key the model doesn't have, a key twice, an empty text, a non-string resource or a file that doesn't parse is `ARN0031`, and a `[Display]` text a file doesn't translate is the warning `ARN0032` (one per file, listing the keys), except the default texts of Aronia's own built-in types, which a site doesn't have to translate. The Aronia build passes the files to the generator as additional files and keeps them out of the project's resources (no satellite assemblies). Aronia's `DisplayAttribute` shares its name with `System.ComponentModel.DataAnnotations`' (as `MaxLength` and `Range` do): a model file importing both names it with an alias (`using DisplayAttribute = Aronia.DisplayAttribute;`); the generator reads only Aronia's own |
| `[WriteMode]` | *Write mode*: the admin's entry editor opens the type in write mode ([13](13-admin.md#write-mode)): the entry laid out as one document from its fields' order, every field without a `Group` a place in the flow (the first, when it is a text field, the title, and a text field right after it the subtitle) and every grouped field a chip under them. `"writeMode": true` on the manifest's type; it changes no storage, API or plan. On an entry or page type with at least one text, rich-text or component-list field the form shows outside a group (not hidden, not retired); anything else is `ARN0039` |
| `StartingContent<T>` (a static property, like `Route`) | *Starting content* ([03](03-content-model.md#starting-content)): `public static StartingContent<Article> StartingContent { get; } = StartingContent.For<Article>().Set(a => a.Summary, "…").Markdown(a => a.Body, "## …").Set(a => a.Sections, [new Hero { … }]);` The generator reads the chain's syntax through the semantic model and writes the type's `startingContent` in `entries.create` input wire form; no model code runs at build time. The property must be initialized with `StartingContent.For<T>()` naming the declaring type (a static member of another shape is `ARN0042`). Markdown becomes `{ "$markdown": "…" }`. Typed `Set` makes a wrong value type or an unknown field a C# compiler error; `ARN0042` refuses non-constant expressions, nested or static selectors, spread elements, values that don't convert implicitly to the field's own type, references, `[Unique]` fields, a page's `slug`, a singleton's `Key`, constraints, disallowed components, more than 16 nesting levels and Markdown over 200 000 characters, at the offending expression. On a page, entry, asset or standalone component type only. It changes the manifest hash and no storage or plan |
| `[Hidden]`, `[ReadOnly]` | *v2 (M11)*: hidden or read-only in the admin (the API still reads and writes them). *As built (M11-A)*: on fields; `Aronia.ReadOnlyAttribute`, not `System.ComponentModel`'s. Since #705 `[Hidden]` also applies to a computed property (admin only; every API still returns its value), while `[ReadOnly]` on one is `ARN0030` |
| `[MultiLine]`, `[Format("email" \| "url" \| "color" \| …)]` | *v2 (M11)*: editing hints for text fields: a textarea, and the input's type. `[Format]` is checked on write as a warning, and refused at publish. *As built (M11-A)*: `[MultiLine]` on text; `[Format]` on text or a list of text (each item), with `TextFormats.Email` (one `@` with text on both sides, a dot in the domain, no whitespace), `TextFormats.Url` (an absolute `https` or `http` URL with a host) or `TextFormats.Color` (`#rgb` or `#rrggbb`, hexadecimal); any other value or kind is `ARN0030`. The check is a validation constraint like `[Pattern]` (`fieldInvalid`), and adding a format to a field is a checked `alterField` plan step (published values that break it stay until published again) |
| `[Stega(false)]` | *M17-A*: the field's values never carry stega marks in the admin's preview ([07](07-frontend.md#stega)); for text a front end compares or computes with. On a field that would never be marked (not text, rich text or a list of text) it is `ARN0033`. The manifest carries `stega: false`. *As built (M17-A)*: `[Stega(true)]` writes nothing; a computed value or a list of objects with the attribute is `ARN0033` too; adding or removing it changes the manifest's hash and no storage (no plan step) |
| `[RequiresPermission<TPermission>]` | Field-level edit permission, enforced in the core. Permissions are `IPermission` types. |
| `[Visibility("members")]` | *M20; as built on types (M20-A) and fields (M20-B)*: on a type, the least restricted visibility its entries can have (an entry narrows it, never widens it); on a field, who reads the field on the Query API (others get the entry without it; `Visibility.Nobody` for authoring only). Names `signedIn` or declared groups ([below](#visibility-groups-m20), [09](09-security.md#visibility-m20)). On a `[Computed]` property as on a field ([below](#computed-values-rules)) |
| `[Searchable(Weight)]` | Full-text weight (`SearchWeight.A`–`D`, default `B`; the title is always `A`). *As built (M4-B, issue #504)*: text, slug and rich-text fields, on an entry type's own fields or inside its embedded components and plain objects at any depth, including components embedded in rich text; anything else is `ARN0007`. The manifest records `searchable: "B"`. Their text is indexed into the entry that holds it, with each field's own weight. A shared component (a reference to an entry of its own) is never followed: its text stays out of the page's index. Rich text stops at embedded components: a component's rich text is searched only through the component's own `[Searchable]` fields. A field with a `[Visibility]` and everything below it stays out of the index; so does a nested field inside a component or plain object that asks for a permission (`[RequiresPermission]`) and everything below it. Personal data is indexed (an entry can be found by a searchable personal field); only a snippet read as an actor that withholds personal data is cut from the other searchable fields ([08](08-agents.md#personal-data)). An entry's own `[Searchable]` field that asks for an edit permission is indexed as before (the permission governs changing it, not reading it). A nested field inherits those rules from every field that holds it, and on a host running an older model the applied model's rules count too. Nested components and plain objects contribute at most 100 000 characters per entry, cut in document order ([10](10-platform.md#search)) |
| `[PersonalData]` | *M10-B*: the field holds personal data (an email address, a phone number, a person's name); `aronia sync pull --scrub` replaces its values when content is copied into another environment ([11](11-dx-testing.md#environment-sync)). Its values are withheld from the admin's assistant ([08](08-agents.md#personal-data)) and never sent to an embedding provider ([10](10-platform.md#search)); full-text search has them where the field is `[Searchable]`. An entry type's own fields only, not inside components or plain objects (ARN0028 otherwise), and `[Computed]` properties; the manifest records `personalData: true` and codegen notes it in the field's comment. Marking a field changes the manifest's hash and no storage (no plan step). *M10-B2*: scrubbing only gives values that publish. An optional field becomes null (its default when it can't be null, an empty list for a list); a required text or slug field becomes `[PersonalData(Placeholder = "user-{hash}@example.invalid")]`'s placeholder when one is declared (`{hash}` is 8 hex characters, the same for the same entry and field; the manifest records `personalDataPlaceholder`), else `scrubbed-{8 hex}`. ARN0029 refuses what that wouldn't meet: a required field of another kind; a required text field with `[Pattern]`, a `[MinLength]` over 17 or a `[MaxLength]` under 17 and no placeholder; a placeholder on a field that isn't text, or one that misses the field's length, pattern or slug format; a `[Unique]` field's placeholder without `{hash}`. *M10-C1*: a placeholder is checked with `{hash}` as several values (all digits, all letters, mixed), its length counted in text elements as publishing counts it, and an empty placeholder on a required field is refused |
| `[Filterable]`, `[Sortable]` | Allowed in Query API `where` and `sort` (REST and GraphQL); generates an index. *Part 3 of #497*: a `[Sortable]` text field gets a key index on its stored sort key (`aronia_s_{type}_{field}`, then the entry id) instead of a value index; if it is also `[Filterable]` it keeps the value index too. Queries sort and page on the key; `where` still compares values as before. A text or slug with a value index (`[Filterable]`, or `[Sortable]` that isn't a text sorted by key) is at most 2 048 bytes (UTF-8), which is what every storage can index: a longer one is a draft with a warning, and publishing refuses it (`fieldInvalid`); a retired field's too, unless it is what is published already. So is the key of a keyed singleton, refused when the entry is created. A list's items may be longer |
| `[Computed]` | Computed properties stored in published documents and returned like ordinary fields, with the rules they declare themselves ([below](#computed-values-rules)): none come from the fields they are computed from |
| `[AiInstructions("…")]` | Guidance surfaced to agents in the schema description and MCP tool hints. Not built yet ([12](12-roadmap.md#after-v1)): today agents read `[Display]`'s descriptions in the manifest (`describe_schema` returns them) and the remote MCP server's `Aronia:Mcp:Instructions` ([08](08-agents.md#tools)) |

### Visibility groups (M20)

Visibility groups are the audiences a site's visibility can name ([09](09-security.md#visibility-m20)). The
model declares them, once per model assembly, with labels from `[Display]` and the `Labels.*.resx` files like types:

```csharp
[assembly: VisibilityGroup("members")]
[assembly: VisibilityGroup("staff")]

[Page("guide"), Visibility("members")]                    // every guide is at least members-only
public partial record Guide : IPage
{
    public required string Title { get; init; }
    [Visibility("members")] public string? CouponCode { get; init; }   // left out for other readers
}
```

- A name that isn't declared (or `signedIn`) in `[Visibility]` is a generator error, and read tokens, the
  `Aronia-Visitor-Groups` header and Razor's `VisitorGroups` are checked against the declared names.
- `[Visibility]` goes on entry types (pages, entries, assets) and on an entry type's own fields, not on component or
  plain object fields: a field rule inside a component would make every reader's document a different shape at depth.
  Not on the `[Title]` field (every listing reads it) or on a field used in a route pattern. A `[Computed]`
  property takes one as a field does ([below](#computed-values-rules)).
- Adding, removing or changing `[Visibility]` on a field changes the manifest's hash and no storage; it is an
  `alterField` plan step because it changes what the search index holds (`searchIndex`: the field's values leave the
  index, or are indexed again).

*As built (M20-A)*: groups and type minimums. *As built (M20-B)*: field visibility, with its rules and plan step as
in [09](09-security.md#visibility-m20) (the property must be nullable; a widening is `destructive`). When any searchable
field at or below it in the old or new schema is affected — including one in a component or plain object it holds, or a
component's or plain object's own field — the step drops the search documents and vector chunks (`dropSearchDocuments`)
of every entry type that can hold it; since the M20 review every field visibility step purges the affected types' cached
responses in every site (`purgeType`: `s:{site}`, `x:{site}` and the type's listings).

- `[assembly: VisibilityGroup("members", Label = "Members", Description = "…", RenamedFrom = ["subscribers"])]`: the
  label and description are the group's English texts, and `Labels.*.resx` translate them under `visibility:{key}` and
  `visibility:{key}:description`. An earlier name is on the group's own attribute (`[RenamedFrom]` takes types and
  members).
- `ARN0036` refuses a group name that isn't 1 to 64 ASCII characters: a lowercase ASCII letter, then ASCII letters,
  digits and hyphens; the reserved names (`public`, `signedIn`, `nobody`), a group declared twice or renamed from one still
  declared, and on a type: a name that isn't declared, `public`, `signedIn` beside groups, or the attribute on a component.
  Every group name an operation, a read token, a visitor header or content visibility takes is ASCII only too (1 to 64
  ASCII characters without spaces, `|`, `&` or `,`; one outside is `usage`/`badInput` naming it), with or without declared
  groups.

#### Computed values' rules

`[Visibility]`, `[RequiresPermission]` and `[PersonalData]` go on a `[Computed]` property and hold for its value as for a stored field's:

```csharp
[PersonalData] public string? Email { get; init; }
[Computed, PersonalData] public string? EmailDomain => Email?.Split('@')[^1];

[Computed, Visibility("members")] public partial string? MemberTeaser { get; }
private string? ComputeMemberTeaser() => MemberText?.Split('.')[0];
```

- **None is inherited.** A value computed from a field with a rule has that rule only when it declares it; whether a word count of a
  members-only text is for members is the model's to say. `ARN0041` warns of a getter that names a field of its own type with a
  `[Visibility]` or `[PersonalData]` that the computed property doesn't have (any `[Visibility]` will do; the names aren't compared).
  It doesn't see what a method the getter calls reads, or a referenced entry's fields, and says nothing of `[RequiresPermission]`, which is mostly about who edits a
  field. Nor of a `bool` that only compares the field with null (`HasEmail => Email is not null`). Any other value meant for everyone silences it with `#pragma warning disable ARN0041`.
- **`[Visibility]`**: the property is nullable or a list, as a field's is (`ARN0036`). A reader it doesn't admit gets the entry without the
  value, everywhere a document is shaped ([09](09-security.md#visibility-m20)), and typed reads give null, or an empty list.
- **A computed property with a `[Visibility]` is `partial`**, and a private method named `Compute` and the property's name computes the value
  (`ARN0025` otherwise, saying what to write). In a C# instance (a template's `Entry`, an entry read whole) a property is code that runs on the
  fields the reader got, which may be everyone's, so the generator writes the getter: on an instance read for someone the rule doesn't admit it
  gives null or an empty list, also after `with`. Whoever is admitted reads as a visitor with groups, whose answers no shared cache keeps. An instance that the code
  makes itself hides nothing, nor does one the EF Core bridge reads, which has every stored field. A host that still runs
  a model from before the property had the attribute doesn't hide it in its instances, though its documents do.
- **`[PersonalData]`**: withheld from the assistant. Sync leaves computed values out and computes them again from the scrubbed fields, so a
  `Placeholder` is refused (`ARN0029`).
- **`[RequiresPermission]`**: a webhook's documents leave it out for a reader without the permission ([10](10-platform.md#webhooks)). Nobody writes a computed value.
- A computed value is never filtered, sorted or counted by, searched or taken as a title, with rules or without; `[Searchable]`,
  `[Filterable]`, `[Sortable]`, `[Retired]` and `[RenamedFrom]` on one are `ARN0025`, naming the attribute. Nor is it validated
  as input or given a locale: `[MaxLength]`, `[MinLength]`, `[MaxItems]`, `[Range]`, `[Pattern]`, `[Unique]`, `[Localized]` and
  `[Invariant]` on one are `ARN0025` too, saying to put the rule on the fields it is computed from. Nor is it rich text or a
  component field: `[RichText]` and `[AllowComponents<…>]` on one are `ARN0025` as well. Every attribute a model property can
  carry is decided for computed values: `[Computed]`, `[PersonalData]` (without a `Placeholder`), `[RequiresPermission]` and
  `[Visibility]` work on one, and so do `[Display]` (its `Name`, `Description`, `Group` and `Order`, without `Placeholder`) and
  `[Hidden]`; `[ReadOnly]`, `[MultiLine]`, `[Format]` and `Display(Placeholder = …)` are `ARN0030`, saying that the value is
  shown in the form, calculated and never typed. `[Stega]` is `ARN0033` and `[Title]` is `ARN0014`. A test fails when a new
  field attribute is added without deciding it.
- A computed value's display metadata is the manifest's `types[].computed[]` members `label`, `description`, `group`, `order`
  and `hidden`, each written only when declared. Its translations use the same keys as a field's (`{type}.{computed}` and
  `{type}.{computed}:description`), an unknown key is `ARN0031` and a missing one is the warning `ARN0032`. The admin shows the
  label, translation, description, group and order in the form and in write mode, and leaves a `[Hidden]` value out there and
  wherever a hidden field is left out; `[Hidden]` affects only the admin, and every API still returns the value.
- The manifest has them on `types[].computed`. Changing one is planned as a field's is and builds no document again, and
  changing only its display metadata (`label`, `description`, `group`, `order`, `hidden`) plans no step at all.

## The schema manifest

- The build (an MSBuild target in `Aronia.Abstractions`) writes `aronia.schema.json` next to the model project.
  It is committed. **The build fails when the committed manifest is stale**, the way a lockfile check does.
  - The source generator emits the manifest as a constant on the model class (`SiteModel.ManifestJson`, with
    `SiteModel.ManifestHash`). The target copies that constant into `aronia.schema.json` after every compile, so the
    runtime, the database and the committed file always hold the same text.
  - A local build rewrites the file when it changed. With `AroniaVerifyManifest=true` (the default when
    `ContinuousIntegrationBuild=true`) a stale file fails the build instead (error `ARONIA`).
  - *M9-B1:* the same target writes **`aronia.graphql`** beside it, the read-only GraphQL schema the generator writes
    from the manifest (a constant in `aronia.graphql.g.cs`, verified the same way). One writer
    (`src/Aronia.GraphQL/Sdl`, compiled into the generator too) writes it there and in the host, so the committed file is
    exactly what `/api/query/v1/graphql` serves ([06](06-api.md#graphql)). Commit it with the manifest.
- The manifest is the language-neutral contract. It contains:
  - types, fields, kinds, nullability and defaults;
  - localization;
  - constraints;
  - component unions;
  - tree rules;
  - sites and locales;
  - route patterns (in a normalised token form);
  - filterable and sortable fields;
  - computed fields;
  - image presets;
  - the rename history.
- Derived artifacts are generated from it:
  - JSON Schema 2020-12 per type (for agents and validators);
  - TS types and the query builder (`aronia codegen`);
  - the GraphQL SDL (*M9-B1*: committed as `aronia.graphql` by the build);
  - the MCP schema resources.
- **Front ends in other repositories** don't need the C# code. `aronia schema pull` fetches the manifest from a
  running environment, or they take it from a package or artifact. Codegen never needs a running server when the
  manifest is at hand. Typegen that needs a live server is fragile.

### Manifest format (version 1)

This is the format the generator writes today. It holds what the current content model can express (see
[What this version supports](#what-this-version-supports)); members are added (tree rules, filterable and sortable
flags, computed fields, presets and the rename history arrived this way) without changing the ones below. Consumers must ignore
members they don't know. `formatVersion` changes only for an incompatible change: M2 added type kinds, field kinds
and members (marked *M2* below) and kept version 1, because a consumer that doesn't know a kind already stops
(codegen's `unsupportedFieldKind`, the core's `InvalidManifestException`) instead of misreading it. Kind-specific
members appear only on the kinds they belong to, and `objects` only when the model has plain objects, so a model
that uses none of them has the same manifest as before.

```json
{
  "formatVersion": 1,
  "hash": "sha256:6519d695…",
  "sites": [
    { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" }
  ],
  "types": [
    {
      "key": "article",
      "name": "Article",
      "kind": "page",
      "localized": false,
      "titleField": "heading",
      "route": { "tokens": ["parent", "slug"], "tree": true },
      "fields": [
        { "key": "slug", "kind": "slug", "format": null, "required": true, "nullable": false, "localized": false,
          "default": null, "constraints": {}, "builtIn": true },
        { "key": "heading", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false,
          "default": null, "constraints": { "maxLength": 120 }, "builtIn": false },
        { "key": "summary", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false,
          "default": null, "constraints": { "maxLength": 300 }, "builtIn": false },
        { "key": "body", "kind": "richText", "format": null, "required": false, "nullable": false, "localized": false,
          "default": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [] }, "constraints": {}, "builtIn": false },
        { "key": "publishedOn", "kind": "date", "format": null, "required": true, "nullable": false, "localized": false,
          "default": null, "constraints": {}, "builtIn": false }
      ]
    }
  ]
}
```

| Member | Meaning |
|---|---|
| `formatVersion` | `1` |
| `hash` | `sha256:` and the lowercase hex SHA-256 of the manifest rendered **without** the `hash` member. Every Query API response carries it as `Aronia-Schema`, and `schema_revisions` records it. |
| `sites[]` | Sites declared in the model assembly, sorted by `id`. `locales` in declared order; the first is `defaultLocale`. `urlStrategy` is `singleLocale` (no prefix: `/hello`), `localePrefix` (`/en/hello`) or *M2* `localePrefixExceptDefault` (`/hello` and `/nb/hei`). |
| `presets` | *M4*, when the model declares any: named image presets, `{ name, width?, height?, fit, formats }` (`fit`: `cover`, `contain`, `fill`, `inside`; *M6* `formats`: `webp`, `jpeg`, `png`, the first the default), from `[ImagePreset("card", Width = 640, Height = 360)]` on the model class; requested in `select` as `hero:card` |
| `sites[].fallbackRouting`, `sites[].fieldFallback` | *M2*, when set: the fallback-routing mode (`redirect` or `canonical`; absent for `none`) and field fallback (`true`) ([03](03-content-model.md#fallback-and-routes)) |
| `sites[].fallbacks` | *M2.* Each locale's fallback chain: the locales after it, in order (`"nb-NO": ["nb", "en"]`). Declared with `[Fallback("nb-NO", "nb", "en")]` on the site class; without one a locale falls back to the default locale. Written only when the site declares a `[Fallback]` (then for every locale), so a site without one keeps its manifest. |
| `types[]` | Content types and component types, sorted by `key`. |
| `types[].key` | The persistent key from `[Page("…")]`, `[Entry("…")]`, `[Component("…")]` or `[Asset("…")]` |
| `types[].name` | The C# type name, for generated type names (`Article`) |
| `types[].kind` | `page` (routable), `entry`, *M2* `component` or *M2* `asset` |
| `types[].localized` | The type's default for its fields (`[Localized]` on the type). |
| `types[].titleField` | The key of the `[Title]` field, or `null` (the entries are then named by their first text field with a value, [03](03-content-model.md#system-fields)) |
| `types[].route` | Pages only (`null` otherwise): the route pattern as `tokens`, and `tree: true` when the pattern uses `parent`. Tokens: `parent`, `slug`, *M2* `literal:{segment}`, `field:{key}` (`field:{key}:{format}` for a date), `ref:{field}:{targetField}` (a segment from the entry a required reference points to) and `mount:{settingsType}:{field}` (the page a singleton's reference points to). Without a declared `Route`, a page's tokens are `["parent", "slug"]`. |
| `types[].standalone` | *M2*, components only: `Standalone = true`, so the component type can also exist as a shared entry |
| `types[].plural` | When declared: `Plural = "people"` on `[Page]`, `[Entry]`, `[Asset]` or `[Component]`, the name GraphQL gives the type's listing (a key-shaped word, `ARN0008` otherwise) |
| `types[].assetKind` | *M2*, assets only: `image`, `video`, `audio` or `file` |
| `types[].childTypes`, `types[].parentTypes` | *M2*, pages that declare them: the page type keys allowed as tree children (`[ChildTypes<…>]`) or as the tree parent (`[ParentTypes<…>]`), marker interfaces expanded |
| `types[].leaf` | *M2*, `true` on a `[LeafPage]` |
| `types[].allowedSites` | *M2*, when declared: the site ids entries of the type may belong to (`[AllowedIn<…>]`) |
| `types[].term` | *M2*, `true` on an `ITerm<T>` type, whose fields start with the built-in `parent` (`ref` to the type itself) |
| `types[].singleton`, `types[].singletonKey` | *M2*, when declared: one entry per site (`[Singleton]`), and the key field of a keyed singleton (`[Singleton(Key = "key")]`, one per site and value) |
| `types[].redirects` | *M2*, `true` on the built-in `Redirect` type, whose published entries are manual redirect routes |
| `types[].computed` | *M2*, when declared: computed values (`[Computed]`), each with `key`, `kind`, `format`, `nullable` (and `enum` or `item`), and its own `visibility`, `requiresPermission` and `personalData` where declared; since #705 also `label`, `description`, `group`, `order` and `hidden` where declared (the admin's `[Display]` without `Placeholder`, and `[Hidden]`; admin metadata the schema planner ignores) |
| `types[].renamedFrom` | *M2*, when declared: the type's earlier keys (`[RenamedFrom("label")]` on the class) |
| `types[].retired` | *M2*, `true` on a `[Retired]` type: no new entries, its entries still served until it is pruned |
| `types[].visibility` | *As built (M20-A)*, when declared: the type's minimum visibility (`signedIn` or group names) |
| `types[].writeMode` | *Write mode*, `true` on a `[WriteMode]` type: the admin's editor opens it in write mode ([13](13-admin.md#write-mode)). Written only when declared; it changes the hash and no storage, API or plan |
| `types[].startingContent` | *Starting content*, when the type declares a static `StartingContent` property: the JSON object of field values `entries.create` applies to fields its input leaves out ([03](03-content-model.md#starting-content)); Markdown is `{ "$markdown": "…" }`, converted by the core as input. Written only when declared; it changes the hash and no storage, API or plan |
| `types[].fields[]` | Fields in declaration order. Pages start with the built-in `slug`. |
| `fields[].key` | The property name in camelCase, the same rule as the wire's JSON naming |
| `fields[].kind` | `text`, `number`, `boolean`, `date`, `time`, `instant`, `richText`, `slug`, and *M2* `link`, `ref`, `refs`, `asset`, `component`, `components`, `object`, `objects` (a list of plain objects), `decimal`, `enum`, `list`, `geo`, `json`, and *M6* `blob` (asset types' file) |
| `fields[].format` | For `number`: `int32`, `int64` (within ±2^53) or `float64`. *v2 (M11)*: for `text`, the `[Format]` hint (`email`, `url`, `color`; *as built (M11-A)* also `item.format` for a list of text). `null` otherwise. A version of Aronia that doesn't know a format refuses the manifest (`InvalidManifestException`), as for a kind. |
| `types[].label`, `types[].description`, `fields[].label`, `fields[].description`, `fields[].group`, `fields[].order`, `fields[].placeholder` (*write mode* and preview hints), `fields[].hidden`, `fields[].readOnly`, `fields[].multiLine`, `types[].computed[].label`, `types[].computed[].description`, `types[].computed[].group`, `types[].computed[].order`, `types[].computed[].hidden`, `enums[].labels` (member key → label), `labels` | *v2 (M11)*, when declared: the editor attributes' default text, and `labels: { "{language}": { "{key}": "…" } }` with the `.resx` translations ([Editor and query metadata](#editor-and-query-metadata)). They change the hash and no storage. *As built (M11-A)*: each is written only when declared (a model without the attributes and files keeps its manifest byte for byte); a type's after its other members, before `fields`; a field's after its other members; `enums[].labels` for the members that have one; `labels` last, languages and keys in ordinal order, only languages with translations. Codegen puts a field's description first in its TSDoc comment and notes a text format; the GraphQL schema doesn't carry them. The schema planner ignores them (no plan step), computed values' display metadata included (#705); a package's labels merge in, the site's own winning key by key and language by language |
| `fields[].required` | Must have a value to publish: not null, and not an empty string, an empty rich-text document or an empty list. Drafts may leave it empty. |
| `fields[].nullable` | May be `null` in published content. Generated published types are `T \| null` exactly when this is `true`; a required field is never nullable. Lists are never null. |
| `fields[].localized` | One value per locale, kept in the locale's variant; `false` keeps it in the invariant part. `[Localized]` and `[Invariant]` override the type's default. Fields of plain objects and of component types that aren't standalone are never localized (`ARN0021`); a standalone component type's are, for its shared entries. Embedded, a component's fields belong to the part of the field that holds it. An `[Invariant]` on an item field is recorded as `matchedInvariant`, not here. |
| `fields[].matched` | *Matched lists*, when declared (`[Matched]` on a localized `Components<T>` field): `true` makes the field a matched list ([03](03-content-model.md#components)). Written only when declared, so a model without it keeps its manifest byte for byte. Allowed on a localized `Components<T>` field of a page, entry or asset, or a localized standalone component; on a field that isn't a localized `Components<T>` field, on a type whose entries have no languages, or inside a component or plain object that is only ever embedded it is `ARN0046` |
| `fields[].matchedInvariant` | *Matched lists*, when declared (`[Invariant]` on a field of an embedded component or a plain object in a list, or a plain object reachable from a component type): an item field that is the same in every language of its matched list. It is a member of its own because `localized: false` means the invariant part on a standalone component's field. Written only when declared, so a model without it keeps its manifest byte for byte. Outside a matched list it does nothing, and the generator warns (`ARN0047`) for a site's own component or plain object type that is not an item of any matched list anywhere in the model; a type used correctly in one matched list somewhere is not warned about when it is also used in an ordinary list. A package's own build never reports that warning, and a site never reports it about a package's type. A plain object field held only directly by an entry, page or asset, in no list and reachable from no component type, is still `ARN0021` |
| `fields[].default` | The value a field has when nothing set it, in wire form (`"Welcome"`, `0`, `false`, the empty rich-text document, `[]` for lists, an array for a list with `[Default(…)]`, an object of its fields' defaults for a plain object with `= new()`), or `null` when the field has no default (required and nullable fields). `[Default(…)]` takes a value the manifest records for a compiled assembly, and a site's own types may use it too. |
| `fields[].constraints` | Only the declared ones: `minLength`, `maxLength` (text, in characters), `min`, `max` (numbers and decimals), *M2* `pattern` (text, a .NET regular expression, except that `$` is the end of the text: .NET's own also matches before a final newline. In multiline mode (`(?m)`, or `(?m:…)` for one group) it is the end of a line. For that, a value that ends with a line break is matched against a pattern with a `$` as it is and with one more after it, and both must match, so a pattern that counts or forbids line breaks in a row may judge it wrongly; `\z` is always exact), `maxItems` (`refs`, `components` and `list`), `unique: true` (text, number, decimal, enum, slug or date fields of entry types). On a `list`, all but `maxItems` apply to each item. Enforced when a publish is validated. A pattern is matched with .NET's backtracking engine, which can take exponential time on some patterns and texts, so a match has a limit: 250 ms, then once more with 1 s, since a busy machine can pause a match that is fast. A value whose match reaches both limits is refused with a message that the check took too long, not that it doesn't match. The second tries of one pattern in one operation share about a second (never more than two); once it is spent, 250 ms a match alone decides for that pattern. A text over its `maxLength` isn't matched, so declare one beside a pattern that can be slow. |
| `fields[].builtIn` | `true` for fields Aronia adds (the page `slug`), which have no C# property |
| `fields[].targets` | *M2*, `ref`, `refs` and `asset` only: the type keys the reference may point to. An interface (`Ref<IPage>`) expands to every type implementing it. |
| `fields[].components` | *M2*, `component`, `components` and (when it allows any) `richText`: the component type keys allowed, from the interface in `Components<T>`/`RichText<T>` or from `[AllowComponents<…>]` |
| `fields[].object` | *M2*, `object` and `objects`: the plain object's name in `objects[]` |
| `fields[].interface` | *M9-B1*, a reference or component field declared with an interface (`Ref<IPage>`, `Components<ISection>`; not `IEntry`, `IComponent` or an `[AllowComponents<…>]` set): its name in `interfaces[]` |
| `fields[].allow` | *M2*, `richText` with `[RichText(Allow = …)]`: the `nodes` and `marks` the field allows (text, list items, table rows and cells come with their parents) |
| `fields[].enum` | *M2*, `enum` only: the enum's name in `enums[]` |
| `fields[].item` | *M2*, `list` only: the items' `kind`, `format` (and `enum`) |
| `fields[].requiresPermission` | *M2*, when declared: the `IPermission` type's name |
| `fields[].visibility` | *As built (M20-B)*, when declared: who reads the field on the Query API (`signedIn`, group names, or `nobody`), sorted |
| `fields[].renamedFrom` | *M2*, when declared: the field's earlier keys (`[RenamedFrom("title")]`); stored values under them read as the field, and the Query API and codegen serve them as deprecated aliases |
| `fields[].retired` | *M2*, `true` on a `[Retired]` field: read-only, still served and marked deprecated, never required, and its values never checked (nor is any field inside it) |
| `fields[].filterable`, `fields[].sortable` | *M2*, `true` with `[Filterable]`/`[Sortable]`: the schema plan keeps an expression index for the field (`ARN0007` for kinds that can't be indexed) |
| `interfaces[]` | *M9-B1*, when fields are declared with interfaces: each interface (other than `IEntry`) a `Ref<T>`, `Refs<T>`, `Asset<T>`, `Component<T>` or `Components<T>` field names, sorted by `name` (its C# name; two of one name in different namespaces is `ARN0027`), with `kind` (`entry`, or `component` for a component field's), `types` (the type keys implementing it) and `fields` (the keys every one of them has with the same kind and shape). GraphQL makes an entry interface an interface with those fields and a component interface a union. |
| `enums[]` | *M2*: enum types used by fields, sorted by `name`, each with `values` (member keys in declaration order) and, when members were renamed, `renamedFrom` (earlier keys by current key) |
| `objects[]` | *M2*: plain object types (records without a type key, such as `SeoMeta`), sorted by `name`, each with `name` (the C# name, unique in the model, `ARN0022`) and `fields[]` as above |
| `visibilityGroups[]` | *As built (M20-A)*, when the model declares any (a model without groups keeps its manifest): the declared visibility groups, sorted by `key`, each with `label`, `description` and `renamedFrom` when declared |

**Wire forms per kind**, used for defaults here and for values on every API:

| Kind | JSON | Notes |
|---|---|---|
| `text`, `slug` | string | A slug is lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit (`hello-world`, `reports_2023_q4`, `a--b`); `.` and upper case are refused, checked at publish |
| `number` | number | `int32` and `int64` are whole numbers |
| `boolean` | `true` / `false` | |
| `date` | `"YYYY-MM-DD"` | |
| `time` | `"HH:mm:ss"` | Fractions only when present (`"09:30:15.5"`). `"HH:mm"` is accepted as input. |
| `instant` | `"2027-03-01T09:30:00Z"` | Input needs an offset; it is stored and returned in UTC with `Z` |
| `richText` | ProseMirror-shaped document | [07 Frontend](07-frontend.md#rich-text). Internal links store `{ "ref": { "id", "type" } }` with optional `anchor` and `query` (no `#`, whitespace, control characters, `(`, `)`, `<` or `>`, and no `#` or `?` prefix); reads add a resolved `url` beside `ref`, ignored on input. |
| `ref`, `asset` | `{ "id": "…", "type": "author" }` | Input also accepts a plain id or a returned stub (`sys` is ignored). Returned as a [stub](06-api.md#entries-components-and-references-on-the-wire). |
| `refs` | a list of references | Never null; `[]` when empty |
| `link` | `{ "kind": "internal", "ref": {…}, "anchor": null, "query": null }` or `{ "kind": "external", "href": "https://…" }` | Returned with a resolved `url` (and the internal link's `ref` as a stub); `url` is ignored on input |
| `component` | `{ "key": "7Hq2", "type": "hero", "fields": {…} }`, or `{ "key", "type", "ref": "…" }` for a shared one | Returned as `{ key, type, sys: { ref }, fields }`, a shared component resolved to its entry's fields, its `sys` also carrying `locale` (the locale of its document as read) while it is live |
| `objects` | a list of `{ "key": "a1B2", "fields": {…} }` | Never null. Keys are generated when missing and unique within the part, across every list and component in it (`fieldInvalid`: "The item key …", "The component key …", or "The key …" when an item and a component share it, "… is used more than once"). A field of the object given on the item instead of in `fields` is refused with a hint to move it. A patch sends the list whole (paths into items by key come later). |
| `components` | a list of components | Never null |
| `object` | an object with every field of the plain object | Missing fields take their defaults on input |

### What this version supports

The model the generator accepts today is the M1 slice plus M2's model breadth; the rest of this page describes where
it is going.

- **Kinds:** `string`, `int`, `long`, `double`, `decimal`, `bool`, `DateOnly`, `TimeOnly`, `DateTimeOffset`, enums,
  `Slug`, `GeoPoint`, `JsonElement` (`ARN0023` warns; silence it per project with `NoWarn` when it is deliberate),
  `RichText` and `RichText<T>` (with component nodes), `Link`, `Ref<T>`, `Refs<T>`, `Asset<T>`, `Component<T>`,
  `Components<T>`, `IReadOnlyList<T>` of the primitives (strings, numbers, decimals, booleans, dates and times, enums,
  `Slug`, `GeoPoint`), plain records declared in the model assembly (nullable or not), and `IReadOnlyList<T>` of a
  plain record (the `objects` kind; lists are never nullable). Anything else is `ARN0001`. The C# value of a list of
  plain objects has no keys: a typed write gives its items new ones.
- **Wire forms of the M2-C kinds:** `decimal` is a string in invariant culture without an exponent or trailing zeros
  (`"19.9"`; a JSON number is accepted as input; a value with more significant digits than `decimal` holds, 28, is
  refused rather than rounded, and `[Range]` compares decimals exactly); `enum` is a member's key, its camelCase name or its `[EnumKey("csharp")]`; `geo` is
  `{ "lat", "lng" }` in range; `json` is any JSON value (JSON's `null` is no value); `list` is an array of item values.
  A component node in rich text is `{ "type": "component", "attrs": { "key", "componentType", "fields" } }` at the top
  level of the document.
- **Attributes:** `[Page]`, `[Entry]`, `[Component]` (with `Standalone`), `[Asset]`, `[Site]` and `[Fallback]`,
  `[Title]`, `[Localized]`, `[Invariant]`, `[Matched]`, `[MaxLength]`, `[MinLength]`, `[Range]`, `[Pattern]`, `[MaxItems]`,
  `[Unique]`, `[AllowComponents<…>]` (up to six types; on component fields and rich text), `[ChildTypes<…>]` and
  `[ParentTypes<…>]` (up to four types, repeatable), `[LeafPage]`, `[AllowedIn<…>]` (sites), `[Computed]`,
  `[Singleton]` (with `Key`), `[RichText(Allow = …)]`, `[Site(…, FallbackRouting = …, FieldFallback = …)]`,
  `[RenamedFrom]` (on enum members: stored values and input with an earlier key read and save as the current key; on
  fields and types: see [Schema migrations](#schema-migrations)), `[Retired]`, `[Filterable]`, `[Sortable]`,
  `StartingContent<T>` (a static property of starting field values, written into the manifest) and
  `[RequiresPermission<T>]` (recorded in the manifest; enforced with authorization, M3). Interfaces: `ITerm<T>` (a built-in `parent`) and
  `IPermission`. A standalone component type may be `[Localized]`.
- **C# values:** `Ref<T>`/`Asset<T>` hold an id (`new Ref<Author>(id)`, or a `Guid` directly); `Refs<T>` and
  `Components<T>` are collections (`[]`, `[id1, id2]`); a component is `new Component<ISection>(new Hero { … })`
  (an optional key as the second argument) or `Component<ISection>.Shared<Hero>(entryId)`; `Link.Internal(id,
  anchor, query)` or `Link.External(href)`. The generated serializers write these in the stored form above; the
  domain core fills in reference types and component keys when they are saved.
- **Built-in asset types** live in `Aronia.Assets` (`Image`, `Video`, `Audio`, `File`; their own namespace so `File`
  never shadows `System.IO.File`). A model's manifest includes one when a field references it or an interface it
  implements (`Asset<Image>`, `Asset<IImage>`). They carry localized `alt`/`title` and `caption` fields and, as built
  (M6-A), the invariant `blob` field: C# `AssetBlob` (`Sha256`, `Name`, `FocalPoint`, and `MediaType`, `Size`,
  `Width`, `Height`, `Duration` filled in from the upload), manifest kind `blob`, TS `Aronia.AssetBlob`. Only asset
  types hold one, named `Blob` (ARN0011). `[ImagePreset]` takes `Formats` (`ImageFormat.Webp`, `Jpeg`, `Png`; WebP then
  JPEG by default), and the manifest's presets carry `formats`.
- **Localization:** a type with localized fields has an invariant part and a variant per locale
  ([03](03-content-model.md#invariant-part-and-variants)); a type without them has only an invariant part, served in
  every locale of its sites. The built-in `slug` follows the type's localization.
- **Routes:** every builder step of [route patterns](03-content-model.md#route-patterns): tree pages
  (`.Parent().Slug()`, also the default), mounts (`.MountedAt<TSettings>(s => s.Page)`, where `TSettings` is a
  `[Singleton]` entry type and the field a `Ref<T>` to tree pages), literals, field segments and segments from a
  referenced entry ([03, as built](03-content-model.md#as-built-m2-d)). A site has one root page, at the locale prefix
  (`/`, `/en`, or `/` for the default locale with `localePrefixExceptDefault`).
- **Rich text:** `[RichText(Allow = RichTextFeatures.Paragraph | RichTextFeatures.Bold | …)]` restricts a field's
  nodes and marks (`RichTextFeatures.Basic` is paragraphs, bold, italic and links); anything else is refused when saved
  (`fieldInvalid`, pointing at the node or mark), and when published, for a document saved before the field allowed less.
- **Built-in navigation types** (`Aronia.Navigation`): `Redirect` (manual redirects, including 410 gone with no
  target) and `Menu` (a keyed singleton with nested `MenuItem` components) are part of every model with page types,
  unless it declares a type with their key.
- **Sites** are declared in the model assembly (`[Site("main", "en")] public sealed partial class MainSite : ISite;`),
  so the manifest can list them. The host serves them with `AddSite<MainSite>()`; host names stay in configuration.
- **The model class:** one per model assembly, `public sealed partial class SiteModel : IContentModel;`. The
  generator implements it with the manifest, the registry and per-type serializers (component types included:
  `SiteModel.Model.Find<Hero>()`), with no runtime reflection. `[ContentModel(Include = typeof(…), Except = […])]`
  adds a package assembly's content types to its model and leaves component types out, and
  `[AllowedIn(typeof(…), typeof(Site)…)]` on the model class limits a package's type to some of the model's sites
  ([Content types from packages](#content-types-from-packages)).
- **Schema plans** (M2-E) cover every step below, with each step's data actions, an analysis of stored content and
  the environment policy for destructive steps; see [Applying plans](#applying-plans) for what is built.

## Schema migrations

The database stores the history of applied manifests (`schema_revisions`). A **schema plan** is the diff between the
applied manifest and the code's manifest.

| Change | Plan step | Data effect | For consumers |
|---|---|---|---|
| Add type, add optional field | `addType`, `addField` | None (indexes for `[Filterable]`/`[Sortable]` fields are created; a new `[Sortable]` text field's key is filled on existing documents) | Safe |
| Add required field | `addField` + default | Needs a default (applied when reading old versions) or a content migration that backfills it | Safe |
| Make an optional field required | `require` | Publishing validates it from then on. Existing published values may still be null until a migration backfills them: the plan lists the entries, apart from those where the value is only missing inside a retired field. For a reference, asset or link field it also lists the published entries whose reference publishing would then refuse ([03](03-content-model.md#references)), judged with the visibilities the plan leaves (its group renames and type minimums): those whose target won't be live in a site and locale where the entry that holds it is served (`requiredRefNotLive`), and those whose live target has fewer readers than the entry that holds it (`referenceRestricted`, [09](09-security.md#visibility-m20)). What published entries point to in a reference, asset or link field can't be unpublished or deleted from then on, without anything being published again; the step's description says so. A plain object's field has the step too, naming the `object`. | Breaking |
| Rename a field (`[RenamedFrom]`) | `rename` | The type's published and draft documents are projected again under the new key, so filters, sorts and the field's index (which read the current key) see documents published before; a `[Sortable]` text field's keys and key index move to the new key, and earlier keys are still read when keys are rebuilt. For a component type's field, so are the documents of every type that embeds it, at any depth, and for a plain object's field those of every type that holds the object, in objects, lists, components and rich text, so stored documents are what a fresh database would hold. Drafts and versions are read through the key history. | Safe while `[RenamedFrom]` stays: the old key is served as a deprecated alias (nested fields of objects and components too, in rich text as well). Removing the attribute is breaking; that `alterField` step rewrites drafts and documents under the new key (a plain object's field has the step too, naming the `object`), and versions stay readable through the history. An older host reads a renamed field of a type or component beside a newer one, and what it writes stores documents and sort keys under the new key, but it can't run beside a plain object's rename (below). A plain object has no key of its own: a plan matches its class to the applied one through the fields that hold it ([below](#reading-old-versions)), so renaming the class in the same deploy as its field changes nothing here. |
| Use a renamed field's earlier key for a new field, in a deploy after the rename (or rename another field to it) | `addField`, `rename` | What is stored under the key from before is the renamed field's, wherever it is read ([below](#reading-old-versions)); the new field starts empty. Drafts are rewritten and documents projected again, so nothing of the old field is left under the key. The step says whose the older values are. A plain object's or component's field, and a component type's key, go the same way. | Breaking for a consumer that still reads the alias: the key is the new field's. An older host goes on beside it, except one from before the rename, which has the key for the renamed field |
| Rename a field and use its key for a new one in **one** deploy | `unsupported` | Nothing stored tells whose the values are, nor this from a new field that names a kept one with `[RenamedFrom]`, so both are refused, whatever is stored. Deploy the rename first, and add the new field in a later deploy (every environment needs both deploys, one after the other); or, if the kept key is still the same field, take the attribute off the other one. | Safe as two deploys |
| Rename an enum member (`[RenamedFrom]`) | `rename` | The documents of each type with a field, a list or a computed value of the enum are projected again, once per type, so filters, sorts and counts find entries published before under the new key; drafts and versions are read through the key history. For a member inside a component or a plain object, the documents of every type that embeds the component or holds the object are projected again too, so they hold the new member as a fresh database would. A type whose route pattern has a segment from the field gets its routes recomputed as well, as for a changed route pattern: its pages' URLs take the new member when the plan is applied, the old paths redirect, and a path another page holds refuses the plan (`routeTaken`, or `breaksScheduled` for one a scheduled changeset takes). The step's description says that the URLs move. | Breaking: responses carry the new member, with no alias for the old one, and a filter on the old one is refused. Input may still name it while `[RenamedFrom]` stays. URLs that move are safe: the old ones redirect. An older host can't run beside it. |
| Add `[RenamedFrom]` to an enum member in a deploy after the one that removed the member it names | `rename` | As when both come in one deploy: from then on what is still stored under the removed member's key reads as the new member, so the same documents are projected again and the same routes recomputed; a path another page has been published at since refuses the plan (`routeTaken`). There is a step for each field where a version, a draft or (for a computed value) a document has a value that read as the removed member, and none in the deploys after. A key stored while the field was of another enum, or while it was another member's, isn't the new member's ([below](#reading-old-versions)). A member that comes back after the one it was renamed to was removed has an `alterField` step that projects the documents again in the same way. | Safe when the model already had the new member: the breaking change came with the deploy that replaced the old one, and an older host goes on beside this one. When the new member comes in the same deploy as the attribute, as for any added member |
| Use a renamed enum member's earlier key for another member, in a deploy after the rename | `alterField` | What is stored under the key from before is the renamed member's, wherever it is read ([below](#reading-old-versions)). Drafts are rewritten; documents hold the renamed member since the rename. The step says whose the older values are. In a component or a plain object it is the same. A field that moves to another enum keeps what it held as the members it had: where a key stored in it would read as another member there, the plan has the same step. | Breaking, as for any added member. An older host can't run beside it. |
| Rename an enum member and use its key for a new one in **one** deploy | `alterField` | The kept key keeps its values, and the member with the attribute starts with none: one value can't be both. The step says to deploy the rename first when it was one. | Breaking, as for any added member |
| Rename a type (`[RenamedFrom]`) | `rename` | Entries, documents and anchor keys move to the new key, and its field indexes are recreated. A component type's embedded instances are rewritten in drafts and documents, and read through the history in versions, whichever of the component, the components around it and the embedding type the same plan renames. | Breaking: documents, reference stubs and embedded components carry the type key. Input may name the old key while `[RenamedFrom]` stays. |
| Add `[RenamedFrom]` to a component type in a deploy after the one that removed the type it names, or in that one when the type naming it was there already | `rename`, or `unsupported` | As when a component type is renamed: embedded components still stored as the removed type are the new one's, in versions, drafts and documents, and the drafts and documents of every type that accepts the new one are rewritten (one that accepts neither any more keeps the old key in its documents until they are projected again). The attribute names the key the removed type had last. A field the new type lacks goes from those components (a destructive `prune` step). `unsupported` where a value could read as something else ([below](#reading-old-versions)). There are no steps when no version or draft holds such a component. An entry or page type has no such step: it isn't removed while it has entries. | Safe when the model already had the type with the attribute and nothing is pruned: an older host goes on beside this one. When it comes in the same deploy as the attribute, as for a renamed type |
| Any kind change (`string → richText`, `Ref → Refs`, split, merge) | Add a new field, a `ContentMigration`, then `retire` the old one | New drafts in a migration changeset. Changing the field itself is an `unsupported` step, in a plain object as in a type or component (the step names the `object`), also when the class or the field is renamed in the same plan. Lossless kind changes may become automatic read-time conversions after v1. | Safe, if done as expand/contract |
| `invariant → localized` | `localize` | Reads fall back to the invariant value (published, and an unpublished draft change) until a variant sets its own. When the type gains its first localized field, every entry gets a variant per locale holding the values, published where the entry is (`createVariants`) | Safe |
| `localized → invariant` | needs a `ContentMigration` | Choose which locale's value wins | Safe |
| Turn `[Matched]` on an existing field, or an item's `[Invariant]` on a field reached from matched lists in both the applied and new model (directly or nested) | `unsupported` | None: the plan refuses the step while existing languages may have different items or values, until `entries.alignList` can bring them in line (it is not built yet); it never treats the lists as aligned. A new matched field, a component type newly allowed in a matched list, an `[Invariant]` added to a component held only by ordinary lists, and a plain object class whose only new holding field starts empty are allowed, because no stored items could differ. A matched list replaced by a new matched field is not paired with the old one, so the new field starts empty. The step's hint says to take the attribute away again or put it on a new field and move the content there; from a package it says to go back to the package's earlier version | Safe once the languages are aligned |
| Turn `[Matched]` or an item's `[Invariant]` off | `alterField` | None: stored lists and values stay as they are, and each language's list or value becomes independent | Safe |
| Retire a field (`[Retired]`) | `retire` | The data stays, and holds nothing back (but for a text its index can't hold, [below](#retired-fields-that-are-still-needed)): a value that breaks a rule of the field, or of a field inside it (a constraint, a missing required value, `[Unique]`, a type, target, node or mark it doesn't allow), is published as before, and a reference in it needs no live target, also where a field inside it is required, from when the step is applied (the generated types don't change, so such a required reference can read as `null` where its type isn't nullable). The exception is a shared component in it, which is part of the entry and is always required: it can't be unpublished or deleted while the entry is published. The field is read-only and still served, marked deprecated: at any depth (inside a plain object, a list of them or a component), whether a write names its path or a whole value around it. Writing back the value it has is accepted, a whole value written without it keeps it, and copies and synced new entries leave it out. When new content still needs the field, the step says so ([below](#retired-fields-that-are-still-needed)). | Safe until pruned |
| Retire a type (`[Retired]`) | `retire` | No new entries. Refused while live entries exist (unpublish them, or delete them with a migration, first). When pages of another type still need the type, the step says so ([below](#retired-fields-that-are-still-needed)). | Safe until pruned |
| Remove a field or type from the code | `prune` | Removes the field's values from drafts and documents (versions keep their history, and reads and writes drop the pruned key) and its reference-index rows; a type needs no active entries. A component type's or plain object type's field goes from every embedded instance too. When a field names more than one of the removed ones with `[RenamedFrom]`, it takes the first one's values and the others are pruned. Not destructive when nothing is stored, nested values and earlier keys (of the field and of the fields that hold it) included. A field added later under the same key starts empty. A property renamed without `[RenamedFrom]` plans as an `addField` and this `prune`; when exactly one field added to the type has the removed field's definition apart from its key, and no other removed field has it, the step's description names that field and the `[RenamedFrom]` that would keep the values (a hint only: the plan stays an add and a prune). | Breaking |
| Add or remove `[Filterable]`/`[Sortable]` | `index` | Creates or drops the expression index while the plan is applied (a `[Sortable]` text field's index is on its stored key in `sort_keys`, `COLLATE "C"` on Postgres and `BINARY` on SQLite, then the entry id; a field that is also `[Filterable]` keeps its value index). Adding or removing `[Sortable]` on a text field also refreshes that type's document keys in batches; removing is breaking for queries that filter or sort on it. A step that makes a value index, whatever its kind, is refused while a published entry has a text in the field longer than an index holds (2 048 bytes), since the index couldn't be made without it: the step lists the entries, and its description, which a host that doesn't start prints, names the first of them. Shorten and publish them on a host with the applied model, then deploy; leave the attribute that makes the value index (`[Filterable]`, or `[Sortable]` on a slug) off a field that is retired already. A computed value of the applied model with the field's key counts too, since the value index is made of the documents before they are projected again: add it in the deploy after. On Postgres the index can't be made either while something from before a text was shortened is open, a read of this database or a transaction that writes in any database of the server (`concurrentChange`, or a host that doesn't start and says so): wait for it to end. Building large indexes concurrently as a background job comes after v1. | Removing is breaking for queries that filter or sort on it |
| Change a route pattern | `route` | Recomputes the route of every live page of the type through the publishing pipeline: collisions are refused, old paths become redirects, reference prefixes move in one row each. Switching between tree pages and a collection needs a migration. | Safe (old URLs redirect) |
| Tighten a constraint, allowed types or nodes, enum members, tree rules or allowed sites | `alterField`, `alterType` | None: the plan lists the published entries the new rules refuse (`affected`, `affectedCount`; for a new `[Unique]`, the entries sharing a value); they keep their values, and are served with them, until the part that holds one is published again, which is refused (`fieldInvalid`, naming the component, the node or mark, or the reference) until the value is changed or removed. For fewer allowed types, targets, nodes or marks too, in rich text and inside components; a reference counts by the type its target has now, whatever type is stored with it, so a type renamed is the same type, also after its earlier key is given to a new type. A retired field, and every field inside one, is left out of this: its values are neither listed nor refused, whatever the rule, since nobody can change them. Making it writable again brings the rules back, and that `alterField` step lists the entries whose values publishing then refuses, at any depth: values that break a rule, required ones missing inside it (for the field itself when it is required, the `require` step beside it lists them), required references inside it whose target, judged once the plan is applied, isn't live or has fewer readers than the entry that holds it (`requiredRefNotLive`, `referenceRestricted`; the field's own are the `require` step's too) and shared `[Unique]` values. References in it that are required keep their targets live again from then on. Moving, unpublishing, deleting and restoring an entry publish none of its values and aren't refused, nor is a plan that moves its URL. A component's field lists its shared entries and every entry that embeds such a component, once each, and values are found under each key the field and those around it have been read by, as each locale reads them. A plain object's field has the step a type's field has, naming the `object`, when stored values can break the change (a tighter constraint, a new format, fewer allowed types, nodes or enum members) or front ends can (more allowed types or enum members, null allowed or not), or when it is made writable again, and lists the entries wherever the object is; its other changes (a default, a looser constraint, a permission, retiring it) are only part of the step of the fields of types and components that hold the object directly | Safe, except removed types and enum members removed or added (breaking: a front end may handle each member). An older host can't run beside an enum's change (members added, removed or renamed) |
| Make a type a singleton | `alterType` | Records each entry's singleton key; refused while a site has more than one, or a key is longer than an index holds (2 048 bytes; the entries are listed) | Safe |
| Change computed values (not their rules, which are an `alterField` as a field's are) or the title field; for a type without `[Title]`, change which text fields name its entries (add, remove, retire or reorder one, or give it a visibility or a permission) | `alterType` | Projects the type's published and draft documents again | Removing a computed value is breaking |
| Change a type's starting content (`StartingContent<T>`) | none | The manifest hash changes; nothing stored changes (existing entries never get it, and only `entries.create` applies it to a new one) | Safe |
| Change a site's URL strategy | `alterSite` | Recomputes every route of the site: its pages, the reference prefixes they hang off and its drafts' routes in every layer. The old paths redirect | Breaking: every URL of the site can move |
| Change a site's fallback-routing mode or fallback chains | `alterSite` | Recomputes the site's routes (fallback routes appear or go) | Safe |
| Change a site's default locale (its first) | `alterSite` | As for the URL strategy: the pages of the old default locale move under its prefix, those of the new one out from under theirs, and the old paths redirect. Like every reroute, it is one transaction over the whole site, not a chunked run. A redirect stored in one locale still answers a path that now names another (`resolve` without a locale falls back to it), so manual redirects keep working | Breaking: URLs of two locales move |
| Add a site | `addSite` | Records the site; its routes come as its pages are published. When it brings a locale no applied site had, the documents of every type without variants allowed in it are projected again (`rebuildDocuments`), so shared entries without variants are live in the new locale at once (by id, in listings, as expansions, and as drafts for `entries.search`), as for a locale added to a site | Safe |
| Remove a site | `removeSite` | Refused while anything of it is live or scheduled, or an entry outside it refers to one of its entries; otherwise deletes everything of it, see [Removing a site](#removing-a-site). Not destructive when nothing is stored for it | Breaking for the site's consumers (its tokens are revoked) |
| Add a locale to a site | `alterSite` | Recomputes the site's routes; for an added locale, the documents of every type without variants allowed in the site are projected again first (`rebuildDocuments`), so those entries, a mount's settings among them, are live there at once. One transaction over the site, as above | Safe |
| Add a visibility group, rename one (`RenamedFrom` on `[VisibilityGroup]`) | `addGroup`, `rename` | A rename rewrites entries' and read tokens' visibility under the new name | Safe |
| Remove a visibility group | `prune` | Refused while an entry's visibility, a type, a field or a read token names it (the plan lists them; *as built (M20-A)*: entries, through the `groupInUse` check, and a type through the generator); never by dropping the level, so a schema change can't make content more public | Breaking for read tokens and front ends that name it |
| Add, change or remove a type's `[Visibility]` minimum | `alterType` | Recomputes the type's entries' effective visibility and their subtrees, with the events and cache tags a publish has (the `recomputeVisibility` action) | Narrowing is safe; widening is reported in the plan as the entries it makes readable to more readers, and needs `allowDestructive` |

### Retired fields that are still needed

Nobody can set a retired field, so new content can't have a value there. That holds nothing back, except where the value is
needed for something other than the field's own rules:

| The retired field | What it holds back |
|---|---|
| A field the route pattern uses, a reference included | A page without a value can't be published: every new page, and copies |
| The field a pattern takes from a referenced entry | A page that refers to an entry without a value, so to any new one |
| The reference a collection is mounted by | Every page of the collection, in a site where the reference is empty |
| A singleton's `Key` | No new one can be created |
| A `[Filterable]` text or slug, or a `[Sortable]` slug | A page or entry whose draft, from before the field was retired, has a text there of more than 2 048 bytes that isn't what is published: discard the draft, or leave the attributes that index it off the field. A longer text that is published already is published again |

Nobody can create an entry of a retired type either, and none is live when it is retired, so a whole type can be needed too:

| The retired type | What it holds back |
|---|---|
| The settings type a collection is mounted by (`.MountedAt<T>`) | Every page of the collection, in a site without live settings |
| Every page type that mount can point to | The same, in a site without such a page |
| Every type the reference of a segment can point to | Every page of the collection that has no published entry to refer to. While one of the types isn't retired, nothing is said: pages can refer to that one |

The build warns of it (`ARN0040`), and so do the descriptions of the plan's steps that make it so (`retire`, `route`, `addType`, and
`alterType` for a singleton or a type brought back), for a manifest that came another way. When a page's URL can't be made or a singleton
can't be created for it, the problem's hint names what is retired: the field, the field of each type a segment's reference can point to, or
the type a mount needs. Take the field out of the pattern first (the old URLs redirect), then retire it. It is a warning and
the plan isn't refused, because entries that have the value publish and change as before: a collection that only keeps its old pages,
or one mounted in every site that has it, works. In a project where warnings are errors, `NoWarn` with `ARN0040` keeps such a model
(`#pragma` doesn't silence the generator's diagnostics). A retired type gets no new entries, so nothing is said of what
its own pattern or key needs; what other types need of it is said of the type, not of its fields.
A retired `[Title]` or `[Unique]` field holds nothing back: a new entry has no title from it, and the value isn't checked.

### Removing a site

A site removed from the code (`AddSite<T>()` gone, with its `Aronia:Sites:{site}` configuration in the same deploy) plans a
`removeSite` step. Its analysis reads storage, and the step is refused (`notSupported`, so a host that would start with it
doesn't start) while:

- any of the site's entries is live in some locale: unpublish them first, through a changeset and its review as usual;
- a changeset that is scheduled or publishing holds one of its entries: unschedule it first (an actor whose grants limit what they read sees the scheduled changesets they see named, and how many others there are without their ids);
- an entry outside the site (a shared one: a site's entries may refer only to their own site's and to shared ones) refers
  to one of its entries, in its draft or its published state: point it elsewhere first;
- a shared entry has variants in a locale the site was the last to have (removing a locale isn't supported yet).

Otherwise the step is destructive (`allowDestructive`, and outside development the approved plan's hash, as for every
destructive step) and its description and `removal` list what goes, which the dry run shows; `removal.changesets` leaves out changesets the actor doesn't see. What the plan's hash (and so
an approval, and a dry run's confirm token) binds to is the removal itself (the site, and the locales that go with it), not
the counts, which change as people work (an autosave's checkpoint, a preview token): applying it removes everything of
the site whatever they say, and the refusals above are what decide it. Applying checks the references again where it
writes, after locking the site's entries so no other writer can refer to one until it commits (a draft write takes neither
the publish lock nor the entry it refers to), and refuses the same way when one appeared since the analysis. What goes:
the site's entries with their drafts, versions, checkpoints, parts, documents, routes and route history, redirects,
drafted places, leases, find keys, search documents and sync bookkeeping; their drafts and changes in changesets still
under way (the changesets stay, with what they hold of other sites and shared entries, and lose an approval as after any
content change; a changeset left empty can be abandoned), and the history rows finished changesets kept of them. Read and
preview tokens for the site that haven't expired are revoked (with the tokens made from them, and the approvals given with
them voided; `token.revoked` for each), grants limited to the site or to a subtree in it are removed (`user.rolesChanged`
for each user and source, as for any change of grants), and webhooks stop filtering on it: one filtered to the
site alone is disabled with the reason and keeps its filter, so enabling it again never widens it to every site. Shared
entries' documents in a locale no remaining site has go, with the locale's row. Files stay with their assets (shared);
`blobs.collect` takes those nothing refers to any more. Purges carry `s:{site}`, `x:{site}` and the site's `r:{site}:{locale}`;
`tree_versions` keeps counting, so a site of the same id added later never matches an old tree cursor.

When nothing is stored for the site, the step isn't destructive and startup applies it.

### Expand/contract for consumers

Front ends are deployed separately, with types generated from an older manifest, so a change that is safe for storage
can still break them. Schema changes therefore follow expand/contract ([ADR 0021](../adr/0021-schema-expand-contract.md)):

- Every plan step is classified as `consumerSafe` or `consumerBreaking` (the last column above). `aronia schema plan`
  shows the classification next to the data effect, and the environment policy can require approval for breaking
  steps.
- Renamed keys stay available as deprecated aliases, and retired fields stay readable and deprecated, so a front end
  built against the previous manifest keeps working until the developer contracts.
- Codegen marks deprecated fields `@deprecated`, so editors and linters show what to move off.
- Every Query API response carries a `Aronia-Schema` header with the manifest hash that shaped it.

### Reading old versions

Versions are never rewritten. Each version records the schema hash it was written under. Reading it applies the
**rename map and defaults** from the manifest history.

The rename map is the **key history**: each schema revision records it (`schema_revisions.history`), cumulatively,
with every earlier key of a type, a field (of a type or a plain object) and an enum member, the field keys that were
pruned, and the keys that went from one field to another (with the revision of each change, and whose the values from before
it are). It is the one record that reads,
writes, alias serving and the planner use, so removing a `[RenamedFrom]` never hides a value stored under the old key,
a pruned value never comes back on the next publish, and a field added under a pruned key never inherits the old
values (a version written before the revision that added it doesn't count for it). Pruning a field prunes its
earlier keys with it (they no longer read as anything), and the same holds inside plain objects and components, whose
types keep their own pruned keys and re-added keys (as built, M3).

A key can **change hands**: a field is renamed, and a later deploy gives the key to a new field, or renames another field to it. A version
written before that has the renamed field's value under the key, and is read so: the version's schema hash says which revision it is from, and the history whose
the key was then. The value follows the field through its later renames, and is dropped once the field is pruned; a key can change hands any number of times. It is the
same in components, plain objects, lists and rich text, and for a component type's key that goes to another type. Drafts and documents say nothing of the
model they are from, so the plan that gives the key away rewrites them. `[RenamedFrom]` may stay on the renamed field or go: once the
key is another field's (or was one's that is pruned) the attribute doesn't claim it.

A **component type** that is removed leaves its record in the history, since components of it can still be stored (#419). They keep the key it had last, with their fields under the keys they were stored with, while the model lacks the
type. When it comes back they are its own again, read by the keys it had when it went, except that a field it comes back without is pruned (a destructive step where a value is stored). They become another type's when that one names the last key with `[RenamedFrom]`, or is renamed to it. A model that is exactly the manifest of an earlier revision (the same hash) is refused at startup as an older model when the changes since it aren't safe to run beside, as for a site's own types; putting a component type that was left out or removed back with the very same manifest is that case. Give the model another change so it is a new manifest, such as a new field, a `[RenamedFrom]` or a changed display label, or bring the type back under a new key with `[RenamedFrom]`.

Nothing stored says which of the two types wrote a component once both are one, so that is `unsupported` while any version or draft (a deleted entry's and a changeset's too, at any depth) has a component of the removed type, if

- either type has ever had a field key renamed, removed or used again, in this deploy too, or a field of the new one has `[RenamedFrom]`;
- a field both have is of another kind, plain object class or enum in the two; or
- an enum member's key in a field of either has gone to another member while the model had the type;

and also if the type was removed by a version of Aronia that kept no record of its fields. What happens to the members of its enums and to its plain object classes while the type is gone isn't recorded: don't use their keys again until its components are moved. Instead of the rename, bring the removed type back beside the other one, leave it out of `[RenamedFrom]`, and move its components with a content migration.

An **enum member's** key changes hands in the same way (#352): a version from before reads as the renamed member, in a field, a list, a component, a plain object or rich text, and the plan rewrites drafts.
The history says it for each field, not for the enum: a field can move from one enum to another, and enum classes can become one, and what a field held is always of the enum it had then. Two plain object
classes whose fields read a member's key differently don't become one: the plan refuses it, as for a field's key, unless the enum names the key with `[RenamedFrom]`, which makes it that member's in both.
Nor do the members the other enum renamed before the field moved to it count for what the field held (#402): a key that isn't a member there is a removed member's, as the plan's step says, and not the renamed one's that once had the same key.
It is served as it is stored until the entry is published again, which asks for a member the enum has. Only where the enum still names the key with `[RenamedFrom]` does it read as that member, and the plan has a `rename` step for it.
The attribute may come in a later deploy than the one that replaced the member (#406): it claims the key from then on, in versions, drafts and documents alike, unless the key has been another member's since. Versions and drafts
are read so at once, and the plan projects the documents. When the member is renamed once more, what is stored under the key follows it, also after the attribute is gone.
In a `[Unique]` field two published entries can then have the member; both stay as they are, and the rule is checked when one is published again.
A key that was renamed in an enum the field has left isn't in the field's history: if it becomes a member again in the enum the field has now, a document can keep what it held until its entry is published again.
Nor does an attribute in the new enum find what is stored under it when it names the member the key was renamed to: the entry is served as the new member, but filters and counts find it only when it has been published again.
Three things differ from a field. A member that takes the key back once the renamed one is gone has the values from before the rename again:
nothing else can. When the member that took the key is removed while the renamed one still names it with `[RenamedFrom]`, its values become the renamed one's, and the plan has a `rename` step that says so. And
when two new members name the key of one that goes in the same deploy, it is the last one's.

A plain object's class has no `[RenamedFrom]`: the
plan, the history and a host on an older model all match classes through the fields that hold them (a type's, a
component's or another object's, themselves matched by key or `[RenamedFrom]`), and never by what their fields look like. A
renamed class keeps its history, one class split in two gives it to both, and a field that takes another class
compares with the class it had, so a field only the earlier class has is a `prune`. A class only new fields hold starts
empty, and one no matched field holds goes by its name. When classes become one (a field that takes a class another field
already has is the same thing), a stored value doesn't say which of them it was written with, so the classes must have the same history: a key
that two of them have must be the same in each (a field, an earlier key of the same field, or a pruned one, used again in the same revisions if at all, and an enum member's key in a field both have).
Where one isn't, the plan has an `unsupported` step that names the classes and the key, whatever is stored. Renaming a field first doesn't help, since versions keep the
key: keep the classes apart, add new fields of the class they were to become, migrate the content with a content migration, then retire the old ones. `[RenamedFrom]` itself decides
only how long the old key is served as an alias and accepted in input. That is all v1 does at read time, and it's a cheap lookup.
Anything that changes a value's shape goes through a content migration. Schema migrations that rewrite published
bodies in place break the immutability of versions.

Published and draft documents are derived data. After a schema change they are rebuilt in the background, and each
document records its schema hash. Until a document is rebuilt, the Query API upgrades it when reading, with the same
rename map and defaults, so responses always have the shape of the **latest applied manifest**. The manifest history
is data in `schema_revisions`, so every replica can do this, including one still running older code. `[Computed]`
values keep their previous value until the rebuild.

### Content migrations

```csharp
public sealed class SplitAuthorName() : ContentMigration<Author>("2027-03-split-author-name")
{
    public override void Migrate(Author current, EntryPlan<Author> plan) =>
        plan.Set(a => a.Name, current.Name.Trim());
}

builder.AddAronia(cms => cms.AddContentModel<SiteModel>().AddSite<MainSite>().AddContentMigration<SplitAuthorName>());
```

A content migration produces drafts in a named **migration changeset** through the same typed plan builder that
module tools and tests use ([08 Agents](08-agents.md#typed-plans-in-c)). That changeset is validated, previewable,
and needs approval where the policy requires it, then publishes like any other. It is deterministic, so a dry run
shows exactly what will change. A migration never mutates history and never bypasses validation.

`migrations.run` (`POST migrations/{id}/run`, with `publish`) calls `Migrate` for every published entry
of the type (once per published variant for a type with localized fields; invariant fields are set from the first
locale), writes the resulting `set` steps into the changeset `UUIDv5(migrations, id)` of kind `migration` through
`plans.apply`, and publishes it when asked. A migration whose changeset published is recorded in `content_migrations`
and doesn't run again (`alreadyApplied`, naming its changeset only for an actor who sees it); one that didn't publish writes into the same open changeset when run again.

### Applying plans

- **Development:** non-destructive plans are applied automatically at startup and on hot reload. Destructive steps
  wait for `aronia schema apply --allow-destructive` (it asks in a terminal and refuses with `needs_confirmation`
  everywhere else).
- **Other environments:** non-destructive steps are applied at startup (expand). Retiring is safe for old code
  that is still running in a rolling deploy, because the data stays. Destructive steps (`prune`, and migrations
  that delete) run only as an approved plan with `aronia schema apply --plan <id>`. Approval binds to the plan's
  hash.
- **Startup never guesses.** If the code needs a step it isn't allowed to apply, the host refuses to start. The
  message names the step and the command to run; in development it also says that if `aronia dev` runs this database,
  `aronia dev --reset` starts over, losing all content, users, passkeys and tokens (never outside development).
- <a id="getters-that-throw"></a>**Getters that throw.** Where a plan projects a type's published documents again, the
  analysis computes every published entry's values first, as applying the plan would read them. A getter that throws on
  values the model takes refuses the step (`notSupported`): its description names the fields whose getters threw, how
  many entries fail, the first five of them and the exception's type, so `schema.plan`, a dry run and a host that
  doesn't start all say it in one go. Every type the analysis finds is in that one refusal, those a step shares too:
  each with its fields and count, and the first five types with ids and what their getter threw, cut at 200 characters.
  The exception's message is in the refusal of `schema.apply` alone, never in the plan, and it is withheld from an actor
  that doesn't get personal data or doesn't read the content of every site. Pages that the plan only routes again are computed as they are written: an apply or its dry run refuses with the
  same text, `schema.plan` doesn't list them, and where the analysis refuses the plan already they are first named on the next attempt. Entries whose values the model refuses or can't read don't count
  ([03](03-content-model.md#computed-values)). Correct and publish the entries on a host with the model that is applied
  now, or make the getter handle the value. Changing only a getter's body changes no manifest and builds nothing again,
  so a getter that starts to throw is found by the next plan that builds the type's documents, or by the next publish.
- **Judged by what is stored when it writes.** Whether a step removes anything, or is refused for what is stored, is asked
  while the plan holds the publish lock and the locks of every entry it touches. A draft that a replica with older code
  writes before that counts, so a removal that began as "no stored values" is destructive by then, and waits to be
  allowed. Such a replica isn't kept from making new entries meanwhile. So a step that removes something (a field's
  values, at any depth, a type's drafts, a site's entries, tokens, grants and webhook filters) also looks, in the
  removal itself, at what it removes: something made since the plan was judged rolls the whole plan back, and it is
  judged again from the start, up to four times, then `conflict`/`concurrentChange` with nothing changed. A field whose
  removal was allowed goes from new entries too. A step that only reshapes what is stored (a rename, at any depth, a key
  that isn't served any more) takes new entries along, and never has the plan judged again. The plan can't lock such an entry
  any more, so it reads its drafts for update: an edit that is being saved is waited for, and kept.
- **Rolling deploys.** The first replica with new code applies the allowed steps under an advisory lock. (This is about the content model; for a new version of Aronia itself, see
  [02](02-architecture.md#rolling-back-aronia).) A replica
  whose code manifest is an **ancestor** of the applied manifest (an older replica restarting mid-deploy) starts
  normally, as long as every step in between is expand-compatible: `addType`, `addField`, a field `rename`, `retire`,
  `localize` or an added `index`. A replica refuses to start (`unavailable`/`schemaAhead`, naming the changes) when its
  manifest has diverged from the applied history, or when a step it needs isn't applied.
  - **An older replica never erases newer data.** Reads hide fields its manifest doesn't know; writes carry them
    through unchanged: drafts keep their values (and keep them marked as changed), and a publish keeps them in the
    version. A field the newer manifest renamed (of any kind, an entry type's own or a component's) is read from its
    new key, and writing it is refused (`schemaAhead`), so the older code can't leave a stale value under the old
    key. A draft's value for it counts, whichever of the two keys the draft and the published version hold it under.
    A renamed enum *member* isn't a field's rename: nothing is read under another key for it. A plain object's renamed
    field has a `rename` step that names the `object` and isn't expand-compatible; a site-only host on the older
    model, which goes on anyway, reads it as missing.
  - **What an older replica writes is in the applied model's shape, once it has followed it.** Within ten seconds at
    most of another host applying a manifest, an older replica's published and draft documents, their sort keys and
    the search documents indexed from them store a renamed field under the applied key (with the applied model's
    fields inside components and plain objects too), and are stamped with the applied manifest's hash, so filters,
    sorts, counts and search on hosts on the applied model find what it wrote as if one of them had written it. Its
    own filters, sorts and counts read a field it has by its applied key as well, so it goes on finding it by the
    name its manifest gives. Versions and drafts keep the values as that model wrote them and are read through the
    key history; the reference index keeps the paths those values have. Until the replica has followed the applied
    manifest, a write is stored in its own shape even though the database has applied the newer one; that write,
    like a document stored before the plan that renamed the field projected the type's documents, is served whole
    through the alias, but filters, sorts, counts and search read the applied key and miss it until an edit and
    publish of the entry, or a plan that rebuilds the type's documents, projects it again.
  - **Nested fields go along with the value that holds them.** A write on an older replica that sends a whole component, plain object, list
    or rich text keeps the fields inside it that only the applied model has, as they are stored: for the same object, or for the item with the
    same `key` and type, also when it moved to another list. Sending back what was read works, since unknown fields that equal what is stored
    are taken as they are; one that is new or has another value is `unknownField`. Restoring a version, resolving a conflict,
    adding a locale and duplicating an entry carry them alike, from the version or the entry they copy. Matched-list carrying keeps
    such fields as [03](03-content-model.md#components) says. Object types are matched between the models through the
    fields that hold them, whatever their classes are called. An item of a whole field sent without a key takes the key
    of the item of the same type at its place (03), and with it that item's unknown fields.
  - **A replica that runs when another applies a newer model follows it too**, within ten seconds and without a restart. When every step
    since its own is expand-compatible it goes on as above. Otherwise it keeps reading, writes nothing, leaves background work to the replicas on the newer model
    and isn't ready. While it can't read the applied manifest at all it answers 503 for content
    ([02](02-architecture.md#hosts-on-an-older-model)).
  - **An older replica follows the applied model for what its own doesn't say**, from when it starts and while it runs. The Query API, typed reads and Razor pages on it leave out the fields its manifest doesn't know at every depth (an entry type's, a component's, a plain object's),
    and every field of a component or an entry of a type it doesn't know: a reference to such an entry is a stub, expanded
    or not, and a listing of every type has it with empty `fields`. A field goes to the readers **both** models admit
    ([09](09-security.md#visibility-m20)), matched by key or through a rename; one that only the applied model restricts
    counts as a field with a visibility here too (`where`, `sort` and counts, search, caching; the site's own queries by it are
    `schemaAhead`). A field's permission and whether it is personal data are both models' too
    ([02](02-architecture.md#hosts-on-an-older-model)). The Authoring API still
    shows the nested values it doesn't know, as writes carry them through. This ends when the replica's own model is the
    applied one, and is worked out anew when the applied model changes again.
  - A type rename isn't expand-compatible: applying it moves stored entries to the new key, which the older code
    doesn't know.
- **As built (M2-E).** `schema.plan` returns the steps with their classification (`consumerSafe`, `destructive`,
  `expandCompatible`, `supported`), their data `actions` and what the analysis of stored content found (`affected`,
  `affectedCount`); a step that can't apply because of stored content (a singleton with duplicates, retiring a type with
  live entries, pruning a type with entries) is `supported: false` with the reason. `schema.apply` (with `expectedHash`
  and `allowDestructive`) refuses unsupported steps (`usage`/`notSupported`), then destructive ones: in development
  without `allowDestructive` with `needs_confirmation`/`destructiveSteps` (in every environment). As built (M8-B2), outside
  development destructive steps apply only as an **approved plan**: `schema.plan` returns the plan's `planHash` (SHA-256
  over the manifests it goes from and to and each step's kind, names, description and whether it is destructive; not the
  analysis counts) with `approved` and `approvalPath` (`/admin/schema/plans/{hash}`, the approval page M8-C serves);
  `schema.approve` (`POST /schema/plan/approve`, `planHash`) records a person's approval of exactly that hash (only a
  person in a first-party session with a recent step-up, as for changesets, [09](09-security.md#approvals); refused with
  `contentChanged` when the plan changed since; `schema.planApproved`); and `schema.apply` with `allowDestructive` (and
  `plan`, the approved hash: `aronia schema apply --plan <hash>`) runs only when an approval of the current plan's hash
  exists and its approver can still apply schema plans (checked again). Without one it is `refused`/`approvalRequired`
  (with `planHash` and `approvalPath`); when `plan` names another hash, or a plan from the same applied manifest was
  approved but not this one, `conflict`/`approvalStale`. In development `allowDestructive` alone is enough. A host whose plan needs destructive
  steps starts with the schema pending in every environment (reads work, writes are `unavailable`/`schemaPending`)
  until that apply. While it is pending, the Query API reads with the newest applied manifest (documents keep the
  shape they were stored in, and `Aronia-Schema` names that manifest), not with the code's manifest over data its plan
  hasn't migrated; the readiness signal is `schemaPending` in the Authoring API's `/meta` and the Query API's `/health`. It then takes the publish lock, locks every entry its actions touch in one statement
  (before its first write; [very many](02-architecture.md#very-many-entries-at-once) with one lock over all entries, so saves wait), runs the actions, and records the revision with the plan and a `schema.applied` event carrying
  the tags of anchors it moved and of what it rewrote. The actions run in an order of their own, not the steps', since a
  step can name a type another step renames: stored type keys first; then refreshed sort keys, indexes, drafts, prunes,
  new variants, singleton keys and visibility; then the published documents, projected again once per type; then the routes, recomputed from all
  of that through the publishing pipeline, with their events (the prefixes pages take from a reference, such as a
  category's, move first, for a type whose pattern changed and for a site whose URLs did; a mount whose settings type or
  field was renamed keeps nothing under its earlier key, published or in a layer); and last the same types' drafts, in
  every layer, and for a site whose URLs changed every draft with a route or a prefix, whose routes follow from what is published: entries without routes, then tree pages, then the layers' own mounts, then the pages
  below them. Drafts whose visibility follows a changed minimum, or the page above them, whatever their type,
  are projected again after those. Actions over entries work through
  them in batches of 500, the seam where M3's resumable runs split a plan across transactions. The routes are the exception:
  every type and site the plan reroutes goes in one publish, so only the end state counts. A plan that reroutes also derives
  again, in every layer with a mount of its own, the routes that mount gives the published pages below it, so a layer that
  moved a mount before those were kept is repaired. A page may take a path another
  one leaves in the same plan, and two types may swap paths; each old URL redirects to its page unless another page is there
  now. A collision in the end state refuses the plan (`routeTaken`), and so does a page that would be at a
  [reserved address](03-content-model.md#reserved-addresses-m19) (`addressReserved`; a page moved there by a pattern
  is refused even though its stored route already has the new prefix). A scheduled changeset whose pages' new routes
  fail refuses it with `breaksScheduled`: a collision with live pages or between pages only scheduled changesets have,
  a reserved address, or a value the new pattern takes that the changeset's page leaves empty. The state without the
  plan already has its patterns and prefixes, so the usual comparison (fails only with the change) can't tell. A failure
  counts as the plan's doing when the route that fails is one the plan moves: a taken path; any route of a page whose
  type's pattern changed; a reserved address for a canonical route in a site and locale whose address the new URL
  strategy changes (its path prefix, or its host name: every locale when the site moves to or from a host per locale);
  or one for a fallback route in a site whose fallback mode, chains or locales' addresses changed. Any other
  failure gets the usual comparison. A changeset at an address the CMS came to share after it was scheduled doesn't
  refuse a plan that moves none of its routes (another type's pattern, the site's fallback mode, a strategy that keeps its
  locale's address, host and prefix); it fails when it comes due, as it would without the plan. Recomputing routes publishes nothing, so it doesn't validate what is published again: an article that requires
  an author whose type became `staff` in the same plan stays live, its author is left out for readers who aren't staff at once,
  and the rule ([09](09-security.md#visibility-m20)) refuses it the next time it is published. A plan gives what its changes give
  applied one at a time. A development host
  whose plan waits for a destructive step starts anyway with the schema pending: reads work, writes are refused
  (`schemaPending`) until the apply.
  - Read-time renames: stored values under a field's earlier key read as the field (in documents, drafts and versions,
    nested objects and components too), a write saves them under the current key, and input may still name the earlier
    key. The Query API serves the earlier key beside the current one with the same value while `[RenamedFrom]` stays;
    codegen declares it `@deprecated`. A type rename moves entries, documents and anchor keys to the new key, and
    input may still name the earlier key.
  - Localizing: a variant reads the value the invariant part held before the field was localized (the invariant part
    keeps it) until the variant sets its own; publishing the variant writes the value it shows. A variant added after
    the change (without a locale to copy from) starts from that value too (M2-F).
  - Indexes are named `aronia_f_{type}_{field}` on `published_documents` for a field's value: btree on
    `(site_id, locale, value)` for scalars (filtering, and sorting fields that aren't `[Sortable]` text fields), GIN
    (`jsonb_path_ops`) for references and lists, partial on the type. A `[Sortable]` text field has `aronia_s_{type}_{field}`
    on `(site_id, locale, (nullif(sort_keys ->> 'field', '!!') COLLATE "C"), entry_id)`, partial on the type, and no value
    index unless it is also `[Filterable]`. Index names are at most Postgres' 63 bytes (a long name is shortened and
    hashed), including the sort key index's.
- **As built (M2-F): data-safe application.**
  - Every revision stores the key history (above); the apply folds the plan's renames and prunes into it and reads
    through it while it analyses and applies, and every host reads through the latest revision's history from startup.
  - A type that gains its first localized field gets `createVariants`: each entry gets a variant per locale holding the
    localized fields' values from the invariant part, as a published variant version where the invariant part is
    published (an unpublished entry's last version, unpublished), and variant drafts in each layer whose invariant draft
    changes a localized field (or where the entry was never published); the invariant drafts stop listing those fields.
    Schema actions reshape stored state without changing published values, so they write versions and documents
    directly rather than through the publishing pipeline.
  - `rewriteDrafts` saves every draft of a type's entries in the current shape (earlier keys moved, embedded components
    under their current type key, pruned values dropped); it runs, with `rebuildDocuments`, for the contract step of a
    field rename (a type's, a component's or a plain object's), for a component type's rename, and for prunes of component and object fields in every type that
    embeds them. An instance counts wherever it is: in a component field, in rich text, or in a component
    or an object inside either. Stored values are detected with SQL/JSON paths over every version and draft. It re-indexes the
    drafts' and published versions' references, so a pruned nested reference leaves the reference index. Schema
    actions that project published documents again (`pruneField`, `rebuildDocuments`, `createVariants`) name every
    re-projected entry (`e:{id}`) in the `schema.applied` event's cache tags; the first two also name the type's listings
    (`l:{site}:{type}:{locale}`), which a response of counts has alone; every schema action whose event carries cache
    tags adds `x:{site}` for every site, so a response collapsed over the tag budget is purged too.
  - A type rename purges every site (`s:{site}`, `x:{site}`, `r:{site}:{locale}`, and the type's listings under both keys): responses name
    the type of every entry they show, in reference stubs, trees and routes listings too, without a tag of the entry's.
  - `createVariants` and `rewriteDrafts` rewrite drafts in every layer, scheduled changesets included, without
    changing what they publish; their content hash changes. (Relevant to v1 approvals, which bind to that hash: a
    schema apply drops approvals of the changesets it rewrote.)
  - A type rename drops the old type's field indexes and creates the new one's, and references or component fields
    naming its old key aren't reported as narrowed. `schema.plan` and `schema.apply` compare the indexes that exist with
    the ones the model needs and plan the repair, also when the schema is otherwise up to date.
  - The apply takes the publish lock before the analysis, so nothing it checked (a type being retired, duplicates,
    stored values) changes before its actions run. "Live" in the analysis is 03's: live in some locale.
  - Content migrations read entries leniently: a required field without a value reads as null (or a value type's
    default), so a migration can backfill it; entries that can't be read at all are listed in `skipped` with the reason.
    A plan or migration that changes nothing leaves no changeset behind (`changeset: null`).
- **No drift by construction.** The code is the model. Anything retired is listed explicitly by
  `aronia schema status` and can be pruned. Nothing is orphaned silently the way types synced silently at startup are, and
  no source scanner is needed to find out what the model is.

### Checking before a deploy

`dotnet Site.dll schema check` runs the site's own build against its database and says whether deploying it would go through, without serving and without writing. `AddAronia` finds the command in the process's arguments, so a site needs no line in `Program.cs`; only the arguments `schema` then `check` with its options after them are taken. A program's own arguments, and a third word, are left alone. `AddAronia` runs the check in the host lifetime's first step, before `Host.StartAsync` resolves any hosted service, and ends the process there: before any other hosted service is constructed or starts, the server listens, system migrations run, the environment stamp is made, startup tasks run, the schema plan applies or worker loops start. No other hosted service is resolved or started during a check, whether the app, a module or a worker loop registered it, and `MapAronia` maps nothing and resolves no endpoint surface, returning its endpoints for chained calls. If a site registers another `IHostLifetime` after `AddAronia`, replacing the one that holds the check, `MapAronia` runs the check itself before the host starts. A site that replaces the lifetime and never calls `MapAronia` reaches hosted-service resolution without the check having run, and the process ends with an error instead of serving. Code in a site's own `Program.cs` before `Run()` still runs, and code after `Run()` does not; a site skips its own pre-start work by checking the arguments (`args is ["schema", "check", ..]`) or by moving it into a hosted service. Configuration is the host's own, with `--Section:Key=value` after the command and `--json` last: `schema check [--json]`.

It validates the host's configuration as startup does, before reading anything: the options validators and the storage's configuration. A configuration failure is a report, not a stack trace: exit code 1, the CLI's envelope with `--json`, or `error:` on standard error otherwise, with no password from a connection string. A site whose configuration keeps it from starting never exits 0. Only a database connection string that failed to parse is reported as an invalid connection string; another configuration exception keeps its own message, with passwords redacted.

It reads through read sessions only and writes nothing: no migration, no environment stamp, no schema plan, no job, no lock a running host waits for, no temporary table. It makes no blob folder: the file system blob store ordinarily makes its root when the host is configured, and the check skips that and leaves the folder missing, warning when it is missing and couldn't be made by this user. On Postgres its user needs `SELECT` on Aronia's schema and nothing else. A sign-in the database refuses is `databaseUnreachable` (exit code 4) and says the sign-in was refused. On SQLite one process has the database file: while another process has it, the check refuses with `databaseLocked` (exit code 4) and says to run on a copy or stop the host first. It goes by the same header rule as startup's `Prepare`: a file whose beginning isn't SQLite's is refused as startup refuses it, and a file with 1 in header byte 18, a copy made without write-ahead logging as `storage.backup` and `VACUUM INTO` make, ignores any `-wal` beside it and warns that startup moves that log aside to `-wal-replaced`. Without such a `-wal` that has content, it opens the file as immutable, writing no `-shm` or `-wal` and working on a read-only copy; afterwards it verifies the lock is still free and the file's size and time are as before, or reports `unchecked` (exit code 4) saying the database changed. With a `-wal` that has content (a host that was killed), it reads it as SQLite needs, which may write the `-shm` SQLite rebuilds; the database and `-wal` must not change. Where that can't work, as on a read-only folder, it reports `unchecked` and says to copy the file and its `-wal` to a folder that can be written. A nonempty `-journal` beside the database is `unchecked` (exit code 4) and says to let SQLite finish or roll back the transaction, or copy the database after that, because an immutable read would see its uncommitted changes. A folder the user can't enter is `unchecked` (exit code 4), not a missing database. The immutable URI escapes `%`, `?` and `#` in the path. A missing database file is not created, and a missing folder is not made.

It checks what startup would:

- the host's model and its starting content;
- the database's system schema. Empty or absent is a warning and exit code 0, because startup makes it and there is no content to check. A site-only host (`Aronia:Roles=site`) doesn't make or migrate the database: its warning says the host with the `web,worker` roles does, and that this one waits for it and answers 503 until then. Older is a warning: the check reads the schema as it is, and when tables or columns the build reads are missing it reports `checkIncomplete` (exit code 4) and says startup upgrades it; a site-only host is told the host with `web,worker` upgrades it first. Newer is refused as startup would (exit code 3), unless `Aronia:Storage:AllowNewerDatabase` lets the host start on it, which is a warning in the report. A database that refuses the connection is `databaseUnreachable` (exit code 4), and one whose user can't read every table Aronia reads is `checkIncomplete`. A database stamped by another environment is a warning that the host would start in restored mode, with outbound work off until `aronia env adopt` except on a production host; the plan is the same;
- the content model the database has applied beside the build's. The check plans from the applied model to the build's. A build older than the applied model runs beside it when the changes since are expand-compatible, and is refused with the reason when they aren't (exit code 3);
- the plan's steps with their classifications and checks, read by the same analysis as `schema.plan`, so its steps, `supported`, `planHash` and approval path are the host's for the same database and build. When a getter throws for a type the plan projects, the host's plan refuses the step for that computed failure; when that is the only reason a step is refused the report exits 5, and when another step or check refuses the plan too it exits 3. A plan with pages routed again warns that address collisions are found only when it applies. A destructive step outside development without a valid person's approval of this plan's hash, recorded with `schema.approve` by someone who can still apply schema plans, is `needsApproval` (exit code 6), and the report names the plan hash and its approval path. The plan is approved and applied on a host that runs this build, which starts with the plan pending (reads work, writes are refused until it is applied): a host with another build works out a plan and a hash of its own. In development destructive steps need no approval and only warn. An approval is checked read-only, without taking the approver's access lock;
- every published entry of every entry type with computed values, whether or not a plan step touches its type, so a getter whose body changed and now throws is found too. It reads entry ids in pages of 500 and computes each entry as the plan would project it; the pass over every published entry computes getters outside its read transaction, and a type gaining variants counts its active entries, as when applying. For each type and field whose getter threw it reports how many entries failed, the first five ids in id order, and the first exception's type and its message cut at 200 characters, as in [Applying plans](#getters-that-throw). The command runs for the operator with the database's access, not as a token, and writes terminal control characters and direction changes out of text as `\u001b`, as the CLI's output contract does ([08](08-agents.md#output-contract)).

The report goes to standard output; progress on a long run (every five seconds), errors and logs go to standard error. In text it prints the outcome, the applied and code hashes, the plan's steps with their marks (`breaking`, `not expand-compatible`, `destructive` and `refused`, their checks in the step's description) and affected entries, the refusals, the computed failures, approval, what wasn't checked, and warnings. `--json` prints the CLI's envelope: `ok`, `data` with `outcome`, `database`, `appliedHash`, `codeHash`, `plan`, `planHash`, `approvalNeeded`, `approvalPath`, `computed` with `entries` and `failures`, `refusals` and `unchecked`, and `meta` with the environment, version and warnings. When nothing could be checked the envelope is `ok: false` with `error` `code: "unavailable"` and `reason` `databaseLocked`, `databaseUnreachable` or `checkIncomplete`, and still carries `data`. A configuration error has `code: "usage"` and `reason: "invalidConfiguration"`.

Several problems are all reported, and the exit code is the most serious one's. From least to most serious: `ok` (exit code 0), `needsApproval` (6), `unchecked` (4), `getterThrew` (5), `refused` (3). Configuration errors, usage errors and internal failures exit 1; Ctrl+C and SIGTERM stop the check promptly with exit code 130. The codes are the CLI's ([08](08-agents.md#output-contract)): 3 is refused, 4 is unreachable, 5 is conflict or validation, and 6 is needs_confirmation.

It works in an ordinary build, a published ReadyToRun build and a native AOT host. At 100,000 published entries of a type with a computed value in the test host, a check took about 15 seconds and stayed around 30 MB of heap above its baseline, with pages of 500 and about 1.7 GB allocated in all.

## Analyzers

The generator reports model errors at compile time. Examples:

| Id | Problem |
|---|---|
| `ARN0001` | Unsupported field type |
| `ARN0002` | Two types share a key |
| `ARN0003` | A property disappeared and a compatible one appeared: did you mean `[RenamedFrom]`? Not built yet: the generator sees the committed manifest, which the build rewrites, not the applied schema. Until then the schema plan's `prune` step names a likely rename (above). |
| `ARN0004` | A required field was added with no default and no migration, on a type the committed manifest says is in use. Not built yet: until then the schema plan's `addField` step says that entries published before the change need a value before they can be published again. |
| `ARN0005` | A tree rule (`[ChildTypes<…>]`, `[ParentTypes<…>]`) names a type that isn't a tree page, or is on a type that isn't a page |
| `ARN0006` | A component interface or `[AllowComponents<…>]` set has no component types, or names a type that isn't a component assignable to the field's type |
| `ARN0007` | A field's kind can't be indexed: `[Filterable]`/`[Sortable]` on a kind or inside a component or object that has no such index, `[Searchable]` on a field that can't hold text (only text, slug and rich-text fields can be searched) |
| `ARN0008` | A key isn't a valid identifier for every generated target (TS, GraphQL, JSON Pointer, CLI) |
| `ARN0009` | A route pattern uses an optional field, a non-routable mount, more than one anchor (`.MountedAt` plus a reference segment, or two reference segments), or produces paths that can collide. As built: a step that isn't a builder step; a pattern that doesn't end with one `.Slug()`; a tree pattern other than `.Parent().Slug()`; `.MountedAt` after another step, on a type that isn't a `[Singleton]` (without a key), or on a field that isn't a `Ref<T>` to tree pages; anything but literals before a reference segment; a segment field that is optional or of another kind, a date without a `yyyy`/`MM`/`dd` format; a reference segment's target without the field as required text or slug; a literal that isn't lowercase letters and digits, with `-` and `_` inside, starting and ending with a letter or digit (and `/`) |
| `ARN0010` | `[LeafPage]` is combined with `[ChildTypes<…>]`, or a collection (a page that isn't a tree page) declares tree rules |
| `ARN0011` | A type declared with `[Page]` doesn't implement `IPage<Self>`, one declared with `[Entry]` doesn't implement `IEntry` (or is a page or an asset), one declared with `[Component]` doesn't implement `IComponent` (or is an entry), or one declared with `[Asset]` doesn't implement exactly one asset interface |
| `ARN0012` | An optional field has no default the manifest can record: mark it `required`, make it nullable, give it a constant initializer, or add `[Default(…)]` on a property whose getter returns only `base.X`; for its own backing field on a list of plain objects, `Refs` or `Components`, write `= []` |
| `ARN0013` | A constraint doesn't apply to the field's kind (`[MaxLength]` on a number, `[MaxItems]` on a single value, `[Unique]` on rich text or inside a component, an invalid `[Pattern]`) |
| `ARN0014` | `[Title]` is on a field that isn't text, on more than one field, or on a property that isn't a field (a `[Computed]` or get-only one) |
| `ARN0015` | A field uses a reserved key (`slug` on a page, `parent` on a term type, `id` on any entry type) |
| `ARN0016` | A content type can't be constructed (no accessible parameterless constructor, or a positional record) |
| `ARN0017` | A site declaration is invalid (id, locales, URL strategy, or not a partial `ISite` class) |
| `ARN0018` | Content types are declared but the assembly has no content model class (a warning; no manifest is written). A package assembly marked `[assembly: ContentPackage]` writes no manifest and isn't warned |
| `ARN0019` | An assembly declares more than one content model class |
| `ARN0020` | A reference's target isn't an entry type (a component type in `Ref<T>`), or no type in the model is or implements it |
| `ARN0021` | `[Localized]` or `[Invariant]` doesn't apply: on a component type that isn't standalone, on a `[Localized]` field of a component type that isn't standalone or of a plain object, on `[Invariant]` of a plain object held only directly by an entry, page or asset (in no list and reachable from no component type), or both on one field. `[Invariant]` on a component's field or on a plain object reachable from a component type or in a list is an item field, recorded as `matchedInvariant`; `ARN0047` warns when it does nothing outside a matched list |
| `ARN0022` | A plain object type can't be a field: it contains itself, can't be constructed, or shares its name with another plain object |
| `ARN0023` | A field is a `JsonElement` (a warning: an escape hatch with no schema). On a package's type the warning names the package's assembly |
| `ARN0024` | An enum type can't be a field: `[Flags]`, two members with one value, no members, or its name is taken by another enum |
| `ARN0025` | A `[Computed]` property isn't a public get-only primitive (or list of them) on an entry type, its key is taken, it has a `[Visibility]` and isn't `partial` with a private `Compute…` method, or it has `[Searchable]`, `[Filterable]`, `[Sortable]`, `[Retired]`, `[RenamedFrom]`, `[Default]`, `[MaxLength]`, `[MinLength]`, `[MaxItems]`, `[Range]`, `[Pattern]`, `[Unique]`, `[Localized]`, `[Invariant]`, `[RichText]` or `[AllowComponents<…>]` ([Computed values' rules](#computed-values-rules)) |
| `ARN0026` | `[Singleton]` is on a type that isn't an entry or page type, or its `Key` doesn't name a required, invariant text field |
| `ARN0027` | *M9-B1*: a generated name is taken: two interfaces share a C# name, or a GraphQL name the schema derives (a type's `…Where`, `…Sort`, `…Connection` or `…CountBy`, a component field's union, a root field, a type that counts return) would name two things, or a field's key is one its GraphQL type uses itself (`id`, `locale`, `sys`, an asset's `url`…, a component's `key`), or an enum member is stored as `true`, `false` or `null`, which no GraphQL enum value can be: rename the member or give it another key with `[EnumKey]`, with `[RenamedFrom("true")]` if content holds it; or a page, entry or asset type is keyed one of the three, which makes it a value of the `EntryType` enum: give it another key, with `[RenamedFrom("true")]` on the class if content holds it. See [06](06-api.md#graphql)'s naming rule. |
| `ARN0028` | *M10-B*: `[PersonalData]` is on a field inside a component or plain object; mark the entry type's own field |
| `ARN0029` | *M10-B2*: a placeholder on a `[Computed]` property, or sync's scrub couldn't give a `[PersonalData]` field a value that publishes: a required field that isn't text, a required text field whose pattern or lengths `scrubbed-{8 hex}` can't meet (declare a `Placeholder`), or a placeholder that misses the field's constraints (or has no `{hash}` on a `[Unique]` field) |
| `ARN0030` | *M11-A*: an editor attribute doesn't apply: `[MultiLine]` on a field that isn't text, `[Format]` on one that isn't text (or a list of text) or with a format Aronia doesn't know, `[Display]` with `Group`, `Order` or `Placeholder` on a type, with more than `Name` on an enum member or a site, on a plain object class, or on a computed property beyond `[Display]` (without `Placeholder`) and `[Hidden]` (its `Placeholder`, `[ReadOnly]`, `[MultiLine]` or `[Format]`), or with an empty text |
| `ARN0031` | *M11-A*: a label translation is invalid: a `Labels.{language}.resx` key the model doesn't have (in a package's own build too), a key twice, an empty text, a non-string resource, a file that isn't valid XML or whose name isn't a language code, two files for one language, or two packages translating the same key differently in a language unless the site gives its own label |
| `ARN0032` | *M11-A*: a model's labels file doesn't translate every `[Display]` text of the model (a warning, one per file; the default text shows instead; Aronia's built-in types' own texts are left out; a package's file is checked in the package's build) |
| `ARN0034` | *M19-B*: nothing renders a type of the model (a warning, in a project that has page templates, a 404 page or an error page): a page type without a `PageTemplate<T>`, or a component type without a `ComponentView<T>`, its own or an interface's, in the site or any referenced assembly that references `Aronia.Razor`. `[assembly: WithoutView(typeof(T))]` silences one |
| `ARN0035` | *M19-B*: a path in an `[Include]` on a template or component view names no reference of the type, or goes more than three references deep |
| `ARN0037` | A page or entry type, or a standalone component type, has no `[Title]` field (a suggestion, Info: nothing fails). It names the text fields its entries are named by instead ([03](03-content-model.md#system-fields)), or says they will be untitled when it has none. Singletons, inline-only component types and assets aren't reported |
| `ARN0038` | A typed query (`SiteQuery<T>`, or `SiteQuery<T, TResult>` after `Select`; [07](07-frontend.md#reading)) filters, sorts or counts on a field the query engine refuses: `Where`, `WhereIn`, `WhereContains` or `WhereExists` on a field that isn't `[Filterable]`, `OrderBy` or `OrderByDescending` on one that isn't `[Sortable]` or is a decimal, `CountByAsync` on one that isn't `[Filterable]` or isn't a reference, reference list, list, enum or boolean, or an operator the field's kind doesn't take (`Is.GreaterThan` on a decimal or a boolean, `Where` on a list, `WhereContains` on text; a comparison that isn't a constant is checked for `[Filterable]` only). An error: the query fails on every read. Over an interface it counts the types that have it: it reports a field one of them without `[AllowedIn]` refuses (that type is in every site), or that all of them refuse. A system field named by a constant (`Where("parent", …)`, `OrderBy("publishedAt")`) is checked too: that the engine can filter or sort on it, and that it takes the operator |
| `ARN0039` | *Write mode*: `[WriteMode]` doesn't apply: on a component or asset type or a plain object, or on a type with no text, rich-text or component-list field outside a group to write in (every such field grouped, hidden or retired) |
| `ARN0040` | New content needs something `[Retired]` (a warning). A field, which nobody can set: a field the route pattern uses, or takes from a referenced entry (`.Segment(p => p.Category, c => c.Slug)`), the reference a collection is mounted by (`.MountedAt<T>`), or a singleton's `Key`. Or a type, which nobody can create an entry of: the settings type of a mount, or every type that a mount or a segment's reference can point to. It names the pattern or the singleton and what can't be published or created ([Retired fields that are still needed](#retired-fields-that-are-still-needed)) |
| `ARN0041` | A `[Computed]` property reads a field of its own type with `[Visibility]` or `[PersonalData]`, for more than whether it has a value, and doesn't have that attribute itself (a warning; [Computed values' rules](#computed-values-rules)) |
| `ARN0042` | *Starting content*: the static `StartingContent` member isn't a property of type `StartingContent<T>` of the declaring type, or its chain uses something other than `.Set(field, value)` and `.Markdown(field, markdown)`, or `For<…>()` names another type; the selector isn't a member directly on the lambda's parameter; a collection has a spread element; a value doesn't convert implicitly to the field's own type; an expression isn't a constant (a method call, `DateTime.Now`, a variable); it is a reference, a `[Unique]` field, a page's `slug`, a singleton's `Key`, text over `MaxLength`/under `MinLength`, a number outside `[Range]`, an integer outside its range (int, or ±2^53 for long), a value of the wrong kind, too many items, a char, a component the field doesn't allow, Markdown over 200 000 characters, a computed or `[Retired]` field, a field the type doesn't have or is set twice, or more than 16 nesting levels; or it is on a component type that isn't standalone or on a plain object. Build time (the host's own compiled model is also checked once at startup, never a stored or applied manifest, [03](03-content-model.md#starting-content)) |
| `ARN0043` | `[ContentModel]` has no `Include`, `Include` isn't a named type such as `typeof(T[])`, the included type or a containing type isn't public, its assembly has no `[assembly: ContentPackage]` attribute, or that package declares an invalid prefix |
| `ARN0044` | *Content packages*: a checked package type, property, setter or constructor isn't public or is inside a non-public containing type; a package type is a page, declares starting content, has a computed value with a `[Visibility]`, is generic or nested in a generic type, or implements `IContentModel`; a package assembly declares a `[VisibilityGroup]` or a `[Site]`, or a package type declares `[AllowedIn<T>]`; its key doesn't start with the package's prefix; a stored field isn't a public auto-property in the package, is inherited from another assembly, is redeclared, is abstract, or has an accessor body or is partial; a checked package type or a base from the package has a declared instance constructor or primary constructor (only the compiler-made parameterless constructor is accepted, a record's compiler-made copy constructor aside), whatever its accessibility; a record has positional parameters that aren't properties; a field's initializer isn't an accepted form (a constant of its own type, `null` or `default`, `default(X)` for the field's exact type, `RichText.Empty`, `string.Empty`, a collection expression of constants matching `[Default]`, or `new()`/`new X()` of its exact plain-object type), doesn't match what the site records or `[Default]`, or a list lacks `= []` or the values `[Default]` names; a site uses a package type outside the checked scope as a base or field's type; a site type redeclares or hides a property of a package base; a field is declared on a package type outside the scope; a struct is used as a field; an error in a package's type when the site reads it from metadata, named with the type and assembly; or a warning from a package type in the site keeps its warning severity |
| `ARN0045` | `[Default]` doesn't fit the field: a value of the wrong kind, a required or nullable field with a default, a list of plain objects, `Refs` or `Components` with any `[Default]` or a getter other than its own backing field or `base.X`, a positional value that differs from the C# default (or any positional list of those three kinds), a null value or null array, a site type's constant initializer (constant collections included) or C# default without one differs from `[Default]`, a field's getter returning its own backing field has an own or inherited `[Default]` that differs from its initializer or C# default, one returning `base.X` has an own `[Default]` that differs from a base declaration's default that was read, or any other getter has no own `[Default]` |
| `ARN0046` | `[Matched]` doesn't apply: on a field that isn't a localized `Components<T>` field, on a page, entry or asset type or standalone component whose entries have no languages, or inside a component or plain object type that is only ever embedded (a list inside a matched item is matched already, and a list inside an ordinary item has no counterpart in the other languages, so there is nothing to pair) |
| `ARN0047` | `[Invariant]` on an item field does nothing (a warning): a site's own component or plain object type is not an item of any matched list anywhere in the model (a plain object reachable from a component type or in a list is an item field even if never in a matched list). A type that is used in a matched list somewhere is not warned about, even when it is also used in an ordinary list. Never reported in a package's own build, nor at a site about a type that comes from a package |
| `ARN0048` | *Content packages*: `[AllowedIn(typeof(T), typeof(Site)…)]` on the model class names no site, a component type, a type that isn't an included package's content type, or a site type not declared with `[Site]`; `[ContentModel(Except = […])]` names a type that isn't a component type, a type from an assembly that isn't a content package, a type from a package the model doesn't include, or a type that isn't public; a field names a left-out component type directly; leaving out component types leaves an interface field with no component types; or the non-generic `[AllowedIn]` is on a content type or site instead of the model class |
| `ARN0049` | *Content packages*, a warning: a package with `Labels.*.resx` files doesn't set `<AroniaContentPackage>true</AroniaContentPackage>` in its project, so its labels aren't packed; add the property to the package's project |
| `ARN0050` | A `new` field hides a base field's `[Visibility]`, `[RequiresPermission<…>]` or `[PersonalData]` without repeating it (a warning): repeat the attribute, with the same or another value, or add `ARN0050` to `NoWarn` in the model project if losing the rule is meant |
| `ARN0051` | A derived declaration that isn't a field hides or overrides a base field (a get-only `override`, a `new`, or a non-public or `static new` declaration): a field must be a public property with a getter and an init or set accessor, and the field isn't dropped |
| `ARN0052` | A site type's constructor assigns a stored field, its own or an inherited one, with a value other than the field's manifest default (a warning): includes a base record's constructor in the same compilation and base arguments passed to positional primary-constructor fields; a required field has no default, and an assignment that can't be told apart from the default of a list or plain object doesn't warn; add `ARN0052` to `NoWarn` in the model project if a constructor value is meant. Packages keep the constructor rule of `ARN0044` |

`ARN0034` and `ARN0035` come with `Aronia.Razor`, not `Aronia.Abstractions`: they run in the site's project, not the model's, and
see the classes Razor generates ([07](07-frontend.md#templates-and-component-views)). `ARN0038` comes with `Aronia.Abstractions`
like the model's diagnostics, so it runs in any project that reads with `Aronia.Reading`, the model's own or one that references it.

A component type deriving from another allowed one (`[Component] BigPromo : Promo` in `Components<Promo>`) is
allowed: the generated serializers test the most derived type first.

The operation catalog generator has its own diagnostics: `ARN0101` (an operation has no handler), `ARN0102` (more
than one handler), `ARN0103` (two operations share a name), `ARN0104` (`[Operation]` on a type that isn't an
`IOperation<TResult>`), `ARN0105` (`[Operation]` doesn't name its `Effect` and its `Scope`; one that needs no scope names
`Scopes.None`, [10](10-platform.md#modules)) and `ARN0106` (a warning: an `[Operation]` with another effect than `Read` names no `Permissions`, its
input doesn't implement `IRequiresPermissions`, and its scope isn't one that asks for a permission, so everyone who can sign in may run
it; an analyzer, so `#pragma warning disable ARN0106` silences it).
