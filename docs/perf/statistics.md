# Statistics: what a page pays, and what reading costs

The adapters look at every page's response to see whether a bot asked for it (`collector.page`,
[plan](../plans/statistics.md#the-collector-server)). A person's request costs one regular expression over its user agent.

Measured over a million requests with browsers' user agents (the ones in `tests/fixtures/statistics/bots.json`), five rounds, with a token
configured, in Node 26.7 on a Ryzen 9 9950X:

| | Per request |
|---|---|
| `collector.page`, a browser | 0.21 to 0.25 µs |
| `looksAutomated` alone, a million different browser user agents | 0.16 to 0.31 µs |
| `collector.page`, a bot's fetch, batching and sending to a CMS that answers at once included | 1.4 µs |

The bar is 1 µs for a browser. Nothing here waits: sending happens after the response, one request at a time, and is given up after two seconds.

## Statistics operations

`StatisticsBenchmark` (`ARONIA_PERF=1`) on Postgres 18 in a container on the same machine: 100 000 published pages, 180 days of views on a tenth of them a
day (1.8 million rows) and 270 000 rows of fetches. Each call goes through the Authoring API, 15 times after one that warms it up; the period is 28 days where
nothing else is said. The bar is a p50 of 300 ms for `statistics.pages` at up to 28 days.

| | p50 / p95 (ms) |
|---|---|
| `statistics.pages` | 234 / 253 |
| `statistics.pages`, 7 days | 206 / 210 |
| `statistics.pages`, 90 days | 340 / 348 |
| `statistics.pages`, by fetches | 239 / 257 |
| `statistics.pages`, `rising` | 236 / 244 |
| `statistics.pages`, `falling` | 238 / 250 |
| `statistics.pages`, `changedSinceAiSearch` | 244 / 254 |
| `statistics.pages`, `neverFetchedByAiSearch` | 234 / 255 |
| `statistics.pages`, `notUpdated` | 237 / 244 |
| `statistics.pages`, `readLess` | 234 / 241 |
| `statistics.pages`, the next page | 231 / 238 |
| `statistics.pages`, a grant for one section (2 000 rows gone through) | 212 / 230 |
| `statistics.entry` | 2 / 3 |
| `statistics.entry`, 90 days | 2 / 2 |
| `statistics.findings` | 453 / 460 |
| `statistics.site` | 37 / 39 |
| `statistics.searches` | 101 / 105 |
| `statistics.missing` | 74 / 78 |
| `statistics.bots` | 1 / 2 |
| `statistics.referrers` | 1 / 2 |

`statistics.pages` adds up every page's views and fetches in the period, since each filter's number is in the answer, and looks titles up only for the rows
the page can hold: looking up all of them cost about 100 ms more. At 90 days it adds up three times the rows and is over 300 ms, which the bar leaves out.
`statistics.findings` runs six kinds' queries, and resolves each missing address it goes through; it has no bar.
