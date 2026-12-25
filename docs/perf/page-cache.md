# One render for requests that arrive together

A publish drops a popular page from the [page cache](../spec/07-frontend.md#the-page-cache), and the requests that arrive before it is kept again
used to render it each. Now they wait for one render.

64 requests at once, the host and the load pinned to the same eight cores of a shared machine that was busy with other work (load average about 45).
"Before" is main without this. Times are compared within one run, not with other harnesses'.

## After a purge

The sample's front page, asked for just after it was purged, 30 rounds; ranges are of three runs.

| | Renders per burst | p50 | p95 |
|---|---|---|---|
| Razor, before | 64 | 134–171 ms | 262–380 ms |
| Razor, after | 1 | 18–22 ms | 32–40 ms |
| TanStack Start, before | 64 | 64–82 ms | 84–175 ms |
| TanStack Start, after | 1 | 22–47 ms | 31–120 ms |

The Razor host read Postgres through a proxy that adds 1 ms each way, as a database across a network would. On the same machine's SQLite file a
render is over before most of a burst has arrived, so there it was a median of 7 renders before and 1 after, at about the same times (p50 10 and
11 ms). TanStack Start is the built sample front end with its revalidate webhook purging the whole site.

## Purges one after another

A render made to take 100 ms, and the page purged every 30 ms while the 64 wait, so that no render under way can be kept: the worst there is. 20
rounds; Razor in the test host on SQLite, the JavaScript cache on its own.

| | p50, one purge | p50, a purge every 30 ms |
|---|---|---|
| Razor, before | 116 ms | 115 ms |
| Razor, after | 106 ms | 315 ms |
| JavaScript, before | 102 ms | 102 ms |
| JavaScript, after | 102 ms | 303 ms |

A request waits for two renders that keep nothing and then renders alone: three renders' time. Without that bound the requests took turns until
their two seconds were up (p50 2.1 s). The same three renders' time is what a burst takes where every request has `If-None-Match` and the app
answers `304` itself (303 ms, 101 ms before), since its answer keeps nothing.
