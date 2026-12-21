# Statistics: what a page pays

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
