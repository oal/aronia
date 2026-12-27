# 07 Frontend

A front-end developer gets server rendering, precise generated types, preview, editing on the page and exact cache invalidation, with little code that
belongs to one framework. TanStack Start, Astro and [Razor](#the-razor-front-end-m19) are supported. Nuxt, SvelteKit and Next.js are to follow.
The website says how to use each.

## Layers

| Layer | Packages |
|---|---|
| Generated types | `aronia codegen` writes `aronia.gen.ts` from the manifest |
| Framework-free | `@aronia-cms/client`, `@aronia-cms/richtext`, `@aronia-cms/preview` |
| Components | `@aronia-cms/react`, and the `.astro` files of `@aronia-cms/astro` |
| Adapters | `@aronia-cms/tanstack-start`, `@aronia-cms/astro` |

- **Adapters stay thin.** They connect the framework-free packages to one framework's routing, headers and refresh, and hold no behaviour of their own.
  Virtual modules, global provider hacks and inlined function source would couple them to a framework's internals.
- **The framework-free packages run anywhere**: Node, Bun, Deno, workers and edge runtimes. They need no DOM on the server, and the client has no
  runtime dependencies.

## Codegen

- **It works from the manifest**, a file or a running host's, and never needs a server when it has the file. The output is deterministic and doesn't say
  where the manifest came from, so both sources give the same text. `--check` fails on a stale module, for CI.
- **A field is `T | null` exactly when the manifest says `nullable`**, and never `?:`. The one exception at run time is a retired required reference (or one inside
  a retired field), which can read as `null`, since nothing keeps its target live ([04](04-schema.md#schema-migrations)).
- **Component lists are unions discriminated on `type`.** A loose block type would give up what codegen is for.
- **Drafts are partial at any depth** (`Draft<T>`): every field may be `null`, lists stay lists, and whole values stay whole.
- **A field kind the CLI doesn't know stops codegen**, and so do two declared names that clash. It never falls back to a loose type.
- Decimals are strings, for precision. Dates, times and instants are strings with brands that keep them apart. A reference is a stub narrowed to the types it
  may point to.
- Retired types stay in the unions while they are still served.
- A locale the host serves but the generated types don't know still arrives at run time.

**GraphQL.** The introspection file is computed from the SDL writer that the model build and the host use, so no server is needed. A trusted document is one named query
with the fragments it spreads, and its id is the SHA-256 of that text. Operation and fragment names are unique, documents hold no interpolation,
and mutations are refused. Documents are registered with the host before the front end that sends them is deployed.

## Two ways to query, one engine

The typed client (REST) and GraphQL use the same engine, so filtering, expansion, visibility, preview and cache tags are the same
([ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md)). A project may mix them.

`cms.graphql(document)` sends a trusted document's id with `trustedDocuments`, the default in production, and its text without:

- **A stale documents module is never silent.** When a document's own text differs from the module's, the client warns and runs the text. With `trustedDocuments` it throws,
  since the id would name another document.
- **An id the host doesn't know** is sent again as text, once. A production host refuses it, and that refusal is the error.
- **Cache tags, preview tokens and the bound site** work as in a REST call. The client fills in a `$site` variable that the operation declares and the call left out.
  An explicit value, `null` included, stays.

## The client and the typed query builder

- **The result type is inferred from `select`.** Unknown fields, presets, component types, filters on fields that aren't `[Filterable]` and sorts on fields that aren't
  `[Sortable]` are compile errors. System fields can always be filtered and sorted on. At run time an unknown field or component type is a `TypeError`, and the host refuses the rest.
- **Equal queries give equal URLs** (sorted keys, canonical encoding), so they share a CDN entry. One place turns a query into a URL, and a batch entry is the same
  description of the query.
- **A GET whose URL would be too long goes as a `POST`** (`batchGetLimit`, 4000 characters). Shared caches don't keep that, and it isn't retried.
- **Errors are thrown as `AroniaError`** with the problem's `code`, `reason`, `hint` and `fix`. A failed response reports its cache tags too, so a page that shows a miss is
  purged when the content appears.
- **A client on a schema with several sites and none chosen throws** for a query that needs one, and names `cms.forSite(site)`.
- **The site's answer is kept.** `cms.site()` keeps its answer for a minute. When a refresh fails for a passing reason (unreachable, a timeout, 5xx, 429) it uses the last good
  answer for up to a day, but never after another 4xx. Sites change only when the host restarts, so a short outage must not make pages `noindex`
  or leave a site without its locales.
- **Types of the Authoring API client** (`@aronia-cms/client/authoring`) are generated from the committed OpenAPI document.

**Time limits**

- `timeoutMs` is per attempt. A GET is retried (`retries`, once by default) after a network failure or a 502, 503 or 504. **A timeout is not retried**, or a slow host would get
  more work.
- **A page view has one deadline**, and every read it makes shares it (`client.withDeadline(at)`). A read past it fails at once with a
  `DeadlineError` and doesn't start. It costs a page that is slow but working: the visitor gets the error page even if the CMS would have answered a
  moment later. The next request starts over with a new limit.
- One caller's deadline never aborts a read that others share. That caller stops waiting, and new callers start a fresh read.
- The change feed, static builds, preview's routes and stream, statistics and the revalidate endpoint are not page views and get no deadline unless a call names one.

## Routing: one catch-all route

A catch-all route resolves the path and answers by what it gets:

| Result | Answer |
|---|---|
| An entry | the template for its type, from a registry. A missing type is a type error unless there is a `fallback` |
| A redirect | the redirect |
| Gone | 410 with the site's not-found page, or a short plain page where the framework can't render that one |
| Nothing | 404 with the site's not-found page |
| Restricted | 401 or 403 ([Members-only content](#members-only-content)) |

### Per framework

| | TanStack Start | Astro |
|---|---|---|
| Resolves in | `loadPage`, in a server function | `resolvePage`, in `[...path].astro` |
| Other reads | `withRequest` | `Astro.locals.aronia.client` |
| Cache, preview routes, headers | `aroniaHandler` around the server entry | `aroniaMiddleware` |
| After a draft change | `router.invalidate()` | the page reloads |

Both follow these rules, and so does Razor unless [its section](#requests) says otherwise:

- **A response carries the tags of everything read for it**, misses and failed reads included. Astro reads HTML whole before it sets the headers, since components read
  while the page streams. With `stream: true` only the frontmatter's reads tag the page.
- **`Cache-Control`** is `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` by default, since a publish purges. `private` or `no-store` from any part of the page
  wins. An error is always `no-store`. A preview is `private, no-store`.
- **An answer to a request with a preview cookie is never public**, also when the token was refused: at least `private, max-age=0`.
- **A signed-in visitor's request neither reads nor fills the page cache.** The visitor hook runs once per request, before the cache. If it throws, the answer is a 500
  with `no-store` and never the cached public page.
- **Too many tags** (`maxTags`, 200) collapse to `s:{site}` and `x:{site}` in the header only. The page cache keeps the full list.
- **An error thrown to the browser doesn't name the CMS's address.** TanStack Start writes a thrown error into the page's HTML. So a failed read, and an error of the app's own that names the CMS's host or is
  a failed `fetch`, is logged on the server and thrown as a copy without details. Other errors pass as they are. Development shows the original.
- **The page shell** (menus and settings around every page) is read beside the page, never as side queries on `resolve`. Its locale is the route's, not the entry's, because a
  fallback page belongs to the address's locale. A redirect that never used the shell doesn't carry its tags.
- **Entering preview** is refused unless `Sec-Fetch-Site`, or else `Origin`, says that the post comes from the site itself, so another site can't put a browser into a preview of its choosing. A client that sends neither `Sec-Fetch-Site` nor `Origin` isn't a browser to protect.

**Astro's own**

- Its route cache isn't used: it answers before the middleware runs, so a preview request would get the published page, and it purges only exact tags.
- Its Node adapter gives the host as `localhost` unless `security.allowedDomains` matches. The middleware then takes the `Host` header, but a probe host (an IP address or `localhost`) only when it is
  a configured origin of a site. The starter fills `allowedDomains` from `ARONIA_ALLOWED_HOSTS` and leaves it empty by default. Allowing every host would trust
  `X-Forwarded-Host` from anyone, and one visitor could then store another host's page in a cache.
- **The content layer loader** reads every route once, then follows the change feed. A changed entry's page and every stored page that names the entry are resolved again,
  found by id and never by the stored path, so a page that moved with its parent is kept. It starts over when its `select`, types, locale or the schema change, or when the host refuses the cursor.

**Where the CMS is.** A JavaScript front end reads `ARONIA_URL`. It has a default only under a dev server and in Vitest. A deployment that forgot the variable stops
when it starts, rather than looking for a CMS on its own machine. An Astro build with a prerendered page fails without it, since the build reads the CMS.

**Protective headers** are in [09](09-security.md#a-sites-pages). With `contentSecurity`, TanStack Start reads a page whole before it sends it.

### Which site and locale

The rule is `siteOfRequest` and `resolveOfRequest` in `@aronia-cms/preview`, and Razor's is the same. The site is the first of these that exists:

1. the adapter's `site` option, else the client's own site
2. the host's only site
3. in a preview, the token's site
4. the site with an origin, for any locale, on the request's host
5. the site that the CMS says the host is an alias of. The answer is then a redirect to its origin

**A host name that is nobody's.** Where the host name picks the site or the locale, it gets a 404 if the site is indexable, so a proxy that rewrites `Host` is noticed. If the site isn't indexable it gets the page. A probe host always gets a page,
since health checks use one. Such a page is `noindex` and `no-store` in Razor, and in the adapters on a site with a host per locale. Where the host name picks nothing, any host shows the page, and the canonical URL names the origin.

**The locale** comes from the path. On a site with a host per locale (`urlStrategy: "hostPerLocale"`, [03](03-content-model.md#sites)) paths name none, so it
is the locale whose origin the host is. Every URL the helpers write is then on its own locale's origin, and each host has its own sitemap and `robots.txt`.

- A page whose site or locale was picked by host says `Vary: Host`. Some CDNs don't cache a response that varies on that. Set those to key on the host and ignore the header.
- The front end must see the browser's `Host`. A proxy keeps it, or redirects aliases itself.
- When the site can't be read at all, the page is `noindex` and `no-store`, so no cache keeps it past the outage.
- A server route outside a page (a sitemap, `robots.txt`) gets its client from the request too, and says `Vary: Host` where its answer differs by host. It is `no-store` where the site has no origin, since its addresses then come from the request.

## The Razor front end (M19)

`Aronia.Razor` needs no Node: it renders a site with static Razor components in an Aronia host, reading in process
([ADR 0031](../adr/0031-razor-front-end-reads-in-process.md)). It can do nothing the Query API can't, and what a template needs that the engine lacks is added to the engine, for every API.

### Templates and component views

- **Inheriting is registering.** A template inherits `PageTemplate<T>`, a component view `ComponentView<T>`. `T` may be an interface, and the nearest type wins. Two that are equally near, two for one type, and an
  include that names no reference stop the host at startup. A type nothing renders is a warning.
- **A page whose type has no template** is an exception naming the type in development, and the site's error page elsewhere. A component without a view is left out and logged
  once.
- **A package brings component views only**, never page templates. The site's own view for the same model type replaces a package's. Two packages with a view for one type stop the host unless the site has its own.
- **Names.** A Razor component is a class named after its file, so `Article.razor` would hide the model's `Article`. Templates are `{Type}Template.razor` and views `{Type}View.razor`, and
  model types don't take the names of `Aronia.Razor`'s public types.
- **The site owns its document and layouts.** Aronia supplies the head, pictures, rich text, component lists and the preview script.
- **Rendering is static.** An interactive part is a custom element. Blazor's interactive modes aren't blocked, but may not work with preview.
- **There is no raw HTML**: text and attributes are encoded, and an unsafe link is shown as its text.

### Reading

`Aronia.Reading` is in the core, not in `Aronia.Razor`, so any ASP.NET Core code can read this way. `ReadScopes` makes the scope for it and for the Query API's endpoints, so one definition says what a
token or a group may read. There is no HTTP client for .NET.

- **A reader trusts the groups it is given**: the caller has checked the visitor. It checks a preview token as the Query API does.
- **An instance holds what its visitor may read.** A field or computed value that `[Visibility]` hides is `null` or an empty list. `[RequiresPermission]` and `[PersonalData]` hide nothing from a site's visitors ([04](04-schema.md#computed-values-rules)).
- **`[Include]` names the references to read whole**, at most three deep. Reading one that wasn't included throws and names the include to add. An included reference that isn't live is `null`.
  A component view's includes apply wherever the component is, except inside an included entry, so a read never grows past what the template says.
- **The query offers only what the engine supports.** A filter or a sort the engine would refuse is a build error.
- **Several reads may run at once** on one reader. `ResolveAsync` sets the locale of the reads after it, so it is awaited first. Each read holds one connection and
  never waits for a second while it does, so a small pool makes reads slower and can't deadlock them.
- **A typed projection** (`Select`) reads only the fields its selector touches. Only a returned, filtered, sorted or counted field with a visibility makes the answer restricted. An input of a computed value doesn't:
  the value has a visibility of its own, and a reader it doesn't admit gets null, never the getter's result. A selector that hides what it reads (passing an entry or
  a component to a helper, grouping a list of them) throws and names the expression.
- **Cache tags** of every read are collected, misses included. `Personal` says that a response must stay out of shared caches.

### Requests

- **The site's endpoints come after all others of the app**, whichever was mapped first. A path below `/__aronia` is never a page. Neither is one below `/api/authoring` or `/api/query`
  on a host name the site shares with the CMS. On a host name of the site's own those are paths like any other.
- **A page is rendered whole before anything is sent**, so its headers have the tags of every read, and a failure halfway is an error page.
- **One time limit per page view** (`PageTimeout`, 10 seconds). When it has run out by the time rendering ends, the visitor gets the error page as a 503 with `Retry-After`, whoever's read
  it was, and nothing is kept. The error derives from `TimeoutException`, not `OperationCanceledException`, since Blazor ignores a cancelled component and would send half a page. The app's own reads stop only if they honour `SiteRequest.CancellationToken`.
- **The error page should read nothing**, because reading may be what failed. When it fails too, the visitor gets a line of text. An unreachable database is a 503, another failure a 500.
- **A page of the app's own** (`SitePageResult<T>`) is `no-store` unless its endpoint says otherwise. Read with a visitor's groups it is `private` all the same.
- **A page where a template caught a failed read** is `no-store`, since it shows less than it should. A refused cursor doesn't count.
- **`ETag`.** A page has a weak one, and a matching request gets a 304. The page is still rendered. Previews, `no-store` pages, answers that set a cookie and page endpoints have none.
- **The sitemap** leaves out what `HiddenFromSearch` names, also as an alternate of another locale. `robots.txt` refuses everything where the site isn't indexable.
- **Stega marks** stay in the page's text only ([Stega](#stega)). A value a template compares is marked in the admin's pane, so compare ids and enums.
- An app that sends its own `frame-ancestors` must name the preview's admin origin in it ([09](09-security.md#a-sites-pages)).
- It differs from the other adapters in two ways: a path with a slash at its end shows the page, and a redirect within one origin is sent as a path.

### Visitors who sign in

Signing in is the app's own code. The site asks a hook, `VisitorGroups`, which [visibility groups](09-security.md#who-can-read-published-content) the visitor is in: `null` for one who isn't signed in, an empty list for one in no group.
Take the groups from the sign-in, never from the request. When the hook is set, every page says `Vary: Cookie`.

A page the visitor isn't admitted to is answered with `Challenge` or `Forbid` through `VisitorScheme`. Without one it is a plain 401 or 403, never the app's default scheme, which may be the CMS's own sign-in.

### Forms

A form is an ordinary endpoint of the app. A page with an antiforgery token is one visitor's, so it is `no-store`. Put such a form on a page of its own where the page is read a lot.

### Page endpoints

A page endpoint answers at `{page}/{name}` for every page of a type: a feed, a fragment, JSON. It stores nothing and isn't a [route](../../GLOSSARY.md).

- **A page at the path comes first.** A slug never has a dot, so a name with one (`feed.xml`) can't be hidden by a child page.
- **It is as visible as its page.** It has the page's preview, groups, redirects and cache headers, and the page's answer where the page is restricted. Authorization attributes on the handler are refused, since
  they would suggest a second rule.
- **Stega marks are off**, also in the admin's pane, because a mark in a feed or in JSON is junk.
- `AbsoluteUrl` gives a path where the site has no origin outside development: a cache would keep whatever host a request named.

### Words the site writes

The words a template writes itself, and how it writes numbers and dates, are the site's code. Razor renders a page in the culture of the locale its path resolves to, also on the 404 and error pages and where the
content came from a fallback locale. A page endpoint's handler runs in the host's culture, since a feed is written for machines. What machines read (`datetime`, JSON-LD, URLs) uses the invariant culture.

Words editors change are content: a localized singleton with a field per word.

### The page cache

A site with no CDN can keep finished pages in the host's memory (`Aronia:PageCache:Megabytes`, off by default; [design](../plans/razor-page-cache.md)).

- **It keeps what `Cache-Control` lets any shared cache keep**, for that long and at most an hour. It has no rule about content. Before turning it on, check that no template shows one visitor
  something of their own without saying `private`.
- It keeps only pages of entries, on the site's configured origin. It leaves out search results, because the index follows a publish later than the purge.
- **One render at a time per page.** Requests that arrive meanwhile wait, for at most two renders and two seconds. They are given only what the cache kept, never the other request's answer, which may be one visitor's own.
- **A publish drops the pages that read what changed**, on every host, by the event log. A host that can't read the log stops answering from its cache after a minute.
- It is bounded by size and by eight variants a path, of which the one without a query is never dropped for another. Campaign parameters are ignored.

### Where it runs

In the host that serves the admin, or in a [site-only host](02-architecture.md#site-only-hosts-m19) on the same database. The site and the admin may share a host name, but
[one each](02-architecture.md#one-process-two-host-names-m19) is recommended ([09](09-security.md#a-site-and-the-admin-on-one-host-name)). On a shared one the CMS's own addresses can't be pages
([03](03-content-model.md#reserved-addresses-m19)). Pages take images from `/__aronia`, so they never need the CMS's host name.

Not included: form and membership features, static export, and a .NET client over HTTP.

## Cache limits

A page that shows something no publish purges, such as a poll's numbers, needs a shorter lifetime. The code that renders the changing thing sets it (`CacheAtMost`, `cacheAtMost`), in every front end:

- **The shortest limit on the page wins**, whoever sets it and in any order. A limit never lengthens the site's own.
- It cuts `s-maxage`, `max-age` and the stale periods, so no shared cache that counts `Age` serves the page older than the limit. `private` and `no-store` win.
- **A header for CDNs alone** (`CDN-Cache-Control`, `Surrogate-Control`) is the app's to keep in step, also with `private`: Aronia doesn't look at one, and a CDN may prefer it.
- It holds for whatever the request answers, a redirect or a 404 too.
- Zero, less than a second and negative values mean `no-store`, so a computed limit (`nextEvent - now`) needs no check.
- After the headers are sent, development throws and other environments log it.
- Aronia's page caches send an `Age` with a limited page, so a CDN in front counts the time it was kept here. One that ignores `Age` can keep a page for twice the limit.
- A prerendered page is a file, so a limit can't work there. The Astro build warns.

## Members-only content

The front ends' part of visibility ([09](09-security.md#visibility-m20)):

- **The front end signs visitors in and names their groups with each read.** One server-side token that carries every group the site uses serves all visitors, and never reaches the browser.
- **Every client an adapter hands out reads as a visitor who isn't signed in, unless the caller names one.** So a page, sitemap or feed that is cached publicly was never read with the token's groups. Reading with them is asked for
  (`withVisitor(undefined)`). The app's own client, from `createClient`, does read with all of them when it names no visitor, which suits a script.
- **`restricted` is a typed error** (`RestrictedError`, with `signedIn` and `visibility`), from REST and GraphQL alike. The answer is 401 or 403 with `private, no-store`, and the app's own page is shown.
- A group's name that a token couldn't hold fails each read with a message that says which.
- **A static build** has no visitor, so it skips restricted pages and lists them.
- **Restricted files** have signed URLs that expire within two hours. Pages that show them are `private`, so no cache keeps the URL for longer. The image helpers append to the URL and keep the signature.

## Navigation

| The navigation | Read |
|---|---|
| Curated menus | the built-in `Menu`, a keyed singleton. Editors choose its items, and it doesn't follow the tree |
| A menu that opens on click | the tree, one level at a time. `hasChildren` says whether to draw an arrow |
| A whole structure | `cms.tree()`, which walks every page and stops at `maxNodes` |
| A large section listed as content | `entries` with `where: { parent }`, sorted by a field |
| Sitemaps and static builds | the routes listing. It has no tree |

The tree may change while `cms.tree()` walks it. When the tree's version differs between pages it starts over once. If it changes again it keeps what it read, without pages it saw twice or whose parent it didn't see.

## Preview

1. The admin, the CLI or an agent makes a token for a stack (changesets, with or without shared drafts) and a link to the site's `/__aronia/preview?path=…#token=…`.
2. A small page there posts the token to the adapter's route, which checks it with the CMS and swaps it for an `HttpOnly` cookie that expires with the token.
3. The site renders with the token. The bridge listens for changes and asks the framework to refresh.

- **The token travels in the URL's fragment**, which browsers never send, so no server, proxy or CDN logs it. Scripts can't read the cookie. It is partitioned, so the preview works in the admin's frame.
- **The page to go to** is a path on the same origin without dot segments. Anything else becomes `/`.
- **A draft change renders the page again on the server**, so it works the same with server components, islands and plain rendering. The page's data is never patched in the browser, except [plain text](#editing-on-the-page) until the
  server's render catches up.
- **A preview shows that it is one**: a badge with the stack, the expiry and a way out. The admin's frame has its own, so the badge is left out there.
- Leaving is refused when another site asks for it. A token that stopped working falls back to published content.

### A change the stream missed

A draft saved after the page's content was read but before the stream opened would never show. So the page says which events it was rendered with, and the stream says whether there have been others.

- **The cursor** is read with the token's check, before the page's content. The bridge opens the stream with it, and refreshes once when the stream answers `changed`. After a dropped connection the last event's id takes its place.
- **It isn't a position.** On Postgres, positions are given when an event is written, not when it commits, so comparing them would miss a write that commits late. The cursor is the read's transaction snapshot, and a change is an event that the
  snapshot couldn't see. The preview therefore never waits for another transaction, unlike the event log's consumers ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)).
- **It is at most 1000 characters**, since it goes in a URL. A longer list of running transactions is cut, and what doesn't fit counts as unseen: a change may refresh the page once more than needed, and none is missed.
- **No loops.** The frame remembers what it last refreshed for, so a page that comes back unchanged from a cache isn't reloaded for the same change.

### A stream that ended

`EventSource` gives up for good on an answer that isn't a stream, such as a proxy's 502 while the CMS restarts, and doesn't say why. The bridge then asks the address once with `fetch`:

| Status | The bridge |
|---|---|
| 401 | reloads, and the page shows published content. A page whose stream never started does nothing, so it can't reload over and over |
| Another below 500, except 408 and 429, and the stream never started | stops: there is no stream there |
| 400 for the cursor | opens a stream without one, and refreshes when it starts |
| Anything else | tries again after 2 seconds, then 4, 8, 16 and every 30 |

A refresh that comes due while the stream is away waits for it, since the page would become an error page. One that started less than ten seconds before the stream ended is done once more, because a framework doesn't say whether its
refresh got its answers.

### The admin preview pane

The admin ([13](13-admin.md#preview)) shows the site in a sandboxed frame. The two talk by `postMessage`, in **protocol version 2**. A message with another version is ignored. New abilities don't raise the version: each side names what it can do in `features`, and without a feature both send what they
sent before, so packages and admins of different versions work together. The code is `bridge.ts` in `@aronia-cms/preview` and `editor/preview/link.ts` in the admin, which change together with this table.

| Message | From | Says |
|---|---|---|
| `aronia:ready` | page | the page shown and the overlay's `features`, again after navigation without a load |
| `aronia:focus` | page | a region was chosen: `entry`, `locale`, `path`, and for [opening](#fields-opened-over-the-page) `rect` and `open` |
| `aronia:edit` | page | an edit in place: `phase` is `start`, `input`, `commit` or `cancel` |
| `aronia:region` | page | where the open field's region is now |
| `aronia:scroll` | page | where the person scrolled to, when comparing |
| `aronia:highlight` | admin | outline a field, or `entry: null` for none |
| `aronia:fields` | admin | which of the form's fields can be edited in place, with labels and texts in the admin's language |
| `aronia:patch` | admin | a plain text field changed from `previous` to `value` |
| `aronia:point` | both | choose one region without following links or editing |
| `aronia:opened` | admin | which field is open over the page |
| `aronia:outline`, `aronia:scrollTo` | admin | what to outline and show, when comparing |

- **The overlay trusts one origin**: the link's admin origin, and only when the host confirms it (`Aronia:Admin:Origin`, else the issuer's). It never uses the referrer. The admin accepts messages only from its frame's window and origin.
- **`aronia:focus` acts only while it follows the person's own click or key press in the frame**, so a script in the previewed site can't move the form's focus. [Edits](#editing-on-the-page) have the same rule for their start and input.
- **Framing.** A preview page allows the confirmed admin origin in `frame-ancestors`. A site that sends its own framing headers must too.
- A preview across two sites needs https, since its cookies are `Secure`. Chromium takes them over plain http on `localhost` and `127.0.0.1`.

**Slots.** One browser can preview two layers at once, and cookies are per site, not per frame. So each admin tab has a slot, each slot has cookies of its own, and **every request names its slot**: in a header on fetches, in the query on full-page loads and on the stream.

- The last slot used is also in a cookie that scripts can read. It is only for a load that nothing could name (a redirect's target, a history entry), and is read only for a load into a frame, or where the browser doesn't say. A tab of its own gets the site as published, unless its address names a slot.
- A link without a slot gets a random one, so that preview is that tab's only. Leaving clears one slot.
- At most sixteen slots are kept, so the cookies stay well under the 8 KB that proxies allow for headers.
- On a site with a host per locale the link names the form's locale beside the slot, since the pane frames one origin. In a preview it wins over the host.

## Visual editing

- **An address is `entryId:locale:path`**, with components by key (`sections[k:7Hq2].headline`). An index would break when items are reordered. A shared component's fields are addressed in its own entry.
- `editable()` writes the address as `data-aronia`, in preview only. Its paths are typed.
- **Outside the admin's pane** the overlay offers to copy `aronia get <id> --locale <locale> --path <path>`, for a developer or an agent. It copies only an address in the form the CMS writes, since the command is pasted into a terminal.
- The overlay's styles are in a cascade layer, so the site's own rules win, except over the few that must hold (`!important`), such as a region being edited and hidden hints. Custom properties set the look of regions.

### Component views

A list picks the view for each component and tells it where its fields are edited, in React, Astro and Razor alike. A view gets `fields`, `componentKey` and `edit`.

- **A view never builds an address.** `edit("headline")` knows whether the component is in a list, alone, in rich text or shared.
- **Every type the field allows needs a view**, or it is a type error. `null` leaves one out on purpose. A type that the site doesn't know yet is left out and logged once, and the page never fails.
- `edit` is a prop because Astro has no context. It is a function, so an island that hydrates gets what `edit("image")` returns.
- A list's extra `props` can't replace the view's own three.

### Stega

In the admin's pane, preview responses carry each field's address hidden in its text, so a click finds the field without `editable()`. It is the same address. Published reads, a preview in a tab of its own and a frame without a confirmed admin origin never carry marks.

- **A read asks for them** with a preview token and `Aronia-Stega: 1`. The query engine writes them as it projects values, so REST and GraphQL mark the same ones. `Aronia:Preview:Stega` or an adapter's `stega: false` turns them off.
- **Only text a person reads is marked**: text without a format, items of a list of such text, and the first text of each top-level rich-text block. Never slugs, links, enums, numbers, dates, ids, keys, assets, `[Unique]`, `[Hidden]` or computed values, code blocks, `sys` or paths. `[Stega(false)]` leaves out one field.
- **The mark** is `U+2064`, the address's UTF-8 bytes as four zero-width characters each, then `U+2064`. It comes after a plain value and before a rich-text block's first text, which is how the overlay knows that the region is the block. A mark that doesn't decode is junk: it is removed, and is never an address.
- **Don't compare, cut, look up or put a marked string in a URL.** Clean it first (`stegaClean`). The adapters' helpers clean what they write outside the body.
- **Marks stay in text** and in `alt`, `title` and `aria-label`. Razor and Astro take them out of everything else as the page is sent (Astro not with `stream: true`, nor in an `astro-island`, which hydrates from its props). TanStack Start can't, because the page's data is also in a script for hydration, and the two would differ. There a template cleans
  a value it puts in an attribute itself.
- **Marks never reach stored content.** Copying and dragging out of the frame cleans them, and the core removes every mark that decodes from every write.
- **The overlay never writes to the page's DOM to find regions**, so hydration is untouched. `data-aronia` wins over marks inside its element.

### Editing on the page

In the admin's pane the page follows the form as an editor types, and plain text can be edited on the page. Both go through the admin's editor session. **The site never writes, and its token stays read-only** ([13](13-admin.md#on-the-page)).

**From the form to the page.** A patch replaces a marked text only where it holds the field's previous value and nothing else. A cut, formatted or combined text waits for the server's render after the autosave.

**From the page to the form**

- A double-click, or Enter on a focused region, edits in place. A region can be edited when it holds exactly the field's text, the field is in the last `aronia:fields` and the entry is the form's. Another entry's field opens that entry's form instead.
- Enter or leaving commits, and Escape cancels. In a field with several lines Enter is a new line, and Ctrl or Cmd with Enter commits.
- **One edit at a time, bound to its field.** `start` and `input` need the person's activation in the frame. `commit` and `cancel` don't, since none is left after leaving the frame, but they write only while the field holds what the page last set. Typing in the form since then wins.
- **The accepted risk:** a script on the site can type into the field a person is editing there, while they edit it. It writes drafts only, visibly in the form, and the history can undo it.
- An edit ends, cancelled, when the page or the form goes to something else, when the field is no longer offered and when a render removes its element. Refreshes wait while a region is edited, and one follows.
- The element is put back as the framework rendered it, with the same nodes.

**Pointing.** While the admin asks for it (`aronia:point`), the next region chosen is sent as a focus, and no link is followed and no edit starts. Escape ends it on both sides.

**Links.** A plain click follows a link, as on the site. Nearly every link sits in a region, so a pane whose clicks went to the form couldn't navigate. Alt-click or Alt+Enter opens a region's field, and a hint over the link says so. A link's text isn't edited in place.

**A click's focus is sent at once, and the admin waits** 500 ms for a second click where the field can be edited in place. If the frame waited, the click might no longer count as the person's when the message arrives.

### Fields opened over the page

In the admin's full-screen preview a field that isn't plain text opens beside its region ([13](13-admin.md#editing-fields-in-full-screen)). The overlay says what the person asked for and where the region is. The admin draws the field and writes. The feature is `open`.

- The admin offers it in `aronia:fields`: `"double"` opens on a double-click or Enter, `"tap"` (a phone) from the admin's own bar.
- The page keeps saying where the region is as it moves, with a null `rect` while it doesn't show. It also says when the person clicked outside every region or pressed Escape, and the admin decides what that means.
- **On a phone** there is no Alt-click, so the first tap on a link that holds one of the page's own fields selects the field, and the next follows the link. Other links are followed at once, so menus work as on the site.
- An image, a link, a list or a whole formatted text opens only where an element is marked with `editable()`.

### Browsing the page

*The admin redesign's B1.* In the admin's **Browse** mode ([13](13-admin.md#modes)) the previewed page works as it does on the site. The
admin says so with `{ type: "aronia:browse", version, on }`, and again after every `aronia:ready`. It is the `browse` feature of protocol
version 2: the admin sends it only to an overlay that named it in `features`.

While `on` is true the overlay outlines no region under the pointer, gives none a pointer cursor and sends no `aronia:focus`. A click does what the page does with it. A region the admin highlights is still outlined. While the person
points for the assistant (`aronia:point`) the regions are there, whatever the mode.

An overlay without the feature keeps its regions. The admin then ignores its focus messages while the person browses, and sends it no
fields, so nothing opens and nothing is edited in place.

*As built*: `readBrowse` in `bridge.ts` and `PreviewChannel.browse` in the admin's `editor/preview/link.ts`, which change together;
`test/browse.test.ts` and the admin's `test/stage.test.tsx`.

### Field hints

A preview read with `Aronia-Hints: 1` also gets the label and placeholder of each empty field that has a placeholder ([06](06-api.md#field-hints)). `FieldHint` and Razor's `Hint` show it in the field's place.

- **Published HTML is unchanged**: outside a preview, or with an older host, nothing is rendered.
- A field the reader can't see gets no hint, so it is never mistaken for an empty one.
- A hint is a region like any other. A plain text field is edited in place from an empty value, and the hint's text is never the value.
- Hints are hidden when comparing and in pictures of pages. They are in the language of the person who made the preview token.
- The markup is in `tests/fixtures/hints/render.json`.

### Comparing two frames (M24)

The admin shows a changeset's page before and after, side by side ([13](13-admin.md#comparing-on-the-pages-m24)). The feature is `compare`, and `blocks` adds single blocks of rich text.

- **Outlines** are the changed fields' regions, with one label per entry, also where an entry shows on another's page. A path without a region outlines the closest one around it. A changed block is found by its text. When it isn't found, the field's region is outlined.
- **Scrolling.** The page tells the admin where it is only just after the person's own gesture in that frame, so two frames never echo each other. It names regions near a line in the viewport. The other frame moves in proportion between the regions that both have, so shared content stays level and a stretch that only the first one has barely moves it.
- **Each frame has a slot of its own, and keeps its slot state in `window.name`.** The two share the site's `sessionStorage`, so an overlay that keeps its slot there would mix them up: Before would show After. The admin loads a second frame of a site only once a first has named `compare`. Until then it shows one at a time, and says that the site's packages should be updated.
- **Pictures of pages** are frames with `static=1`. The overlay draws nothing in them, and they open no stream, since a browser allows six connections a host over HTTP/1.1 and each live frame would hold one.
- **What the frames read** follows the token, not what the adapter understood: published content and the changeset for an open one, two version overlays for a published one ([06](06-api.md#comparing-a-changeset-m24)).

## Rich text

Rich text is stored and returned as **ProseMirror-shaped JSON under a schema Aronia owns** ([ADR 0007](../adr/0007-portable-rich-text-ast.md)). ProseMirror editors read and write it without a converter. Another kind of editor would need one, and that cost is accepted. TipTap's own export format is not the contract.

- **Nodes:** `paragraph`, `heading`, `bulletList`, `orderedList`, `listItem`, `blockquote`, `codeBlock`, `table` (`tableRow`, `tableHeader`, `tableCell`), `horizontalRule`, `hardBreak`, `text`, and Aronia's `component`.
- **Marks:** `bold`, `italic`, `underline`, `strike`, `code`, `subscript`, `superscript`, `link`.
- **Everything else is refused when saved**, and so is what the field doesn't allow. The generated type narrows components and top-level blocks. Marks and nested nodes are checked only when saved.
- **There is no raw HTML node.** An embed is a component type with validated fields. Content is checked when it is saved, so renderers only escape. A sanitizer at render time would bring a DOM into every server bundle.
- **Optional attributes are left out when unset**, never `null`, except `heading.id`, `codeBlock.language` and a cell's `colwidth`, where TipTap writes `null`.
- **A link** is an internal reference with an optional `anchor` and `query`, or an external address with a safe scheme. `newTab: true` is the only control of its target. There is no free `target` or `rel`.
- **Internal links are references**: in the reference index, resolved to the current URL when read, and unbroken by moves. `url` is ignored on input.
- **Renderers leave out what the validator would refuse today** (an unsafe link, a wrong heading level), since older content may hold it. A link's text stays.
- A document nests at most 20 levels and has at most 50 000 nodes by default.
- All renderers give the same markup (`tests/fixtures/richtext`).

**Markdown** is for agents and imports. It is a subset of GFM that maps onto the schema, parsed by `@aronia-cms/richtext` and by the core. The cases in `tests/fixtures/richtext/markdown` define it.

- **Reading reports what it can't express**: `unsupported` lists the kinds, and `issues` gives the place of each. Raw HTML and images stay as text.
- **What `toMarkdown` writes reads back as the same document**, except for what Markdown has no syntax for: underline, sub- and superscript, `newTab`, heading ids, cell spans and alignment, a table without a header row, and some components. The text of a mark stays. An internal link is written as its URL unless `internalLinks: "ref"` is given.
- **An internal link** is `[text](aronia:<entry id>?<query>#<anchor>)`. In a [plan](08-agents.md#plans) `[text](aronia:$key#anchor)` names an entry by its key. A key may hold `?`, so a key link has no query.
- **A component** at the top level is a directive:

  ```markdown
  :::callout{#tip1 tone=tip title="Read this first" count=3}
  The body is **Markdown**, parsed like the rest.
  :::
  ```

  `#tip1` is the component's key, so applying the same text again keeps it. An unquoted `true`, `false` or number is that value, and anything quoted is a string. The body goes into the type's first rich-text field. A body that holds a line of colons is written with more around it.
  Lists, objects, references and shared components have no syntax here, and are sent as JSON.
- **Both parsers are linear in their input, whatever its shape.** Nesting deeper than six stays text. A document that would grow past the limits on nodes or output is refused as soon as it would. Hostile inputs are in `markdown/adversarial`.

## Images

- **An asset stub has everything an image needs**: `url`, size as displayed, media type, `alt` and focal point. The URL changes with the file, so it is immutable.
- **What the policy allows needs no signature**: a named preset, or a width bucket in AVIF, WebP or JPEG, never larger than the file. A static build can then write `srcset`. Anything else is signed on the server ([10](10-platform.md#media)). Nothing in a browser signs, so no image waits for hydration.
- **Presets are declared in code.** An unknown name is a compile error, or an exception in Razor.
- A `srcset` names the width that each file really has.
- **A share image** is JPEG or PNG, since not every reader of Open Graph tags takes AVIF or WebP. The public must be able to reach its address: `Aronia:Media:BaseUrl`, else the site's origin, where a headless site's proxy sends `/api/query/v1/assets` to the CMS.

### Images in a preview

An asset that isn't published has no public URL, and an `<img>` carries no token. So a read with a preview token gives each asset URL a **grant**: the token's id, an expiry, the file's hash and the focal point, with a MAC over them and the asset's id.

- The key is derived from `Aronia:Media:SigningKey` for this use only.
- The endpoint checks the MAC, the expiry and that the token still works. Then it serves the file the grant names, under the same transform policy, as `private, no-store`. Anything changed or used for another asset is `not_found`.
- The grant is a bearer capability for one file until the token ends, like the preview link itself.
- Published reads carry none. The image helpers append to the URL, so they keep it without knowing.

## Caching and revalidation

- **Pages tag themselves** with what they read, and **a publish purges exactly those tags** ([06](06-api.md)). A `revalidate` webhook posts them to the front end, which drops its pages and calls the CDN's purge.
- **The message** is a Standard Webhook with `data.tags`. A publish with more than 250 tags comes in parts. The front end checks the signature over the raw body and a timestamp within five minutes. It checks the headers before it reads the body, and reads at most 256 KiB. A failed purge
  is answered with an error, so the host sends it again. A message whose purge succeeded isn't done twice.
- `s:{site}` stands for the whole site. `x:{site}` purges the answers whose tags were collapsed, and every publish that can change the site sends it.

**The adapters' page cache** (`createTagCache`) is on by default when a revalidate secret is set, outside development. Without a secret nothing would say what changed, so there is none, and the adapter logs that once.

- It keeps tagged, public GET answers with status 200 that set no cookie, for an hour at most. It is bounded by entries, bytes and eight variants a path.
- **The key is the path without the host**, so made-up `Host` headers share one page, unless the page says `Vary: Host`. A kept page is served on its own origin and to a probe host, so an alias still reaches its redirect. A host seen to render the page itself, such as one a proxy rewrote, shares it too.
- **A page being rendered when one of its tags is purged is sent but not kept.** A cache that an app writes itself in a shared store needs the same: take a ticket before reading, check it in the write's own atomic step, and keep the record of purges in the store, since the webhook reaches one process.
- **One render at a time per page**, with the rules of [Razor's cache](#the-page-cache).
- It never answers 304: the kept page's policy names that render's scripts, and the browser may hold another body.

## Statistics

The front ends' part of the [statistics module](10-platform.md#statistics). Its [plan](../plans/statistics.md) has the contract.

- **People are counted in the browser**, by a component that posts to `/__aronia/collect` on the site's own origin, which refuses posts from other sites. A search counts once, when it settles or a result is opened.
- **Bots are counted on the server**, outside the page cache, so a cached page counts too. The internal header `Aronia-Entry` tells which entry a page shows and is removed on the way out.
- **A page never waits for statistics.** Counts go to the CMS in batches, and a batch that fails is dropped.
- **Left out:** previews, prefetches, known bots among the browser's counts, refused pages, redirects and gone answers.

A CDN that caches pages hides the bots it answers. A site with no server counts nothing.

## Structured data

Every page has its schema.org data as one JSON-LD graph in the head, built from what the read returned. The template adds what only it knows. **The content model says nothing about schema.org**: a mapping kept in the CMS drifts from what the page shows, which is what search engines
check it against, and the types they use change faster than a model should.

- The graph has the `WebSite`, the `WebPage`, its breadcrumbs, the site's `organization` when given, and the template's own nodes. `tests/fixtures/jsonld/cases.json` defines it.
- **The template's first node is what the page is about**, and gets `mainEntityOfPage`. A node with another's `@id` is merged into it, and its properties win.
- **Empty values are left out** at any depth, so optional fields need no conditions.
- Only what the page shows belongs in it, so a date comes from the content's own field, not from `sys`.
- No graph without an absolute URL. It carries no stega marks, and no value can end its script.

## SEO and i18n helpers

- **Absolute URLs come from the site's origin**, which the host's configuration gives per environment ([ADR 0029](../adr/0029-site-host-names-in-configuration.md)). One build then writes production's address in production and staging's in staging.
- **A site that isn't indexable** has `noindex` on every page and a `robots.txt` that refuses everything. A template can add `noindex` and never take it away. A preview always has it.
- **A URL in another locale** goes to that locale's origin: `hreflang`, canonical URLs, redirects, references and links in rich text. The stub names the locale its URL is in. References resolve in the reading chain ([03](03-content-model.md#invariant-part-and-variants)), so their URLs are the reading locale's wherever it has a route.

### The canonical URL of a paged list

A page's canonical URL is its path without a query, which is right for a campaign's parameters. The later pages of a paged list aren't copies of the first, so each gives its own (`Canonical` in Razor, `canonical` in `seoHead`). Name only the parameters that make the page what it is.

- **A query alone** goes after the page's own URL. A path goes on that URL's origin. An absolute `http` or `https` URL stays as it is, and a fragment is dropped.
- **`//docs.example.org/news` is a path**, not another host. The request's path can start with two slashes, and must not name a host.
- Nothing is escaped or decoded, so escape what goes into the query. Stega marks, tabs and line breaks are removed.
- The page's structured data follows it. `hreflang` stays without the query, since a cursor in one locale's list means nothing in another's.

The cases are in `tests/fixtures/seo/cases.json`.
