# Storage-side document cut

Issue #199's storage half: when a selection names fields, both storage providers cut returned documents to the
selection's stored field keys before the shaper sees them (`DocumentFieldCut`, docs/spec/05-storage.md). This note
records typical everyday reads before and after that cut, alongside the synthetic rich-text benchmark in
[typed-reads.md](typed-reads.md).

## Setup

`EverydayReadsBenchmark` (`ARONIA_PERF=1`) seeds the test model's docs site with a published author, a root article and
40 `article` entries with 1,774-character markdown bodies and summaries, indexes them, and creates one changeset editing
8 of them for a preview-stack read. After two warm-ups it takes the median of `ARONIA_PERF_RUNS` (15 below) runs of
allocated bytes (`GC.GetTotalAllocatedBytes`) and elapsed time (`Stopwatch`) for each read. Run it on its own (not in
the same test process as another benchmark: `GC.GetTotalAllocatedBytes` is process-wide, so two benchmarks running in
parallel in one test process are counted together and inflate each other):

```sh
ARONIA_PERF=1 ARONIA_PERF_RUNS=15 dotnet test tests/Aronia.IntegrationTests \
  --filter "FullyQualifiedName~EverydayReadsBenchmark"
ARONIA_TEST_STORAGE=sqlite ARONIA_PERF=1 ARONIA_PERF_RUNS=15 dotnet test tests/Aronia.IntegrationTests \
  --filter "FullyQualifiedName~EverydayReadsBenchmark"
```

`before` is base `89bff260` (the typed-read shaper cut is already present; storage still sends whole documents) and
`after` is this branch's storage cut, both built and run on the same development machine (debug test build). The same
benchmark file ran in both worktrees. Numbers are medians of allocated bytes and elapsed time; compare relative sizes
and the listing controls, not absolute milliseconds as a guarantee. Times move with machine load; allocations were
stable across runs.

## Postgres 18

| Read | before: allocated / time | after: allocated / time |
|---|---|---|
| REST listing, whole (`entries?type=article&limit=50`) — control | 4.4 MB / 6.8 ms | 4.4 MB / 6.8 ms |
| REST listing, select (`select=heading,summary`) | 1.7 MB / 3.2 ms | 1.4 MB / 2.9 ms |
| REST mixed listing, whole (`entries&limit=50`) — control | 4.4 MB / 7.2 ms | 4.4 MB / 7.0 ms |
| REST mixed listing, select (`select=heading,summary`) | 1.7 MB / 3.4 ms | 1.5 MB / 3.0 ms |
| Typed listing, whole (`Query<Article>().Take(50)`) — control | 2.5 MB / 4.6 ms | 2.5 MB / 4.7 ms |
| Typed listing, select (`Select(a => new { a.Heading, a.Summary })`) | 1.6 MB / 2.8 ms | 1.3 MB / 2.8 ms |
| GraphQL listing, select (`articles { nodes { heading summary } }`) | 1.6 MB / 3.3 ms | 1.3 MB / 3.6 ms |
| REST resolve, select with expanded `author{name,bio}` | 0.2 MB / 3.9 ms | 0.2 MB / 5.6 ms |
| REST preview stack listing, select (`select=heading,summary`) | 1.7 MB / 4.3 ms | 1.4 MB / 5.5 ms |
| REST search, select + snippet (`q=zebralookup&snippet=true`) | 0.2 MB / 2.0 ms | 0.3 MB / 2.6 ms |

The whole/default listing controls are unchanged (same allocated bytes). Selected listings, typed/GraphQL projections
and the preview stack return cut documents and allocate less; whole documents are still read for `*`/no selection. A
resolve's one-entry document is tiny compared to its expanded author, so its allocated bytes are dominated by the
response envelope; its millisecond difference is noise/query overhead on a small row. Search with a snippet computes the
excerpt from the whole stored document on Postgres and keeps a searchable-fields document internally only when the
selection omits a searchable field of a rich-text type; its allocations are roughly flat (the selected document is cut,
while the internal searchable-fields document still carries the body once).

## SQLite 3 (file-backed, in process)

| Read | before: allocated / time | after: allocated / time |
|---|---|---|
| REST listing, whole (`entries?type=article&limit=50`) — control | 4.5 MB / 7.1 ms | 4.5 MB / 8.2 ms |
| REST listing, select (`select=heading,summary`) | 1.8 MB / 3.1 ms | 1.5 MB / 2.8 ms |
| REST mixed listing, whole (`entries&limit=50`) — control | 4.5 MB / 7.8 ms | 4.5 MB / 7.3 ms |
| REST mixed listing, select (`select=heading,summary`) | 1.9 MB / 4.3 ms | 1.6 MB / 3.1 ms |
| Typed listing, whole (`Query<Article>().Take(50)`) — control | 2.6 MB / 4.4 ms | 2.6 MB / 3.7 ms |
| Typed listing, select (`Select(a => new { a.Heading, a.Summary })`) | 1.7 MB / 2.8 ms | 1.4 MB / 2.7 ms |
| GraphQL listing, select (`articles { nodes { heading summary } }`) | 1.7 MB / 3.8 ms | 1.4 MB / 2.8 ms |
| REST resolve, select with expanded `author{name,bio}` | 0.1 MB / 1.2 ms | 0.2 MB / 0.8 ms |
| REST preview stack listing, select (`select=heading,summary`) | 1.8 MB / 3.2 ms | 1.5 MB / 4.2 ms |
| REST search, select + snippet (`q=zebralookup&snippet=true`) | 0.4 MB / 1.7 ms | 0.5 MB / 1.9 ms |

SQLite cuts selected listing documents in SQL too; its controls are unchanged in allocated bytes. The SQL cut parses
JSON in the process, so selected SQLite reads trade some query time for fewer returned bytes and less .NET allocation;
the search snippet keeps the body once for the excerpt/section. Datasets are small enough that list/whole times vary
with machine load; allocations show the cut.

## Typed rich-text benchmark

The synthetic `TypedReadBenchmark` (67 entries, 66 with ~11 KB rich-text JSON) is recorded in
[typed-reads.md](typed-reads.md): the storage cut takes `.Select(p => new { p.Summary })` and REST `select=summary`
from 3.7 MB to 2.1 MB on Postgres while the whole read stays 5.8 MB; on SQLite it takes typed select from 3.9 MB to
2.4 MB and REST select from 3.8 MB to 2.3 MB (whole read 5.9 MB both).
