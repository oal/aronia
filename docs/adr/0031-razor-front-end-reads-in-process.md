# The Razor front end reads the query engine in process, and references carry what was read

Aronia is headless, and stays so. Teams that work only in .NET still need a Node process to render a site. The **Razor
front end** (`Aronia.Razor`, [07](../spec/07-frontend.md#the-razor-front-end-m19)) is a third supported front end beside
TanStack Start and Astro: static Razor components, one template per page type, in an ASP.NET Core app. It is
built in phases (M19, [12](../spec/12-roadmap.md#the-razor-front-end-m19)), all done. A throwaway spike rendered the sample
content this way, with the admin's preview pane and its unchanged overlay. Three parts are hard to reverse once sites
depend on them.

1. **The site runs in an Aronia host and reads the query engine in process.** There is one way to read, the engine the
   Query API uses, so REST, GraphQL and Razor agree on visibility, fallback, preview and cache tags. The host may be the
   one that serves the admin, or a second host on the same database that serves the site only. Razor gets no ability the
   Query API lacks: what it needs and the engine can't do is added to the engine, for every front end.
2. **Templates read the model's own types, and references carry what was read.** `Ref<T>`, `Asset<T>` and `Link` get
   members a read fills in: a reference's title, URL and, when the template included it, its entry; an asset's file; a
   link's URL and title. There is no second set of types for reading. While content is being authored the members are
   empty, and equality stays by id.
3. **A template names the references it includes.** C# can't infer the shape of a read from a query as TypeScript does
   from `select`. `[Include(nameof(Article.Author))]` on the template says it, an analyzer checks the name, and reading
   an entry that wasn't included throws an error that names the missing include. It is never shown as "not published".

## Considered options

For rendering:

- **View components and Razor views** (MVC): no typed parameters checked at compile time, no slots, no scoped CSS,
  and a class plus a view per component. Razor components have all four and render statically without any Blazor script.
- **Static Razor components** (chosen): the component model Astro users know, in one file.

For the types templates read:

- **The model's types as they are, with a resolver** (`Read.Title(entry.Author)`): no change to the public value types, but
  every reference, image and link in every template goes through the resolver.
- **Generated view types** (`ArticleView`): the cleanest reading, but a second type for every entry, component and plain
  object, and a shared component can't take a model type and a view alike. In the spike a cut-down article needed 64
  lines of views, which a generator would write and everyone would still read.
- **References that carry what was read** (chosen): templates as clean as with views, on the types people already know.

For where the site reads:

- **A .NET client over HTTP**, as the other front ends have: the site could run anywhere, but it needs a second typed client
  with its own query builder, serialization and preview session, for the same data from the same process or the
  same data centre. Rejected; a .NET app elsewhere can call the Query API.
- **EF Core over the read model** (`Aronia.EntityFrameworkCore`): it reads published content only, so it can't preview, and
  it collects no cache tags. It stays what it is, a way to join content with an app's own tables.
- **The query engine in process** (chosen).

## Consequences

- `Aronia.Abstractions` is a public contract, and its value types now have members that are empty when authoring. The
  documentation and the types' comments have to say so, and the members never take part in equality or in what is
  written back.
- A reference has to know whether it was included: `Entry` is empty both when it wasn't and when the target isn't there.
  The readers therefore take the selection, not only the document.
- The engine returns `null` for a reference whose target isn't live or is hidden, included or not, and a draft in a preview may
  lack required values. The model's types say neither can happen. A typed read fills in an empty value (a required reference
  becomes a reference to nothing) instead of failing the page (refined in M19-A).
- Reading doesn't depend on rendering, so it lives in the core beside the engine, and `Aronia.Razor` only renders
  (M19-A).
- Whether a reference was included is a runtime error, not a compile-time one. The analyzer catches names that don't
  exist, not a template that reads what it didn't include.
- The engine's public surface grows: making a request's read scope was internal before M19-A.
- A site that shares a host name with the admin shares its origin. Script injected into the site can then act as a
  signed-in editor who visits it. That is each developer's choice ([09](../spec/09-security.md#a-site-and-the-admin-on-one-host-name)):
  a second host name or a site-only host separates them. With two host names in one process each answers on its own only
  (M19-C), since a site's page shown on the CMS's host name would be on the admin's origin again.
- Two hosts on one database can run different versions for a while. The site-only host is the one that follows: it writes
  nothing and applies no schema plan, and says "unavailable" where it can't know, never "not found"
  ([02](../spec/02-architecture.md#site-only-hosts-m19)).
- A site on the CMS's host name shares its URL space with the CMS's own addresses, so publishing at one of them is refused.
  Sharing decides it, not the front end, and the host knows it from configuration: nothing about it is in the model
  ([03](../spec/03-content-model.md#reserved-addresses-m19)).
- Behaviour that the npm packages have (rich text, image URLs, the preview handshake, stega) is written a second time
  in C#. Both run the same fixtures, as the Markdown parser and the stega codec do already.
