# EF Core bridge

How content fields translate to SQL in the EF Core bridge, which field kinds are supported, and SQLite differences.

> **At a glance**
>
> SQL translation rules for `d.Field(...)`, supported field kinds, field renames, and SQLite behavior. For setup and joins, see [Query published content from EF Core](/docs/how-to/ef-core).
>
> - [`d.Field(...)`](/docs/ref/ef-core#filter-and-sort-on-fields) reads one field in a LINQ query, uses the value index for `[Filterable]` fields, and matches the Query API's `where` and `sort`.
> - Booleans work as conditions, though a null or missing value matches neither `== true` nor `== false`. Decimals support equality only, and references, lists, components, and rich text fail at query compilation.
> - [Field renames](/docs/ref/ef-core#field-renames) follow the applied schema, and a rename applied by another host propagates within ten seconds.
> - On SQLite, [compare your columns with content](/docs/ref/ef-core#comparing-your-columns-with-content) using SQLite text formats, and review [other differences on SQLite](/docs/ref/ef-core#other-differences-on-sqlite) for sort order, transactions, long reads, connections, and unqualified names.
> - A compiled query keeps its old SQL after a schema plan applies, so rebuild it or restart the app.

The EF Core bridge translates `d.Field(...)` calls in LINQ queries to SQL over published content. For setup steps, joins, visibility, and tests, see [Query published content from EF Core](/docs/how-to/ef-core).

## Filter and sort on fields

`d.Field(x => x.Property)` reads a single field inside a LINQ query. On PostgreSQL, it translates to `NULLIF(doc -> 'fields' -> 'key', 'null'::jsonb)`, matching the [Query API](/docs/ref/query-api)'s `where` expression. On SQLite, it reads a scalar with `doc -> 'fields' ->> 'key'`.

Filtering on a `[Filterable]` field uses its value index for a single-locale query. Sorting on any field other than a `[Sortable]` text field compares stored values using the database's collation. A field with neither `[Filterable]` nor `[Sortable]` has no index.

### Boolean fields

A boolean field works anywhere a condition is expected: `f`, `!f`, `&&`, `||`, `? :`, `Count`, `Any`, `All`, `p.Value`, `p ?? false`, and comparisons with another condition.

- A `null` or missing value matches neither `== true` nor `== false`, so `Where(!f)` excludes it. `All(f)` returns `true` over rows that match neither.
- `Select(f)` reads the stored value, and `Select(!p)` returns `null` for a `null` or missing value. Projecting that result into a non-nullable `bool` throws.
- `p.GetValueOrDefault()` is not translated. Write `p ?? false` instead.
- A join key comparing a boolean field with your own `bool` column throws `InvalidOperationException`. On PostgreSQL, a list compared with both also throws `InvalidOperationException`. Compare the field with `== true`, or read the value first.
- On PostgreSQL, a boolean content field cannot be compared with, mixed with, or assigned to your own `bool` column that has a value converter.

### Sorting text

A direct `OrderBy`, `OrderByDescending`, `ThenBy`, or `ThenByDescending` with key selector `d.Field(x => x.SomeText)` on a `[Sortable]` text field sorts by its stored language key and uses its key index (`aronia_s_{type}_{field}`). On PostgreSQL, it translates to `nullif(sort_keys ->> 'field', '!!') COLLATE "C"`. On SQLite, it translates to `sort_keys ->> '$."key"'` with `COLLATE BINARY`. This matches the Query API's `sort` (see [Sorting text](/docs/ref/field-types#sorting-text)). Missing, `null`, and empty text sort last ascending and first descending.

Language-key sorting works after joins, across several `Published<T>` sets in one query, through the fallback chain's `DISTINCT ON`, with `Skip` and `Take`, inside a subquery, and in a compiled query. Through a multi-locale fallback chain on PostgreSQL, filters and sorts run after `DISTINCT ON` and do not use the field index. SQLite's fallback chain is the exception.

All other expressions sort by stored value and database collation, including comparisons, `==`, `Where`, `Contains`, `GroupBy`, sorting after a projection, other field kinds, and non-`[Sortable]` text fields. `Max` on a text field is not supported on PostgreSQL because `max(jsonb)` does not exist. The bridge does not expose `sys.title` ordering. `Field` on a `[Title]` text field sorts by its stored value unless it is also `[Sortable]`.

### Index and fallback behavior

For a type that can hold shared entries, no single index orders both the site's documents and the shared documents together. A sort with `Take` reads all documents for the site and sorts them, so these listings can be slower than listings that return only shared entries.

On SQLite, a join by entry ID seeks each entry through an index in both a single locale and a fallback chain. A filter on a `[Filterable]` field also uses its index in both modes. In one locale, a sorted listing, a count, or a filter without a matching field index skips through other sites' index entries for the type. Through a fallback chain, a listing reads the type's documents in the chain's locales (both site and shared) and nothing from other types or sites. Without `OrderBy`, row order is undefined.

Joining from many of your own rows, such as 100,000, looks each row up through the chain whether or not the query filters on a field, unless it asks for one value of an indexed field. That is slower than reading a small content type once.

Applying a schema plan while the app runs changes the applied keys and sort keys. A compiled query (`EF.CompileAsyncQuery`) or an `IQueryable` built before the plan keeps its old SQL, so rebuild the query or restart the app for a compiled query. The same applies when another host applies a newer model and this host follows it.

### Supported field kinds and limits

| Field kind | In a query |
| --- | --- |
| Text, slug, number, boolean, date, time, instant | Compare, sort, test for `null`, or check `Contains` on a collection of values. A `[Sortable]` text field sorts by its language key in a direct `OrderBy`. Other sorts use the stored value. |
| Decimal | Equality only. Decimals are stored as JSON strings, so `<`, `<=`, `>`, `>=`, sorting, `Min`, `Max`, `Sum`, `Average`, arithmetic, and functions are rejected. `Count`, `Distinct`, `GroupBy`, null checks, and `??` (via `COALESCE`) stay allowed. Select the value and compute in memory. |
| Reference (`Ref<T>`) | Evaluates to the target's `Ref<T>` for joins and `null` checks. Not indexed. |
| Enums, links, reference lists, assets, components, objects, lists, geo, JSON, blobs, and rich text | Rejected when the query compiles. Select `Entry` instead. |

Additional limits apply to `Field`:

- Indexed text length follows the bounds on value indexes versus sortable-only text in [Sorting text](/docs/ref/field-types#sorting-text).
- String methods such as `StartsWith`, `string.Contains`, `EF.Functions.Like`, and `.Length` are not supported. Equality checks and `Contains` over a collection of values are supported.
- Pass a direct property access on `T` in the lambda (optionally cast to nullable), such as `d.Field(a => a.Heading)`.
- A JSON `null` value and a field missing from an older document both read as `null`.
- Calling `Field` in memory outside an EF Core expression tree throws an exception.
- `Field` resolves each field's current key automatically, so documents published before a rename still match, and a `[Sortable]` text field sorts by the key stored under its current name. See [Field renames](/docs/ref/ef-core#field-renames) for rolling deploys.

Unsupported `Field` usage throws when EF Core compiles the query (on first execution or on `ToQueryString()`), so integration tests catch errors immediately. Most errors throw `NotSupportedException` naming the field. A property that is not a content field throws `InvalidOperationException`, and decimal refusals name the translated SQL expression.

### Field renames

On a host running an older model than the database's applied model, `Field` follows the applied model. It finds the field by key history under its applied key and uses the applied model's kind and sort rule. If the applied model removed the field or it cannot be identified unambiguously, query compilation fails with an error naming the field and stating that the host runs an older model. Once the host has followed the plan, the field never silently returns empty.

The schema follower checks for applied plans every ten seconds once ready, and every two seconds until then. Between another host applying a plan and this host noticing it, this host still reads with its previous view. During that window, a newly renamed field reads as `null` and filters on it match nothing.

## Comparing your columns with content

SQLite stores dates, decimals, and IDs as text, and EF Core formats some of these types differently from Aronia. To prevent silent query mismatches, the bridge rejects SQL comparisons between incompatible types:

| Your column type | SQL comparison with content |
| --- | --- |
| `Ref<T>`, `string`, `bool`, numeric types, `DateOnly` | Supported. Your own columns compare when the same converter, or none, writes both. Against content, any converter on a `string` column is rejected, and a converter on `bool` or `DateOnly` is rejected if it changes the stored form. |
| `DateTimeOffset`, `DateTime`, `decimal`, `TimeOnly`, `Guid` | Rejected with `NotSupportedException` against content unless a converter on `DateTimeOffset`, `decimal`, `TimeOnly`, or `Guid` writes Aronia's own form. |

The same rules apply to joins, `??`, `Union`, and `ExecuteUpdate`.

### Your own values

Two of your own values compare when the same converter, or none, writes both. A `??` or `? :` over values written the same way keeps that form. A converted column is rejected against content in another form, a computed value, or a differently written column.

A converter that takes arguments and is instantiated twice counts as two distinct converters, even with equal arguments. Create it once and share the instance.

Instants, times, and IDs compare by their stored format instead, so converters that only set a `DateTime`'s kind compare with each other and with a plain column. A `bool` written by a converter as anything other than `1` or `0` cannot be negated or used as a condition in `??` or `? :`.

### Values computed from a converted column

In a query that reads content, expressions computed from a converted `string`, `bool`, `DateOnly`, or `decimal` column are rejected. This includes `r.Email.ToLower() == mail`, `Substring`, `string.IsNullOrWhiteSpace(r.Note)`, `r.Note ?? r.Slug` (even when only selected), and a `Sum` compared with a number. Compare the column itself, run that part in a separate query that reads no content and pass the result in, or compute in memory.

The exception is a `decimal` with `HasConversion<double>()` on a `REAL` column. `+`, `-`, `*`, `/`, `Sum`, `Average`, and casts such as `(double)r.Price` or `(int)r.Price` work and compute as doubles. `%`, rounding functions, and converters to `float`, `int`, or `long` do not.

### Lists and decimals

A collection variable or `new[] { ... }` has one form for all its values. Comparing one list with both content and your own column is rejected when the two write the type differently. Beside content, a list accepts only a column or a value with a known form, not a computed one. `new[] { r.At, d.PublishedAt }.Contains(v)` is also rejected because `v` takes only one form. Compare each side on its own.

Multiplying your own decimal column by a content number works. Arithmetic on a stored decimal field is rejected.

To compare incompatible types, read the content value first and pass it as a local variable:

```csharp
var published = await db.Published<Article>(MainSite.Definition, "en")
    .Where(d => d.Id == id).Select(d => d.PublishedAt).SingleAsync();
var synced = await db.Syncs.AnyAsync(s => s.At == published);
```

## Other differences on SQLite

- [SQLite storage](/docs/how-to/sqlite) supports only one host process, and your `DbContext` runs inside it.
- A transaction on your `DbContext` never spans changes to Aronia content.
- Content fields sort `null` and empty values last in ascending order, matching PostgreSQL. Your own columns keep SQLite's default order (nulls first). Text fields without `[Sortable]` sort byte-by-byte.
- Holding an open read transaction over content prevents SQLite from checkpointing Aronia's WAL file, so the log grows until the transaction ends.
- If you pass a `SqliteConnection` instance to `UseSqlite`, pass it closed.
- Unqualified names resolve to your app's database file first, then to the attached `aronia` schema. Raw SQL naming a table your app's file lacks can read (never write) an Aronia table.

Source: https://getaronia.com/docs/ref/ef-core
