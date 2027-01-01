# Members-only content

Restrict pages, fields, and files to signed-in visitors or specific groups using visibility rules, read tokens, and the visitor header.

> **At a glance**
>
> Visibility controls who can read published content across the site and Query API, while authoring permissions stay separate. Your front end handles visitor sign-in and tells the Query API which groups the visitor belongs to.
>
> - An entry's [effective visibility](/docs/topics/visibility#who-may-read-an-entry) combines its own setting, any type-level `[Visibility]` minimum, and every ancestor page in the tree; non-tree entries such as mounted collections do not inherit.
> - [Field-level `[Visibility]`](/docs/topics/visibility#fields-only-some-readers-get) omits hidden fields from REST responses instead of returning `null` (GraphQL and typed reads show `null`, or an empty list), keeps them out of search indexes, and supports `Visibility.Nobody` for authoring-only fields.
> - [When a reader is not admitted](/docs/topics/visibility#when-a-reader-isn-t-admitted), direct REST reads return `401` or `403` with reason `restricted`. GraphQL reports it as an error with `extensions.code: "restricted"`. Razor uses the `VisitorScheme`'s challenge (not signed in) or forbid (signed in), or a plain `401` or `403` without one, or your `OnRestricted` page. Listings, search, and trees omit those entries.
> - [Restricted files](/docs/topics/visibility#restricted-files) are served with expiring `&access=...` signatures; a public asset referenced from a members-only field remains public until you restrict the asset itself.
> - [Widening visibility in the model](/docs/topics/visibility#changing-the-model) is a destructive schema step that requires `allowDestructive` and, outside development, a person's approval of the plan.

Published content is public by default on both the site and the [Query API](/docs/ref/query-api). To keep some of it for signed-in visitors, or for groups of them such as members or staff, give entries a visibility. The Query API then excludes restricted content for readers who can't access it across every read path: REST, batches, GraphQL, search, trees, routes, and typed reads in .NET.

Visibility controls who can read *published* content on the site, not who can edit it (that is handled by [permissions](/docs/ref/permissions)). Drafts are never public; reading them requires a preview token.

## Who may read an entry

An entry's own visibility is one of:

| Visibility | Who can read it |
| --- | --- |
| `public` | Everyone. The default. |
| `signedIn` | Any signed-in visitor, whatever their groups. |
| One or more groups, such as `members`, `staff` | A signed-in visitor in at least one of the groups. |

`public` can't be combined with anything else, and `signedIn` combined with a group counts as `signedIn` alone.

An entry's *effective* visibility, which readers are checked against, combines its own visibility with two inherited rules:

- `[Visibility]` on a content type sets the least restricted visibility its entries can have. An entry can narrow it, not widen it.
- A tree page must admit a reader at every level: its own visibility and every page above it. A page created under a members-only section is members-only without anyone setting it, and a page cannot be more public than its parent. Entries outside the tree, such as a collection mounted on a page or shared entries, do not inherit visibility.

For example, a page set to `staff` under a section set to `members` can be read only by a visitor in both groups. In the Authoring API, `sys.visibility` is an entry's own visibility as a list of names (for example, `["members", "staff"]`), while `sys.effectiveVisibility` is a list of requirements that must all hold. Each requirement is a list of names where any one admits a reader (for example, `[["members"], ["staff"]]`).

To set an entry's visibility, follow [Restrict content](/docs/how-to/restrict-content). That guide covers the admin, the CLI, and the MCP, dry runs, and widening.

## Declaring groups and minimums

Groups are declared in the model assembly, once each with `[assembly: VisibilityGroup(...)]`. [Declare groups in the model](/docs/how-to/restrict-content#declare-groups-in-the-model) shows the code.

Declared group names must be 1 to 64 ASCII characters, starting with a lowercase letter followed by ASCII letters, digits, or hyphens. `public`, `signedIn`, and `nobody` are reserved.

Group names passed in read tokens, content visibility, the visitor header, or Razor's visitor groups must also be ASCII: 1 to 64 printable ASCII characters with no spaces, `|`, `&`, or `,`. Non-ASCII names are refused with `usage`/`badInput` naming the invalid value.

Once the model declares any, read tokens and Razor's visitor groups are checked against them. The visitor header is checked only for the ASCII rule and against the read token's groups. Content visibility is always checked against the declared groups, and a group the model does not declare is refused there, even when the model declares none. Read tokens and Razor visitor groups accept undeclared (ASCII-valid) names when the model declares no groups.

To make every entry of a type at least as restricted as a group, put `[Visibility]` on the type. It takes `Visibility.SignedIn` or declared groups. An entry can narrow its type's minimum, not widen it. [Field types and attributes](/docs/ref/field-types) lists where each attribute can go and the build errors (`ARN0036`) for a wrong one.

## Fields only some readers get

`[Visibility]` on a field of an entry type restricts that field only. In REST and other JSON documents, a reader without access gets the entry without the field: it is omitted rather than `null`, so a hidden field can't be mistaken for an empty one. GraphQL and typed reads give `null` instead, or an empty list for a list. Use `Visibility.Nobody` for an authoring-only field that should not reach the Query API, even in a preview.

A field with a visibility must be nullable or a list, and can't be the title or a field the route uses. In typed reads it is `null` (or an empty list) for a reader without access, and in the generated TypeScript and GraphQL it is optional. Filtering (`where`), sorting (`sort`), or counting (`by`) on it from a reader without access is refused as `usage`/`fieldHidden`. [Declare groups in the model](/docs/how-to/restrict-content#declare-groups-in-the-model) shows `[Visibility]` on a type and a field.

A restricted field is never indexed for full-text or vector search, regardless of `[Searchable]`, and neither are any components or plain objects nested below it. That prevents search from matching a public entry on a hidden value.

### Searchable references

A referenced entry's title is indexed for search only when the referrer's effective visibility implies the target's. A restricted target is left out for every reader, members included. Until the indexer's next pass, a target that was just restricted can still be what finds an entry; the target itself is hidden at once.

When a field gains or loses a visibility and any searchable field at or below it is affected (in the old or new schema, including one inside a component or plain object it holds, or a component's or plain object's own field), applying the schema plan drops the search documents and vector chunks of every entry type that can hold it before the indexers rebuild them.

An admitted reader who filters, sorts, or counts by a field with a visibility gets a `private, max-age=0` response, because which entries appear and their order depend on a value not every reader gets. A query that reads, filters, sorts, and counts by public fields only stays publicly cacheable when read without a token, except on a private site, where a tokenless anonymous read is personal too. A read with a token is `private, max-age=0` regardless of the fields used.

A computed value does not inherit the visibility of the fields it reads. If it reads a restricted field, give it a `[Visibility]`. Use the same one if it should reach the same readers.

The build warns (`ARN0041`) only when it declares no `[Visibility]` at all. It sees only fields the getter or `Compute…` method reads directly. It does not see fields read through an ordinary called method or on a referenced entry, but it does follow a call to another computed value's `Compute…` method. It stays silent for a `bool` that only compares the field with `null`. The names are not compared.

Declare the property `partial`, nullable or a list, and compute it in a private method named `Compute` followed by the property's name:

```csharp
[Visibility("members")]
public string? MemberNote { get; init; }

[Computed, Visibility("members")]
public partial string? MemberNoteLine { get; }
private string? ComputeMemberNoteLine() => MemberNote?.ToUpperInvariant();
```

Changing a computed value's visibility is a [schema plan](/docs/topics/schema-migrations) step, as it is for a stored field.

Field visibility is set in code only, not by editors.

The CMS doesn't sign your visitors in: your front end does, with its own accounts, and then tells the Query API which groups the visitor is in. To create a read token, send the visitor header, or wire up a headless front end or Razor, follow [Restrict content](/docs/how-to/restrict-content).

## When a reader isn't admitted

Reading a restricted page directly, by path, URL, or ID, returns the problem reason `restricted`. Because the visitor already requested that URL, returning `restricted` lets your front end prompt for sign-in instead of showing a 404:

- `401` with the code `unauthenticated`, for a signed-out reader (no token, or the header says `public`);
- `403` with the code `refused`, for a signed-in reader who doesn't meet the visibility requirement.

The problem's `visibility` says what the page needs, as requirements, and the response is `Cache-Control: no-store`. In GraphQL it is an error with `extensions.code: "restricted"`. A singleton the reader can't access returns `not_found`. A fallback route or a redirect from an old path leads to the page, which then returns `restricted`.

Everywhere else restricted content is absent: listings, search, trees, routes, and breadcrumbs exclude it, and references to it are `null`.

In the front-end libraries:

- `@aronia-cms/client` throws a `RestrictedError` (test with `isRestrictedError`). Its `signedIn` is `false` for a `401` and `true` for a `403`, and `visibility` holds the requirements.
- Astro's `resolvePage` returns `{ kind: "restricted", error, response }`, where `response` is the bare `401` or `403`; render your own "sign in to read this" page with it.
- In .NET typed reads, resolving a path gives a `ResolvedRestricted`, with `SignedIn` and `Visibility`, and reading an entry throws the problem.
- In Razor, a restricted page responds with the `VisitorScheme`'s challenge (not signed in) or forbid (signed in), or a plain `401` or `403` without one. Set `RazorSiteOptions.OnRestricted` to render a custom page instead. The response is `private, no-store` unless you set a `private` header of your own; it is never public.

## Restricted files

An asset's file follows the asset's visibility. A restricted asset's URL includes an `&access=…` signature covering the file. The signature expires at the end of the hour after the one it was read in, so a URL stays the same across reads within the hour and expires within two hours. Only readers who can access the asset get the signed URL; everyone else gets `null`. The image helpers in `@aronia-cms/client`, the Astro components, and Razor's `<Picture>` keep the signature when adding their parameters, so front ends do not need to sign anything.

The plain URL of a restricted file, or one with a wrong or expired signature, is refused as `refused`/`signatureRequired` (`403`), for the file and every transform of it. A signed file is served `private`.

> **Warning: A public asset in a restricted field stays public**
>
> A public asset in a members-only field is as public as the asset: make the asset restricted too.

## Search, sitemaps, and caching

| Surface | Behavior |
| --- | --- |
| Search | Full-text and semantic search on the Query API return only what the reader can access. Fields with a visibility, and everything below them, are not indexed. A referenced title is indexed only when the referrer's visibility implies the target's. |
| Sitemaps | `Aronia.Razor`'s `sitemap.xml` reads as an anonymous visitor, so it lists public pages only. Build a headless sitemap from the routes listing the same way, with the client from an adapter, or with `withVisitor(null)` on your own client that has a read token. |
| Caching | Successful Query API content responses read with a token are `Cache-Control: private, max-age=0` with `Vary: Authorization` (and `Aronia-Visitor-Groups` when sent), so a shared cache does not keep them. Responses read without a token hold public content only, except on a private site. |
| Webhooks | Webhooks read as an authoring actor and see everything. Each entry event that names an entry includes its effective `visibility` (null when the entry's row is gone), and a webhook with `visibility: public` sends only IDs for entries the public can't read. See [Webhooks](/docs/topics/webhooks). |
| EF Core bridge | Filters entries by visibility, but not fields. See [Query published content from EF Core](/docs/how-to/ef-core). |

### Search rebuilds and cache purging

Changing a field's visibility drops search documents and vector chunks as described under [Searchable references](/docs/topics/visibility#searchable-references), so nothing is found through it before the indexers rebuild.

A listing or count whose `where`, `sort`, or `by` uses a field with a visibility is `private` for an admitted reader. A visibility change purges the entry's cache tags, its listings, the routes of pages whose visibility changed, and entries that reference it.

## Changing the model

A [schema plan](/docs/topics/schema-migrations) requires confirmation before making restricted content more public:

- Widening a type's `[Visibility]` minimum, or widening or removing a field's `[Visibility]`, is a **destructive** step because more readers get the content. It requires `dotnet aronia schema apply --allow-destructive` in development. Outside development, a person must approve the plan (`schema.approve`). Apply the approved plan with `dotnet aronia schema apply --plan <hash>`. `--plan` implies `--allow-destructive`. Narrowing applies like any other change, though narrowing a field isn't consumer-safe because front ends must handle it missing.
- Removing a group is refused while entries name it.
- To rename a group, keep the old name in `RenamedFrom` on the group's own attribute. The plan rewrites stored visibilities and read tokens' groups and purges the site; front ends that send the old name as a visitor's group must move to the new one.

```csharp
[assembly: VisibilityGroup("subscribers", Label = "Subscribers", RenamedFrom = ["members"])]
```

Source: https://getaronia.com/docs/topics/visibility
