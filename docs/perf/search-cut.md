# A search cuts its matches before it looks them up

A search ranks at most 1 000 matches, the newest the reader may see ([06](../spec/06-api.md#query-api)). On Postgres the published search used to join
every match with `published_documents` and only then keep the newest 1 000, so a word most documents have looked up most of the site. A published search
without `where` now sorts the matches newest first and looks them up until it has 1 000 (`SearchSql.CutFirst`). The sort carries keys and `ctid` only, and
the vectors of the rows kept are read afterwards.

## Which searches still join first

- **A `where`.** It may admit a handful of documents that a field's index finds at once. Cut first, every match would be looked up to find them.
- **Types with at most 5 000 published documents** in the site and locale (`SearchSql.FewOfTypes`). Postgres can start from the type's index, as before.
  The statement counts up to that many and takes one of two branches. Cut first, a common word with a type that has no documents went from 0.1 ms to
  174 ms in a prototype.
- **Preview stacks**, which join drafts with published documents and cut them together.

Hybrid search's full-text half is the same statement, so it gets the same shape. SQLite already took its matches newest first and stopped at 1 000.

## Numbers

Postgres 18 and the test process pinned to eight cores (`taskset -c 8-15`), on a machine that was busy with other work: compare before with after, not the
times with another machine's. Block counts were steady.

`LatencyBenchmark` at 50 000 pages (`ARONIA_PERF=1 ARONIA_PERF_ENTRIES=50000`, Release, 200 samples), three runs of each build in alternating order,
p50 in ms:

| Search | Before | After |
|---|---|---|
| a word every page has | 160, 154, 178 | 18.6, 17.0, 15.6 |
| that word and a rare one | 2.1, 2.6, 3.7 | 3.8, 2.5, 3.7 |

The second row is noise: asked 500 times each, alternating, the two statements took 0.57 and 0.54 ms (p50), then 0.40 and 0.36.

The two statements on 50 000 pages with 150 more words each (and 40, for the short documents), `EXPLAIN (ANALYZE, BUFFERS)`, planning and execution,
median of 31 alternating runs. The types with none and with 1 % of the pages have at most 5 000 documents, so they join first; the others cut first:

| Search | Before ms | After ms | Before blocks | After blocks |
|---|---|---|---|---|
| word in every page | 154.9 | 21.5 | 504 820 | 16 227 |
| its prefix | 163.8 | 22.5 | 709 469 | 20 180 |
| word in every page, short documents | 161.3 | 22.5 | 509 948 | 20 645 |
| word in half the pages | 81.1 | 14.9 | 255 555 | 16 356 |
| word in a tenth | 21.1 | 9.3 | 55 443 | 16 400 |
| rare word (5 pages) | 0.3 | 0.3 | 115 | 121 |
| every page, a type with none | 0.3 | 0.5 | 9 | 18 |
| every page, type 1 % | 12.7 | 13.6 | 3 720 | 3 679 |
| every page, type 10 % | 124.5 | 45.3 | 504 820 | 106 100 |
| every page, type 89 % | 150.1 | 22.1 | 504 820 | 17 456 |
| word in a tenth, type 10 % | 12.7 | 15.0 | 51 397 | 51 445 |
| rare word, type 89 % | 0.4 | 1.1 | 115 | 120 |

Where the reader may see few of the matches (the newest 49 500 of 50 000 hidden), every match is looked up either way, and sorting them all costs about
a tenth more:

| Search | Before ms | After ms |
|---|---|---|
| word in every page | 200.5 | 214.8 |
| word in half | 138.4 | 149.8 |
| every page, type 10 % | 117.6 | 140.5 |
| rare word | 0.3 | 0.3 |

## Costs

- A search with types that have more than 5 000 documents pays for counting them: about 0.8 ms for a rare word.
- On a site of millions of documents, a type with a little over 5 000 is rare enough that cutting first looks up many matches for each one kept (some
  200 000 at a million documents), where starting from the type would look up 5 000. A higher bound would make every typed search count further.
