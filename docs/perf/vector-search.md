# Vector search: the exact fallback (#538)

Vector search reads the nearest chunks through an HNSW index (`hnsw.iterative_scan = relaxed_order`, `ef_search` 400,
set for the transaction; [10](../spec/10-platform.md#search)). Visibility, type, locale, site and a preview stack's
replaced documents filter tuples inside that scan; when the scan stops at `hnsw.max_scan_tuples` (20 000 by default)
before filling the chunk limit (`Candidates * 4`, 800 by default), the statement ranks every matching chunk exactly in
a second branch instead ([06](../spec/06-api.md#search)). The exact branch has no smaller bound of its own: it reads
every matching chunk and its cosine distance, keeps the nearest 800 with a top-N heapsort and ranks at most 200
documents. The whole search runs under the Query API's `statement_timeout` (default 5 s, shared across the search's
statements) and without JIT (`SET LOCAL jit = off`, for every vector search since the exact branch's planner cost
would otherwise compile it).

## Exact ranking at 100 000 chunks

Postgres 18 with pgvector 0.8.7 in rootless Podman on a 32-thread, 123 GB machine, 100 100 chunks of 1536 dimensions
(800 MB), warm, JIT off, `chunks` limit 800. Times are the statement alone (ms); a few runs each. The matching set is
what the filters leave before distances are computed.

| Filter | Matching chunks | Exact branch (warm) |
|---|---|---|
| none (all public articles) | 89 100 | 390 (first run 500) |
| none | 100 100 | 421–441 |
| `where`, many matching | 89 100 | 408 (first run 564) |
| `where`, few matching | 120 | 34–36 |
| no `where`, few matching | 101 | 6 |
| no `where`, nothing matching | 0 | 5 |
| `where`, nothing matching | 0 | 23 |

The empty and few-match cases stay cheap because matching filters are applied before the distance expression (no
`where`: no distance is computed; `where`: one unique-key lookup per chunk that passes the chunk filters, 23 ms for
100 000). The worst case is many matching chunks far from the query, about 0.4 s for 89 000 chunks at 1536
dimensions; it is linear in matching chunks and bounded by the statement timeout. An unfiltered reader whose
approximate scan fills its 800 chunks never executes the exact branch (the plan shows the sequential scan as
never executed).

## Before and after, 100 000 chunks of 32 dimensions

The issue's case: 100 102 chunks of 32 dimensions with an HNSW index, 87 501 near chunks of `landingPage` pages and
12 601 far chunks of public `article` pages (`type=article` sought, default `hnsw.max_scan_tuples = 20 000`).

| | Hits | Time |
|---|---|---|
| Before: HNSW scan only (0 rows survive the type filter in the scan budget) | 0 | 3–7 ms |
| After: exact fallback ranks the 12 601 matching chunks | 200 documents (800 chunks ranked) | 8–11 ms |

The small test in `tests/Aronia.IntegrationTests/VectorSearchTests.cs` forces the same short scan with
`hnsw.max_scan_tuples = 100` on a few hundred chunks, and checks semantic and hybrid modes, REST, batch and GraphQL,
visibility, type, locale, site and a preview stack whose replaced document would otherwise fill the scan.
