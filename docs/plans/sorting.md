# Sorting by the language's alphabet: the contract

For those who build sort keys and the surfaces over them (#497). Why this way is in
[ADR 0040](../adr/0040-sort-keys-for-the-languages-alphabet.md); the glossary is [GLOSSARY.md](../../GLOSSARY.md).
Part 1 (the key function, generated table, fixtures, tests and the ADR) is built; the rest is the plan in the same issue.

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

## Where it is stored (next parts)

A nullable `sort_keys jsonb` column (JSON text on SQLite) on `published_documents`, `draft_documents` and `overlay_documents`:
one key per sortable text field, e.g. `{ "sys.title": "…", "heading": "…" }`. It stays out of `doc`, so ETags and API answers
don't change. Slugs, enums, numbers and dates sort as today.

- Publishing, schema actions, drafts and stored version overlays already build documents in C# and add keys to the row. Preview
  stacks carry the column; overlays built per request send keys with their documents.
- `entry_find_keys` gets `title_key`/`default_title_key`; Postgres' `refresh_entry_find_keys` copies them from the document row.
  A changeset's entries with no draft document have their title worked out in SQL today: read those titles and make keys in C#.
- A sortable text field's index is on `sort_keys ->> 'field'` with `COLLATE "C"`, then the entry id. Adding `[Sortable]` fills the
  keys; a field also `[Filterable]` keeps its value index.
- EF Core's `FieldRewriter` can point a direct `OrderBy`/`ThenBy` on a sortable text field at the key column; `Published<T>`
  selects it. Other shapes, such as `Max()` or sorting after a projection, keep the database's order.

## What a reader sees

- **Fallback and shared entries**: each document sorts by its own locale's rules. Types without variants have a document per
  locale, so they follow the locale read.
- **The admin's list**: with a locale chosen, that locale's order; without one, each entry sorts by the language its title is
  shown in; types without variants have one row there in the default locale.
- **Empty values**: missing, null and empty text come last ascending and first descending; in `entries.find`, untitled entries
  stay last both ways. (Empty text in a published listing sorts first today, so that changes.)
- **Filters don't change**: `=` stays exact and `where title >= "O"` still compares `jsonb` as the database does; a range filter
  and a sort can disagree about "Å".

## Cursors, upgrade and rebuild

The cursor carries the key instead of the title. The Query API adds the key version to the cursor's fingerprint when a sort uses
keys; old cursors then answer `badCursor`. `entries.find` renames its sort tag in the cursor, so old ones answer `badInput`.

A migration on each provider adds the column (Postgres needs no table rewrite; SQLite remakes its tables as the heads upgrade
did, keeping `doc` last). At startup one step compares a stored marker (key version, sortable fields, language rules) with the
code's; when they differ it recomputes keys in batches in one transaction and refreshes `entry_find_keys`. Stop old hosts first.
There is no fallback for old keys or old cursors: they are rebuilt at startup, and old cursors may simply fail.

## Tests

- Part 1 (`tests/Aronia.Core.Tests/SortingTests.cs`, `SortingFixtureTests.cs`, `tests/Aronia.PropertyTests/SortingProperties.cs`,
  `tests/Aronia.IntegrationTests/SortingDatabaseTests.cs`): fixture lists for nb, nn, da, sv, fi, de, en and the general order;
  CsCheck properties for total order across languages, same key twice, numbers by value, prefixes first, ordinal vs UTF-8 order;
  ICU comparison per language with only numbers and mixed-case `aA` named, skipped where ICU is absent; fixtures inserted as keys
  into both databases with `COLLATE "C"`/`BINARY`; fixtures once in a child process in invariant globalization mode; a
  time/allocation bound on worst inputs; the table-current check; a fixture-key SHA-256 digest beside the version; and the
  packed package carrying `UNICODE-LICENSE.txt`.
- Next parts: paging in either direction returns every row once with mixed languages, ties and long texts; every stored key equals
  the key of its document; the changeset view of `entries.find`.
