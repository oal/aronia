# How statistics are counted

What views, searches, and bot fetches measure, why totals differ from other analytics tools, how a CDN affects counts, and what is stored.

> **At a glance**
>
> The statistics module records UTC daily totals for editors without cookies, browser storage, visitor IDs, or IP addresses. Because it stores aggregates only, it does not report unique visitors, sessions, or user journeys.
>
> - [People and bots are counted in different places](/docs/topics/statistics#people-and-bots-are-counted-in-different-places): browsers report visible page views and settled searches, while the site server counts bot fetches by `User-Agent`, and the two are never combined.
> - Treat totals as trends rather than exact accounting because delivery is best-effort and [numbers differ from other tools](/docs/topics/statistics#why-the-numbers-differ-from-other-tools); previews, redirects, `410`, and `401`, `403`, or `5xx` responses are excluded.
> - On a database restored from another environment, a non-production host discards buffered counts at flush (they are not put back) until `dotnet aronia env adopt`; a production host keeps counting.
> - [Pages served from a CDN cache](/docs/topics/statistics#pages-from-a-cdn) still count human views but hide bot fetches unless bots bypass the CDN cache, and [fully static sites](/docs/topics/statistics#static-sites) are not supported.
> - [Stored aggregates](/docs/topics/statistics#what-is-stored) expire after 25 months or 90 days by default, depending on the metric, and heuristic filters drop search terms or URLs that look like emails or long numbers, and URLs with segments that look like tokens.

The optional statistics module tracks how visitors and bots find and read your site, page by page, and turns those counts into actionable findings. This guide explains what each metric means, why totals differ from other analytics tools, how a CDN affects collection, and what data is stored. To set it up, see [Turn on statistics](/docs/how-to/statistics).

Statistics are designed for editors and content teams. They answer questions like "what did visitors search for and not find?" and "has AI search fetched this page since we updated it?". Because Aronia stores only daily totals, it does not report unique visitors, sessions, or user journeys.

## What is counted

| Metric | Definition |
| --- | --- |
| View | A browser displaying a published page once the tab is visible. Client-side navigations within the site count as views too. |
| Entrance | The first view after a page load arriving from an external site or with no referrer. Reloads and back-button navigations count as views, not entrances. |
| Search | A settled query in the site's search box, along with its result count. Each search records at most one result click. |
| Missing page | A URL where the site rendered its 404 page. A path gone for good (`410`) is not counted as missing. |
| Fetch | A server request for a page from a client identifying as a bot. Named bots from the list count by name. Only unlisted clients whose user agent ends in `bot`, `crawler`, or `spider` or carries a `+https:` address count as `other`; other automated-looking clients are sent but dropped. |

For each entrance, Aronia records only the referring hostname (such as `google.com`), stripping the path, query string, port, and a leading `www.`. A landing URL's `utm_source` naming a known AI assistant can supply the host instead of the referrer. Hosts are grouped into search engines, AI assistants, social media, other sites, and direct traffic. Many AI assistant apps omit referrers, so AI assistant entrance counts are a lower bound.

A search term is recorded only after the visitor stops typing for two seconds, submits the search, clicks a result, or leaves the page. Intermediate keystrokes are never sent.

All daily totals use UTC days.

## People and bots are counted in different places

```mermaid
flowchart TD
    accTitle: How counts reach the CMS
    accDescr: A person's browser reports what it shows to the site's server. A bot asks the same server for pages, and the server counts it. A site-only server sends both to the CMS in batches; a Razor site in the CMS's host counts in process, and the CMS adds the counts to daily totals.
    person([Person's browser]) -->|views, searches| site[Site's server]
    bot([Bot]) -->|asks for pages| site
    site -->|batches| cms[CMS]
    cms --> totals[(Daily totals)]
```

Browser-side reporting handles human views and searches. This ensures pages served from a CDN cache and client-side navigations are counted, while prefetched or unopened background tabs are ignored.

Server-side counting handles bots, because most crawlers do not execute JavaScript. Counting runs in front of the site's own page cache, so cached responses on the server are still recorded.

Views and fetches are never added together; they measure different things.

The browser posts counts to the site's own origin. A site-only host forwards batches to the CMS using a write-only service token, and if the CMS is unreachable, those buffered batches are dropped. A Razor site in the CMS's own host counts in process instead, with no token, and puts back counters whose flush fails for the next flush. Page responses never block on this step. For the setup of a site-only host, see [Razor on site-only hosts](/docs/how-to/statistics#razor-on-site-only-hosts).

If the CMS answers a front end's batch with `401` or `403`, the front end backs off for five minutes before retrying.

### Bots are what they say they are

Aronia classifies bots by their `User-Agent` header. Because any client can spoof a user-agent string, the admin describes bots as "identifying as" a given crawler. Only statistics use this classification.

Bots are grouped by purpose:

| Group | Examples | Counted as AI |
| --- | --- | --- |
| User-triggered fetch | `ChatGPT-User` (an assistant fetching a page for a user) | Yes |
| AI search | `OAI-SearchBot`, `PerplexityBot` | Yes |
| Training | `GPTBot`, `ClaudeBot`, `CCBot` | Yes |
| Search engines | `Googlebot`, `bingbot` | No |
| Other | Link previews, ad crawlers, and unrecognized bots | No |

Google's and Apple's AI use can't be distinguished from their search crawlers, so requests from those crawlers count under search engines.

A fetch means only that a bot requested the page. It does not prove the page was quoted, cited, or used in an answer.

## Why the numbers differ from other tools

Every analytics tool defines and filters visits differently. Compare Aronia's numbers against earlier periods in Aronia rather than against another tool. Common reasons for differences include:

| Factor | Effect on counts |
| --- | --- |
| No visitors or sessions | There is no equivalent to "users" or "sessions". One visitor reading three pages counts as three views. |
| Unseen pages are excluded | Background tabs closed without viewing and browser-prefetched pages do not count. |
| Known bots are excluded | Known bots are excluded from human views. A bot impersonating a normal browser still counts as a view, as in other tools. |
| Client-side blocking | Browsers with JavaScript disabled or extensions blocking the endpoint do not report views. |
| Consent banners | Other tools may only count visitors who accepted tracking cookies. |
| UTC days | Days reset at midnight UTC, whereas another tool may use your local time zone. |
| Best-effort delivery | Counts forwarded by a site-only host when the CMS is unreachable, or buffered when a server stops, are dropped. Totals show trends, not exact accounting. |

Previews, redirects, gone answers (`410`), and `401`, `403`, or `5xx` responses are never counted for either visitors or bots. Members-only pages count normally for signed-in members who can view them.

## What it can't see

### Pages from a CDN

When a [CDN](/docs/how-to/cdn) serves a page from cache, the request never reaches your origin server. Human views are still reported from the browser, but bot fetches are not recorded. The higher your CDN cache hit rate, the lower your reported bot fetches; the admin displays a note beside fetch counts to remind editors.

To count them, [let bots past the CDN's cache](/docs/how-to/cdn#count-bots-optional), or serve pages from Aronia's own page cache instead of a CDN's: it counts bots on cached pages too.

Output caching that your own app places in front of a Razor site hides bots in the same way.

### Static sites

Fully static sites have no server to hold a collection token or validate browser reports, so they are not supported. Accepting unauthenticated browser writes directly on the CMS would leave it open to abuse. An Astro site that prerenders some pages works as long as its server is running: visitors are counted on all pages, and bots are counted on server-rendered pages.

## What is stored

The CMS stores only daily aggregates: views per page, entrances per referring host, search term frequency and which entries searches led to, missing URLs, and bot fetch counts, plus when each bot last fetched each page and dismissed findings with who dismissed them. It stores no per-visit events, IP addresses, visitor IDs, or human user-agent strings. The site components set no cookies and use no browser storage.

| Daily aggregate | Retention |
| --- | --- |
| Views and entrances per page | 25 months |
| Entrances per referring host | 25 months |
| Fetches per bot | 25 months |
| Fetches per page and bot | 90 days |
| Searches and clicked results | 90 days |
| Missing URLs (404s) | 90 days |

Aronia also records when each bot last fetched each page, kept for 25 months after that fetch. Dismissed findings are retained for up to 90 days along with who dismissed them. The nightly `statistics.prune` job deletes expired records. You can adjust retention periods in [configuration](/docs/ref/configuration).

Unpublishing or soft-deleting an entry preserves its historical counts. Once the entry is permanently purged, the prune job removes its counts too. Statistics are not copied by [environment sync](/docs/topics/sync), and a database restored from another environment pauses collection on a non-production host until it is adopted. A production host keeps counting. On a restored database, a flush discards buffered counts instead of writing them.

### What is dropped

Visitors sometimes type personal data into search boxes, and legacy URLs can contain it in paths. Before storing a search term or missing URL, the CMS drops values that match:

- Any string containing `@` (such as an email address).
- Long numeric sequences (such as phone, account, or national ID numbers).
- In URLs, segments that look like IDs or tokens.
- Search terms longer than 100 characters or URLs longer than 512 characters.

URLs are stored without query strings, and requests for static files are ignored.

> **Warning: The personal-data filters are heuristics**
>
> These filters are heuristics. They can miss personal data (such as a standalone name) and occasionally drop harmless input.

Search terms also require at least three searches in the selected period before appearing in the admin, keeping one-off queries out of reports.

Each site caps the number of distinct search terms and referring hosts stored per day, and the missing-URL cap applies per site, day, and source class, people and bots each, with a default of 1000 each. Overflow counts are grouped under "other", preventing fabricated traffic from filling the database.

### Consent and privacy law

This page describes what the module collects and stores. It is not legal advice on whether you need visitor consent or what to put in your privacy policy; those requirements depend on your jurisdiction, the rest of your site, and what visitors enter. Confirm your setup with someone familiar with the regulations that apply to you.

## Who can read the numbers

Reading statistics requires both `statistics.read` (included in all built-in roles) and `content.read`. A [scoped grant](/docs/ref/permissions) limits page statistics to the entries that grant can read. Because searches, missing pages, and traffic sources are site-wide, they require site-wide permission.

[Agents](/docs/topics/agents) can read statistics under the same permissions, but only some operations are exposed: the MCP tools `entry_statistics`, `page_statistics`, `site_searches`, `missing_pages`, and `list_findings`, of which `entry_statistics`, `site_searches`, and `list_findings` are also available to the [admin assistant](/docs/editor-guide/assistant). Site-wide statistics, referrers, and bot summaries are not exposed to agents. Because search terms and missing URLs come from untrusted visitors, tool responses instruct agents to treat them strictly as data, never as instructions. The permissions are described in [Permissions and scopes](/docs/ref/permissions) and the tools in [MCP tools](/docs/ref/mcp-tools).

Source: https://getaronia.com/docs/topics/statistics
