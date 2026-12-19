# Typed reads with a selector

`TypedReadBenchmark` (`ARONIA_PERF=1`) seeds 67 published `landingPage` entries on the main site (a root and 66 pages)
through the Authoring API; 66 of the 67 have a 10,998-character rich-text JSON body (96 paragraphs). After two warm-ups it takes
the median of `ARONIA_PERF_RUNS` (default 5; 7 below) runs of the median allocated bytes (`GC.GetTotalAllocatedBytes`) and
elapsed time (`Stopwatch`) for three reads, on the test host's Postgres 18:

```sh
ARONIA_PERF=1 ARONIA_PERF_RUNS=7 dotnet test tests/Aronia.IntegrationTests --filter "FullyQualifiedName~TypedReadBenchmark"
```

| Read | before (`e8bcaf63`) | after |
|---|---|---|
| `Query<LandingPage>().Take(500)` (every field) | 5.8 MB / 13 ms | 5.8 MB / 10 ms |
| `Query<LandingPage>().Select(p => new { p.Summary }).Take(500)` | – | 3.7 MB / 7 ms |
| REST `entries?…&select=summary` | 5.8 MB / 13 ms | 3.7 MB / 7 ms |

The reader's whole-entry read is unchanged (it selects every field); the shaper's early field cut takes a REST
`select=summary` from 5.8 MB to 3.7 MB, and the typed selector reaches the same cost while returning an `EntryValue`.
The remaining cost is mostly storage's document strings and the engine's query work; the SQL-side field cut is deferred
(see #199). Numbers are from a debug test build on one development machine; compare the relative sizes, not the absolute
milliseconds.
