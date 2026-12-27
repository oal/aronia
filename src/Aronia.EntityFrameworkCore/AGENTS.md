# The EF Core bridge

- The EF Core bridge ([10](../../docs/spec/10-platform.md#ef-core-beside-aronia)) is `src/Aronia.EntityFrameworkCore` (what both
  storages share; a storage's part is a `BridgeProvider`) with `.Postgres` and `.Sqlite`. It reads the read model and never
  writes Aronia's tables. On Postgres field expressions are defined by `Aronia.Postgres.DocumentSql` (the
  schema plan's indexes and `QuerySql` use it); `FieldTranslatorPlugin` builds the same SQL as an EF Core expression tree
  (it can't call `DocumentSql`), so a change to `DocumentSql.Scalar` or `DocumentSql.SortKey` is a change to the plugin too.
  On SQLite `AroniaSqlGenerator` writes `Aronia.Sqlite.DocumentSql`'s own text (and `NULLS LAST`/`FIRST` on orderings by
  content), and `AttachedContent` attaches Aronia's file to the app's connections, read-only and no other way (anew after a host
  takes that file again, `ProcessLock.Generation(path)`; per-open work is cached by Aronia's file, so keep it cheap).
  `BooleanGuard` makes a stored boolean a SQL boolean where SQL needs one (a plain equality in filters, so the index holds),
  and changes a node only when a stored boolean goes into it. `ContentTextGuard` refuses, on every statement of the
  translated SQL (`TranslatedStatements`: split collections' selects sit in the shaper) and by type mappings, a content
  instant, decimal, time or id meeting another text form (EF Core's own), or being cast or computed with, and it compares
  bool, date and string values, lists and the app's converters by what writes them. What is content is where a value comes
  from (unknown counts as content), never what a mapping writes, a statement that reads none is left alone, and two app
  values compare when the same converter, or none, writes both: never decide that from what a converter does to sample
  values. A new way for two expressions to meet in SQL gets a case in `Meet`'s callers, and a new kind of value
  SQLite holds as text of its own a `Kind`. Its tests are
  `EntityFrameworkBridgeTests` on both storages and `Aronia.Sqlite.Tests`' `EntityFrameworkTests`.
  A direct `OrderBy`/`ThenBy` (and descending forms) on `d.Field(x => x.SomeText)` of a `[Sortable]` text field is
  rewritten before translation (`FieldRewriter`) to `AroniaFunctions.SortKey`, the stored key column
  `nullif(sort_keys ->> 'key', '!!') COLLATE "C"` (`Published<T>` selects `sort_keys` internally); every other shape
  reads the value and the database's collation. Decimal fields are
  refused in ordering comparisons, sorts, `MIN`/`MAX`, sums, arithmetic and any function on the translated SQL
  (`DecimalGuard`, which wraps each provider's postprocessor), not on LINQ shapes. `Published<T>` refuses a context whose
  postprocessor or SQL generator was replaced (`BridgeProvider.CheckServices`): a new service the bridge needs joins it. `Published<T>` mirrors each storage's
  `QuerySql.From` in which documents it shows (site or shared, one per entry through the fallback chain, visibility after it):
  a change to that changes both. On Postgres the SQL is the same shape (`DISTINCT ON`). On SQLite they differ on purpose:
  the bridge's chain is an `OR` branch per locale and site with a `NOT EXISTS` of the earlier locales, one `SELECT` that
  SQLite merges into the app's statement, where `QuerySql.From` ranks with `row_number()`. Its `unlikely()` keeps SQLite
  seeking the branches; a change there is checked against plans for chains of two to five. `EntityFrameworkBridgeTests`
  check the SQL shape and, with `EXPLAIN`, the indexes;
  `d.Field(...)` is rewritten before compilation (`FieldRewriter`) and translated by `FieldTranslatorPlugin`, whose
  nested `JsonTraversal` calls must keep rendering as chained `->` (the test fails otherwise).
