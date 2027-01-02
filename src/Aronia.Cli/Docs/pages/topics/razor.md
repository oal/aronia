# Razor sites

How the CMS host renders a site with Razor: templates, typed queries, components, and caching.

> **At a glance**
>
> `Aronia.Razor` renders server-side HTML inside the CMS host using static Razor components typed against your C# model, with no Node.js runtime, no second deployment, and no codegen step.
>
> - `App.razor` is the site's document: `<SiteHead />` in the head and `<PageView />` in the body. `MapAronia()` maps the site behind every other endpoint, and `/admin`, `/api`, and `/mcp` are never pages ([How a page renders](/docs/topics/razor#how-a-page-renders)).
> - Templates inherit `PageTemplate<T>` and component views inherit `ComponentView<T>`. Duplicate templates or conflicting views stop the host at startup, and a component without a view is omitted with a warning ([How a page renders](/docs/topics/razor#how-a-page-renders)).
> - `Site` reads as the visitor or preview sees it and records cache tags automatically. Queries, projections, includes, and components are also listed in [Razor reference](/docs/ref/razor) ([Typed queries](/docs/topics/razor#typed-queries)).
> - A page renders in its locale's culture; set `options.Culture` in `AddRazorSite` to choose another ([The page's culture](/docs/topics/razor#the-page-s-culture)).
> - By default each request renders from the database. `Aronia:PageCache:Megabytes` caches pages in host memory and purges them on publish ([Page cache](/docs/topics/razor#page-cache)). The steps are in [Render a site with Razor](/docs/how-to/razor-front-end).

`Aronia.Razor` renders a site inside the CMS host using static Razor components typed against your C# model. Pages render as server-side HTML; add interactivity with `<script>` tags or custom elements. Because the site runs inside the host, there is no Node.js runtime, no second deployment, and no codegen step, and preview and click-to-edit work without extra configuration.

To build the site, see [Render a site with Razor](/docs/how-to/razor-front-end). Every option, member, and helper is in [Razor reference](/docs/ref/razor). To compare it with a separate front end, see [Front ends](/docs/topics/front-ends).

## How a page renders

`App.razor` is the site's document. It puts `<SiteHead />` in the `<head>` and `<PageView />` in the `<body>`, which renders the page's template in its layout. A template names its own layout with `@layout`; `PageView`'s `DefaultLayout` is the layout of one that doesn't.

`MapAronia()` maps the site behind every other endpoint of the app. A page never hides your own endpoint or static file, and the CMS's own addresses (`/admin`, `/api`, `/mcp`) are never pages. `NotFoundTemplate` and `ErrorTemplate` supply the site's 404 and error pages.

A template renders the pages of one type by inheriting `PageTemplate<T>`. A type renders with its own template when one exists, else with the template for the nearest interface or base type it has. Two templates for one type, or two templates for equally near types, stop the host at startup.

A component view renders one component type by inheriting `ComponentView<T>`; a component in a list without a view is omitted, with a warning logged. A site view for the same model type replaces a package view, and two views for one type, or any page template in a package assembly, stop the host at startup. Templates, component views, and naming rules are covered in [Render a site with Razor](/docs/how-to/razor-front-end#templates).

## Typed queries

`Site` reads the site as the request's visitor sees it, or as its preview shows it. Everything it reads adds its cache tags to the page's `Cache-Tag` header, including what wasn't found (since it might be published later), so, within the 200-tag budget (`Aronia:Cache:MaxTags`), a publish purges exactly the pages that read it; over the budget the header holds the site's `s:` and `x:` tags instead, and every publish that can change the site's content purges that page.

Templates query with `Query<T>()`, read singletons with `SingletonAsync<T>(key)`, search with `Search<T>(text)`, and walk the page tree with `TreeAsync()`. The query language is the same as the [Query API](/docs/ref/query-api)'s: filters, sorts, limits, and cursors. [Razor reference](/docs/ref/razor#typed-queries) lists every method, filter, sort, and limit, and [Render a site with Razor](/docs/how-to/razor-front-end#lists-and-menus) shows a paged list and a menu.

## Projections

`.Select(...)` reads only the fields a template displays and returns `EntryValue<TResult>` with the projected `Value` and the entry's identity fields. Filters and sorts may still name fields the selector does not return. A computed value can have a `[Visibility]` of its own, and computed values do not inherit source visibility. See [Projections](/docs/ref/razor#projections) for the selector rules and the fields it returns.

## Includes

A reference holds the referenced entry's ID, title, and URL. To read its fields through `Ref<T>.Entry`, declare an include on the template with `[Include(nameof(BlogPost.Author))]`, or name it on the query with `.Include("Author")`, at most three references deep. Without one, `Entry` throws a `NotIncludedException` that names the include to add, so a template never reads references one at a time by accident (an N+1). See [Includes](/docs/ref/razor#includes).

## Built-in components

`Aronia.Razor` provides `<SiteHead>`, `<PageView>`, `<PageHead>`, `<RichTextView>`, `<ComponentList>`, `<ComponentItem>`, `<Picture>`, `<SiteStatistics>`, and `<SearchStatistics>`. `<RichTextView>` takes `<Node>` and `<Mark>` to render a kind of block or mark another way.

Structured data is on by default: every entry page with an absolute canonical URL has a JSON-LD graph of the site and the page, a template adds schema.org nodes by overriding `JsonLd(JsonLdContext context)`, and component views add theirs by overriding `JsonLd` on `ComponentView<T>`. `PageHead` also writes share image tags from `ShareImageOf`. The full list of props and the share image rules are in [Built-in components](/docs/ref/razor#built-in-components).

## The page's culture

A page renders in its locale's culture. `CurrentCulture` and `CurrentUICulture` are set for its template, layout, and components, so `IStringLocalizer` with `.resx` files (`Text.resx`, `Text.nb.resx`) matches the page's locale and formats numbers and dates accordingly.

By default, the culture is the one .NET knows for the locale's name (`RazorSiteOptions.CultureOf`). Set `options.Culture` in `AddRazorSite` to choose another (for example, `en-GB` for `en`), or set it to `null` to keep the host's culture. `SiteRequest.Culture` reports the chosen culture. Write machine-readable values (`datetime` attributes, JSON-LD) with `CultureInfo.InvariantCulture`, and keep editor-editable text in a localized [singleton](/docs/topics/content-model). The `Culture` option is listed in [Razor reference](/docs/ref/razor#razorsiteoptions).

## Page cache

By default, a Razor site renders each request from the database, so the host itself never serves a stale page. To cache finished pages in the host's memory, set `Aronia:PageCache:Megabytes`; [Caching](/docs/topics/caching) explains what is kept, how a publish purges it, and what is never cached, and [Cache headers and tags](/docs/ref/cache-headers) lists the response headers.

## Site-only hosts

To run dedicated front-end instances without exposing `/admin`, `/api`, or `/mcp`, set `Aronia:Roles` to `site` and connect with a read-only PostgreSQL user. The same image serves both roles, so the site instances scale independently. See [Run site-only hosts](/docs/how-to/site-only-hosts) and [Split roles when scaling](/docs/how-to/deploy) in the deployment guide.

## Forms

For a form that editors build in the admin, such as a contact form, see [Add a contact form](/docs/how-to/contact-form) and [Change how a form looks](/docs/how-to/customize-forms). A form that your own code acts on is an ordinary endpoint of your app, returned with `SitePageResult<TComponent>`; the component and endpoint code, and `AntiforgeryToken`, are in [Razor reference](/docs/ref/razor#forms).

Source: https://getaronia.com/docs/topics/razor
