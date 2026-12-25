# Sorting by the language's alphabet: the contract

For those who build sort keys and the surfaces over them (#497). Why this way is in
[ADR 0040](../adr/0040-sort-keys-for-the-languages-alphabet.md); the glossary is [GLOSSARY.md](../../GLOSSARY.md).
Part 1 (the key function, generated table, fixtures, tests and the ADR), part 2 (title sorting through storage,
both providers, cursors, `entries.find` and the startup rebuild), part 3 (`[Sortable]` fields) and part 4 (the
EF Core bridge and website docs) are built.

## Answers

| Question | Answer |
|---|---|
| Numbers in titles | By value: "Chapter 2" before "Chapter 10". Any ASCII digit run, however long; leading zeros are a deterministic tie-break. |
| "aa" in Norwegian and Danish | Sorts as "å", as CLDR does; "Aaron" goes with Åsen. All case combinations. |
| An entry in another language | By its own language's order, one key per entry. a–z have the same weights everywhere, so mixed-language lists have a total order. |
| Languages with rules first | nb, nn, da, sv, fi, de, en (`no` as nb). Others get the general order: right for a–z and accents, wrong for letters such as Spanish ñ. |

## The key

`Aronia.Content.SortKeys.Of(string? text, string? locale)` with `SortKeys.Version` beside it. A null/empty text is the empty
key; a null or unknown locale uses the general order. Raise `Version` when the rules or table change.

- **Three parts separated by `!`**: letters, accents, case (lower first; upper first in Danish). Each part is a sequence of
  weights in ascending ASCII order, so a shorter part sorts before a longer one with the same prefix, across separators too.
  The key consists of `!` and 90 printable ASCII characters (U+0023–U+007E except `'` and `\`); no U+0000, no lone surrogates.
  Ordinal string order, UTF-8 byte order, Postgres `COLLATE "C"` and SQLite `BINARY` are the same order.
- **Rules**:
  - nb, nn, da: æ, ø, å after z; ä variant of æ; ö variant of ø; ü variant of y; þ after t; `aa` contracts to å (with all case
    combinations; ICU's mixed-case `aA` differs). Danish puts upper case before lower case.
  - sv: å, ä, ö after z; æ variant of ä; ø variant of ö; ü variant of y; þ after t. fi has the same letters, with þ after z.
  - de, en, general: a–z with accented forms as variants of their base (umlauts with a, o, u; æ as ae; ø as o with stroke; å as a
    with ring; ß as ss). DUCET order gives accents and punctuation, Greek and Cyrillic after Latin.
- **Canonical equivalence and compatibility presentation forms**: the generated table carries Unicode 16.0.0 decompositions
  and combining classes and canonical reordering is done in code; composed and decomposed forms of a letter (Latin, Greek,
  Cyrillic) give the same key. U+2126 OHM SIGN, U+212A KELVIN SIGN and U+212B ANGSTROM SIGN have the same key as their
  canonical letters Ω, K and Å. The six Latin presentation ligatures U+FB00 to U+FB06 have the exact key of their letters
  (`ff`, `fi`, `fl`, `ffi`, `ffl`, `st` and `st`), including the long-s ligature as `st`; each is one character toward the
  120-character cut. No `string.Normalize`, ICU, `CompareInfo` or `CultureInfo` is used anywhere in the key.
- **Numbers**: a run of ASCII digits is a numeric token in the letters part: significant-digit count, then the significant
  digits included in the cut; the count of leading zeros is written at the end of the case part as a tie-break. Numbers of
  equal value therefore compare equal at the letters level, and leading zeros decide only when the letters, accents and case
  around them are all equal: `"Chapter 02: A"` comes before `"Chapter 2: B"`, `"2024-01-04"` before `"2024-1-05"`, and
  `"2"` < `"02"` < `"002"` (and `"0"` < `"00"`) when everything else is equal. Several numbers in one text compare in order,
  each number's zero count at the end of the case part. Any run length is handled without integer overflow (the run is scanned
  to its end). Other Unicode decimal digits, decimal separators (`1.5`) and minus signs are ordinary punctuation; a hyphen is
  punctuation, so `1-2` is two number runs around a hyphen. A digit run separated by completely ignorable characters is one
  number (`1<ZWSP>2` is 12).
- **Completely ignorable characters**: characters DUCET gives zero weights emit nothing and do not count towards the 120
  characters: soft hyphen, ZWSP/ZWJ/ZWNJ, LRM/RLM and the bidi controls, word joiner, C0/C1 controls other than tab and
  line-break controls, U+FEFF, and variation selectors (including the supplementary ones). Tabs and line-break controls
  U+0009 to U+000D and U+0085 have their DUCET weights (tab before newline before space before letters). An ignorable between
  two plain `a`s stops the Norwegian/Danish `aa` contraction, so `a<ZWSP>a` is two `a`s rather than å, as in ICU; elsewhere
  marks attach across it. Emoji, lone surrogates and unknown scripts sort after the known table by code point (a lone surrogate
  by its UTF-16 code unit).
- **Cut and bounds**: the first 120 characters count, a character being a base scalar plus up to 64 combining marks; at most 300
  mark weight characters are included overall. The cut never splits a surrogate pair, a combining sequence or a number run in a
  way that misorders texts that differ before the cut: composed/decomposed forms cut alike, number runs keep their full
  significant length, and a number whose leading zeros reach the cut keeps its first significant digit (so after 119 characters
  `"0"` comes before `"007"`). The largest single-character contribution is still U+2057 (four collation elements: 8 primary
  bytes + 4 secondary + 4 tertiary = 16 bytes). A ligature expands to at most three letters of 3 bytes each = 9 bytes, below
  16. A one-digit number run is 14 bytes (including its five-byte leading-zero tail, whose total only replaces bytes moved out
  of the letters part). With 120 characters, two `!` separators and the 300 mark bytes: 120 × 16 + 2 + 300 = **2 222 ASCII
  bytes**; with a 36-byte id that is 2 258, below Postgres' 2 704-byte index row limit.

The generated table is `src/Aronia.Core/Sorting/SortTable.g.cs` (about 33 KB of data, 101 KB source) from pinned Unicode 16.0.0
`UnicodeData.txt` and `allkeys.txt` (DUCET) via `scripts/sorting/generate.mjs`. The committed extract is
`scripts/sorting/unicode-16.0.0.txt`; `node scripts/sorting/generate.mjs --check` verifies the table without the network and a
core test runs it. The Unicode data is under Unicode License V3 (`src/Aronia.Core/Sorting/UNICODE-LICENSE.txt`, repeated in
the table and packed as `Sorting/UNICODE-LICENSE.txt` in the Aronia.Core NuGet package).

## Known differences from ICU

- **Numbers** sort by value; ICU's default collation compares digits as characters.
- **`aa` in nb, nn and da** contracts for all case combinations; ICU leaves mixed-case `aA` uncontracted.
- **þ** is placed after `t` in nb, nn, da and sv (after `z` in fi and the general order); ICU treats it as `th` in nb, da
  and sv.
- **Rarer letters** that differ from ICU: `ő` is with ø/ö in ICU's nb, da and sv; `œ` in nb and sv; `ű` is with y in ICU's nb,
  da and sv; `ę` in nb and sv; `ô` in sv.
- **Presentation ligatures** U+FB00 to U+FB06 have the exact key of their plain letters here; ICU ranks them after the plain
  letters as variants.
- **Ignorables** are transparent in a digit run here; ICU also ignores them there, and the `a<ZWSP>a` contraction break above
  matches ICU for that pair.

## Where it is stored (parts 2 and 3 built)

A nullable `sort_keys jsonb` column (JSON text on SQLite, before `head` and `doc`) on `published_documents`,
`draft_documents` and `overlay_documents`: `{ "sys.title": "…", "field": "…" }`, the title's key and one key per
`[Sortable]` text field of the entry type (the one rule `FieldSchema.SortsByKey`: kind text and `[Sortable]`), from each
document's own value and locale. A retired sortable text field still has a key until it is pruned. It stays out of `doc`,
so ETags and API answers don't change. Numbers, dates, enums, slugs and references sort as today in their value indexes.

- Publishing, schema actions, drafts and stored version overlays build documents in C# and add the keys to the row. Preview
  stacks carry the column; overlays built per request carry the keys with their documents. Tombstones leave it null.
- `entry_find_keys` gets `title_key`/`default_title_key` holding the title's key (null without a title), `COLLATE "C"` on Postgres and
  `BINARY` on SQLite; Postgres' `refresh_entry_find_keys` copies them from the document row, and SQLite's key refresh makes them
  in C# from the titles one statement reads. A changeset's entries with no draft document have their title worked out in SQL:
  those titles are read first in one statement and their keys made in C# before the page's statement.
- `published_documents_title` indexes `(site_id, type, locale, (nullif(sort_keys ->> 'sys.title', '!!') COLLATE "C"), entry_id)`
  on Postgres (SQLite's JSON path and `BINARY`), serving title-sorted listings in both directions. Each `[Sortable]` text field
  has `aronia_s_{type}_{field}` on `(site_id, locale, (nullif(sort_keys ->> 'field', '!!') COLLATE "C"), entry_id)` partial on
  the type (SQLite: its JSON path, `BINARY`, and `entry_id, visibility` as its value indexes have); names longer than
  Postgres' 63 bytes are cut and hashed. A field also `[Filterable]` keeps its value index `aronia_f_{type}_{field}`; a field
  only `[Sortable]` has no value index, which also lets a value longer than a value index holds publish (#594).
- The startup marker `system_keys.sort.keys` is `v{SortKeys.Version}:sys.title|type:field,…;…|blankTitle=none`, naming every type's sortable
  text fields and the title rule (#669). `SortKeysStartup` runs after the schema plan and compares the marker with the applied model's. When it differs,
  one host at a time (Postgres advisory lock; SQLite's single writer) recomputes every row of the three tables in batches of
  1 000 (reading just the title and sortable fields, under the keys they may be stored under) and refreshes `entry_find_keys`
  in batches of 1 000, all with no command timeout and in one transaction with the marker. An interrupted transaction leaves
  the old marker and keys; a site-only host waits for the applied model's marker before it is ready. An ordinary deploy
  whose marker is current rebuilds nothing.
- Schema plans that add, remove or rename `[Sortable]` on a text field, add or prune one, or move it under `[RenamedFrom]`
  add a `refreshSortKeys` action for the type (batched, bounded memory, under the publish lock and entry locks) and the index
  actions; a plan applied when the keys were current records the marker for its model, and when they weren't (a database from
  before fields had keys) leaves it for the startup rebuild. A refresh (and each type's part of the startup rebuild) extracts
  only that type's sortable fields' keys, in calls small enough for each database's function argument limit; the apply order
  fills the keys before creating a key index over them. A rename also projects documents again under the new key for
  `where` and for reading. Part 4 points EF Core's direct `OrderBy`/`ThenBy` at the key column; other shapes keep the
  database's order.

## What a reader sees

- **Fallback and shared entries**: each document sorts by its own locale's rules, for its title and every `[Sortable]` text
  field. Types without variants have a document per locale, so they follow the locale read.
- **The admin's list**: with a locale chosen, that locale's order for types with variants; types without variants keep their
  entry's default-locale order, as their stored row does; without one, each entry sorts by the language its title is
  shown in. `entries.find` sorts titles only, not content fields.
- **Empty values**: missing, null and empty text come last ascending and first descending for titles and `[Sortable]` text
  fields (the key `"!!"` becomes null in the sort expression); in `entries.find`, untitled entries stay last both ways.
- **Filters don't change**: `=` stays exact and `where title >= "O"` still compares `jsonb` as the database does; a range filter
  and a sort can disagree about "Å".
- **Other surfaces**: the admin's type lists and keyed menus use `entries.find`'s title order; the statistics page list's title
  tie-break reads the same `entry_find_keys` keys. The media library stays newest-edit first, references keep their reference
  order, the palette uses search rank, and the tree's siblings keep their stored place keys.

## Cursors, upgrade and rebuild

The cursor carries the key instead of the value, for `title` and every `[Sortable]` text field. The Query API adds the key
version to the cursor's fingerprint when a sort uses keys, so old cursors answer `badCursor`; its key sort values must be keys
the key function makes (`SortKeys.IsKey`). `entries.find` renames its sort tag in the cursor to `title{SortKeys.Version}`, so
old ones answer `badInput`; redirects validate their title keys too.

A migration on each provider adds the column (Postgres needs no table rewrite; SQLite remakes its tables as the heads upgrade
did, keeping `doc` last). At startup the step compares the stored marker (key version and every type's sortable text fields)
with the applied model's; when they differ it recomputes keys in batches in one transaction and refreshes `entry_find_keys`. There is no fallback
for old keys or old cursors: they are rebuilt at startup, and old cursors fail.

An older build publishing or saving drafts on this database writes rows without keys or leaves the old key on rows it updates while the
marker stays current: before the newer build starts, delete the `sort.keys` row from `system_keys` so startup rebuilds them.

The same goes for a deploy that adds `[Sortable]` to a field while older hosts go on writing: a host keys by the applied model too, but
learns of it up to ten seconds late. An entry it writes before that sorts as one without a value until it is written again or the keys are
rebuilt.

## Tests

- Part 1 (`tests/Aronia.Core.Tests/SortingTests.cs`, `SortingFixtureTests.cs`, `tests/Aronia.PropertyTests/SortingProperties.cs`,
  `tests/Aronia.IntegrationTests/SortingDatabaseTests.cs`): fixture lists for nb, nn, da, sv, fi, de, en and the general order;
  CsCheck properties for total order across languages, same key twice, numbers by value, prefixes first, ordinal vs UTF-8 order;
  ICU comparison per language with only numbers and mixed-case `aA` named, skipped where ICU is absent; fixtures inserted as keys
  into both databases with `COLLATE "C"`/`BINARY`; fixtures once in a child process in invariant globalization mode; a
  time/allocation bound on worst inputs; the table-current check; a fixture-key SHA-256 digest beside the version; and the
  packed package carrying `UNICODE-LICENSE.txt`.
- Part 2 (`tests/Aronia.IntegrationTests/SortingTitlesTests.cs`): the word fixtures through a published listing, a preview stack
  and `entries.find` (ascending and descending, with and without a locale, and a changeset's view, whose unprojected
  titles take one statement whether the changeset has 1 or 20 of them); paging in both directions
  returns every row once with mixed languages, ties, long titles and untitled entries; emptied, invisible and null draft
  titles (including a type without `[Title]`) stay the draft's title source, sort last and don't match the old published
  title with `q`, in shared drafts and changesets; a chosen locale keeps types without variants on their default-locale
  key; an unprojected nb variant uses the nb key; every document writer keys å, aa and ä in en and nb with the document's
  own locale; cursor tags and key validation; the startup rebuild from a database without keys, an interrupted rebuild, one
  host rebuilding with a site-only host waiting, and the find keys refreshed in batches of 1 000 on both storages (also
  after a site's default locale changes on SQLite); and `EXPLAIN` plans using `published_documents_title` and
  `entry_find_keys_title` on Postgres and SQLite's planning test. `Invariants.CheckSortKeysAsync` checks every stored key
  against its document's title and locale in all three tables, from the note, route, tree and query programs (the query
  programs make a version overlay for it), and `Invariants.FindKeysSql`/`SqliteChecks.FindKeys` check `entry_find_keys`
  against them after every property step.
- Part 3 (`tests/Aronia.IntegrationTests/SortingFieldsTests.cs`, `tests/Aronia.Core.Tests/SortingFieldsCoreTests.cs`): the
  word fixture lists through a `[Sortable]` text field in several locales (published, preview stack, paging in both directions);
  missing, null, empty, very long and equal texts paged one and three at a time, every row once; every writer (publish, draft,
  changeset, stack) keying fields in the document's locale for localized and invariant fields, and a hidden field sorted by key
  for members only; a sortable-only field publishing a 20 000-character value (#594) with only its key index; index plans on
  both storages, statistics on SQLite, and repair of a pre-part-3 value index into a key index; schema plans adding, removing,
  renaming and pruning sortable fields (and a text kind change refused as unsupported without actions), with keys and indexes filled,
  dropped and moved, index steps' descriptions and flags, and the marker recorded; startup rebuild of missing field keys, an ordinary
  restart rebuilding nothing, and the rebuild refreshing 1 001 documents in two batches; refreshes and the startup rebuild with
  more than 50 and more than 500 sortable fields and only the refreshed type's keys extracted; an older host writing the applied
  model's keys for fields only it sorts by; cursor key version and bad keys; listing round trips not growing with entries; a
  20 000-document preview stack sorted listing paging in both directions; and the property suite's key invariant over every
  sortable text field in the note, route, tree and query programs (with sortable text reads in `QueryProperties` and
  `GraphQLProperties`).
- Part 4 (`tests/Aronia.IntegrationTests/EntityFramework/EntityFrameworkBridgeTests.cs`, `scripts/e2e-efcore/`): the
  bridge's direct `OrderBy`/`ThenBy` (and descending forms) on a `[Sortable]` text field read `sort_keys` with
  `COLLATE "C"` and use the key index; the word fixtures in nb, sv and en match the Query API's listing for the same
  reader, nulls both ways, paging, a renamed field's earlier key, joins, two `Published<T>`, `DISTINCT ON`, a subquery
  and a compiled query; other shapes stay on the value (database collation), and no sort key column is public; and the
  e2e app has a sorted endpoint checked on the running and compiled models.
