# Listings merged from index ranges (2026-12-25)

A published listing that falls back between locales, or names several types, used to read and sort every match to give one
page. It now merges the page from index ranges, one per type, locale and scope, when those are few
([05 Storage](../spec/05-storage.md#read-model-query-api) has the shape and the bounds). Listings of one type in one locale
already read their index.

## Before and after

Pages with `en` documents and, for every other one, `nb` ones, Release, `nb` falling back to `en`, 20 rows, newest first. "Three"
names three types that hold a third of the pages each (`landingPage`, `note`, `tag`: 6 ranges in `en`, 12 in `nb`). The deep cursor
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
| three, `nb` | 100 | 0.29 → 1.13 | 0.15 → 0.94 | 65 → 129 |
| | 1 000 | 1.28 → 1.12 | 0.20 → 0.94 | 641 → 107 |
| | 20 000 | 55.1 → 1.87 | 0.36 → 1.53 | 12 071 → 147 |
| | 100 000 | 363 → 2.00 | 0.41 → 1.55 | 60 071 → 152 |
| three, `nb`, deep cursor | 100 | 0.37 → **2.51** | 0.19 → 2.15 | 65 → 147 |
| | 1 000 | 1.36 → **2.37** | 0.18 → 1.98 | 641 → 167 |
| | 20 000 | 73.9 → 2.63 | 0.40 → 2.18 | 12 071 → 197 |
| | 100 000 | 591 → 5.27 | 0.45 → 4.36 | 60 071 → 200 |

`en`, newest, is one range either way (0.1–0.2 ms, the same blocks).

**What a small site pays is planning**: each range is a scan of `published_documents`, and Postgres weighs every index of it (21 with the test model) for each
(about 0.1–0.15 ms a range). Nothing simple removes it: the shadowing probes are under a tenth of it, and a plan can't be kept, since
it must be made with the request's values. One type costs at most 0.3 ms more; twelve ranges behind a cursor about 2 ms more, which a
site of a few thousand pages gets back.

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
for each range × term: 4 ranges × 320 date terms took 22 ms, 24 ranges × 320 took 128 ms (300 kB of SQL). Hence at most **12 ranges**
(three shared types with one fallback) and at most **64 ranges × terms** (16 terms for one shared type with one fallback). An
`ancestor` is a walk of the tree that every range makes, so it counts 8.

**JIT** is off for merged statements. Their estimates are far above what they read: with 24 ranges and 50 `ancestor` terms at 20 000 pages (before
the bounds) the statement took 84 s with JIT and about 1 s without. The one statement over every match has the same trouble with `ancestor` filters (0.6–3 s with
JIT at 20 000 pages, under 0.2 s without); that is as it was and isn't changed here.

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
