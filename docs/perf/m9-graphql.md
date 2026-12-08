# M9-A: what GraphQL costs on top of REST

The GraphQL spike's measurement ([ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md#the-m9-a-spike)): the
sample `ArticlePage` query (06-api's example on the sample model) run through the GraphQL executor, against the same
resolve run through the query engine with REST's `select`.

## How to reproduce

```sh
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
dotnet build tests/Aronia.IntegrationTests -c Release
ARONIA_PERF=1 ARONIA_PERF_OUT=perf.md dotnet test tests/Aronia.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~GraphQLBenchmark"
```

`GraphQLBenchmark` (skipped unless `ARONIA_PERF=1`) seeds a slice of the sample site (an article with an author, tags,
a hero component linking to the home page, a quote, rich text and SEO fields; the tree and the news mount its URL hangs
off) and runs each path 200 times to warm up, then `ARONIA_PERF_SAMPLES` (default 2000) times, one at a time, in
process (no HTTP: neither path goes through the pipeline, so the difference is GraphQL's own work).

| Path | What it does |
|---|---|
| REST: engine resolve with select | `QueryEngine.ResolveAsync` with `heading,publishedOn,kind,author{name},tags,sections{…},body,seo{title}`: parse and check the select, find the route, read the document, expand the author and the hero's link, shape, tags |
| GraphQL: executor end to end | `GraphQLExecutor.ExecuteAsync`: parse, validate (Hot Chocolate), bind variables, compile to the `Selection`, the same engine call, project into `data`, cache tags |
| GraphQL: parse + validate only | Hot Chocolate's `Utf8GraphQLParser` and `DocumentValidator` against the generated schema |
| GraphQL: parse + validate + compile | The above, plus binding variables and compiling every root field (no database) |

## Results (2026-12-02, M9-A)

2000 samples each, in process, Release build, µs:

| Path | p50 | p95 | p99 |
|---|---|---|---|
| REST: engine resolve with select | 2302 | 2914 | 3336 |
| GraphQL: executor end to end | 2290 | 2819 | 3176 |
| GraphQL: parse + validate only | 35 | 38 | 43 |
| GraphQL: parse + validate + compile | 46 | 51 | 71 |

Schema generation and SDL parse (once per schema): 0.5 ms; the sample's SDL is about 10 000 characters.

**Reading it.** GraphQL's own work is about 46 µs at the median for this document (35 µs of it Hot Chocolate's parse and
validation), about 2 % of the request's 2.3 ms, which is the engine and Postgres; end to end the two paths are within
run-to-run noise of each other (the projection into GraphQL's shape costs about what REST's serialisation of the
fuller body would). Trusted documents (M9-B) are validated and compiled once per document id, which takes even that
off the request path. Same machine and caveats as [M4](m4.md): one sequential client, warm buffers, in process.
