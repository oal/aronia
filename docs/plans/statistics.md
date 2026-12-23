# The statistics module: the contract

For those who build `Aronia.Statistics` (issue 254). What it is for the site's owner is in [10](../spec/10-platform.md#statistics), the front ends'
side in [07](../spec/07-frontend.md#statistics), the credential and what is trusted in [09](../spec/09-security.md#statistics), the admin in
[13](../spec/13-admin.md#statistics), the phases in [12](../spec/12-roadmap.md#statistics), and why people and bots are counted in different places
in [ADR 0039](../adr/0039-people-are-counted-in-the-browser-bots-on-the-server.md). The words (view, entrance, fetch, finding) are in the
[glossary](../../GLOSSARY.md). Three parts are built against this page, by different people: **the core** (`src/`), **the front ends**
(`packages/client`, `tanstack-start`, `astro`, `razor`, `src/Aronia.Razor`, samples and starters) and **the admin** (`packages/admin`). A change to
a name, a limit or a rule here is a change for the others: change this page in the same commit.

**Status.** Built, in all three parts: `Aronia.Statistics` with both stores, every operation with its MCP and assistant tool, the module in
the committed OpenAPI document and the typed client, the three front ends, the samples and the starters, and the admin with its
demonstration.

## What it is

An optional module, `cms.AddStatistics()`, that counts how people and AI find and read a site, by entry, and turns the counts into things to do.
Every list leads to an action: a search nobody could answer becomes a page, a missing address a redirect, a popular old page an edit.

It keeps **totals only**. No event is stored, no visitor is identified: no cookie, no browser storage, no fingerprint, no IP address, no user agent
of a person, no "unique visitors". The words are **searches** and **views** (never "visitors"), and **fetches** (never "AI views" or "AI
visibility": a fetch isn't a citation). People's views and AI's fetches never share a chart or a total.

## Semantics

- **A view** is a person's browser showing a published page of the site, once the page is visible. Navigating within the site without a page load is
  a view too. The same page with another query string isn't a new view without a page load.
- **An entrance** is the first view of a page load whose referrer isn't the site itself. A reload, a page restored by the back button and navigation
  in the browser are views, never entrances.
- **A search** is a term somebody settled on in the site's own search, with how many results it gave. It led to a click when a result was opened;
  one search has at most one click.
- **A missing page** is an address the site answered with its not-found page: reported by the browser for people, seen by the server for bots.
- **A fetch** is a request for a page by a client that *identifies as* a known bot. Anybody can send a bot's name, so every surface says "identifies
  as", and nothing about access is decided by it.
- **Days are UTC**, by the CMS's clock when the count arrives. A period of N days is today and the N − 1 days before it. **The previous period** is
  the N days before that.
- **Change** compares averages per whole day: `(views of the period without today / (N − 1)) / (views of the previous period / N) − 1`, so that a
  day just begun doesn't read as a fall. It is null when the previous period isn't wholly after counting began or holds no views. For what has
  views now, the admin then says "New" in the second case and "Too early to compare" in the first: a page isn't new because the counting is.
- **What is left out:** previews (a preview cookie or token), prefetches and prerendering, known bots among the browser's counts, pages answered
  401, 403, 5xx or with a redirect, everything that isn't a page (files, images, `robots.txt`, the sitemap, `/__aronia`), `HEAD` requests.
- **Members-only pages** count like others when they were shown: the totals say nothing about who. A visitor or bot answered 401 or 403 counts
  nothing.
- **An unpublished or deleted entry** gets no new counts, and what it had stays: `statistics.entry` still answers for it, the lists leave it out.
  When an entry is gone for good (its row no longer exists), the retention job removes its counts.
- **What it can't see:** a page a CDN serves from its own cache reaches no server, so bots' fetches of it aren't counted (views are: the browser
  reports them). The admin says so beside fetches. A fully static site has no server to collect through and isn't supported ([Not in the first
  version](#not-in-the-first-version)).

## 1. The browser's body: `POST /__aronia/collect`

Answered by the **site** (the adapter or `Aronia.Razor`), on the site's own origin. One event per request, `Content-Type: application/json`, at most
**4 096 bytes**, sent with `fetch(…, { method: "POST", keepalive: true, credentials: "same-origin" })` and never awaited by the page.

| `type` | Fields | Notes |
|---|---|---|
| `view` | `entry` uuid, `locale` ≤ 35, `entrance` bool, `referrer` string ≤ 253 or null, `source` string ≤ 100 or null | `referrer` is a **host only**, lower case, and only on an entrance. `source` is the address's `utm_source`, only on an entrance |
| `search` | `term` ≤ 200, `locale`, `results` int 0–1 000 000, `click` uuid or null | `click`: the result opened before the search settled |
| `searchClick` | `term`, `locale`, `entry` uuid | At most once per `search`, after it |
| `missing` | `path` ≤ 1 024, starts with `/` | `location.pathname`: no query, no fragment |

An unknown property or `type` is refused, so a bot's fetch can't come from a browser. So is what would make the CMS refuse the batch it ends up in
(item 2): a string with half a surrogate pair, an empty one, a `locale` of anything but letters, digits and `-`. Every field is there, null where the
table allows it.

**Answers.** All without a body and with `Cache-Control: no-store`.

| Status | When |
|---|---|
| 204 | Taken, **or dropped on purpose**: the site has no token, the request is in preview, its user agent [looks automated](#5-bots-and-hosts), the buffer is full. The browser never learns which |
| 400 | Not JSON, an unknown `type`, a missing, unknown or wrongly typed field, over a length above |
| 403 | Posted from another site (below) |
| 405 | Not `POST` (`Allow: POST`) |
| 413 | Over 4 096 bytes (by `Content-Length`, and while reading) |
| 415 | Not `application/json` |
| 429 | `Aronia.Razor` only: the `statistics` rate limit, per network |

**Refusing other sites.** With `Sec-Fetch-Site`: only `same-origin` passes. Without it: `Origin` must be there and its host and port equal the
request's public ones (`publicUrlOf` in Astro, `request.url` in TanStack Start, `Request.Host` in Razor). No CORS header is ever sent, and
`application/json` needs a preflight across origins, so a form on another site can't post either.

The path is fixed. Both adapters take `statistics: false` to leave the route out (404).

## 2. The site's body: `POST /api/authoring/v1/statistics/collect`

Answered by the **CMS**, from the module's own endpoint (`IAroniaEndpoints`, tagged as the CMS's surface): not an operation, since nobody confirms,
retries or audits a count. Browser events and bot fetches share one body and one buffer. `Authorization: Bearer ars_…`, `Content-Type:
application/json`, at most **262 144 bytes** and **100 events**.

```json
{ "events": [
  { "type": "view", "site": "main", "host": "example.com", "entry": "0195…", "locale": "en",
    "entrance": true, "referrer": "www.google.com", "source": null },
  { "type": "search", "site": "main", "host": "example.com", "term": "parental leave", "locale": "en", "results": 5, "click": null },
  { "type": "searchClick", "site": "main", "host": "example.com", "term": "parental leave", "locale": "en", "entry": "0195…" },
  { "type": "missing", "site": "main", "host": "example.com", "path": "/old-address" },
  { "type": "fetch", "site": "main", "host": "example.com", "userAgent": "Mozilla/5.0 … GPTBot/1.4 …", "entry": "0195…", "locale": "en" },
  { "type": "fetch", "site": "main", "host": "example.com", "userAgent": "…", "path": "/old-address" }
] }
```

- The browser's fields are copied by name after the adapter checked them; `site`, `host` and every `fetch` come from the adapter alone.
- `site` (null or an id): the site the adapter already chose for the request (`siteOfRequest`'s, or its `site` option). `host`: the request's public
  host with a port when there is one, ≤ 260. `userAgent`: cut to 512.
- A `fetch` has `entry` and `locale`, or `path`; never both.

| Status | Problem | When |
|---|---|---|
| 204 | – | Taken. Also when the module counts nothing right now (development, [restored mode](#7-counting-in-the-cms), a kind switched off) |
| 400 | `usage`/`badInput` | Not JSON (`RequestJson.Parse`), over 100 events, an event with a wrong shape. The whole batch is refused: it is our adapter's bug |
| 401 | `unauthenticated` | No token, or one the Authoring API doesn't take: invalid, expired or revoked, a read or preview token, and outside development one the local developer made |
| 403 | `refused`/`missingScope` | Any other token, an administrator's included: only a **service** token whose own list of scopes names `statistics:collect` |
| 413, 415 | `usage` | As above |
| 429 | `rate_limited` | The `statistics` policy |
| 503 | – | The host is starting or has no applied schema |

**Site and locale.** `site` names a served site, else the event is dropped. When null: the site whose origin or alias `host` is (`SiteOrigins`),
else the host's only served site, else dropped. A `missing` or path `fetch` gets a locale only on a site with a host per locale (from `host`; null
when the host is none of them); elsewhere the path itself says it.

**What is dropped silently**, event by event, and counted on the meter: an entry not published in that site and locale (checked in bulk at the flush
against `published_documents`: the site's own, or shared), a locale the site doesn't have, a kind switched off, terms and paths the [privacy rules](#6-privacy-rules-and-caps)
refuse, a user agent that is no bot.

## 3. The credential

An ordinary **service token** with one new scope, `Scopes.StatisticsCollect = "statistics:collect"`.

- It covers no permission (`AccessRules.PermissionOf` is null, `ScopesCover` false). It is in `Scopes.All`, so `tokens.create` takes it, but in none
  of the defaults: a `tokens.create` or `clients.create` that names no scopes, a session's token and OAuth's `scopes_supported` leave it out
  (`Scopes.All` without it becomes `Scopes.Default`).
- **It can only send counts.** An actor whose scopes are exactly `statistics:collect` is refused every operation (`refused`/`missingScope`) at the
  top of `DefaultOperationPolicy`, the ones that need no scope included. The Query API, `/mcp` and preview never took service tokens.
- The endpoint wants the scope by name: `*` and `admin` don't stand for it, so nobody puts an administrator's token on a web server to make it work.

The endpoint signs a token in as every request to the Authoring API is signed in (`IAuthoringAuthenticator`), and only then looks at its kind and scopes.

Someone who holds `tokens.manage` makes one (service tokens don't expire unless told to; revoke it with `aronia token revoke`):

```sh
aronia login --admin
aronia op tokens.create --input '{ "kind": "service", "name": "Website statistics", "scopes": ["statistics:collect"] }'
```

The secret goes to the site's server, never the browser: `ARONIA_STATISTICS_TOKEN` beside `ARONIA_URL` for the JavaScript adapters,
`Aronia:Statistics:Forward` for a site-only Razor host. A site rendered in the CMS's own process needs no token. One made by the local developer
stops working outside development, like all of theirs.

Like every token made with another, it belongs to the sign-in that made it: it outlives that token's expiry, but revoking that connection, or disabling
the person, revokes it, and the site then stops counting. The documentation says so, and the section's "last" day shows it.

## 4. The front ends

### Shared, in `@aronia-cms/client`

New subpath `@aronia-cms/client/statistics` (`src/statistics.ts`; browser code, no dependencies, no import side effects) and
`@aronia-cms/client/statistics-element` (defines the elements when imported, and guards against being imported twice):

```ts
/** Counts a view of an entry. Waits until the page is visible and no longer prerendering. */
export function countView(page: { entry: string; locale: string }): void;
/** Counts the address the browser shows as missing. */
export function countMissing(): void;
/** One per search box. */
export function countSearches(options?: { settleMs?: number }): SearchCounter;   // default 2000
export interface SearchCounter {
  /** Each time results are shown. `settled` for a search that was submitted (a page of results), rather than typed. */
  results(search: { term: string; locale: string; results: number; settled?: boolean }): void;
  /** When a result is opened. */
  clicked(entry: string): void;
}
```

- **Entrance**: decided once per page load, by the first `countView`: `document.referrer` has another host than `location.host` (or is empty), and
  `performance.getEntriesByType("navigation")[0]?.type` is `navigate`. `source` is `utm_source` from `location.search` at load. The CMS decides
  again: a referrer that is one of the same site's origins or aliases makes it no entrance.
- **Waiting**: `document.prerendering` → `prerenderingchange`; `visibilityState === "hidden"` → `visibilitychange`. Leaving before that counts
  nothing.
- **Settled**: `results` with another term (trimmed, lower case) restarts the wait. After `settleMs`, on `settled`, on `clicked`, or on `pagehide`,
  the search is sent, once per term until the term changes. So "ar" and "aro" are never sent on the way to "aronia". A click before that goes in the
  same event; the first one after goes as `searchClick`; later ones aren't sent. An empty term sends nothing.
- **Coming back** to a page of results isn't another search, or going back from a result would lower every term's click rate. A `settled` search
  isn't counted when the page load that shows it was a reload or came by the back or forward button (`performance`'s navigation entry, as an entrance
  is decided), at the address it loaded; nor, with a router in the browser, when the history entry had the same search before (the Navigation API's
  `currentEntry.key`, where a browser has it). A result opened after a reload counts as the search's click; after going back it doesn't, since one was
  opened already. A page restored from the back/forward cache runs nothing again.
- Everything is `try`/caught and silent: statistics never break or slow a page.

The elements, for pages the server renders (Astro and Razor use the same file):

```html
<aronia-statistics entry="0195…" locale="en"></aronia-statistics>   <!-- counts a view when it is connected -->
<aronia-statistics missing></aronia-statistics>
<aronia-search term="parental leave" locale="en" results="5">…results, each link inside something with data-aronia-entry="0195…"…</aronia-search>
```

`<aronia-search>` counts a settled search when connected, and a click on a link in or at a `data-aronia-entry`. An element connected again with the
same entry and address doesn't count again within the same page load. Both count **a task after they are connected**, when they are still there: a client-side
router may put the new page in before it moves the address (Astro's does, some microtasks before), and the address, the history entry and whether the page was
reloaded are what the count goes by.

`packages/client/src/cache.ts` exports `ENTRY_HEADER = "Aronia-Entry"`, value `{entryId};{locale}`: internal, like `SITE_HEADER`.

### The collector (server)

`packages/client/src/collector.ts`, exported from `@aronia-cms/client/collector` (server code; both adapters use it):

```ts
export function createCollector(options: { url: () => string; token: () => string | undefined; fetch?: typeof fetch }): StatisticsCollector;
export interface StatisticsCollector {
  /** Answers POST /__aronia/collect (item 1); null for any other path. */
  handle(request: Request, context: { publicUrl: URL; site: () => Promise<string | null>; preview: boolean }): Promise<Response | null>;
  /** After a page's response: counts a bot's fetch. Returns at once for anything but a page asked for by something automated. */
  page(request: Request, response: Response, context: { publicUrl: URL; site: string | null; preview: boolean }): void;
  /** Sends what is waiting (tests; a host shutting down). */
  flush(): Promise<void>;
}
export function looksAutomated(userAgent: string | null): boolean;
```

| | |
|---|---|
| Sent | when 100 events wait, or 10 s after the first of them (an `unref`ed timer, and also checked at each event, for platforms that stop a process between requests). A batch ends before 262 144 bytes too, whichever comes first: 100 of the longest events are over it, and the CMS refuses a batch whole |
| Waiting at most | 1 000 events; past that new ones are dropped |
| Clock | one that only goes forward (`performance.now()`), for sending, pausing and warning: a clock set back would hold everything |
| Timeout | 2 s (`AbortSignal.timeout`), one request at a time |
| Any answer but 204, or none | the batch is **dropped**, never retried: numbers may be low, a page is never late. Logged with `console.warn` at most once in 10 minutes, with the status and never the token |
| 401 or 403 | also: nothing is kept or sent for 5 minutes |
| No token | nothing is kept or sent; `handle` answers 204 |

`page` is called with the response already made and returns nothing to wait for. Its `site` is the response's `SITE_HEADER`, else the `site` option,
else null (the CMS then goes by `host`). A path over 1 024 characters isn't sent.

### Which response is a fetch

`page` counts when: the method is `GET`; `looksAutomated(User-Agent)`; not in preview; no `Sec-Purpose` or `Purpose` naming `prefetch`; and

- the status is **200** with a `Content-Type` of `text/html`, or **304**, and the response has `ENTRY_HEADER` → `fetch` with that entry and locale
  (TanStack's data for a navigation in the browser carries the header too, as JSON, and isn't a page); or
- the status is **404** and its `Content-Type` is `text/html` → `fetch` with the path.

### Where it sits

- **TanStack Start** (`aroniaHandler`): `handlePreviewRequest` → revalidate → **`collector.handle`** → cache or render → **`collector.page`** →
  `capped`, which also deletes `ENTRY_HEADER`. Outside `cache.handle`, so a page from the cache counts. `loadPage` sets `ENTRY_HEADER` with
  `setResponseHeader` beside `ORIGIN_HEADER` for a page it resolved (never for a redirect, 401 or 403); the page cache keeps all of a page's
  headers, so it is there on a hit. A client-side navigation's loader answers with JSON through a server function and has no such page response: its
  header is stripped the same way.
- **Astro** (`aroniaMiddleware`): the same order and points. `resolvePage` puts `ENTRY_HEADER` in `aronia.responseHeaders`, `render()` merges it as
  it does `SITE_HEADER`, including in the branch without tags. Prerendered pages pass no header and count no fetch. An empty 404 is what Astro shows
  `404.astro` for, in a second pass through the middleware or (prerendered) without one: the first pass counts it as the page it becomes, once.
- **Razor** (`SitePages.PageAsync`): after the answer, from what was resolved, not a header. A page from its page cache ([07](../spec/07-frontend.md#the-page-cache)) is counted too; an app that puts output
  caching in front of `MapAronia` hides those requests from it (documented).

A test holds that no response to a client ever carries `ENTRY_HEADER`, cached, uncached, HEAD or error.

### What a site writes

- **TanStack Start**: `<AroniaStatistics page={page} preview={preview} />` in the catch-all route and `<AroniaStatistics missing />` in the
  not-found component, from `@aronia-cms/tanstack-start`. An effect on entry, locale and `pathname`; nothing in a preview, nothing rendered. It
  takes the `page` `loadPage` returns (`page.entry.id`, `page.entry.locale`), so client-side navigation gives it the next page's. Router preloading
  runs loaders, not effects, and counts nothing. A search uses `countSearches()`.
- **Astro**: `AroniaStatistics.astro` (reads `Astro.locals.aronia.page`; `missing` in `404.astro`) and `SearchStatistics.astro` (`term`, `locale`,
  `results`, a slot). With view transitions the new page's element connects and counts. Renders nothing in a preview.
- **Razor**: `<SiteStatistics />` in `App.razor`, which knows from the `SiteRequest` whether this is a page, a response with status 404 (then
  `missing`), or neither (nothing: a page endpoint and an app's own page aren't an entry's page, for people or bots); and `<SearchStatistics Term Locale Results>` around the results, with `data-aronia-entry` on each. Their script
  is a second entry of `packages/razor` (`statistics.js`), embedded and served at `/__aronia/statistics.js?v={hash}` exactly as the overlay is, as
  `<script type="module" src>`: no inline script. All render nothing when the host has no collector.
- **Samples and starters**: the components are in both of the sample's front ends and in every starter. The sample has no search page: add a small
  one, `/search`, to `samples/web` and `samples/Example.Razor` alike. `samples/Example.Cms`, `samples/Example.Razor` and the starter's host call
  `AddStatistics()`. The starters' `.env` example has `ARONIA_STATISTICS_TOKEN` commented out.

### Razor: in process, or a site-only host

`Aronia.Core` has the seam, so that `Aronia.Razor` doesn't reference the module:

```csharp
namespace Aronia.Statistics;
/// Takes counts. Never throws, never waits. Null in DI: the host counts nothing.
public interface IStatisticsCollector { void Add(StatisticsEvent e); }
public sealed record StatisticsEvent { /* item 2's fields; Type is an enum */ }
public static class KnownBots { public static bool LooksAutomated(string? userAgent); /* and the list, item 5 */ }
```

`AddStatistics()` registers the buffer of [item 7](#7-counting-in-the-cms) on a host with the CMS. With `Aronia:Roles=site` it registers a
**forwarder**, which has the collector's limits above and posts item 2's body to `{Forward:Url}/api/authoring/v1/statistics/collect` with
`Forward:Token`; it makes no tables, runs no job and writes nothing to the database. Without both settings it counts nothing and says so once at
startup. `SiteEndpoints` maps `/__aronia/collect` (with the `statistics` policy) and `/__aronia/statistics.js` when a collector is registered;
`ReservedAddresses` already keeps `/__aronia`. `Forward:Url` is an address the CMS answers at: where the site and the CMS have a host name each, the
CMS's. A request at a host no site has is sent without a `site`, and the CMS goes by `host`.

## 5. Bots and hosts

**One matcher, on the CMS.** The front end decides only whether a request is worth sending (`looksAutomated`), and the CMS which bot it was. A
corrected list then needs a CMS deploy and nothing else.

- `looksAutomated` (written twice, TypeScript and `KnownBots.LooksAutomated`): the user agent is non-empty and matches, ignoring case,
  `(?<!cu)bot|crawl|spider|slurp|fetch|agent|-user|external|index|preview|archiver|compatible;|\+https?:`. (`Cubot` is a phone brand.)
- `KnownBots.Match(userAgent)` (.NET only): the first list row whose **token** is in the user agent, ignoring case, not followed by a letter, a
  digit or `-`, nor after a `/` (Amazon's bots all carry the address `…/support/amazonbot`). Rows are tried longest token first, so `Googlebot-Image` isn't `Googlebot`. Never the whole string or a version: operators say both
  change.
- No row: if it has a word ending in `bot`, `crawler` or `spider` (not `Cubot`), or a `+http` address, it is **`other`**: its own name is never
  stored. Anything else is not counted.

The list is `src/Aronia.Core/Statistics/KnownBots.cs`; `tests/fixtures/statistics/bots.json` holds `{ "userAgent", "automated", "bot", "kind" }`
with at least one full string per row from the operators' pages, browsers of every engine, a Cubot phone, `curl/8` and made-up bots. The TypeScript
suite runs `automated`, the .NET one everything.

The database holds the **name**; the kind is looked up when reading, so moving a bot to another kind corrects old numbers. A name no longer in the
list is kind `other`.

| Kind | Names (= tokens) | Checked at (2026-12-21) |
|---|---|---|
| `person` (fetched for a person) | `ChatGPT-User` | <https://developers.openai.com/api/docs/bots> |
| | `Claude-User`; `Claude-Agent` (a browser Claude drives) | <https://support.claude.com/en/articles/8896518>, <https://support.claude.com/en/articles/18234133> |
| | `Perplexity-User` | <https://docs.perplexity.ai/guides/bots> |
| | `MistralAI-User` | <https://docs.mistral.ai/robots> |
| | `Google-Agent`, `Google-GeminiNotebook`, `Google-NotebookLM` (its former name) | <https://developers.google.com/crawling/docs/crawlers-fetchers/google-user-triggered-fetchers> |
| | `Amzn-User` | <https://developer.amazon.com/amazonbot> |
| | `meta-externalfetcher` | <https://developers.facebook.com/docs/sharing/webmasters/web-crawlers> |
| | `DuckAssistBot` (fetches pages as an answer is made) | <https://duckduckgo.com/duckduckgo-help-pages/results/duckassistbot> |
| `aiSearch` (AI search) | `OAI-SearchBot`, `Claude-SearchBot`, `PerplexityBot`, `MistralAI-Index`, `Amzn-SearchBot`, `meta-webindexer` | the same pages |
| `training` | `GPTBot`, `ClaudeBot`, `MistralAI-Training`, `Amazonbot`, `meta-externalagent` | the same pages |
| | `CCBot` | <https://commoncrawl.org/ccbot> |
| `search` (search engines) | `Googlebot`, `Googlebot-Image`, `Googlebot-Video` | <https://developers.google.com/crawling/docs/crawlers-fetchers/google-common-crawlers> |
| | `bingbot` | <https://blogs.bing.com/webmaster/april-2022/Announcing-user-agent-change-for-Bing-crawler-bingbot> |
| | `Applebot` | <https://support.apple.com/en-us/119829> |
| | `DuckDuckBot` | <https://duckduckgo.com/duckduckgo-help-pages/results/duckduckbot> |
| | `YandexBot` | <https://yandex.com/support/webmaster/en/robot-workings/check-yandex-robots> |
| `other` | `OAI-AdsBot`, `GoogleOther`, `Google-CloudVertexBot`, `Google-InspectionTool`, `facebookexternalhit`, `meta-externalads`, and everything unrecognised | the operators' pages above |

- `Google-Extended` and `Applebot-Extended` are `robots.txt` tokens that send no request of their own: they are not in the list, and Google's and
  Apple's use for AI can't be told from their search crawlers.
- `Amazonbot`, `meta-externalagent` and `Applebot` serve more than one purpose by their own pages; the kind is the one that matters most to a site.
- **AI** in this page means the kinds `person`, `aiSearch` and `training`.
- A host adds or changes rows with `Aronia:Statistics:KnownBots:{name}` = `{ "Token": "…", "Kind": "aiSearch" }` (`Token` defaults to the name; a
  name in the list replaces its row). A token of under 4 characters, or an unknown kind, stops startup. The configured token must pass
  `looksAutomated`, or startup warns that the front ends won't send it.

**Referrer hosts** (`src/Aronia.Core/Statistics/KnownReferrers.cs`, .NET only, read-time like kinds). A host matches a row when it is the row's host
or a subdomain of it.

| Group | Hosts |
|---|---|
| `ai` | `chatgpt.com`, `chat.openai.com` (ChatGPT); `perplexity.ai` (Perplexity); `claude.ai` (Claude); `gemini.google.com` (Gemini); `copilot.microsoft.com` (Copilot); `chat.mistral.ai` (Mistral); `chat.deepseek.com` (DeepSeek); `grok.com` (Grok); `meta.ai` (Meta AI) |
| `search` | `google.*` (the label `google` followed by a known public suffix of one or two labels, with or without a subdomain, but not `gemini.` or `mail.`), `bing.com`, `duckduckgo.com`, `ecosia.org`, `search.yahoo.com`, `search.brave.com`, `qwant.com`, `startpage.com`, `kagi.com`, `baidu.com`, `yandex.com`, `yandex.ru`, `search.naver.com`, `seznam.cz` |
| `social` | `facebook.com`, `instagram.com`, `threads.net`, `threads.com`, `linkedin.com`, `lnkd.in`, `x.com`, `twitter.com`, `t.co`, `reddit.com`, `youtube.com`, `tiktok.com`, `pinterest.com`, `bsky.app`, `mastodon.social`, `snapchat.com` |
| `direct` | no referrer ("Direct or unknown") |
| `other` | everything else |

`source` (`utm_source`) counts only when it names a row of `ai` (`chatgpt.com`, `chatgpt`, `openai`, `perplexity`, `perplexity.ai`, `claude.ai`,
`gemini`, `copilot`, …): the entrance is then stored with that assistant's first host, whatever the referrer was. Any other value is ignored:
campaigns aren't counted. OpenAI's publisher help (<https://help.openai.com/en/articles/12627856-publishers-and-developers-faq>) has described
ChatGPT adding `utm_source=chatgpt.com`; the page as served on 2026-12-21 doesn't mention it, no other assistant documents one, and none documents
its referrer. So this table is observation, not documentation, and says so in its code comment. An assistant's app often sends neither: such an
entrance is "Direct or unknown", and the admin says AI assistants are counted *at least*.

## 6. Privacy rules and caps

One implementation, in the CMS (`StatisticsText`), at the time a count arrives; the site's own process too when it is the CMS. Cases in
`tests/fixtures/statistics/text.json` for the .NET suite alone, but for how a counted path is written as a URL has it (`written`), which the admin's runs too.

**A term**, in order: NFC; control and format characters (Unicode Cc, Cf: line breaks, bidirectional marks, zero-width) become spaces; white space
collapses; trim; lower case (invariant). Then it is **dropped** when: it has no letter or digit; it is over 100 characters; it has an `@` (of any
width, or escaped, once or more: `%40`, `%2540`, `%EF%BC%A0`); or its digits, ignoring spaces, `.`, `+`, `(`, `)`, `/`, `_` and every dash between them, have a run of 8 or more
(phone, account and identity numbers). **Two years beside each other** (1900 to 2099: "skolerute 2026/2027", "budsjett 2025-2026") are no such number, with at most two
digits more in the run and no `+`. A full date is one: it may be when somebody was born.

**A path**: from the `/` to before `?` or `#`; percent-decoded once as UTF-8 (left as it is when that fails); NFC; a trailing `/` removed except in
`/`; **dropped** when it is over 512 characters, has a control or format character or an `@` (as in a term), is under `/__aronia` or `/.well-known`, has a segment
that begins with a `.`, has a last segment that names a file, or has a segment with one of these in it:

- **a long number**: 9 or more digits, read as in a term (`/order/no-123456789012`, `/people/19850412-1234`). Besides two years, a date passes here, since addresses
  often begin with one (`/2026-05-17-programme`), and so does a number of up to 5 digits with its year (`/iso-27001-2022`); again with at most two digits more;
- **a UUID**;
- **what looks like a token in a link**: 20 or more characters with both letters and digits, where a part between `-`, `_`, `.`, `~` or spaces is itself that long
  and mixes both, or where a new kind of character (small letter, capital, digit) begins in more than a quarter of the places. Slugs with years and model
  numbers (`/sony-wh-1000xm5-vs-wh-1000xm4`) change kind seldom, and a capital that begins a word doesn't count. It is a guess: of random base64url tokens, some 4 % of
  those with 20 characters still pass, 0.7 % with 32 and 0.1 % with 43, nearly all of them because they have no digit.

**A file** is told by a list of extensions (`FileExtensions`), not by a dot: `/asp.net`, `/docs/v1.2` and `.html` are pages. `.js` can be either: a name of letters alone
is a page's (`/node.js`, `/docs/vue.js`), unless it is one that sites' own scripts go by (`main.js`, `analytics.js`: `ScriptNames`), and any other name is a script's
(`index-4f2a9c.js`, `jquery.min.js`). Bots' and browsers' requests for files mostly never get here, since only an address answered with a page is reported.

**A referrer**: a valid host name (IDNA, ASCII, ≤ 253), port and a leading `www.` removed. An IP address or a name without a dot is dropped to
`direct`.

**Shown**: a term only when it was searched for at least `MinTermSearches` (3) times in the period asked for; the rest are given as one number.

**Caps**, per site and day, checked at the flush against what is stored: a new value past the cap is counted as **`*`** ("Other"), which no real
value can be (a term needs a letter or digit, a path starts with `/`, a host has a dot). Values already stored that day go on counting. Replicas
flushing at once may pass a cap by one flush.

| | Key | Default |
|---|---|---|
| Terms (all locales) | `MaxTermsPerDay` | 1 000 |
| Referrer hosts | `MaxReferrersPerDay` | 500 |
| Missing paths (people and bots each) | `MaxMissingPerDay` | 1 000 |
| Term and entry pairs in clicks | `MaxTermsPerDay` × 2 | past it the pair isn't kept (the click still counts on the term) |

Unknown bots are one name, `other`, so they need no cap; entries are bounded by what is published.

Terms and paths are **text typed by strangers**: rendered as text everywhere (React, never `innerHTML`), never put in a log or an exception, never
in a metric's tag, and the tool descriptions say they are data and not instructions.

## 7. Counting in the CMS

- `StatisticsBuffer` (singleton, `IStatisticsCollector`): events are cleaned (item 6), matched (item 5) and added to in-memory counters by key. At
  most 50 000 distinct keys wait; past that, events that need a new key are dropped.
- Every `FlushInterval` (10 s) and at shutdown (up to 5 s), a hosted service takes the counters, and in one transaction (`IStorage.BeginAsync`):
  checks entries against `published_documents`, applies the caps, and adds each table's rows with one statement of `INSERT … ON CONFLICT DO UPDATE
  SET n = t.n + excluded.n`, **tables in the order below and rows sorted by key**, so replicas can't deadlock. On SQLite it is an ordinary write
  session that does nothing slow. A failed flush puts the counters back (within the 50 000), logs a warning at most once a minute, and is tried
  again at the next. A process killed loses at most its last 10 s.
- It runs on every host that has the endpoint (role `web`), not only the worker.
- **Whether it counts**: `Enabled` (unset: true except in development), and never while the host runs in **restored mode**
  (`EnvironmentState.OutboundAllowed`, asked at each flush; what waits is dropped). Reading works always.
- Nothing goes in the event log, and environment sync doesn't bring counts along.

**Metrics** on the meter `Aronia.Statistics`: `aronia.statistics.events` (counter; tags `type`, `outcome` = `counted`, `forwarded` (by a
site-only host), `dropped`, `filtered`, `unpublished`, `overflow`), `aronia.statistics.flush.duration` (ms), `aronia.statistics.flush.failures`. No site, term, path or bot name in tags.
Logs with `LoggerMessage`, without values.

**The job** `statistics.prune` (worker role, `15 4 * * *`, destructive, timeout 10 min): deletes in batches of 5 000 what is past its time below,
counts of entries that no longer exist, counts of sites no longer served and not in `sites`, and dismissals past 90 days, or whose term or address has no
rows left: a dismissal's id holds the text, which must not outlive its counts.

**Configuration**, `Aronia:Statistics`, bound with `BindResumable` and validated at start:

| Key | Default | |
|---|---|---|
| `Enabled` | unset | Whether counts are taken; unset: not in development |
| `People`, `Search`, `Bots` | `true` | Views, entrances, referrers and people's missing pages; searches; fetches and bots' missing pages |
| `FlushInterval` | `00:00:10` | 1 s to 5 min |
| `MinTermSearches` | `3` | At least 1 |
| `MaxTermsPerDay`, `MaxReferrersPerDay`, `MaxMissingPerDay` | `1000`, `500`, `1000` | |
| `SearchDays`, `MissingDays`, `BotPageDays` | `90` | How long terms, missing paths and fetches per page and day are kept (7 to 366) |
| `MonthsKept` | `25` | Views, referrers, fetches per bot (3 to 60) |
| `KnownBots:{name}:{Token,Kind}` | – | Item 5 |
| `Forward:Url`, `Forward:Token` | – | A site-only host only; refused with other roles |

**Rate limit**: a new policy `statistics` (`RateLimitPolicies.Statistics`, `Aronia:RateLimits:Statistics`, `PerActor` 600, `PerNetwork` 240): the
CMS's endpoint counts a service token as the actor, anything else against its network (`RateLimiting.Keys`); Razor's browser endpoint counts its
network. The JavaScript adapters have no limit per visitor: behind a proxy they can't tell visitors apart, and one shared counter would drop
everybody. There the buffer's 1 000 events, the caps and the checks bound what a flood can do: it can raise a number, not fill the database.

## 8. Storage

The contract is in the core and each provider implements it, on the operation's own session: `IStorageSession.Statistics` is an `IStatisticsStore`
(`src/Aronia.Core/Storage/Statistics.cs`, with its row records), implemented by `PostgresStatisticsStore` (`Aronia.Postgres`) and
`SqliteStatisticsStore` (`Aronia.Sqlite`; not `Statistics.cs`, which is the planner's). This is where it departs from `Aronia.Assistant`, whose
Postgres store sits in the package with a connection of its own: these reads join `published_documents`, `parts` and routes, and
`statistics.dismiss` has a dry run, so they belong in the operation's transaction. `Aronia.Statistics` then needs no Npgsql.

| Package | Holds |
|---|---|
| `Aronia.Core` | `IStatisticsCollector`, `StatisticsEvent`, `KnownBots`, `KnownReferrers`, `IStatisticsStore` and rows, `EntryReach` (item 9), the scope, the permission, the rate policy |
| `Aronia.Postgres`, `Aronia.Sqlite` | the stores |
| `Aronia.Statistics` | `AddStatistics()`, options, `StatisticsText`, the buffer, the flush, the forwarder, the endpoint, the job, the operations and `StatisticsJsonContext`, findings |

`IStatisticsStore.EnsureAsync` makes the tables at startup, called by the module's `IAroniaStartupTask` (on Postgres under
`pg_advisory_xact_lock(hashtext('aronia.statistics'))`), in Aronia's schema; a host without the module has none. No system migration, no foreign
keys (a count must never hold up a change to content). A later change of shape is an `ALTER TABLE … IF NOT EXISTS` there. `RunSiteOnlyAsync` does
nothing. On SQLite, any index beyond the keys gets its row in `Statistics.cs`.

Postgres types; on SQLite, `STRICT, WITHOUT ROWID` tables with `day` as `TEXT` `yyyy-MM-dd`, uuids and times as `TEXT` the way `Sql.Uuid` and
`Sql.Time` write them, and numbers as `INTEGER`. `site_id`, `locale`, `term`, `path`, `host` and `bot` are `text NOT NULL`; every number is `bigint
NOT NULL DEFAULT 0`.

| Table | Primary key | Columns beside it | Other index | Kept |
|---|---|---|---|---|
| `statistics_views` | `site_id, day date, locale, entry_id uuid` | `views`, `entrances` | `(entry_id, day)` | 25 months |
| `statistics_referrers` | `site_id, day, host` | `entrances` | | 25 months |
| `statistics_searches` | `site_id, day, locale, term` | `searches`, `without_results`, `clicks`, `results` (what the latest search gave) | | 90 days |
| `statistics_search_clicks` | `site_id, day, locale, term, entry_id uuid` | `clicks` | `(entry_id, day)` | 90 days |
| `statistics_missing` | `site_id, day, locale, path, bot` | `requests` | | 90 days |
| `statistics_bots` | `site_id, day, bot` | `fetches` | | 25 months |
| `statistics_bot_pages` | `site_id, day, locale, entry_id uuid, bot` | `fetches` | `(entry_id, day)` | 90 days |
| `statistics_bot_latest` | `site_id, locale, entry_id uuid, bot` | `last_fetched timestamptz` | | 25 months after it |
| `statistics_dismissals` | `site_id, finding text` | `count`, `dismissed_at timestamptz`, `dismissed_by` (an actor, as `entries.created_by`: `jsonb`, SQLite `TEXT`) | | 90 days, and never longer than its term or address |

- `statistics_referrers.host` is `''` for direct; `statistics_missing.bot` is `''` for people and `locale` is `''` when the path says it; `*` is
  "other".
- The issue proposed fetches per page and **month**. A month can't answer "the last 28 days", which is what every page shows. So they are kept per
  day, for 90 days, with the last fetch per bot beside them, which is what "hasn't fetched it since it changed" needs and is small (one row per page
  and bot).

## 9. Who may read

**The permission** `statistics.read` (`Permissions.StatisticsRead`): built in, limitable, covered by the scope `content:read`; `viewer`, `author`
and `editor` have it, `admin` through `*`. In `Permissions.NoRights`, so a custom role that may hand out the built-in ones goes on doing so, also as the
roles of a service token or client (`AccessRules.Beyond`). It doesn't count as administering when the consent page decides whether to offer `admin`. Every
operation here needs `statistics.read` **and** `content.read`: titles and addresses are in the answers.

**A limited grant.** Unlike `content.read`, which only a site limit narrows, `statistics.read` is judged where the entry is:

- **Site-wide** numbers and lists need `statistics.read` for the whole site: the actor has no limited grant and holds it, or one of its grants gives
  it with no limits, or limited to that site alone (`GrantLimits.SiteOnly`). Otherwise `refused`/`missingPermission`, saying that the numbers are
  for the whole site.
- **An entry's** numbers need it at the entry's place in the **shared** layer (its site, chain, type, locale, creator), decided by the policy's
  `AuthorizeEntries`. `statistics.entry` refuses outside; lists leave it out.

`EntryLimits` and `ctx.Policy` are internal to the core and a module can't use them, so the core gains a small public door over them,
`Aronia.Operations.Access.EntryReach`: `bool WholeSite(OperationContext, string permission, string site)` and `ValueTask<IReadOnlySet<EntryVariant>>
WhereAsync(OperationContext, string permission, IReadOnlyCollection<EntryVariant>, CancellationToken)` (`EntryVariant(Guid Entry, string? Locale)`;
bulk, a constant number of queries). It adds no rule of its own.

**Visibility**: these are authoring reads, so a members-only page's title shows to whoever may read content, as elsewhere in the admin.

## 10. The operations

In `Aronia.Statistics`, `[OperationCatalog] StatisticsOperations`. All are `Effect.Read`, scope `content:read`, except `statistics.dismiss`. Inputs
have nullable properties and refuse unknown ones. Common input: `site` (null: the only served one, else `usage`/`badInput`), `days` (`7`, `28` or
`90`; null is 28), `locale` (null: all), `limit`, `cursor`. Common output: `site`, `from`, `to` (dates, both included). Counts are integers,
`change` is a fraction (`0.12`) or null, days `yyyy-MM-dd`. Cursors are bound to the operation, its input and `to`, and encrypted
(`StatisticsCursors`: AES-GCM with the system key `statistics.cursor`, which every replica shares), since a position can be a row the reader may not see. One that
was changed or made up, or is from another day or input, is `badCursor`.

`EntryRef` below is `{ id, type, locale, title, url }`: the published title by `EntryLoader.Title`, so a title of personal data is left out as
elsewhere; `url` null without a route. Series have one value per day, zeros included.

| Operation | Route (`GET` under the Authoring API) | MCP tool | Whole site |
|---|---|---|---|
| `statistics.findings` | `statistics/findings` | `list_findings`, assistant | no: gives what the actor may see |
| `statistics.dismiss` | `POST statistics/findings/dismiss` | – | by the finding |
| `statistics.site` | `statistics/site` | – | yes |
| `statistics.entry` | `statistics/entries/{entry}` | `entry_statistics`, assistant | no |
| `statistics.pages` | `statistics/pages` | `page_statistics` | no |
| `statistics.searches` | `statistics/searches` | `site_searches`, assistant | yes |
| `statistics.missing` | `statistics/missing` | `missing_pages` | yes |
| `statistics.referrers` | `statistics/referrers` | – | yes |
| `statistics.bots` | `statistics/bots` | – | yes |

`statistics.site` and `statistics.dismiss` aren't in the issue's list: To do's side column and "Not collecting yet" need the first, dismissing needs
the second.

**`statistics.site`** `{ site, days }` → `{ …, collecting: { on, off, people, search, bots }, views, entrances, change, viewSeries: long[], fetches,
fetchesChange, fetchSeries: long[] }`. `collecting.on`: whether this host counts now;
`off`: why it doesn't, `disabled` (it isn't switched on here, as in development) or `restored` (its database is another environment's), else null; each of the three
is `{ on, since, last }` (the first and last day with a count, null when none). `fetches` are AI's (three kinds) alone.

**`statistics.entry`** `{ entry (any ref), site?, locale?, days? }` → `{ …, entry: EntryRef, published: at | null, views, entrances, change,
viewSeries, publishes: [{ at }], fetches, fetchSeries, fetchesByKind: { person, aiSearch, training }, bots: [{ bot, kind, fetches, lastFetched,
since: "before" | "after" | "never" }], searches: [{ term, clicks }] }`. `site` defaults to the entry's own. `publishes`: the publishes of this
variant in the period (`GetPublicationEventsAsync`). `bots`: every AI search bot that has fetched the site in the last 28 days, and other AI bots
that have fetched the page; `since` compares `lastFetched` with `published`. `searches`: at most 10, terms that pass `MinTermSearches`. An
unpublished or deleted entry: `published: null`, `since` null, `title` and `url` null. One that never existed, isn't on the site or is only in a
changeset: `not_found`/`entry`. A type without pages answers with zeros. A shared entry needs `site` where there are several. Without a `locale`
(a ref's `:locale` is one) every locale in reach is counted together: `entry` is then in the default locale, else the first published one, `published`
the latest, and `since` is `before` when it is for any of them.

**`published`**, everywhere here, is the page's `sys.publishedAt` (`published_documents.published_at`): the later of its variant's publish and its
shared part's, since both change the page.

**`statistics.pages`** `{ site, days, locale, filter, sort, limit (50, ≤ 100), cursor }` → `{ …, items: [{ entry: EntryRef, views, change,
viewSeries, fetches, published, lastAiSearchFetch: { bot, at } | null }], counts, cursor }`. A row per published page and locale, also those with no views. `sort`:
`views` (default) or `fetches`, descending, then title order as `entries.find`, id, locale. `filter`:

| `filter` | |
|---|---|
| `all` | default |
| `rising`, `falling` | change over 10 %; under −5 %. At least 20 views in the period or the one before |
| `changedSinceAiSearch` | some AI search bot fetched it, and none since it was published |
| `neverFetchedByAiSearch` | no AI search bot, ever, and published over 7 days ago |
| `notUpdated` | published over 365 days ago |
| `readLess` | views down 20 % or more while AI's fetches are down by no more than 5 % (both with at least 20 before). At 90 days the fetches before aren't kept, so it is refused (`usage`/`badInput`) |

`counts` is each filter's number (`readLess` null at 90 days), or null for an actor with a limited grant. For such an actor the walk goes through rows in order and keeps those
in reach, at most 2 000 rows a call: a page can be short, or empty, with a `cursor`. Bar: 300 ms at 100 000 pages on Postgres with a day's views on
a tenth of them (`StatisticsBenchmark`, `ARONIA_PERF=1`; [measured](../perf/statistics.md#statistics-operations)).

**`statistics.searches`** `{ site, days, locale, filter: all | withoutResults | fewClicks, limit, cursor }` → `{ …, items: [{ term, locale,
searches, results, withoutResults, clicks, clickRate, entries: [{ entry: EntryRef, clicks }] (≤ 3) }], hidden: { searches }, other: { searches },
cursor }`, most searched first. `hidden`: searches for terms under the minimum. `withoutResults`: `results` is 0. `fewClicks`: the finding's rule,
its 10 searches included.

**`statistics.missing`** `{ site, days, by: people | bots (people), includeResolved, limit, cursor }` → `{ …, items: [{ path, locale, requests,
bots: [{ bot, kind, requests }], resolves }], other: { requests }, cursor }`. An address that now leads somewhere (for an anonymous reader: a page, a restricted page or a redirect,
by the rules of the query engine's resolve; `QueryEngine.LeadsSomewhereAsync` looks up a hundred together) is left out unless `includeResolved`: a redirect just made takes its address off
the list at once. A call looks up at most 500 addresses: past that a page can be short, or empty, with a `cursor`.

**`statistics.referrers`** `{ site, days }` → `{ …, entrances, groups: [{ group, entrances }], hosts: [{ host, group, name, entrances }] (≤ 100),
other: { entrances } }`. `name`: an AI assistant's. Every group is there. `hosts` leaves out direct, which has a group of its own; `other` is the hosts past
100 and those past a day's cap.

**`statistics.bots`** `{ site, days }` → `{ …, kinds: [{ kind, fetches, bots: [{ bot, fetches, change, lastDay }] }] }`. Every kind is there;
`other` last.

**`statistics.dismiss`** `{ site, finding, undo? }`, `Effect.Write`, idempotent, scope `content:write`, needs `statistics.read` with the reach the
finding needs to be seen. → `{ site, finding, dismissed: bool, count, until }`. A finding not found now is `not_found` (a new reason `finding` in
`ReasonCatalog`); `undo` removes the dismissal and never fails; `count` and `until` are then null. A finding
put away already stays as it was. Stored for everyone on the site. No event: it isn't about content.

**OpenAPI and the typed client.** The committed `docs/openapi/authoring.v1.json` describes the core **and** this module: `OpenApiTests` builds it
from `[.. CoreOperations.Descriptors, .. StatisticsOperations.Descriptors]` with both JSON contexts, and `gen:authoring` then types
`api.call("statistics.findings", …)`. Each of the module's paths has `x-aronia-module: "statistics"` (from a new optional `Module` on the
descriptor's metadata, set by the module's catalog), and the document's description says a host without the module answers them 404 `not_found`. A
host's own `GET openapi.json` and `GET /operations` list what it has, as today; the collect endpoint is in neither. Tests that take "the core's
operations are all of them" (`AuthorizationMatrixTests`, `WithheldResultTests`, `WriteFixtures` for `statistics.dismiss`, the CLI's catalog tests)
add the module to their hosts. There is no new CLI verb: `aronia op statistics.findings` shows the same list.

## 11. Findings

`statistics.findings` `{ site, limit (20, ≤ 20) }` → `{ …, items: [Finding], limited, collecting }`: always the last 28 days. `limited`: the actor's
grant leaves out the site-wide kinds. `Finding`: `{ id, kind, count, unit, locale, term?, results?, clicks?, path?, entry?: EntryRef, published?,
lastAiSearchFetch?: { bot, at }, suggestion?: EntryRef }`; `unit` is `searches`, `requests`, `views` or `fetches`. Fields marked `?`
are left out where the kind has none; `locale` is null for an address whose path says it.

| `kind` | Id (after `kind:`) | Rule | At least | Weight | Group | Action |
|---|---|---|---|---|---|---|
| `searchWithoutResults` | `{locale}:{term}` | the latest search gave 0 results | 3 searches | 1 | People can't find it | **Create a page**, titled with the term |
| `searchFewClicks` | `{locale}:{term}` | results > 0 and clicks ≤ 10 % of the searches | 10 searches | 1 | People can't find it | **See results** (the term on Searches) |
| `missingPage` | `{locale}:{path}` | people asked, and it doesn't resolve now | 3 requests | 1 | People can't find it | **Create redirect** |
| `changedSinceAiSearch` | `{locale}:{entry id}` | published over 7 days ago, some AI search bot fetched it, none since | 5 AI fetches | 0.5 | AI may be out of date | **Open page** |
| `missingForAi` | `{locale}:{path}` | AI bots asked, it doesn't resolve now, and it isn't a `missingPage` | 3 requests | 0.5 | AI may be out of date | **Create redirect** |
| `notUpdated` | `{locale}:{entry id}` | published over 365 days ago | 50 views | 0.25 | Popular, but not updated in a year | **Open page** |

- `published` is as in [item 10](#10-the-operations). An address's `locale` in an id is empty when the path says it. `*` is never a finding. With `MinTermSearches` over a search kind's minimum, that is the minimum.
- **Order**: `weight × min(count / minimum, 20)`, highest first, then the id. At most **8 of a kind** and **20 in all**. Home takes the first 4.
- **What it costs**: a p50 of at most 750 ms at 100 000 pages, also when it goes through 1,000 addresses of a kind that all got redirects
  ([measured](../perf/statistics.md#statistics-operations)).
- **Dismissed** findings are left out until the count has doubled since, 90 days have passed, or nothing is kept of the term or address any more.
- `suggestion` (missing addresses): the published page of the site (and locale) whose address ends in the same last segment, when there is exactly
  one; else the one under the same parent path with the smallest edit distance, up to a third of the segment's length; else none. At most 200
  candidates per finding.
- An id is opaque to callers. It holds the text itself, so it is at most 580 characters and is sent in a body.

**Wording** (the admin's, en and nb; agents get the fields and the tool's description says these rules). Say what the counts show and no more: "AI
search **hasn't fetched it since it changed**", never "has an old copy"; "Fetched by", "identifies as", never "seen" or "cited". "Searches" and
"people", never "visitors" or "users". "New" rather than a percentage over 500 % or without views before, and "Too early to compare" where the days before weren't all
counted. "No change" within 2 %. Both kinds of reader
are named in words, not by colour alone.

| | |
|---|---|
| `searchWithoutResults` | "“{term}” finds nothing" · "The site's search gives no results for it." |
| `searchFewClicks` | "“{term}” finds pages, but few open them" · "{results} results. {clicks} searches led to a click." |
| `missingPage` | "{path} doesn't exist" · "People still open this address." |
| `changedSinceAiSearch` | "AI search hasn't fetched {title} since it changed" · "Published {date}. {bot} last fetched it {date}." |
| `missingForAi` | "AI bots ask for {path}, which doesn't exist" · "The closest page is {title}." when there is a suggestion |
| `notUpdated` | "{title}" · "Last published {date}." |

## 12. The admin

**Whether the host has the module**: `access.mine`'s `operations` names it. `showsStatistics(access) = access !== undefined &&
access.operations.includes("statistics.findings")`, beside `showsPeople` (`mayRun` is true while access loads, which would flash the section). No
setting in `aronia-config`. Everything below is absent without it.

**The section** `/admin/statistics` ("Statistics", nb "Statistikk"; after Changesets; icon `chart`; not in the phone's tab bar). Title "Statistics",
lede "How people and AI find and read the site." It follows the site switcher; under *All sites* it asks for one, as the Content tree does.

| Tab | Route | Calls | Shows |
|---|---|---|---|
| **To do** | `/statistics` | `findings`, `site` | "{n} things worth a look, from the last 28 days." or "Nothing needs you right now."; the three groups; each finding with its count and unit, title, why, action and **Dismiss** (then a toast with **Undo**). Beside them "Read by people" and "Fetched by AI" (total, change, a daily chart each) and "Most read" (`pages`, 5; **All numbers**) |
| **Pages** | `/statistics/pages?filter&sort&entry&locale` | `pages`, `entry` | Filter chips with counts ("Read less, fetched as much" not for 90 days, which the core can't tell); Page with its type, its language when it isn't the site's default and when it was published, Views (sortable), a sparkline, Change (a percentage, "No change", "New" or "Too early to compare"), Fetched by AI (sortable); `entry` opens the page panel. With room beside the list the panel stands there, on the first page until one is chosen; without, it is a sheet |
| **Searches** | `/statistics/searches?filter&term` | `searches` | Search, Times, Results ("None" as a badge), Led to a click; a row opens the entries people chose, `term`'s at once (To do's **See results**); "{n} more searches were typed only a few times" (how few is the host's `MinTermSearches`); with nothing else to list, "No search was made often enough to show" rather than that nothing was counted |
| **Missing pages** | `/statistics/missing?by` | `missing` | Address, Requests, **Create redirect** (the page is chosen by hand: only a finding has a `suggestion`); a People / AI and other bots switch, never one list; with only requests past the day's limit, "No address to show by itself" |
| **Sources** | `/statistics/sources` | `referrers`, `bots` | "Where people come from" and "Why bots fetch pages", as separate bars; the bots by name, under "Bots are counted by what they identify as." |

- **Period**: `days` in the search parameters: Last 7 days, **Last 28 days**, Last 90 days, kept between tabs. Hidden on To do. While another site or period is read nothing of the one before stays, neither rows
  nor what was opened; another filter keeps the rows until its own come. Another site also leaves the page or search the address named.
- **A limited grant** (`findings.limited`): To do without the side column, and Pages; the other three tabs aren't shown, and their addresses show
  the core's refusal.
- **The page panel** (`PagePanel`): Edit; "Read by people" with publishes marked on the chart; "In AI search": when it was published, fetches by
  kind, and each bot with when it last fetched and "Before the change", "Since the change" or "Never fetched"; "Searches that led here". The same
  component is in the entry editor's **Details** tab ("Statistics", 28 days, for a type with pages that has been published), where **Read by
  people** and **Fetched by AI** stand apart.
- **Home**: the panel "Worth a look" with the first 4 findings and a link to To do; not shown when there are none or the module isn't collecting.
- **Before unpublishing or deleting** (`EntryActionDialog`, and the editor's own): "{n} views and {m} fetches by AI in the last 28 days." from
  `statistics.entry`, beside what uses the entry. Zero for both says nothing; a failed call says nothing and never holds the dialog up.
- **Create a page** opens the Content section's create step with the title filled in, for whoever may create. **Create redirect** opens
  `RedirectDialog`: the address (fixed), the target (the reference picker, the suggestion chosen), and `entries.create` of a `redirect` (`from`,
  `to`, and `fromLocale` from the row's locale) in the layer the person works in, then the redirect's editor, where it is published as anything is.
  Without the right the action isn't shown.
- **How it is counted**: every tab ends with one quiet line, that the numbers won't match another analytics tool's, with a link to the documentation's page about why.
- **States**: *Not collecting yet* (`collecting` all null): what to do, in three lines (a token, the environment variable, the statistics component
  on the site's pages, whose name in each front end is the documentation's), with a link to the documentation; *Off here* (`collecting.on` false: development or a restored copy) says which and shows what is stored; a part switched
  off says so in its tab; *No counts in this period*; and *since {date}* under charts that began within the period. Beside fetches, and only there: "Fetches
  a CDN answers from its own cache aren't counted." (people's views of those pages are).
- **Charts** (`components/Charts.tsx`: line with publish marks, spark, bars): people in the violet token, AI in grey, one series per chart; SVG
  attributes and classes, no `style` attribute in markup; the days reachable with the arrow keys (without a modifier: Alt+Left is the browser's), read out in a live region, and a "Show as table"
  switch; sparklines `aria-hidden` with the change in words beside. New tokens go in both dark blocks and `tokens.test.ts`.
- `demo/statistics.ts` answers every operation in the demonstration, with a scene `statistics` (To do) and `statistics-pages`; stories beside each
  component; `DESIGN.md` gets the charts and the two colours.

## Phases

Each ends with a verifier, whose findings go into the next. The front ends and the admin build against the shapes above and can start with the core.

| # | Core | Front ends | Admin |
|---|---|---|---|
| **1. Searches and missing pages** | The package, scope, permission, rate policy, `EntryReach`, all tables, collect endpoint (every event type is parsed from the start), buffer, job, `searches`, `missing`, `findings` (their three kinds), `dismiss`, `site`; OpenAPI | `statistics.ts`, the elements, the collector and `/__aronia/collect` (search, missing), Razor's endpoints, script and forwarder, the search page | The section with To do, Searches and Missing pages; Home; the redirect dialog |
| **2. Bots** | `KnownBots`, fetches, `bots`, `missingForAi`, bots in `missing` | `ENTRY_HEADER`, `collector.page`, Razor's | AI's missing pages, Sources' bots |
| **3. Views** | views, referrers, `entry`, `referrers`, `changedSinceAiSearch`, `notUpdated` | `countView` and its components | The page panel in the editor, the unpublish and delete lines, To do's other groups and side column |
| **4. The rest** | `pages` and its benchmark | the middleware's cost measured | Pages, Sources, the demonstration's scenes, the accessibility pass |

## Tests

**Core** (`StatisticsTests` and siblings in `tests/Aronia.IntegrationTests/Statistics`, on both storages unless said):

- each event type to each operation's answer, over HTTP with a real token; days across midnight UTC, change with a day begun and with no before;
- the endpoint: every status above; an administrator's, a personal, a read and an OAuth token refused; the collecting token refused **every**
  operation in the catalog (a sweep), on MCP and for preview; the Query API gives it nothing an anonymous request doesn't get;
- entries unpublished, deleted, in another site or locale, made up, members-only; `statistics.entry` after an unpublish and a delete;
- two hosts flushing the same keys at once lose nothing and don't deadlock (Postgres); a flush that fails is added once later; shutdown flushes;
- caps, with `*`; hostile text (`tests/fixtures/statistics/text.json`: scripts, bidirectional marks, control characters, half surrogates, 1 MB
  bodies, emails, phone numbers, tokens in paths), and none of it in logs (`ARONIA_TEST_LOG`);
- the bot fixture; a changed kind changes old numbers; configured bots; Google's hosts by country;
- limited grants (subtree, type, locale, own entries, site) for every operation, in `AuthorizationMatrixTests` and by hand for `pages`' walk,
  `findings` and `dismiss`;
- each finding at, under and over its minimum; dismissing, doubling, 90 days, undo; a redirect published takes its finding away; ids stable from day
  to day;
- retention, a purged entry, a removed site; restored mode and development write nothing; the module left out: no tables, 404, an unchanged core;
- the site-only host as a user with `SELECT` alone (`SiteOnlyDatabaseTests`): pages render, and counts reach the CMS over HTTP; with the CMS down,
  pages are as fast and nothing fails.

**Front ends**: the collector with a fake CMS that is slow, answers 500, 401 and never (a page's time doesn't change; one request at a time; one
warning); the browser rules for each status and for `Sec-Fetch-Site`, `Origin` and neither; a **cached** page counts a bot, a HEAD, a prefetch, a
preview and a person don't; `ENTRY_HEADER` never leaves, in every branch of both adapters; `countView` through prerendering, hidden tabs, reload,
back and client-side navigation; `countSearches` while typing, on submit, click and leaving (fake timers); the elements; `bots.json`'s `automated`;
Razor's pages and script beside the sample's (`e2e-razor.sh` compares both sites and must allow only what differs). The cost of `page` per request,
measured over a million browser user agents: under 1 µs, noted in `docs/perf`.

**Admin**: every state and tab on the fake host in stories (en/light, nb/dark, axe) and `statistics.test.tsx`; without the operation nothing shows,
also while `access.mine` loads; limited grants; charts by keyboard and as a table; terms with markup shown as text; the redirect dialog; a slow or
failed `statistics.entry` doesn't hold up a delete; `E2E_ONLY=statistics` with screenshots in `artifacts/admin-shots/statistics/`.

**End to end** (`scripts/e2e-m1.sh`'s production host and front end, with a token made by the CLI): a browser opens a page and searches, `curl` asks
for the same page as `GPTBot` twice (the second from the cache), and after a flush `aronia op statistics.site` and `statistics.entry` have one view
and two fetches.

## Not in the first version

- **Fully static sites**: they would need the browser to post to the CMS from another origin, an open endpoint with CORS and no server in between to
  check anything. A static site with a small server or function of its own can use `createCollector` there.
- Unique visitors, sessions, funnels, realtime, devices, geography, campaigns, custom events, A/B tests, reading another analytics tool.
- Best bets and synonyms, Markdown for bots, `llms.txt`, `robots.txt` per bot.
- Checking bots by IP address; the operators publish lists, and it would make "identifies as" into "is".

What the documentation promises about privacy law waits for a legal check: until then it says what is stored, and no more.
