# Listings merged from index ranges (2026-12-25)

A published listing that falls back between locales, or names several types, used to read and sort every match to give one
page. It now merges the page from index ranges, one per type, locale and scope, when those are few
([05 Storage](../spec/05-storage.md#read-model-query-api) has the shape and the bounds). Listings of one type in one locale
already read their index.

## Before and after

Pages with `en` documents and, for every other one, `nb` ones, Release, `nb` falling back to `en`, 20 rows, newest first. "Three"
names three types that hold a third of the pages each (`landingPage`, `note`, `tag`: 6 ranges in `en`; the 12 in `nb` are over the bound now, so only SQLite's rows, from before it, show them). The deep cursor
starts three quarters of the way down. Cores 0-7, runs in the order after, before, before, after, on a machine busy with other work
(load average up to 59), so read blocks and steps first.

### Postgres

Median of planning plus execution in ms, and planning alone; shared buffers. Before is the statement over every match with the
server's JIT setting, after is the merged one with JIT off, as the store runs them.

| Listing | pages | ms, before → after | planning, before → after | blocks, before → after |
|---|---|---|---|---|
| `nb` | 100 | 0.22 → 0.32 | 0.14 → 0.23 | 65 → 152 |
| | 1 000 | 0.58 → 0.39 | 0.19 → 0.27 | 269 → 83 |
| | 20 000 | 25.6 → 0.63 | 0.42 → 0.45 | 5 291 → 109 |
| | 100 000 | 154 → 0.64 | 0.49 → 0.45 | 26 102 → 116 |
| `nb`, selected | 100 | 0.35 → 0.47 | 0.19 → 0.28 | 65 → 152 |
| | 1 000 | 1.16 → 0.47 | 0.34 → 0.29 | 269 → 83 |
| | 20 000 | 34.4 → 0.70 | 0.49 → 0.43 | 5 291 → 109 |
| | 100 000 | 188 → 0.75 | 0.49 → 0.45 | 26 102 → 116 |
| `nb`, deep cursor | 100 | 0.24 → 0.55 | 0.15 → 0.47 | 65 → 64 |
| | 1 000 | 0.64 → 0.60 | 0.20 → 0.48 | 269 → 104 |
| | 20 000 | 24.8 → 0.71 | 0.44 → 0.55 | 5 291 → 120 |
| | 100 000 | 169 → 0.68 | 0.53 → 0.54 | 26 102 → 132 |
| `en`, deep cursor | 100 | 0.17 → 0.21 | 0.12 → 0.18 | 39 → 17 |
| | 100 000 | 38.4 → 0.43 | 0.35 → 0.34 | 25 735 → 28 |
| three, `en` | 100 | 0.14 → 0.40 | 0.08 → 0.33 | 65 → 32 |
| | 1 000 | 0.46 → 0.44 | 0.10 → 0.36 | 641 → 25 |
| | 20 000 | 18.9 → 0.59 | 0.23 → 0.49 | 12 041 → 38 |
| | 100 000 | 90.2 → 0.76 | 0.31 → 0.62 | 60 133 → 41 |

`en`, newest, is one range either way (0.1–0.2 ms, the same blocks).

**What a small site pays is planning**: each range is a scan of `published_documents`, and Postgres weighs every index of it (21 with the test model) for each
(about 0.1–0.15 ms a range). Nothing simple removes it: the shadowing probes are under a tenth of it, and a plan can't be kept, since
it must be made with the request's values. One type costs at most 0.3 ms more; eight ranges cost 0.8 ms more, and 2–4 ms more behind a cursor.

#### Several ranges and shared types

Through the store, median ms, old statement → merged, interleaved in one run on a busy machine (load 20–39): compare within a row. `tag` is a shared
type, `note` can be shared or a site's. The first page breaks even at about 1 000 pages.

| `nb` listing | ranges | 100 pages | 1 000 | 20 000 |
|---|---|---|---|---|
| page type | 2 | 0.58 → 0.89 | 0.96 → 0.75 | 14.3 → 0.80 |
| `tag` | 4 | 0.44 → 0.79 | 0.93 → 0.85 | 13.5 → 1.0 |
| `note`, `tag` | 8 | 0.49 → 1.24 | 1.15 → 1.28 | 22.8 → 1.6 |
| `note`, `tag`, cursor | 8 | 0.59 → 2.94 | 1.59 → 3.05 | 25.0 → 3.1 |
| `note`, `tag`, `-title`, cursor | 8 | 0.64 → 4.04 | 1.71 → 4.71 | 24.6 → 4.1 |
| three types, cursor (over the bound) | 12 | 0.71 → 5.21 | 1.93 → 4.61 | 36.7 → 4.7 |
| three types, `-title`, cursor (over the bound) | 12 | 0.71 → 8.6 | 2.10 → 8.2 | 33.8 → 8.6 |

A cursor on a title or a content field splits a range into more scans than one on `publishedAt`, since a document can have no value there: 8 ranges are
20 scans descending and 28 ascending, against 16.

**Shared documents** have no site, and Postgres takes `site_id = 'main'` out of an index's order but not `site_id IS NULL`. Their range therefore names
`site_id` in its own order. Without that, 20 of 20 000 shared tags in `en` took 48 ms and 12 104 blocks; with it, 0.6 ms and 21.

### SQLite

Median ms through the store (statements kept prepared), and VM steps of the statements that ran.

| Listing | pages | ms, before → after | steps, before → after |
|---|---|---|---|
| `nb` | 100 | 0.67 → 0.28 | 19 212 → 2 665 |
| | 20 000 | 109 → 0.17 | 3 730 562 → 2 665 |
| `nb`, selected | 100 | 0.62 → 0.28 | 20 630 → 4 062 |
| | 20 000 | 149 → 0.33 | 3 731 980 → 4 062 |
| `nb`, deep cursor | 100 | 0.55 → 0.27 | 18 354 → 1 896 |
| | 20 000 | 121 → 0.23 | 3 560 554 → 2 698 |
| `en`, newest and deep (one range) | 20 000 | 0.07–0.09 → 0.07–0.10 | 569–596 → 746–753 |
| three, `en` | 100 | 0.18 → 0.19 | 2 534 → 2 267 |
| | 20 000 | 16.8 → 0.24 | 261 234 → 2 267 |
| three, `nb` | 100 | 0.68 → 0.47 | 21 485 → 3 964 |
| | 20 000 | 110 → 0.42 | 4 180 585 → 4 266 |
| three, `nb`, deep cursor | 100 | 0.63 → 0.74 | 20 627 → 2 244 |
| | 20 000 | 73.1 → 0.61 | 4 010 577 → 4 461 |

## The bounds

A merged statement's planning grows with its ranges and with the filter copied into each. Without a filter, at 100 pages: 4 ranges
planned in 0.7 ms, 8 in 1.3, 12 in 2.1, 16 in 3.2, 24 in 3.6, against 0.2–0.3 ms for the one statement. With a filter, about 0.02 ms
for each range × term: 4 ranges × 320 date terms took 22 ms, 24 ranges × 320 took 128 ms (300 kB of SQL). Hence at most **8 ranges**
(two shared types with one fallback, or four page types) and at most **64 ranges × terms** (16 terms for one shared type with one fallback). An
`ancestor` is a walk of the tree that every range makes, so it counts 8.

**JIT** is off for merged statements. Their estimates are far above what they read: with 24 ranges and 50 `ancestor` terms at 20 000 pages (before
the bounds) the statement took 84 s with JIT and about 1 s without. Listings filtered by an `ancestor` run without JIT too, merged or not
(#710): see [Listings filtered by ancestor](#listings-filtered-by-ancestor-710) below.

## Listings filtered by ancestor (#710)

On Postgres a listing filtered by two or more `ancestor` terms had an estimate far above what it reads, past
`jit_above_cost`. The statement was compiled for seconds, and with enough terms the read ended in `queryTimeout`.
Ancestor-filtered listings now add `set_config('jit', 'off', true)` to the same batch, as merged listings do. The
setting is local to the batch's transaction, which is the count's explicit transaction when there is one and the
batch's implicit one otherwise. It never stays on the pooled connection. Measured on one connection outside a
transaction: inside the batch `current_setting('jit')` was `off`, and the next statement saw `on` again.

20 000 pages under 20 sections, half of them also in `nb`, with `BilingualTestModel` and `LatencyBenchmark.SeedAsync` /
`SeedVariantsAsync`, then `ANALYZE`. 20 rows, newest first, anonymous. Planning plus execution is the median of 5 raw
statements in ms; HTTP is the median of 5 requests in ms, with the statuses in 5 runs where any failed. Before is
`main` at 36a8c789c; after is this branch. Machine load varied between runs, so compare JIT on with JIT off and HTTP
before with HTTP after.

| Listing | `ancestor` terms | JIT on | JIT off, after | HTTP before | HTTP after |
|---|---|---|---|---|---|
| no type, `en` | 1 | 12.3 | 11.0 | 13.3 | 24.8 |
| | 2 | 288 | 26.0 | 322 | 38.2 |
| | 10 | 1 249 | 88.5 | 1 128 | 101 |
| | 50 | >5 000, timeout | 153 | 4 888 (1 of 5: 503 `queryTimeout`) | 150 |
| `landingPage`, `nb` | 2 | 19.1 | 29.1 | 14.7 | 29.4 |
| | 50 | >5 000, timeout | 201 | 3 170 | 201 |
| no type, `nb` | 10 | 2 302 | 153 | 1 215 | 124 |
| | 50 | >5 000, timeout | 152 | 5 008 (3 of 5: 503 `queryTimeout`) | 119 |
| `landingPage`, `en` | 50 | 86.6 | 51.8 | 62.9 | 50.0 |

The issue's base was `main` at 1a8f4b19e, before #688. There `landingPage` in `nb` with 2 terms was one statement and
compiled (271 ms with JIT, 48 ms without). On this branch's base that query is merged: 2 ranges × 17 filter terms = 34,
within the bound of 64. It was not compiled before this change either. 50 terms is 2 ranges × 401 filter terms, over
the bound, so it stayed one statement and was compiled. `landingPage` in `en` is never compiled: its cost is 17 472,
below `jit_above_cost` (100 000 by default).

The estimate for no type in `en` went from 1 165 with one term to 673 227 with two, 3 342 880 with 10 and 16 656 180 with
50. `landingPage` in `en` with 50 terms was estimated at 17 472.

- **The count beside a listing** (`count=exact`) runs in the same batch, under the same setting. The count statement for
  no type in `en` with two terms took 182 ms with JIT (compiled) and 13.7 ms without it.
- **`entries/counts`** (`CountValuesAsync`) already ran with `SET LOCAL jit = off` before every count, so it had no
  JIT problem and is unchanged. Its test now also covers an `ancestor` filter.
- **Preview stacks filtered by `ancestor`** already ran with `SET LOCAL jit = off` since commit 431a37b1a. They now use
  the same batch-local `set_config` as every other ancestor listing. HTTP with two terms was 29.4 ms after the change,
  without JIT, and no explicit transaction is opened just for the setting.

Tests: `ListingRangeTests.An_ancestor_listing_is_read_without_jit` checks the setting sent for a published listing,
its count, a preview stack and value counts. `ReadConnectionTests.A_read_leaves_its_connection_as_it_found_it` checks
that an ancestor listing and its count leave the pooled connection's settings unchanged.

## Worst cases of a merge

A later locale whose entries are shadowed, hidden or filtered out is read once to its end, with a key probe per row the filter and
reader keep. Measured with 30 000 pages all translated, one type: `nb` all members only for an
anonymous reader 359 → 109 ms but 30 051 → 50 727 blocks, and a filter matching nothing 283 → 130 ms but 30 051 → 101 226 blocks.
SQLite: 377 → 136 ms and 11 350 272 → 1 550 119 steps for the first.

## What keeps the old statement

A listing that names no type (documents of types the host doesn't know would be left out, and a model's every type is many ranges);
preview stacks; sorts no index gives (`updatedAt`, `createdAt`, `firstPublishedAt`); named entries; a field under different keys by
type; more ranges or terms than the bounds; and one locale with a filter over types that can be shared. The last was merged at first
and cost 50 588 blocks where filtering the whole type cost 9: Postgres reads each scope in the page's order and guesses a third of the
rows match. Counts always read every match, and no index was added.
