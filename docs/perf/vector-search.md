# Vector search: the exact fallback (#538)

Vector search reads the nearest chunks through an HNSW index (`hnsw.iterative_scan = relaxed_order`, `ef_search` 400,
set for the transaction; [10](../spec/10-platform.md#search)). Visibility, type, locale, site, a preview stack's
replaced documents and `where` filter tuples inside that scan. When the scan returns fewer chunks than the chunk limit
(`Candidates * 4`, 800 by default) -- because it stopped at `hnsw.max_scan_tuples` (20 000 by default), or because
fewer than 800 chunks match at all, so a small site is always short -- a second statement ranks every matching chunk
exactly instead ([06](../spec/06-api.md#search)); a full approximate scan never runs it. The exact statement has
its own deadline of `Aronia:Query:ExactSearchTimeout` (default 1 second), or what is left of the Query API's
`statement_timeout` (default 5 seconds, shared across the search's statements), whichever is less. Vector searches run
without JIT (`SET LOCAL jit = off`), since the exact statement's planner estimate otherwise compiles every vector
search. If the exact deadline runs out, the search returns what the approximate scan found (hybrid keeps its full-text
list), `no-store`, with a `searchApproximate` warning.

Measurements below are on Postgres 18 with pgvector 0.8.7 in rootless Podman on a 32-thread, 123 GB machine, warm, with
a quiet machine, SQL statements alone (an HTTP read adds shaping and response metadata). The chunk limit is 800 and the
document limit (`Candidates`) 200 unless stated.

## Exact ranking at 100 000 chunks

100 100 chunks of 1 536 dimensions (800 MB), the query embedding far from the matching chunks, JIT off, exact statement
alone:

| Filter | Matching chunks | Exact ranking (warm) | Short scan possible with 20 000 tuples? |
|---|---|---|---|
| none (public articles) | 89 100 | 426 ms (first run 471 ms) | No: only 11 000 chunks are filtered, so the scan fills 800 first; **this row shows cost only** |
| none | 100 100 | 458–467 ms | No: nothing is filtered; **cost only** |
| `where`, many matching | 89 100 | 425–426 ms | No: 11 000 filtered; cost only |
| `where`, few matching | 120 | 20–22 ms | Yes |
| no `where`, few matching | 101 | 5.8–7.9 ms | Yes (when the matching chunks are beyond the scan's tuples) |
| no `where`, nothing matching | 0 | 4.6–6.5 ms | Yes (the scan returns no rows, and the exact statement finds none) |
| `where`, nothing matching | 0 | 15–16 ms | Yes |

The empty and few-match cases stay cheap because matching filters are applied before the distance expression (no
`where`: no distance is computed; `where`: one unique-key lookup per chunk that passes the chunk filters, 15 ms for
100 000). The worst case is many matching chunks far from the query, about 0.4 s for 89 000 chunks at 1 536
dimensions; it is linear in matching chunks. On a smaller machine the same ranking took 2.3 s for 60 000 chunks, which
is what the 1-second default caps: with a 100 ms test timeout the exact statement above was cancelled at 100 ms, and
the integration test sets a 1 ms limit and forces the timeout for semantic, hybrid, `where` and a preview stack.

## A preview stack's scan

On the same 100 000 chunks of 1 536 dimensions with an HNSW index, all chunks public, a stack of 20 drafts, no type or
`where` filter, the approximate scan alone:

| | Plan | Time |
|---|---|---|
| Before: `EXISTS` over the stack relation for every chunk | Seq Scan + Sort | 560–600 ms (535–631 ms through the read statement) |
| After: anti-join on the layers' `draft_documents` keys (and `overlay_documents` for a stored version overlay) | Index Scan using `vector_chunks_embedding` | 5.5–9.4 ms (with the candidate join and a 101-row page: 11 ms; 34–41 ms through the read endpoint) |

## Before and after at 100 000 chunks of 32 dimensions

100 102 chunks of 32 dimensions with random near `landingPage` chunks (87 501) and far public `article` chunks (12 601),
HNSW index, the `type=article` query at `limit=100` (a full page fetches 101 rows), with the candidate join:

| | Result | SQL time |
|---|---|---|
| Before: approximate HNSW scan (main) | 5 documents | 26–34 ms |
| After: approximate scan, then exact statement | 101 rows (one full page) | 33–42 ms total (exact statement 6–9 ms; 53–67 ms through the read endpoint with shaping, from 28–38 ms before) |

The small test in `tests/Aronia.IntegrationTests/VectorSearchTests.cs` forces a short scan with
`hnsw.max_scan_tuples = 100` (and `enable_sort`, `enable_seqscan` off so the planner cannot sort a sequential scan) on
a few hundred chunks. It checks semantic and hybrid, REST, batch and GraphQL, visibility, type, locale, site and a
preview stack whose replaced document would otherwise fill the scan, and that a preview stack's plan still uses the HNSW
index. Both the no-`where` filter test and the preview-stack test fail on main.

## Crowding: documents with 64 near chunks (#624)

A document has at most `MaxChunksPerDocument` (64) chunks, so 800 chunks can come from fewer than `Candidates` (200)
documents and lose the rest. The first statement groups the nearest 800 chunks and, only when they give fewer than 200
documents, probes for one more matching chunk in the same statement (`CASE ... EXISTS`; the plan shows the probe
`(never executed)` when the 800 chunks give 200 documents, keeping the 2,242 buffers and one statement of the ordinary
search). When more chunks exist, a second statement reads more chunks first, up to
`Candidates * MaxChunksPerDocument` (12,800), enough for 200 documents since each document contributes at most 64. Only
if that wider scan is short or still groups into fewer than 200 documents does a third statement rank every matching
document by its nearest matching chunk and take 200 documents.

91,280 chunks of `type=article` over `docs`/`en`: 20 documents with 64 near chunks each (1,280 chunks) and 90,000
documents with one far chunk each, HNSW index (`hnsw.iterative_scan = relaxed_order`, `ef_search` 400), JIT off, warm
SQL statement times; 800 chunks group into 15 documents:

| Statement | 32 dimensions | 1,536 dimensions |
|---|---|---|
| First: 800 chunks, the probe finds more, groups 15 documents | 3.4–4.3 ms | 11.8–17.1 ms |
| Wider: 12,800 chunks, groups 200 documents | 25–27 ms (first cold run 177 ms) | 203–267 ms |
| Exact: every matching document by its nearest chunk, 200 documents | 35–40 ms | 388–464 ms |

The wider scan is faster at both sizes (about 1.4× at 32 dimensions and 1.9× at 1,536), so a crowded full scan reads
more chunks before ranking every document exactly. The exact ranking is still used for short scans and for any wider
scan that does not cover the wanted documents. Both follow-ups share `Aronia:Query:ExactSearchTimeout`, are bounded by
the Query API's `statement_timeout` and `hnsw.max_scan_tuples`, and return the approximate scan's rows uncached with
`searchApproximate` when the deadline runs out.

The crowding tests in `VectorSearchTests` use 11 documents with 64 near chunks each and 180 with one chunk each
(semantic and hybrid, paging to the end, a `where` filter, a preview stack, and readers who can and cannot see some
crowding documents), a candidates=5 case where the wider scan alone answers (no exact statement), and ordinary and
no-more-chunks cases that still send one statement.
