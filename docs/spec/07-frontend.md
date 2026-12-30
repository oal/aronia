# 07 Frontend

A front-end developer gets server rendering, generated types, preview, editing on the page and exact cache invalidation, with little code that belongs to one framework. TanStack Start, Astro and [Razor](#the-razor-front-end-m19) are supported; Nuxt, SvelteKit and Next.js are to follow.

## Layers

Generated types are `aronia codegen`'s `aronia.gen.ts` from the manifest; the framework-free packages are `@aronia-cms/client`, `@aronia-cms/richtext` and `@aronia-cms/preview`; components are `@aronia-cms/react` and the `.astro` files of `@aronia-cms/astro`; adapters are `@aronia-cms/tanstack-start` and `@aronia-cms/astro`. **Adapters stay thin**: they connect the framework-free packages to a framework's routing, headers and refresh, with no behaviour of their own. **The framework-free packages run anywhere** (Node, Bun, Deno, workers, edge): no DOM on the server, no runtime dependencies.

## Codegen

- **Works from the manifest**, a file or a running host, deterministically and without naming its origin; `--check` fails on a stale module.
- **A field is `T | null` exactly when the manifest says `nullable`**, never `?:`; a retired required reference (or one in a retired field) may read as `null` ([04](04-schema.md#schema-migrations)).
- **Component lists are unions discriminated on `type`**; **drafts are partial at any depth** (`Draft<T>`). Every field may be `null`, lists stay lists, whole values stay whole.
- **A field kind the CLI doesn't know stops codegen**, as do two clashing declared names; it never falls back to a loose type.
- Decimals are strings; dates, times and instants are branded strings; a reference is a stub narrowed to its targets. Retired types stay while served, and a served locale unknown to the types still arrives at run time.
- **GraphQL.** Introspection comes from the SDL writer of the model build and the host. A trusted document is one named query with its fragments and its SHA-256 as id; names are unique, there is no interpolation, and mutations are refused. Documents are registered with the host before the front end that sends them is deployed.

## Two ways to query, one engine

The typed client (REST) and GraphQL use the same engine, so filtering, expansion, visibility, preview and cache tags are the same ([ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md)); a project may mix them.

`cms.graphql(document)` sends a trusted document's id with `trustedDocuments` (the default in production), and its text without:

- **A stale documents module is never silent**: a document whose text differs from the module's is run as text with a warning, or throws with `trustedDocuments`, since the id would name another.
- **An id the host doesn't know** is sent as text once, and a production host's refusal is then the error.
- **Cache tags, preview tokens and the bound site** work as in REST; a declared `$site` variable left out is filled in, and an explicit value (`null` too) stays.

## The client and the typed query builder

- **The result type is inferred from `select`.** Unknown fields, presets, component types, filters not `[Filterable]` and sorts not `[Sortable]` are compile errors; system fields are always filterable and sortable. At run time an unknown field or component type is a `TypeError`, and the host refuses the rest.
- **Equal queries give equal URLs** (sorted keys, canonical encoding), so they share a CDN entry; a batch entry is the same description.
- **A GET whose URL would be too long goes as a `POST`** (`batchGetLimit`, 4000 characters), which shared caches don't keep and which isn't retried.
- **Errors are `AroniaError`** with `code`, `reason`, `hint` and `fix`; a failed response reports its cache tags too, so a page showing a miss is purged when the content appears.
- **Several sites and none chosen throws** for a query that needs one, naming `cms.forSite(site)`.
- **`cms.site()` keeps its answer a minute**; a refresh failing for a passing reason (unreachable, timeout, 5xx, 429) uses the last good answer for up to a day, never after another 4xx. **Authoring API types** (`@aronia-cms/client/authoring`) are generated from the committed OpenAPI document.

**Time limits**

- `timeoutMs` is per attempt. A GET is retried (`retries`, once by default) after a network failure or a 502, 503 or 504; a timeout is not retried.
- **A page view has one deadline** shared by every read it makes (`client.withDeadline(at)`): a read past it fails at once with `DeadlineError` and doesn't start. It costs a slow-but-working page: the visitor gets the error page even if the CMS would have answered a moment later. The next request starts with a new limit.
- One caller's deadline never aborts a read others share. The change feed, static builds, preview's routes and stream, statistics and the revalidate endpoint are not page views unless a call names a deadline.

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

- **A response carries the tags of everything read for it**, misses and failed reads included. Astro reads HTML whole before the headers; with `stream: true` only the frontmatter's reads tag the page.
- **`Cache-Control`** is `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` by default, since a publish purges; `private` or `no-store` from any part of the page wins. An error is always `no-store`, a preview `private, no-store`.
- **An answer to a request with a preview cookie is never public**, also when the token was refused: at least `private, max-age=0`.
- **A signed-in visitor's request neither reads nor fills the page cache.** The visitor hook runs once per request, before the cache; if it throws, the answer is a 500 with `no-store`, never the cached public page.
- **Too many tags** (`maxTags`, 200) collapse to `s:{site}` and `x:{site}` in the header only; the page cache keeps the full list.
- **An error thrown to the browser doesn't name the CMS's address**: TanStack Start writes it into the page's HTML, so a failed read, or an app error naming the CMS's host or a failed `fetch`, is logged and thrown as a copy without details; development shows the original.
- **The page shell** (menus and settings around every page) is read beside the page, never as side queries on `resolve`. Its locale is the route's, not the entry's, since a fallback page belongs to the address's locale; a redirect that never used the shell carries no tags.
- **Entering preview** is refused unless `Sec-Fetch-Site`, or else `Origin`, says the post comes from the site itself.

**Astro's own**

- Its route cache isn't used: it answers before the middleware, so a preview would get the published page, and it purges only exact tags.
- Its Node adapter gives the host as `localhost` unless `security.allowedDomains` matches; the middleware takes `Host`, but a probe host (an IP address or `localhost`) only when it is a configured origin of a site. The starter fills `allowedDomains` from `ARONIA_ALLOWED_HOSTS`, empty by default: allowing every host would trust `X-Forwarded-Host` from anyone and let one visitor cache another host's page.
- **The content layer loader** reads every route once, then follows the change feed. A changed entry's page and every stored page naming it are resolved again, by id and never by stored path, so a page that moved with its parent is kept. It starts over when its `select`, types, locale or the schema change, or when the host refuses the cursor.

**Where the CMS is.** A JavaScript front end reads `ARONIA_URL`; it has a default only under a dev server and in Vitest. A deployment that forgot it stops at start, and an Astro build with a prerendered page fails without it since the build reads the CMS.

### Which site and locale

The rule is `siteOfRequest` and `resolveOfRequest` in `@aronia-cms/preview`, and Razor's is the same. The site is the first of these that exists:

1. the adapter's `site` option, else the client's own site
2. the host's only site
3. in a preview, the token's site
4. the site with an origin, for any locale, on the request's host
5. the site that the CMS says the host is an alias of. The answer is then a redirect to its origin

**A host name that is nobody's** gets a 404 where it picks the site or locale and the site is indexable (so a proxy rewriting `Host` is noticed), the page where the site isn't indexable, and a probe host always gets a page, as health checks use one. Such a page is `noindex` and `no-store` in Razor, and in the adapters on a site with a host per locale. Where the host name picks nothing, any host shows the page and its canonical URL names the origin.

**The locale** comes from the path, except on a site with a host per locale (`urlStrategy: "hostPerLocale"`, [03](03-content-model.md#sites)): its host picks it, every URL is on its locale's origin, and each host has its own sitemap and `robots.txt`.

- A page whose site or locale came from the host says `Vary: Host`; a CDN must key on the host or ignore the header.
- The front end must see the browser's `Host`; a proxy keeps it or redirects aliases itself. When the site can't be read, the page is `noindex` and `no-store`, so no cache keeps it past the outage, and a server route outside a page gets its client from the request too, says `Vary: Host` where its answer differs by host, and is `no-store` where the site has no origin.

## The Razor front end (M19)

`Aronia.Razor` needs no Node: it renders a site with static Razor components in an Aronia host, reading in process
([ADR 0031](../adr/0031-razor-front-end-reads-in-process.md)). It can do nothing the Query API can't, and what a template needs that the engine lacks is added to the engine, for every API.

### Templates and component views

- **Inheriting is registering.** A template inherits `PageTemplate<T>`, a component view `ComponentView<T>`; `T` may be an interface and the nearest type wins. Two equally near, two for one type, or an include naming no reference stop the host; a type nothing renders is a warning.
- **A page whose type has no template** throws naming it in development, and shows the site's error page elsewhere. A component without a view is left out and logged once.
- **A package brings component views only**, never page templates. The site's view for a type replaces a package's; two packages with one type stop the host unless the site has its own.
- **Names.** A Razor component is named after its file, so templates are `{Type}Template.razor` and views `{Type}View.razor`, and model types don't take `Aronia.Razor`'s public type names.
- **The site owns its document and layouts.** Aronia supplies the head, pictures, rich text, component lists and preview script.
- **Rendering is static**; an interactive part is a custom element. Blazor's interactive modes aren't blocked but may not work with preview. There is no raw HTML: text and attributes are encoded, and an unsafe link is shown as its text.

### Reading

`Aronia.Reading` is in the core, not in `Aronia.Razor`, so any ASP.NET Core code can read this way. `ReadScopes` makes the scope for it and for the Query API's endpoints, so one definition says what a token or a group may read. There is no HTTP client for .NET.

- **A reader trusts the groups it is given**: the caller has checked the visitor. It checks a preview token as the Query API does.
- **An instance holds what its visitor may read.** A field or computed value that `[Visibility]` hides is `null` or an empty list. `[RequiresPermission]` and `[PersonalData]` hide nothing from a site's visitors ([04](04-schema.md#computed-values-rules)).
- **`[Include]` names the references to read whole**, at most three deep. Reading one that wasn't included throws and names the include to add; an included reference that isn't live is `null`. A view's includes apply wherever it is, except inside an included entry.
- **The query offers only what the engine supports**; a filter or sort it would refuse is a build error.
- **Several reads may run at once** on one reader; `ResolveAsync` sets the locale of later reads, so it is awaited first. Each read holds one connection and never waits for a second, so a small pool slows reads and can't deadlock them.
- **A typed projection** (`Select`) reads only the fields its selector touches. Only a returned, filtered, sorted or counted field with a visibility restricts the answer; an input of a computed value doesn't. A selector that hides what it reads (passing an entry or component to a helper, grouping a list of them) throws and names the expression.
- **Cache tags** of every read are collected, misses included. `Personal` says a response must stay out of shared caches.

### Requests

- **The site's endpoints come after all others of the app**, whichever was mapped first. A path below `/__aronia` is never a page, nor is one below `/api/authoring` or `/api/query` on a host name shared with the CMS; on the site's own host name those are paths like any other.
- **A page is rendered whole before anything is sent**, so its headers have the tags of every read, and a failure halfway is an error page.
- **One time limit per page view** (`PageTimeout`, 10 seconds): when it has run out by the time rendering ends, the visitor gets the error page as a 503 with `Retry-After`, and nothing is kept. The error derives from `TimeoutException`, not `OperationCanceledException`, since Blazor ignores a cancelled component and would send half a page. The app's reads stop only if they honour `SiteRequest.CancellationToken`.
- **The error page should read nothing**, because reading may be what failed; when it fails too the visitor gets a line of text. An unreachable database is a 503, another failure a 500.
- **A page of the app's own** (`SitePageResult<T>`) is `no-store` unless its endpoint says otherwise, and `private` all the same when read with a visitor's groups. **A page where a template caught a failed read** is `no-store` too, since it shows less than it should; a refused cursor doesn't count.
- **`ETag`.** A page has a weak one, and a matching request gets a 304; the page is still rendered. Previews, `no-store` pages, answers that set a cookie and page endpoints have none.
- **The sitemap** leaves out what `HiddenFromSearch` names, also as an alternate of another locale; `robots.txt` refuses everything where the site isn't indexable.
- **Stega marks** stay in the page's text only ([Stega](#stega)). A value a template compares is marked in the admin's pane, so compare ids and enums.
- An app that sends its own `frame-ancestors` must name the preview's admin origin in it ([09](09-security.md#a-sites-pages)). It differs from the other adapters in two ways: a path with a slash at its end shows the page, and a redirect within one origin is sent as a path.

### Visitors who sign in

Signing in is the app's own code. The site asks a hook, `VisitorGroups`, which [visibility groups](09-security.md#who-can-read-published-content) the visitor is in: `null` for one who isn't signed in, an empty list for one in no group. Take the groups from the sign-in, never from the request. When the hook is set, every page says `Vary: Cookie`.

A page the visitor isn't admitted to is answered with `Challenge` or `Forbid` through `VisitorScheme`. Without one it is a plain 401 or 403, never the app's default scheme, which may be the CMS's own sign-in.

### Forms

Two kinds of forms, for different things:

- **An editor's form**: a `FormEntry` of the optional `Aronia.Forms` package, built in the admin without a deploy, drawn by front-end components and posted to `/__aronia/form` on the site, so its page stays cacheable and needs no antiforgery token. Razor sites add `Aronia.Forms.Razor` (`AddRazorForms()`): `<FormView Value="Entry.Form" />` draws it with a view per input (`FormInputView<T>`), and a site replaces one input's view or the whole form. A form that isn't live draws nothing.
- **An ordinary endpoint's form**: typed input for business logic, posted to the app's own endpoint with an antiforgery token, so the page is `no-store` and belongs on a page read a lot. It never posts to `/__aronia/form`.

Cases are in `tests/fixtures/forms`, for every front end (Razor now, JavaScript later).

- **Address.** `POST /__aronia/form` on the site's own origin, as `application/json` from a script or `application/x-www-form-urlencoded` from a plain form. Every answer to a post is `Cache-Control: no-store`; `GET` is `405`, `Allow: POST`. The same-origin rule is `PreviewRules.IsSameOriginPost`: a sent `Sec-Fetch-Site` must be `same-origin`; else a sent `Origin` must name the request's host or the first `X-Forwarded-Host`; with neither, a non-browser client is allowed. Another origin is `403`.
- **Body.** `form` (UUID), `locale`, `page` (the form's same-site path), `answers`. JSON adds `id` (the submission's UUID, reused on retry) and optional `instance`, `hidden`, `previewToken`; `answers` maps an input key to a string or list of strings. A plain form sends hidden `form`, `locale`, `page`, `instance`, repeated `answers[<key>]` fields and `hidden` (the honeypot); without `id` the site makes one per post. Absent answer is no value, empty is `""`, a checkbox is `true` or `on`. One id stores one submission. The preview cookie (or `previewToken`) checks everything and stores or sends nothing.
- **Limits** are the CMS endpoint's, over shared code: 256 KiB of body (`413`), site and locale at most 100 characters, page cut to 2 048, hidden at most 10 000, preview token at most 1 000, answer keys 1 to 200 characters, and `FormLimits` per answer. Malformed is `400`. No answer or visitor's address is logged or kept in an exception, metric or trace.
- **The site adds, never the visitor**: the site from the request's host name; the visitor's groups from the site's sign-in hook (a site-only host sends `Aronia-Visitor-Groups`; without it the visitor isn't signed in); and the visitor's address as `Aronia-Visitor-Address`, from the connection after the host's forwarded headers, for the rate limit and a spam check only. A made-up forwarding header changes neither.

**Answers.** A JSON post (`application/json`) gets `200` `{"status":"sent","successMessage":"…","successPage":"/path" | null}` (the message in the form's place, or the page to go to), `422` `{"status":"problems","problems":{"<inputKey>":"<message>"}}` (shown in the form, answers kept), `429` or `503` `{"status":"retry","message":"<FormMessages.TryAgain>"}` (answers kept), or `404` `{"status":"unavailable"}`. A plain form post (`application/x-www-form-urlencoded`) gets `303` to `successPage`, or to `page` with the sent cookie, which shows the message; `422` the posted page with the errors, the answers and an error summary that takes focus; `429` or `503` the posted page with `TryAgain` and the answers kept; or `404`. Both get `400` malformed, `403` another origin, `405` not a `POST`, and `413` too large.

- **The page cache.** A page with a form is cached as usual, and no visitor sees another's answers, errors or message. Every post's answer, and the page after a `303`, is `no-store` and never kept. A request with the `aronia_form_sent` cookie never comes from the cache; the cookie lasts a minute (`Max-Age=60`, `HttpOnly`, `SameSite=Lax`, `Path=/`), holds only `<formId>:<instance>`, and the message never comes from the address.
- **Where to go back to** is the posted `page` or `successPage`, only as a same-site path (one leading `/`, no `//`, backslash, control or dot segment), never an open redirect; a `422` page is the form's page.
- **Two forms on a page, or the same form twice**, have unique ids from their instance (`0`, `1`, …); a `422` page puts the answers and errors on the posted instance only.
- **Accessibility.** Every control has a label, `aria-describedby` for help and error text, `aria-invalid` on an error, the right input type and `autocomplete`; the focused error summary links each error to its control, and the honeypot is hidden from screen readers, keyboards and password managers. Components are unstyled.
- **Messages** come from `FormMessages` (English and Norwegian built in; a site adds languages with `FormsOptions.AddMessages`). **JavaScript** is one external module, `/__aronia/forms.js?v=<hash>`; no inline script is needed and the page works without it.
- **A Razor site with `AddForms()` and no `AddRazorForms()`** is warned at startup, naming `Aronia.Forms.Razor`.
- **A host with the CMS** sends in process through `FormSubmissions.SubmitAsync`; **a site-only host** sends to the CMS with `Aronia:Forms:Forward:Url` and `:Token` (a service token with `forms:submit`), waiting at most ten seconds.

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

Not included: membership features, static export, and a .NET client over HTTP.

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

- **The front end signs visitors in and names their groups with each read.** One server-side token carrying every group the site uses serves all visitors and never reaches the browser.
- **Every client an adapter hands out reads as a visitor who isn't signed in unless the caller names one**, so a publicly cached page, sitemap or feed was never read with the token's groups; reading with them is asked for (`withVisitor(undefined)`). The app's own `createClient` reads with all of them unless it names a visitor.
- **`restricted` is a typed error** (`RestrictedError`, with `signedIn` and `visibility`) from REST and GraphQL alike: 401 or 403 with `private, no-store`, and the app's own page is shown. A group name a token couldn't hold fails each read with a message naming it.
- **A static build** has no visitor, so it skips restricted pages and lists them. **Restricted files** have signed URLs that expire within two hours; pages showing them are `private`, so no cache keeps the URL longer. Image helpers append to the URL and keep the signature.

## Navigation

| The navigation | Read |
|---|---|
| Curated menus | the built-in `Menu`, a keyed singleton. Editors choose its items, and it doesn't follow the tree |
| A menu that opens on click | the tree, one level at a time. `hasChildren` says whether to draw an arrow |
| A whole structure | `cms.tree()`, which walks every page and stops at `maxNodes` |
| A large section listed as content | `entries` with `where: { parent }`, sorted by a field |
| Sitemaps and static builds | the routes listing. It has no tree |



## Preview

1. The admin, the CLI or an agent makes a token for a stack (changesets, with or without shared drafts) and a link to the site's `/__aronia/preview?path=…#token=…`.
2. A small page there posts the token to the adapter's route, which checks it with the CMS and swaps it for an `HttpOnly` cookie that expires with the token.
3. The site renders with the token. The bridge listens for changes and asks the framework to refresh.

- **The token travels in the URL's fragment**, which browsers never send, so no server, proxy or CDN logs it. Scripts can't read the cookie; it is partitioned, so the preview works in the admin's frame.
- **The page to go to** is a path on the same origin without dot segments; anything else becomes `/`.
- **A draft change renders the page again on the server**, the same with server components, islands or plain rendering; the page's data is never patched in the browser, except [plain text](#editing-on-the-page) until the server's render catches up.
- **A preview shows that it is one**: a badge with the stack, the expiry and a way out; the admin's frame has its own and leaves it out. Leaving is refused from another site; a token that stopped working falls back to published content.

### A change the stream missed

A draft change saved after the content was read but before the stream opened would never show, so the page names the events it rendered with and the stream says whether there were others.

- **The cursor** is read with the token's check before the page's content; the bridge opens the stream with it and refreshes once on `changed` (after a dropped connection, the last event's id takes its place). It is at most 1000 characters; it is a transaction snapshot, not a position, so it names what the read couldn't see, late commits included ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)), and a cut list counts as unseen (a change may refresh once more, never less).
- **No loops**: the frame remembers what it last refreshed for, so a page unchanged from a cache isn't reloaded for the same change.

### A stream that ended

`EventSource` gives up for good on a non-stream answer (a proxy's 502 while the CMS restarts). The bridge probes once with `fetch`: `401` reloads to published content; another status below 500 except 408 and 429 stops when the stream never started; `400` opens a stream without the cursor; anything else retries after 2, 4, 8, 16 and 30 seconds. A refresh due meanwhile waits; one started under ten seconds before the end is done once more.

### The admin preview pane

The admin ([13](13-admin.md#preview)) shows the site in a sandboxed frame; they talk by `postMessage` in **protocol version 2**, from `@aronia-cms/preview/protocol`. Another version is ignored, and new abilities are named in `features` rather than raising it, so packages and admins of different versions work together.

| Message | From | Says |
|---|---|---|
| `aronia:ready` | page | the page shown and the overlay's `features`, again after navigation |
| `aronia:focus` | page | a region was chosen: `entry`, `locale`, `path`, `rect`, `open` and `caret` for [opening](#fields-opened-over-the-page) |
| `aronia:edit` | page | an edit in place: `phase` is `start`, `input`, `commit` or `cancel` |
| `aronia:region` | page | where the open field's region is now |
| `aronia:scroll` | page | where the person scrolled to, when comparing |
| `aronia:highlight` | admin | outline a field, or `entry: null` for none |
| `aronia:fields` | admin | which fields can be edited in place, with labels and texts in the admin's language |
| `aronia:patch` | admin | a plain text field changed from `previous` to `value` |
| `aronia:browse` | admin | whether the person browses, again after `aronia:ready`, and `offer` when the admin takes offers |
| `aronia:offer` | page | text double-clicked while browsing, or null when it ends |
| `aronia:point` | both | choose one region without following links or editing |
| `aronia:opened` | admin | which field is open over the page |
| `aronia:outline`, `aronia:scrollTo` | admin | what to outline and show when comparing |

- **The overlay trusts one origin**: the link's admin origin, only when the host confirms it (`Aronia:Admin:Origin`, else the issuer's). It never uses the referrer; the admin accepts messages only from its frame's window and origin.
- **`aronia:focus` acts only while it follows the person's own click or key press in the frame**, so a script in the previewed site can't move the form's focus; [edits](#editing-on-the-page) have the same rule.
- **Framing.** A preview page allows the confirmed admin origin in `frame-ancestors`; a site sending its own framing headers must too. A preview across two sites needs https, since its cookies are `Secure`; Chromium allows http on loopback.

**Slots.** Cookies are per site, not per frame, and one browser can preview two layers at once, so each admin tab has a slot with its own cookies, and **every request names its slot**: in a header on fetches, in the query on full-page loads and on the stream.

- A slot's cookie is read for a load nothing could name (a redirect's target, a history entry) only into a frame or where the browser doesn't say; a tab of its own gets the published site unless its address names a slot. A link without a slot gets a random one, and leaving clears one slot.
- At most sixteen slots are kept, under the 8 KB proxies allow. On a site with a host per locale the link names the form's locale beside the slot, which wins in a preview.

## Visual editing

- **An address is `entryId:locale:path`**, with components by key (`sections[k:7Hq2].headline`), never by index, which breaks on reordering. A shared component's fields are addressed in its own entry.
- `editable()` writes the address as `data-aronia`, in preview only.
- **Outside the admin's pane** the overlay offers to copy `aronia get <id> --locale <locale> --path <path>`, only in the form the CMS writes, since it is pasted into a terminal.
- The overlay's styles are in a cascade layer, so the site's rules win except the few that must hold (`!important`), such as a region being edited and hidden hints. Custom properties set the look of regions.

### Component views

A list picks the view for each component and tells it where its fields are edited, in React, Astro and Razor alike. A view gets `fields`, `componentKey` and `edit`.

- **A view never builds an address.** `edit("headline")` knows whether the component is in a list, alone, in rich text or shared.
- **Every type the field allows needs a view**, or it is a type error; `null` leaves one out on purpose. A type the site doesn't know yet is left out and logged once, and the page never fails.
- `edit` is a prop because Astro has no context; it is a function, so an island that hydrates gets what `edit("image")` returns.
- A list's extra `props` can't replace the view's own three.

### Stega

In the admin's pane, preview responses carry each field's address hidden in its text, so a click finds the field without `editable()`. It is the same address; published reads, a preview in a tab of its own and a frame without a confirmed admin origin carry no marks.

- **A read asks for them** with a preview token and `Aronia-Stega: 1`. The engine writes them as it projects values, so REST and GraphQL mark the same ones. `Aronia:Preview:Stega` or an adapter's `stega: false` turns them off.
- **Only text a person reads is marked**: text without a format, items of a list of such text, and the first text of each top-level rich-text block. Never slugs, links, enums, numbers, dates, ids, keys, assets, `[Unique]`, `[Hidden]` or computed values, code blocks, `sys` or paths. `[Stega(false)]` leaves out one field.
- **The mark** is `U+2064`, the address's UTF-8 bytes as four zero-width characters each, then `U+2064`: after a plain value and before a rich-text block's first text, which tells the overlay the region is the block. A mark that doesn't decode is removed and never an address.
- **Don't compare, cut, look up or put a marked string in a URL.** Clean it first (`stegaClean`); adapters' helpers clean what they write outside the body.
- **Marks stay in text** and in `alt`, `title` and `aria-label`. Razor and Astro take them out of everything else as the page is sent (Astro not with `stream: true`, nor in an `astro-island`, which hydrates from its props). TanStack Start can't, because the page's data is in a script for hydration; there a template cleans a value it puts in an attribute itself.
- **Marks never reach stored content.** Copying and dragging out of the frame cleans them, and the core removes every decodable mark from every write.
- **The overlay never writes to the page's DOM to find regions**, so hydration is untouched; `data-aronia` wins over marks inside its element.

### Editing on the page

On the admin's stage the page follows the form as an editor types, and plain text can be edited on the page. Both go through the admin's editor session. **The site never writes, and its token is read-only** ([13](13-admin.md#on-the-page)).

**From the form to the page.** A patch replaces a marked text only where it holds the field's previous value and nothing else. A cut, formatted or combined text waits for the server's render after the autosave.

**From the page to the form**

- A double-click, or Enter on a focused region, edits in place, when it holds exactly the field's text, the field is in the last `aronia:fields` and the entry is the form's. A press on another entry's field is a focus, and the admin says whose it is.
- Enter or leaving commits, Escape cancels; in a multiline field Enter is a new line and Ctrl or Cmd with Enter commits.
- **One edit at a time, bound to its field.** `start` and `input` need the person's activation in the frame; `commit` and `cancel` don't, since none is left after leaving the frame, but they write only while the field holds what the page last set. Typing in the form since then wins.
- **The accepted risk:** a script on the site can type into the field a person is editing there, visibly. It writes drafts only, and history can undo it.
- An edit ends, cancelled, when the page or form goes elsewhere, the field is no longer offered or a render removes its element. Refreshes wait while a region is edited, then one follows.

**Pointing.** While the admin asks for it (`aronia:point`), the next region chosen is sent as a focus, no link is followed and no edit starts; Escape ends it on both sides.

**Links.** A plain click follows a link, as on the site. Alt-click or Alt+Enter opens a region's field, and a hint over the link says so. A link's text isn't edited in place.

**A click's focus is sent at once**, and the admin waits 500 ms for a second click where the field can be edited in place, so the click's activation doesn't lapse.

### Fields opened over the page

In the admin's Edit mode a field that isn't plain text opens beside its region ([13](13-admin.md#fields-over-the-page)); the overlay says where it is and the admin draws and writes it. The feature is `open`.

- The admin offers it in `aronia:fields`: `"double"` opens on a double-click or Enter, `"tap"` on a tap (a phone), and nothing is edited in place.
- The page says where the region is as it moves, with a null `rect` while it doesn't show, and when the person clicked outside every region or pressed Escape.
- **On a phone** the first tap on a link holding one of the page's fields selects the field, and the next follows the link; other links are followed at once.
- An image, a link, a list or a whole formatted text opens only where an element is marked `editable()`.

### Browsing the page

In **Browse** ([13](13-admin.md#modes)) the page works as on the site: no region is outlined under the pointer, a click is the page's, and no focus is sent. The feature is `browse`. Highlights and pointing still work.

**A double-click on a field's text is offered, not opened** (the feature `offer`): the page sends the field and the caret, and the admin draws **Edit this** beside the word if the person may edit it. A link or button offers nothing. A scroll, another press or Escape ends the offer. An older overlay's focus messages are ignored while browsing.

### Field hints

A preview read with `Aronia-Hints: 1` also gets the label and placeholder of each empty field that has a placeholder ([06](06-api.md#field-hints)). `FieldHint` and Razor's `Hint` show it in the field's place.

- **Published HTML is unchanged**: outside a preview or with an older host nothing is rendered.
- A field the reader can't see gets no hint, and a hint is a region like any other: a plain text field is edited in place from an empty value, and the hint's text is never the value.
- Hints are hidden when comparing. They are in the language of the person who made the preview token.

### Comparing two frames (M24)

The review shows a changeset's page before and after, side by side or one at a time ([13](13-admin.md#comparing-on-the-pages-m24)). The feature is `compare`, and `blocks` adds single blocks of rich text.

- **Outlines** are the changed fields' regions, with one label per entry, also where an entry shows on another's page. A path without a region outlines the closest one around it. A changed block is found by its text; when it isn't found, the field's region is outlined.
- **Scrolling.** The page tells the admin where it is only just after the person's own gesture in that frame, so two frames never echo each other; the other frame moves in proportion between shared regions, so content stays level.
- **Each frame has a slot of its own, and keeps its slot state in `window.name`.** The two share the site's `sessionStorage`, so an overlay keeping its slot there would mix them up. The admin loads a second frame of a site only once a first has named `compare`; until then it shows one at a time.
- **A static frame** (`static=1`) is a still page: the overlay draws nothing and opens no stream.
- **What the frames read** follows the token, not what the adapter understood: published content and the changeset for an open one, two version overlays for a published one ([06](06-api.md#comparing-a-changeset-m24)).

## Rich text

Rich text is stored and returned as **ProseMirror-shaped JSON under a schema Aronia owns** ([ADR 0007](../adr/0007-portable-rich-text-ast.md)); ProseMirror editors read and write it without a converter, and TipTap's export format is not the contract.

- **Nodes:** `paragraph`, `heading`, `bulletList`, `orderedList`, `listItem`, `blockquote`, `codeBlock`, `table` (`tableRow`, `tableHeader`, `tableCell`), `horizontalRule`, `hardBreak`, `text`, and Aronia's `component`.
- **Marks:** `bold`, `italic`, `underline`, `strike`, `code`, `subscript`, `superscript`, `link`.
- **Everything else is refused when saved**, as is what the field doesn't allow. The generated type narrows components and top-level blocks; marks and nested nodes are checked when saved.
- **There is no raw HTML node.** An embed is a component type with validated fields. Content is checked when saved, so renderers only escape; a render-time sanitizer would bring a DOM into every server bundle.
- **Optional attributes are left out when unset**, never `null`, except `heading.id`, `codeBlock.language` and a cell's `colwidth`, where TipTap writes `null`.
- **A link** is an internal reference with an optional `anchor` and `query`, or an external address with a safe scheme. `newTab: true` is the only control of its target; there is no free `target` or `rel`.
- **Internal links are references**: in the reference index, resolved to the current URL when read, and unbroken by moves. `url` is ignored on input.
- **Renderers leave out what the validator would refuse today** (an unsafe link, a wrong heading level), since older content may hold it; a link's text stays.
- A document nests at most 20 levels and has at most 50 000 nodes by default. All renderers give the same markup (`tests/fixtures/richtext`).

**Markdown** is for agents and imports: a subset of GFM that maps onto the schema, parsed by `@aronia-cms/richtext` and by the core. `tests/fixtures/richtext/markdown` defines it.

- **Reading reports what it can't express**: `unsupported` lists the kinds, `issues` gives the place of each. Raw HTML and images stay as text.
- **`toMarkdown`'s output reads back as the same document**, except what Markdown has no syntax for: underline, sub- and superscript, `newTab`, heading ids, cell spans and alignment, a table without a header row, and some components. A mark's text stays. An internal link is written as its URL unless `internalLinks: "ref"` is given.
- **An internal link** is `[text](aronia:<entry id>?<query>#<anchor>)`; in a [plan](08-agents.md#plans) `[text](aronia:$key#anchor)` names an entry by its key. A key link has no query.
- **A top-level component** is a directive: `:::callout{#tip1 tone=tip title="Read this first" count=3}` … `:::`. `#tip1` is its key, so applying the same text again keeps it; an unquoted `true`, `false` or number is that value, anything quoted is a string, and the body goes into the type's first rich-text field. A body holding a line of colons gets more around it. Lists, objects, references and shared components have no syntax here and are sent as JSON.
- **Both parsers are linear in their input, whatever its shape.** Nesting deeper than six stays text, a document that would grow past the limits on nodes or output is refused as soon as it would, and hostile inputs are in `markdown/adversarial`.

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

- **Pages tag themselves** with what they read, and **a publish purges exactly those tags** ([06](06-api.md)); a `revalidate` webhook posts them to the front end, which drops its pages and purges the CDN.
- **The message** is a Standard Webhook with `data.tags`; more than 250 tags come in parts. The front end checks the signature over the raw body and a timestamp within five minutes, checks headers before reading, and reads at most 256 KiB. A failed purge is answered with an error and sent again; a successful one isn't done twice.
- `s:{site}` stands for the whole site. `x:{site}` purges the answers whose tags were collapsed, and every publish that can change the site sends it.

**The adapters' page cache** (`createTagCache`) is on by default when a revalidate secret is set, outside development; without a secret there is none, and the adapter logs that once.

- It keeps tagged, public GET answers with status 200 that set no cookie, for an hour at most, bounded by entries, bytes and eight variants a path.
- **The key is the path without the host**, so made-up `Host` headers share one page unless it says `Vary: Host`. A kept page serves on its own origin and to a probe host, so an alias still reaches its redirect; a host seen to render the page itself shares it too.
- **A page being rendered when one of its tags is purged is sent but not kept.** A cache an app writes itself in a shared store needs the same: take a ticket before reading, check it atomically in the write, and keep purges in the store since the webhook reaches one process.
- **One render at a time per page**, with [Razor's cache](#the-page-cache) rules. It never answers 304: the kept page's policy names that render's scripts, and the browser may hold another body.

## Statistics

The front ends' part of the [statistics module](10-platform.md#statistics); [its plan](../plans/statistics.md) has the contract.

- **People are counted in the browser** by a component posting to `/__aronia/collect` on the site's own origin, which refuses posts from other sites. A search counts once, when it settles or a result is opened.
- **Bots are counted on the server**, outside the page cache, so a cached page counts too; the internal header `Aronia-Entry` says which entry a page shows and is removed on the way out.
- **A page never waits for statistics**: counts go to the CMS in batches, and a failed batch is dropped.
- **Left out:** previews, prefetches, known bots among the browser's counts, refused pages, redirects and gone answers.

## Structured data

Every page has its schema.org data as one JSON-LD graph in the head, built from what the read returned, and the template adds what only it knows. **The content model says nothing about schema.org**: a mapping kept in the CMS would drift from what the page shows, and the types change faster than a model should.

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
