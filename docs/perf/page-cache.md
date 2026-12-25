# One render for requests that arrive together

A publish drops a popular page from the [page cache](../spec/07-frontend.md#the-page-cache), and the requests that arrive before it is kept again
used to render it each. Now they wait for one render.

64 requests at once for the sample's front page, just after it was purged, 30 rounds, the host and the load pinned to the same eight cores of a
shared, busy machine. Times are compared within one run, not with other harnesses'.

| | Renders per burst | p50 | p95 |
|---|---|---|---|
| Razor, before | 64 | 101–122 ms | 122–321 ms |
| Razor, after | 1 | 17–18 ms | 25–46 ms |
| TanStack Start, before | 64 | 46–51 ms | 72–184 ms |
| TanStack Start, after | 1 | 22–23 ms | 26–31 ms |

The Razor host read Postgres through a proxy that adds 1 ms each way, as a database across a network would. On the same machine's SQLite file a
render is over before most of a burst has arrived, so there it was 8 renders before and 1 after. TanStack Start is the built sample front end with
its revalidate webhook purging the whole site.
