# The Razor front end's page cache

A site rendered by `Aronia.Razor` can keep its finished pages in the host's memory, so most requests skip the database and the rendering. How it
behaves is described in [07](../spec/07-frontend.md#the-page-cache). This page says why it is built this way.

## Why pages, and not content

Three things were weighed for making published reads faster: a storage engine of our own, an index of published content in memory, and finished pages.
Pages save the rendering as well as the reads, and everything they need exists: each page already carries the cache tags of all it read, and each publish
already names the tags it changed.

## What may be kept

Only what the site already tells every shared cache it may keep, and for no longer. The cache adds no judgement of its own about content; it reads the answer's
`Cache-Control`. What a CDN would get right for the wrong reason is refused: a page with a `nonce` (its header is new in every answer), a page a signed-in user
asked for, one that varies by a header the cache doesn't look at, one that shows search results (the index follows a publish later than its purge does).

The headers are judged twice: when the page is done, and once its response has started, since middleware such as a session's adds its cookie and `no-store` then.

It is looked up after the request's site, locale, preview and visitor are known, never before. Redirects from aliases, unknown hosts, previews and visitors'
groups are decided as without it. That is also why it isn't ASP.NET Core's output cache, which would answer first.

## Clearing it on several hosts

Every host has its own cache, and any host may publish. So each host reads the event log itself:

```mermaid
sequenceDiagram
    participant A as Host A (publishes)
    participant DB as Database
    participant B as Host B (serves)
    B->>DB: a visitor's page: ticket 7, then reads
    A->>DB: commit: content and its event, with tags
    DB-->>B: wake signal (or the next look, within 2 s)
    B->>DB: tags of events after my cursor
    B->>B: drop pages with those tags, note them as purge 8
    B->>B: the visitor's page is done: ticket 7 is before purge 8 of its tag, so it isn't kept
```

- **Nothing is written.** The cursor is in memory, so a site-only host with a database user that may only `SELECT` works alike. A host that starts begins at the
  end of the log with an empty cache.
- **Events are read before their order is settled.** Other consumers on Postgres wait for every older transaction, so one long transaction anywhere on the server
  holds them all back. A page cache can't wait, and it needn't: dropping a page twice does no harm. It reads all committed events
  (`IEventLog.ReadTagsAsync`), and moves its cursor only past the settled ones, up to the first that isn't.
- **A page is never kept with what it read before a publish.** A page takes a ticket before its first read. When it is done it isn't kept if one of its
  tags was purged after that ticket.
- **When the log can't be read** the cache answers for one more minute, then not at all. When the log can be read again the cache starts
  empty at its end, since the database may have been restored meanwhile.
- **Another content model** (`SchemaRegistry.View`) makes every kept page a miss.

## One render at a time

A publish drops a popular page, and everyone who asks for it at that moment would render it. So a GET that finds none takes the render
(`PageCache.Turn`), and those who come meanwhile wait for it.

```mermaid
sequenceDiagram
    participant V1 as First visitor
    participant C as Page cache
    participant V2 as Others
    V1->>C: no page: take the render
    V2->>C: no page: wait
    V1->>C: kept (or refused)
    C-->>V2: look again
    V2->>C: the kept page, else render their own
```

- **Waiters never get the render's answer**, only what the cache kept. So the rules above for what may be kept, and the ticket, apply to them
  unchanged: there is no second list of what may be shared.
- **A stale or abandoned render is taken over** by one of those waiting; a refused or failed one isn't, and they render side by side.
- **Nobody queues.** A request waits for at most two renders (the one it found and one that took it over), and at most two seconds in all,
  then renders alone. Without that, renders that keep nothing, such as under one purge after another, would be done one at a time.
- **A refused page isn't waited for again** until a page is kept at its key. What says so is a table of 4 096 hashes, so made-up addresses take no
  memory. A collision only means one page is rendered side by side.
- **A render older than two seconds** is no longer joined: a hung one costs those who come meanwhile two seconds once.

## Bounds

One setting, in megabytes; 0, the default, is off. The page used longest ago goes first. A page over a quarter of the size isn't kept, a path has at most eight
variants (made-up queries push out each other, not the page without one), and a page is rendered again after an hour whatever happens.

## Left out

- **On by default.** A layout that greets a visitor by a cookie, or shows the app's own data, works today without a CDN and would be wrong with the cache. The site's
  developer says it isn't so by turning it on.
- **404s, redirects, page endpoints and the sitemap.** They can follow; pages are most of the traffic.
