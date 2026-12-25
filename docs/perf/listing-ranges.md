# Listings merged from index ranges (2026-12-25)

A published listing that falls back between locales, or covers several types, used to read and sort every match to give one
page. It now merges the page from index ranges, one per type, locale and scope
([05 Storage](../spec/05-storage.md#read-model-query-api) has the shape and what it costs). Listings of one type in one locale
already read their index.

## The statements

50 000 `en` pages and 10 000 `nb` variants, Release build, pinned to cores 0-7, on a machine that was busy with other work
(load average 23 to 40), so read the blocks (Postgres shared buffers) and steps (SQLite virtual machine instructions of the
statements that ran) before the times. Each time is a median; 20 rows a page unless said otherwise.

### Postgres

| Listing | ms, before → after | blocks, before → after |
|---|---|---|
| `en`, newest (one range already) | 0.1 → 0.0 | 23 → 23 |
| `nb`, newest | 133 → 0.1 | 12 051 → 110 |
| `nb`, newest, selected | 147 → 0.2 | 60 462 → 110 |
| all types, newest | 43 → 0.4 | 12 113 → 119 |
| all types in `nb` | 137 → 0.9 | 12 051 → 302 |
| 500 rows, cursor at 40 000 | 69 → 0.6 | 40 890 → 513 |
| `nb`, cursor at 40 000 | 154 → 0.2 | 12 051 → 122 |
| `nb` by title | 144 → 0.2 | 12 051 → 110 |
| `nb`, limit 5 000 | 275 → 68 | 60 462 → 31 227 |
| every page translated, `en` all newer than `nb` | 239 → 0.2 | 30 051 → 112 |
| **worst:** every page translated, `nb` all members only, anonymous reader | 359 → 109 | 30 051 → 50 727 |
| **worst:** `nb`, filter matching nothing | 283 → 130 | 30 051 → 101 226 |

Planning a merged statement takes longer as it has more ranges: 1.9 ms for the all-type list above and 5.5 ms for it in `nb`,
against well under 1 ms before. In the worst cases a later locale is read to its end with a key probe for each row, so it
touches more blocks than one scan and sort did (up to about three times), in less time.

### SQLite

| Listing | ms, before → after | steps, before → after |
|---|---|---|
| `en`, newest (one range already) | 0.08 → 0.09 | 569 → 753 |
| `nb`, newest | 305 → 0.22 | 7 720 562 → 2 355 |
| `nb`, newest, selected | 315 → 0.24 | 7 721 980 → 3 752 |
| all types, newest | 94 → 0.39 | 1 100 804 → 1 221 |
| all types in `nb` | 236 → 0.82 | 8 320 568 → 3 170 |
| 500 rows, cursor at 40 000 | 0.61 → 1.00 | 13 556 → 16 586 |
| `nb`, cursor at 40 000 | 242 → 0.20 | 7 260 554 → 2 353 |
| `nb` by title | 252 → 0.21 | 7 371 099 → 2 627 |
| `nb`, limit 5 000 | 415 → 37 | 8 145 280 → 859 067 |
| every page translated, `en` all newer than `nb` | 457 → 22 | 12 000 679 → 951 148 |
| **worst:** every page translated, `nb` all members only, anonymous reader | 377 → 136 | 11 350 272 → 1 550 119 |

Running a statement per range costs a little where one range was enough: the two one-scope cases gain a few hundred to a few
thousand steps, under 0.5 ms.

## What keeps the old statement

Preview stacks; sorts no index gives (`updatedAt`, `createdAt`, `firstPublishedAt`); named entries; a field under different keys
by type; more than 128 ranges; and one locale with a filter over types that can be shared. The last was merged at first and cost
50 588 blocks where filtering the whole type cost 9: Postgres reads each scope in the page's order and guesses a third of the rows
match. Counts always read every match, and no index was added.

## Through the Query API

`LatencyBenchmark` ([m4.md](m4.md)): 100 000 pages, 200 samples per scenario, Release, cores 0-7, run in the order after,
before, before, after. p50 / p95 in ms:

| Scenario | before, run 1 | before, run 2 | after, run 1 | after, run 2 |
|---|---|---|---|---|
| listing: newest 20 | 2.4 / 6.0 | 1.5 / 4.4 | 2.2 / 3.4 | 1.6 / 2.3 |
| listing: filtered and sorted on an indexed field | 2.7 / 7.0 | 2.1 / 4.0 | 2.2 / 3.3 | 2.1 / 2.9 |
| listing: children of a section | 2.7 / 4.1 | 3.0 / 6.2 | 3.9 / 7.9 | 2.4 / 3.9 |
| listing in nb: newest 20 | 180.6 / 471.3 | 184.9 / 567.9 | 1.6 / 2.5 | 1.5 / 1.9 |
| listing in nb: newest 20, selected | 337.0 / 549.0 | 356.1 / 549.0 | 1.5 / 2.1 | 1.4 / 2.0 |
| listing over all types: newest 20 | 84.0 / 132.1 | 77.9 / 127.8 | 6.7 / 13.6 | 5.5 / 11.1 |
| listing: recently updated 20 | 65.3 / 152.6 | 94.3 / 118.7 | 103.7 / 155.1 | 57.5 / 64.1 |
| preview listing: newest 20 | 37.6 / 99.8 | 78.4 / 121.9 | 39.9 / 81.5 | 35.2 / 53.3 |

The machine was busy (load average 31 to 40). `updatedAt` and the preview keep the old statement, so their spread between runs is the noise.
