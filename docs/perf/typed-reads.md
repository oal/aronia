# Typed reads with a selector

`TypedReadBenchmark` (`ARONIA_PERF=1`) seeds 67 published `landingPage` entries on the main site (a root and 66 pages)
through the Authoring API; 66 of the 67 have a 10,998-character rich-text JSON body (96 paragraphs). After two warm-ups it takes
the median of `ARONIA_PERF_RUNS` (default 5; 15 below) runs of the median allocated bytes (`GC.GetTotalAllocatedBytes`) and
elapsed time (`Stopwatch`) for three reads.

`before` is base `89bff260` (the typed-read shaper cut is already present; storage still sends whole documents) and
`after` is this branch's storage cut, both on the same development machine and debug test build, with 15 runs each.
Run `TypedReadBenchmark` on its own, not beside another benchmark in the same test process (`GC.GetTotalAllocatedBytes`
is process-wide and two benchmarks in one test process inflate each other's counts):

```sh
ARONIA_PERF=1 ARONIA_PERF_RUNS=15 dotnet test tests/Aronia.IntegrationTests \
  --filter "FullyQualifiedName~TypedReadBenchmark"
ARONIA_TEST_STORAGE=sqlite ARONIA_PERF=1 ARONIA_PERF_RUNS=15 dotnet test tests/Aronia.IntegrationTests \
  --filter "FullyQualifiedName~TypedReadBenchmark"
```

| Read | before storage cut (Postgres) | after storage cut (Postgres) |
|---|---|---|
| `Query<LandingPage>().Take(500)` (every field) | 5.8 MB / 10 ms | 5.8 MB / 11 ms |
| `Query<LandingPage>().Select(p => new { p.Summary }).Take(500)` | 3.7 MB / 6 ms | 2.1 MB / 6 ms |
| REST `entries?…&select=summary` | 3.7 MB / 6 ms | 2.1 MB / 5 ms |

| Read | before storage cut (SQLite) | after storage cut (SQLite) |
|---|---|---|
| `Query<LandingPage>().Take(500)` (every field) | 5.9 MB / 10 ms | 5.9 MB / 12 ms |
| `Query<LandingPage>().Select(p => new { p.Summary }).Take(500)` | 3.9 MB / 7 ms | 2.4 MB / 5 ms |
| REST `entries?…&select=summary` | 3.8 MB / 8 ms | 2.3 MB / 6 ms |

The reader's whole-entry read is unchanged (it selects every field). The shaper's early field cut had taken REST
`select=summary` from 5.8 MB to 3.7 MB on Postgres; storage's cut to the selected field keys takes both the typed
selector and REST `select=summary` to 2.1 MB, close to the response's own cost while returning the same documents. The
remaining allocation is mostly the engine's query work and response serialization. Numbers are from a debug test build
on one development machine; compare the relative sizes, not the absolute milliseconds. Typical everyday reads are in
[storage-cut.md](storage-cut.md).
