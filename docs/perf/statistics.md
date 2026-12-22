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
nothing else is said. The bar is a p50 of 300 ms for `statistics.pages` at up to 28 days and of 750 ms
for `statistics.findings`.

| | p50 / p95 (ms) |
|---|---|
| `statistics.pages` | 268 / 292 |
| `statistics.pages`, 7 days | 225 / 232 |
| `statistics.pages`, 90 days | 366 / 379 |
| `statistics.pages`, by fetches | 255 / 268 |
| `statistics.pages`, `rising` | 260 / 267 |
| `statistics.pages`, `falling` | 260 / 266 |
| `statistics.pages`, `changedSinceAiSearch` | 250 / 276 |
| `statistics.pages`, `neverFetchedByAiSearch` | 238 / 243 |
| `statistics.pages`, `notUpdated` | 239 / 253 |
| `statistics.pages`, `readLess` | 254 / 284 |
| `statistics.pages`, the next page | 260 / 275 |
| `statistics.pages`, a grant for one section (2 000 rows gone through) | 244 / 252 |
| `statistics.entry` | 3 / 4 |
| `statistics.entry`, 90 days | 3 / 4 |
| `statistics.findings` | 442 / 459 |
| `statistics.site` | 42 / 44 |
| `statistics.searches` | 107 / 120 |
| `statistics.missing` | 8 / 11 |
| `statistics.bots` | 1 / 1 |
| `statistics.referrers` | 2 / 5 |
| `statistics.findings`, 1 500 missing addresses that got redirects | 618 / 638 |
| `statistics.missing`, 1 500 missing addresses that got redirects | 38 / 42 |

`statistics.pages` adds up every page's views and fetches in the period, since each filter's number is in the answer, and looks titles up only for the rows
the page can hold: looking up all of them cost about 100 ms more. At 90 days it adds up three times the rows and is over 300 ms, which the bar leaves out.
`statistics.findings` runs six kinds' queries and looks up where each missing address leads by now, a hundred together (`QueryEngine.LeadsSomewhereAsync`). It goes
through at most 1,000 addresses of a kind, so its worst is more than that many that all got redirects and are asked for more than those that didn't, by people
and by bots: the last row but one. One at a time, 300 such addresses took 1.2 to 1.6 s.
