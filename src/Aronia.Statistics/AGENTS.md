# Statistics

- **Statistics (issue 254, [10](../../docs/spec/10-platform.md#statistics), ADR 0039).** `Aronia.Statistics` (`AddStatistics()`): counts arrive at
  `POST statistics/collect` or through the core's `IStatisticsCollector`, wait in `StatisticsBuffer` and are added to the module's own tables, which
  `IStatisticsStore.EnsureAsync` makes at startup (no system migration; both stores, both alike). A site-only host sends them on (`StatisticsForwarder`).
  Tests drive both with `FlushAsync`; `StatisticsSupport.cs`' `Stats` makes hosts and events, and a test host counts only with
  `Aronia:Statistics:Enabled=true` (development doesn't). Terms and paths are typed by strangers: never in a log, an exception, a problem or a metric's tag.
  Bots and referrer groups are looked up when reading (`KnownBots`, `KnownReferrers`), so only names are stored; `tests/fixtures/statistics` holds both and
  the text rules. A kind of finding is a row in `FindingRules`, a case in the admin's `Finding.tsx` with its words in every UI language, and a phrase in `list_findings`' description.
  A limit, a field or a name of the wire is a change in the core, `packages/client` and the admin together. A bot's row says in a comment where its operator documents it. Test databases are copies of a shared template, which may already
  have the module's tables. Its operations are catalogued with `Module = "statistics"` (`x-aronia-module` in the committed OpenAPI document), and tests over
  all operations add `AddStatistics()` to their hosts. The site's side is `packages/client`'s `statistics.ts` and `collector.ts`, and `Aronia.Razor`'s
  `StatisticsRoutes` and `Components/Statistics.cs` (its script is `packages/razor`'s `statistics.js`). What looks automated is written twice, on purpose
  (`looksAutomated` in `collector.ts`, `KnownBots.LooksAutomated`), held by `bots.json`, which both suites run; so are the browser's body and its refusals
  (`browserEvent`; `StatisticsEventJson`). Which bot it was and what may be stored (`StatisticsText`, `text.json`) are decided once, in the CMS.
  `StatisticsBenchmark` (`ARONIA_PERF=1`) holds `statistics.pages` to 300 ms at 100 000 pages.
  The admin's side ([13](../../docs/spec/13-admin.md#statistics)) is `packages/admin/src/pages/statistics` with `model/statistics.ts`: no rule of its own, not even
  which findings there are, and nothing on a host without the operations. `components/Charts.tsx` draws with SVG attributes (no `style`), people in
  `--chart-people` and AI in `--chart-ai`, never in one chart. Stories, tests and the demonstration share one made-up host, `testing/statisticsFixtures.ts`
  (`demo/statistics.ts`; scenes `statistics` and `statistics-pages`). `E2E_ONLY=statistics` runs its browser flow on counts it posts to the collect
  endpoint (screenshots in `artifacts/admin-shots/statistics/`): the admin's E2E host counts, so Today there can show findings.
