# Localization

Site locales, localized and invariant fields, variants, and fallback chains.

> **At a glance**
>
> Declare a site's locales on `[Site]`, where the first locale is the default for reads and writes that omit one. Fields are invariant unless marked `[Localized]` on the type or the field, and `[Invariant]` opts a field out on a localized type.
>
> - An entry is live in a locale only when its invariant part is published and, if the type has localized fields, that locale's [variant](/docs/topics/localization#variants) is published; a tree page also needs its parent live in that locale ([publishing a translation](/docs/how-to/translate-content#publish-the-translation)).
> - Embedded [components, objects, and lists](/docs/topics/localization#components-objects-and-lists) inherit localization from the field that holds them. `[Localized]` is refused on a non-standalone component type and on its fields or a plain object's fields (`ARN0021`), while `[Invariant]` on those fields marks a matched-list item field.
> - [Fallback](/docs/topics/localization#fallback) runs on read without copying data and defaults to the site's default locale; untranslated page paths return 404 unless you set [`FallbackRouting`](/docs/topics/localization#fallback-routing), and search never falls back.
> - Localizing an invariant field applies automatically, while making a localized field invariant ([changing a field's localization](/docs/topics/localization#changing-a-field-s-localization)) or removing a locale from [`[Site]`](/docs/topics/localization#sites-and-locales) requires a content migration.

A site has one or more locales. Each field of a content type is either **localized**, with one value per locale, or **invariant**, with one value shared by every locale. This guide covers how the model decides which fields are localized, how localization applies to components, matched lists, and singletons, how variants work, and what reads return when content is missing in a locale. To add a locale and translate an entry, see [Translate an entry](/docs/how-to/translate-content). For the attributes themselves, see [Field types and attributes](/docs/ref/field-types).

## Sites and locales

A site lists its locales in `[Site]`. The first one is the site's **default locale**: reads and writes that name no locale use it. A site with a `HostPerLocale` URL strategy serves each locale from its own host, so reads by path must specify the locale or resolve the full URL. See [Locale URL strategies](/docs/topics/routes#locale-url-strategies) in [Pages and routes](/docs/topics/routes) for locale codes, `UrlStrategy`, and how a `HostPerLocale` site is configured.

Changing a site's locales affects the [schema plan](/docs/topics/schema-migrations). See [Changing a site's locales](/docs/topics/schema-migrations#changing-a-site-s-locales) for adding or changing the default locale, and why removing a locale needs a content migration.

## Localized and invariant fields

Fields are invariant unless the model says otherwise.

- **`[Localized]` on a type** makes its fields localized by default. Mark a field `[Invariant]` to share it across locales.
- **`[Localized]` on a field** of a type without it makes that one field localized.
- A field can't be both (`ARN0021`).

```csharp
[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }   // localized

    public RichText Body { get; init; } = RichText.Empty;   // localized

    [Invariant]
    public DateOnly? EventDate { get; init; }   // one value in every locale

    [Invariant]
    public Ref<Person>? Author { get; init; }
}

[Entry("product")]
public sealed partial record Product : IEntry
{
    [Title]
    public required string Sku { get; init; }   // invariant

    [Localized]
    public string? Description { get; init; }   // localized

    public decimal Price { get; init; }   // invariant
}
```

A page's built-in `slug` follows its type: it is localized on a `[Localized]` page type and invariant otherwise. A page type without `[Localized]` has the same slug in every locale.

`[Localized]` goes on entry, page, and asset types and on standalone component types. The built-in asset types (`Image`, `Video`, `Audio`, and `File`) are localized, with an invariant `Blob` (and an invariant `Decorative` boolean on `Image`). The file is the same in every locale while alt text and captions are translated. The built-in `Menu` is localized too, with an invariant `Key`.

### Components, objects, and lists

A component embedded in an entry belongs to the field that holds it, so it is localized or invariant as a whole with that field:

- `[Localized]` on a component type that isn't `Standalone` is refused (`ARN0021`). Localize the field that holds the component instead.
- `[Localized]` on the fields of a component type or a plain object is refused for the same reason (`ARN0021`). `[Invariant]` on such a field is an invariant item field: it stays the same in every language of a [matched list](/docs/topics/content-model#matched-lists), and does nothing outside one (`ARN0047`).

```csharp
[Page("landing"), Localized]
public sealed partial record Landing : IPage<Landing>
{
    [Title]
    public required string Heading { get; init; }

    // Localized with the type: each locale has its own list of sections, each section with its own text.
    public Components<ISection> Sections { get; init; } = [];

    // Shared: one list in every locale, text included.
    [Invariant]
    public Components<ISection> Footer { get; init; } = [];
}
```

The same goes for a plain object (`SeoMeta`), a list of plain objects, and a list of primitives: the field's localization covers everything in it.

When a list's items should stay the same in every language while their texts are translated, mark it `[Matched]`:

```csharp
[Page("form"), Localized]
public sealed partial record Form : IPage<Form>
{
    [Matched]
    public Components<IFormInput> Inputs { get; init; } = [];
}

public sealed partial record EmailInput : IFormInput
{
    [Invariant] public string Key { get; init; } = "email";
    public string Label { get; init; } = "";
}
```

A matched list keeps the same items in the same order in every language, and a write to its items or an `[Invariant]` item field carries the change into the other languages' drafts. See [Matched lists](/docs/topics/content-model#matched-lists) for the full rules.

A standalone component type (`[Component("banner", Standalone = true)]`) can live as its own entry, so it takes `[Localized]` and `[Invariant]` like an entry type. A shared component placed on a page resolves in the requested locale's reading chain through its own variants, even when the page itself came from a fallback locale.

### Changing a field's localization

Localizing an invariant field is a schema plan step that applies automatically. Each variant reads the invariant value until it sets its own. When a type gains its first localized field, the plan gives each of its entries a variant per locale holding the localized values, published where the entry is.

> **Warning: Making a field invariant needs a content migration**
>
> Making a localized field invariant cannot be planned automatically because one locale's value would have to win. Add an invariant field, move the values with a content migration, and retire the old field. See [Schema and content migrations](/docs/topics/schema-migrations).

## Variants

An entry has one **invariant part**, holding its invariant fields, and one **variant** for each locale it has been written in. A type with no localized fields has only the invariant part, which is served in every locale.

Each part has its own published version, its own [shared draft](/docs/topics/changesets), and its own changeset drafts. Publishing the `nb` variant on its own never touches `en`. By default, `entries.publish` publishes *every* variant that has unpublished changes in the shared draft. Pass `locales` or use a changeset to keep an unfinished `nb` draft from going live with an `en` edit. See [Translate an entry](/docs/how-to/translate-content) for adding a locale, translating fields, and publishing a variant.

An entry is **live** in a locale when its invariant part is published and, if its type has localized fields, its variant in that locale is published. A variant cannot go live while the invariant part has never been published. Validation reports `invariantNotPublished`, with a fix that adds the invariant draft. Because this is checked when a publish is validated, a scheduled changeset with the problem fails when it is scheduled rather than when it comes due.

## Fallback

Each locale of a site has a **fallback chain**: the ordered list of locales a read checks when an entry isn't live in the requested locale. `[Fallback]` declares one per locale, listing other locales of the site once each. Without one, a locale falls back to the site's default locale, and the default locale has no chain. Entries by ID, listings, singletons, and routes use a declared chain as written, so end it with the default locale when that should be the last resort. References also follow each fallback's own chain.

```csharp
[Site("main", "en", "nb", "nb-NO"), Fallback("nb-NO", "nb", "en")]
public sealed partial class MainSite : ISite;
```

Fallback happens when content is read. Nothing is copied, so publishing the `nb` variant later replaces the fallback immediately.

Reference lookups use the requested locale's **reading chain**: its fallback chain followed by each fallback's own chain, in first-seen order without duplicates. For example, if `nn` falls back to `nb` and `nb` falls back to `en`, reading `nn` checks `nn`, `nb`, and `en` in order. Cycles stop once every reachable locale is already in the chain. Entries by ID, listings, singletons, routes, and publish validation still use the ordinary fallback chain.

### What reads return

| Read or rule | Fallback behavior |
| --- | --- |
| Entries by ID, listings, and singletons | Served from the first locale in the chain where the entry is live. The entry's `locale` (`EntryRead<T>.Locale` in C#) indicates which locale was served, and `sys.requestedLocale` (`RequestedLocale` in C#) indicates the requested one. |
| References, links, assets, shared components, and breadcrumbs | Resolve in the requested locale's reading chain, even inside a document served from a fallback locale. Each target uses its first live document in that chain for its title, URL, locale, and expanded fields at every nesting level. The served document's own fields stay in the locale it was served from. |
| Listings | Include entries that exist only in a later locale of the chain, served in that locale. To keep only entries with content in the requested locale, filter on it with `where[locale]=nb` in the [Query API](/docs/ref/query-api), or `.Where("locale", "nb")` in a C# query. |
| Pages by path | Do not fall back by default: a page has a URL in a locale only when it is live there. See [Fallback routing](/docs/topics/localization#fallback-routing) to change this with `FallbackRouting` on `[Site]`. A page served by canonical fallback routing is read in the locale of its route. |
| Search | Reads one locale, with no fallback. |
| Required references | Satisfied when their target is live somewhere in the referring locale's fallback chain, so an `nb` page can require an author who is live only in `en`. |

If the reader cannot access a target's first document in the reading chain, that target is omitted as if it were not live. Aronia never falls back to a later locale's document instead.

### Fallback routing

`FallbackRouting` on `[Site]` controls what happens for a path in a locale where a page isn't live, when it is live in its fallback chain:

| Value | `/nb/x` when only `en` is live |
| --- | --- |
| `None` (default) | 404\. Links and alternates use the `en` URL. |
| `Redirect` | A 302 to the `en` URL. |
| `Canonical` | The `en` content at `/nb/x`, with `rel=canonical` to the `en` URL. |

```csharp
[Site("main", "en", "nb", FallbackRouting = FallbackRouting.Redirect)]
public sealed partial class MainSite : ISite;
```

### Field fallback

Setting `FieldFallback = true` on `[Site]` fills gaps inside a live variant. When an optional localized field is null in the served locale, reads return the first non-null value along the locale's fallback chain. Required fields never fall back, because a live variant already has them. This suits a site translated a field at a time.

Field fallback applies to Query API reads and to in-process reads, for both listed and expanded entries. The Authoring API and the admin always show each variant's own values. Only fields selected by the read count for visibility: a value lent by a restricted lender for a selected field makes the response private, whereas a restricted lender that only has a value for an unselected field does not.

```csharp
[Site("main", "en", "nb", FieldFallback = true)]
public sealed partial class MainSite : ISite;
```

## Localized singletons

A [singleton](/docs/topics/content-model) such as the site settings or a menu is an entry like any other, so a `[Localized]` singleton has a variant per locale and falls back like any entry read by type. Keep words editors change per language there (a footer note, a button label) rather than in code, and mark what is the same everywhere `[Invariant]`. A keyed singleton's key field must be invariant (`ARN0026`).

```csharp
[Entry("siteSettings"), Singleton, Localized]
public sealed partial record SiteSettings : IEntry
{
    public string? FooterNote { get; init; }

    [Invariant]
    public Link? HeaderLink { get; init; }
}
```

In a Razor component, `await Request.Site.SingletonAsync<SiteSettings>()` reads it in the request's locale.

## Rendering locales

A front end reads in one locale per request. In-process Razor sites take it from the route: `SiteRequest.Locale` is the request's locale, and a page renders in that locale's culture, so `IStringLocalizer` with `.resx` files translates the template's own words and formats dates and numbers accordingly.

`<PageHead XDefault="en" />` writes the page's canonical link and an `hreflang` alternate for each locale with a route for the page (live locales, plus fallback-route locales when `FallbackRouting` is not `None`). `SiteRequest.Alternates()` returns the same list for building a language menu. See [Front ends](/docs/topics/front-ends) for culture options and for headless sites, which pass `locale` to the Query API.

Source: https://getaronia.com/docs/topics/localization
