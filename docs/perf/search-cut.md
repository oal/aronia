# A search cuts its matches before it looks them up

A search ranks at most 1 000 matches, the newest the reader may see ([06](../spec/06-api.md#query-api)). On Postgres the published search used to join
every match with `published_documents` and only then keep the newest 1 000, so a word most documents have looked up most of the site. A published search
without `where` now sorts the matches newest first and looks them up until it has 1 000 (`SearchSql.CutFirst`). The sort carries keys and `ctid` only, and
the vectors of the rows kept are read afterwards.

## Types

A search of some types leaves the other types' matches out by their search documents (`s.type`, index `search_documents (type, locale, entry_id)`,
migration 0029), so a type with few documents has few matches to sort, and one with none has none. The document's type is still checked. A renamed
type key is renamed in the search documents by the plan's own transaction, so such a search doesn't wait for the indexer.

## Which searches still join first

- **A `where`.** It may admit a handful of documents that a field's index finds at once. Cut first, every match would be looked up to find them.
- **Preview stacks**, which join drafts with published documents and cut them together.

Hybrid search's full-text half is the same statement, so it gets the same shape. SQLite already took its matches newest first and stopped at 1 000.

## Numbers

Postgres 18, on a machine that was busy with other work: compare the statements with each other, not the times with another machine's. Block counts were
steadier.

`LatencyBenchmark` at 50 000 pages, the test process pinned to eight cores (`taskset -c 8-15`; `ARONIA_PERF=1 ARONIA_PERF_ENTRIES=50000`, Release, 200 samples), three runs of each build in alternating order,
p50 in ms:

| Search | Before | After |
|---|---|---|
| a word every page has | 160, 154, 178 | 18.6, 17.0, 15.6 |
| that word and a rare one | 2.1, 2.6, 3.7 | 3.8, 2.5, 3.7 |

The second row is noise: asked 500 times each, alternating, the two statements took 0.57 and 0.54 ms (p50), then 0.40 and 0.36.

The three statements (joined first; cut first with a count of the type's documents, which an earlier version of this change did; the type filtered
on the matches) on 50 000 entries with 150 more words each, `EXPLAIN (ANALYZE, BUFFERS)`, planning and execution, median of 31, each round in a
different order, the older two without the new index. The machine was heavily loaded (load 40 on 32 cores):

| Search | Joined ms | Counted ms | Filtered ms | Joined blocks | Counted blocks | Filtered blocks |
|---|---|---|---|---|---|---|
| word in every entry | 196.6 | 28.4 | 28.3 | 504 087 | 15 694 | 15 694 |
| every entry, type 89 % | 187.3 | 29.5 | 26.9 | 504 087 | 16 908 | 15 715 |
| every entry, type 10 % (5 000) | 152.6 | 155.9 | 16.7 | 504 087 | 504 061 | 15 893 |
| every entry, type 1 % | 19.0 | 19.1 | 10.7 | 3 408 | 3 378 | 8 083 |
| every entry, a type with none | 0.4 | 0.9 | 0.4 | 6 | 12 | 3 |
| rare word (5 entries) | 0.6 | 0.5 | 0.5 | 102 | 107 | 107 |
| rare word, type 89 % | 0.6 | 1.7 | 0.5 | 94 | 100 | 91 |

On 600 000 entries with 40 more words each, median of 15, with parallel workers (the default) and without (`max_parallel_workers_per_gather = 0`):

| Search | Joined ms | Counted ms | Filtered ms |
|---|---|---|---|
| word in every entry | 904 · 2 764 | 701 · 537 | 658 · 530 |
| every entry, type 99 % | 604 · 2 317 | 448 · 440 | 489 · 431 |
| every entry, type of 6 000 | 1 460 · 973 | 1 323 · 737 | 109 · 71 |
| every entry, type of 600 | 4.8 · 9.5 | 5.4 · 11 | 33 · 66 |
| every entry, a type with none | 0.5 · 0.6 | 1.0 · 1.2 | 0.4 · 0.6 |
| rare word, type 99 % | 25 · 0.5 | 2.0 · 1.3 | 0.8 · 0.4 |

Where the reader may see few of the matches (the newest 49 500 of 50 000 hidden), every match is looked up either way, and sorting them all costs about
a tenth more (measured before the type filter, which doesn't change an untyped search):

| Search | Before ms | After ms |
|---|---|---|
| word in every page | 200.5 | 214.8 |
| word in half | 138.4 | 149.8 |
| rare word | 0.3 | 0.3 |

## Costs

- **An untyped common word can get slower on a large site with parallel workers**, which spread the old join over several cores: the review of this
  change measured about 580 → 865 ms at 600 000 entries (without parallel workers, 2 500 → 860 ms). The run above didn't show it (904 → 658 ms) on a
  loaded machine, where the workers had little to spread over.
- **A common word with a type that has a few hundred documents** can be slower: Postgres used to start from the type's documents, and may now start
  from the type's search documents and check each for the word, or from the word's matches. 5 → 33 ms (66 without parallel workers) for 600 of 600 000.
- A reader who may see only a small part of the matches pays for sorting them all.
- **A rare word with a type most documents have** can read the type's index as well: 0.4 → 1.4 ms with 60 000 of 120 000 documents.
- **Renaming a type key** writes its search documents again, in both full-text indexes too, inside the plan's transaction: 6.9 s for 60 000 documents.
