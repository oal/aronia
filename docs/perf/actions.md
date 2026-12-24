# What everyday work takes

How long common actions take on a small machine, and what they use: the host's CPU, what it allocates, its SQL and its memory. The harness is
`scripts/perf/perf.sh`; its header lists the options. The runs kept over time are in [trend.md](trend.md). Load, crashes and very large
content are other harnesses' work ([sqlite.md](sqlite.md), [v1-readiness.md](v1-readiness.md)).

## How to run it

```sh
scripts/perf/perf.sh run small --rounds 1                     # a quick look while working on something
scripts/perf/perf.sh run tiny small vps --save "What changed" # before and after a change that matters; commit what it writes
scripts/perf/perf.sh compare <before.json> <after.json>       # the two side by side
scripts/perf/perf.sh run vps --project ../my-site             # a real site, with its own packages and seed
```

It needs podman (or docker), Node and Linux. Each round starts with an empty database. The site, the admin and the CMS are one process, the
sample's Razor host in Production.

| Profile | Storage | Machine | |
|---|---|---|---|
| `tiny` | SQLite | 1 core, 256 MB | The goal. It is reported, and may fail |
| `small` | SQLite | 1 core, 384 MB | Must work |
| `vps` | Postgres, 16 connections | 2 cores, 1 GB for both (Postgres 448 MB, the host 576 MB) | Must work |
| `desktop` | Postgres | No limits | To compare with |

`-slow` after a name gives it 40 % of its CPU. That is a stand-in for an old or shared processor, not a measurement of one: caches and the
disk stay this machine's.

The site is made up and the same every time: about 100 plan steps with 60 articles (a tenth of them 60 000 characters), 13 pages, a menu of 48
links, some Norwegian, and two photographs. Before the searches that show snippets it adds 40 manuals of 10 000 to 100 000 characters, with
headings and code full of markup (`<div class="…">`, `List<…>`), as a documentation site has. `--size large` adds 5 000 pages. An article's
text is searched (`[Searchable]`) since the searches were added, so the seeds and searches of runs before that indexed less: compare them
with those only roughly.

## What is measured

| Action | What it is |
|---|---|
| `seed, first` | `aronia seed` on an empty, newly started host. The CLI's own start (about 0.2 s) is in every `seed` and `export` |
| `seed, nothing changed` | The same seed again |
| `seed, nothing changed, dry run` | What the CLI does before it asks "Go ahead?". A person at a terminal waits for both |
| `seed, one change` | One heading differs |
| `export` | `aronia export --site main` |
| `admin: a list`, `the tree`, `search` | The admin's reads, a request each |
| `editor: open` | The entry and its edit lease |
| `editor: autosave` | One field changed in the shared draft |
| `editor: publish` | One page |
| `publish 50 pages` | A changeset of edits |
| `site: a page`, `the front page` | The whole HTML, rendered, with nothing cached |
| `api: resolve a page`, `api: search` | The Query API, as a headless front end asks it |
| `api: search as you type` | The Query API's search as a site's search box asks it (`prefix=true`, `limit=8`): a word or two, the last one half typed, each with more hits than it shows |
| `api: search with snippets` | The same with `snippet=true` (`Search<T>(q).AsYouType().WithSnippets().Take(8)` in Razor): each hit's excerpt, its matches and the heading it is under, from the long texts |
| `api: search with snippets, titles only` | The same with `select=sys` (`Select` on a typed search): what a result list shows, without the hits' documents |
| `api: search with snippets, whole words` | With `snippet=true` and without `prefix=true`: a search sent when the words are typed |
| `site: 1 000 pages, 16 at once` | The time for all of them, so 10 000 ms is 100 pages a second |
| `image: upload`, `first rendering` | A PNG of 12 megapixels, then a preset nobody asked for before |
| `site: a page, cached`, `the front page, cached`, `1 000 pages, 16 at once, cached` | The same pages from the host's [page cache](../spec/07-frontend.md#the-page-cache) (`Aronia:PageCache:Megabytes=32`), on a host started again with it on. Every answer must say `X-Aronia-Cache: hit`. Every other action is with the cache off, as it is until a site turns it on |
| `start` | From the process' start to `/health/ready`, on a database that has the content |

- **Host CPU, allocated, statements, Postgres ms:** per action. Work that follows in the background (search documents) is mostly left out.
- **Compiled and compiled ms:** methods the JIT compiled and the time it spent compiling them during the action (`System.Runtime.JitInfo`), and
  **connections**: connections the host opened during it (Postgres' client backends). They are in the result JSON, not in the tables.
- **Allocated** is what .NET handed out, not what it holds. It costs CPU and drives how far the memory grows.
- **Host at most:** memory the kernel can't take back (heaps, compiled code), looked at every 50 ms. Files in the page cache aren't in it, so
  it is lower than the process' resident set.
- **Cached pages at once** say at least how fast the host is: the harness that asks shares its processor, and takes much of it when an answer costs
  the host this little.
- **Doing nothing** is after background work has settled. "Live objects" is the .NET heap after a full collection: the rest is code, native
  memory and heap .NET keeps for later.

**What to trust.** Allocations and statements are within 5 % from run to run, so they are what to compare. Times and CPU can differ by half between
runs of the same code (the host is one core that also compiles and collects), and say nothing across machines: run both sides twice before believing one. With more cores than one, allocations come from a
round of their own: .NET's counter loses some when it changes its number of heaps.

An action with a step before each call (`publish 50 pages`, `editor: publish`, `image: first rendering`) waits for what that step started in the
background before it measures. The baseline below came before that, and counted some of the step's work in those three: compare them with
runs from after it only roughly.

## Releases

Every release is measured on the same small machine, a VM with 2 cores of an Intel i5-6500T (2015) and 2 GB of memory, in the profiles `small` and
`vps`, before it is published: [releases.md](releases.md). `scripts/perf/release.sh` does it, with today's harness whatever the release's age.
What a release didn't have is left out: SQLite came in preview.9 and the Razor front end in preview.4 (before it the host is the CMS alone, so
it has no pages of a site to measure, and its memory is of less work).

Each release runs its own sample site, so a change to the sample moves the numbers as well. Search in the admin went from 17 to 57 ms in preview.11 because
the sample's articles became searchable by their text there; preview.11 without that change takes 18 ms. Look at `git diff <old> <new> -- samples` before
calling a step in the table a slowdown.

preview.16 was measured three times, hours apart. In `vps` no action's time or CPU was more than 6 % off, and memory not more than 8 %; in `small` the same held for
most, but a list in the admin took 31 ms once and 50 ms once, with the same allocations. What the script calls worse than the release before is
set by that (`worse` in `report.mjs`), and how to read it is in [the skill](../../.claude/skills/benchy/SKILL.md).

## The baseline

2026-12-17, commit `0363b709`, on a Ryzen 9 9950X: a processor far faster than a small server's, so the times are a floor. p50 of three rounds.

| | `tiny` | `small` | `small-slow` | `vps` |
|---|---|---|---|---|
| First seed | 2.4 s | 2.3 s | 5.8 s | 3.5 s |
| Seed, nothing changed | 1.0 s | 1.0 s | 2.2 s | 0.9 s |
| Autosave | 15 ms | 21 ms | 48 ms | 20 ms |
| Publish 50 pages | 0.34 s | 0.37 s | 0.80 s | 0.41 s |
| A page of the site | 11 ms | 17 ms | 18 ms | 26 ms |
| The host, started and empty | 58 MB | 57 MB | 57 MB | 71 MB |
| The host at most | 244 MB | 274 MB | 313 MB | 368 MB |

- **`tiny` isn't there yet.** The host was killed for memory in two of three rounds, each time while 16 readers asked for pages at once.
  Seeding, editing and publishing went through in every round, and images in the one that got that far. `small` finished these three rounds, but an earlier run with the same code
  was killed in one of its three.
- **Work allocates far more than its content.** A seed that changes nothing allocates 510 MB, a page of the site 12 MB, an autosave 8 to 10 MB. Live
  objects after all the work are 11 to 23 MB.
- **What a page links to decides the cost.** With `--size large` the pages worked on are short and link to nothing: resolving one allocates 0.09 MB
  instead of 2.8, an autosave 0.4 MB instead of 10. Loading the entries something refers to (`GetReferencedAsync`) read their whole documents, for a
  title and an address; since #183 it reads what a stub shows unless the entry's fields are returned (below). (So the two sizes' page and editing numbers aren't comparable with each other.)
- **An empty host is small.** It needs under 60 MB on SQLite, and up to 1 % of a core.
- **Postgres' memory follows its connections.** It reached 288 MB with 16. With 65, the default before #184 (now 12 on 2 cores, with idle connections closed after a minute), 16 readers at once had it killed for memory at 384 MB.

## Since the baseline

**Referenced entries as stubs show them (#183).** Storage cuts a referenced entry's document to its title, address and (an asset's) file and alternative
text, unless its fields are returned (a shared component's, a reference the selection expands), and a plan's steps no longer build a view of each
entry. Measured against the same base (`8f7c29f9`, main with the harness), allocations:

| | `tiny` | `small` | `vps` |
|---|---|---|---|
| Seed, nothing changed | 513 → 320 MB | 512 → 320 MB | 512 → 324 MB |
| Autosave | 10.1 → 8.1 MB | 10.2 → 8.2 MB | 7.7 → 5.6 MB |
| A page of the site | 12.4 → 3.5 MB | 12.3 → 3.6 MB | 12.4 → 3.2 MB |
| 1 000 pages, 16 at once | 12.4 → 3.4 GB | 12.2 → 3.5 GB | 12.4 → 3.2 GB |
| The host at most | 242 → 204 MB | 322 → 201 MB | 368 → 284 MB |

`tiny` finished all three rounds. The seed that changes nothing still costs 320 MB and 1 350 statements: plans read and compare entry by entry.


**The samples' host uses one collector heap that gives memory back.** `ServerGarbageCollection` false and `System.GC.ConserveMemory` 9 in
`Example.Cms`, `Example.Razor` and the template's host ([02](../spec/02-architecture.md#on-a-small-machine)). Measured with the settings in the
environment on the same build (one round each):

| | `vps` | `desktop` |
|---|---|---|
| The host after the work | 292 → 187 MB | 375 → 263 MB |
| The host at most | 311 → 212 MB | 374 → 276 MB |
| 1 000 pages, 16 at once | 6.6 → 7.7 s | 1.3 → 2.5 s |
| A page of the site, p50 | 12.8 → 11.4 ms | 10.8 → 10.3 ms |

Results before this compare with later ones in memory only with that in mind.

**Search snippets.** The snippet statement on Postgres looks the parser's tag type up once instead of once per token and runs without JIT,
section placing reads the hit's document with `JsonDocument` and stops at the text snippets are excerpted from, shaping takes stored values
instead of copying them, and a tree reads only the fields it returns. `vps`, `--only search`, two runs each side (`26cebe33` → `e060e752`):

| `api: search with snippets` | Before | After |
|---|---|---|
| p50 | 535 / 569 ms | 99 / 118 ms |
| Postgres | 449 / 551 ms | 67 / 84 ms |
| Allocated | 27.2 MB | 13.4 MB |
| Statements | 13.6 / 14.8 | 8.3 |

The other searches allocate and query the same; their times moved within the noise of a busy machine.

**Titles, URLs and dates from a document's head, LZ4 (#354).** What isn't a field is read from a small generated column instead of the whole document
([05](../spec/05-storage.md#document-heads), with what it does by document size). `651945c1` → `cecb775a`. The host allocates the same and sends the same statements (within
noise), as the work saved is in the database. Its time in the statements, `vps`, average per action:

| Time in Postgres | Before | After |
|---|---|---|
| A page of the site | 6.6 ms | 1.7 ms |
| The front page | 8.3 ms | 2.6 ms |
| 1 000 pages, 16 at once | 22.0 s | 4.6 s |
| Resolve a page | 1.4 ms | 0.7 ms |
| Export | 145 ms | 46 ms |
| Seed, one change | 38 ms | 23 ms |
| Search | 11.0 ms | 6.0 ms |
| Search with snippets | 50 ms | 66 ms |

The machine wasn't quiet, so the large differences count and the small ones don't. Snippets are made from whole documents, which the head doesn't change; whether that row
is more than noise isn't measured. On `small` (SQLite) nothing moved beyond the noise of six runs: the sample's documents are short. The saved `small` "before" ran on another
disk than its "after", so don't compare their times for what writes (autosave, publishing).

**Independent reads together (#354).** A page's document goes with its canonical routes and mount, and its breadcrumbs and URLs with what it
references, each as one batch on one connection; a listing without a count takes no transaction. `vps`, two pairs of runs in turn (`b3efe5af` →
`91106c63`):

| | First pair | Second pair |
|---|---|---|
| `api: resolve a page`, statements | 46.5 → 22.6 | 46.7 → 22.4 |
| `site: the front page`, statements | 115 → 76.5 | 115 → 75.2 |
| `api: search`, statements | 26.2 → 14.0 | 26.0 → 14.0 |
| 1 000 pages, 16 at once, statements | 79 305 → 59 913 | 78 872 → 60 299 |
| 1 000 pages, 16 at once | 13.2 → 12.1 s | 15.6 → 10.3 s |

The reads are the same (Postgres spends 1.7 ms on a resolve before and after): fewer times a connection is taken means fewer statements that reset
one, begin and commit. The machine was busy, and actions that didn't change moved as much as the
times here. So the two versions were also asked in turn, in 60 short bursts of 32 readers, with a second copy of the old one as a control: with 1 ms
to the database the new one was faster in 58 of them (a median of 2.2 → 1.9 and 1.9 → 1.7 ms a request), with the database beside it in 41 (1.65 → 1.50
and 1.43 → 1.33 ms). One reader at a time, 1 ms away: the front page 20.2 → 13.8 ms, an article 17.6 → 13.7 ms, a resolve 13.3 → 9.2 ms. SQLite has no
round trips to save, and stayed the same.

**The text of a search's snippets is kept with the index.** It was built from the whole stored document for every hit; it is now a column of the
search document ([10](../spec/10-platform.md#search)), and a typed search can `Select`. On 8 of the longest texts, Postgres alone spent 17 ms on
building the text, 15 ms on finding the words an unfinished word begins, 15 ms on what the parser reads as tags and 9 ms on the excerpt itself: the
first three now come from the index. `--only search`, three rounds each, one after the other (`abb47f80` → `5ef5159d`):

| `vps` | p50 | Postgres | Allocated |
|---|---|---|---|
| `api: search with snippets` | 54.3 → 29.0 ms | 40.1 → 16.6 ms | 13.4 → 8.31 MB |
| `api: search with snippets, titles only` | 57.6 → 19.0 ms | 50.0 → 14.6 ms | 8.25 → 1.36 MB |
| `admin: search` | 31.3 → 30.5 ms | 24.0 → 22.3 ms | 2.54 MB |

On Postgres a search with snippets now costs about what one without them does. On `small` the machine's noise was larger than the change in that
run, so it was run again in turns, two runs of two rounds each side:

| `small` | p50 | Allocated |
|---|---|---|
| `api: search with snippets` | 101 / 91 → 88 / 54 ms | 43.2 → 24.7 MB |
| `api: search with snippets, titles only` | 69 / 83 → 51 / 43 ms | 38.0 → 17.6 MB |
| `admin: search` | 38 / 33 → 21 / 22 ms | 12.7 → 5.14 MB |
| `api: search`, which this doesn't touch | 41 / 40 → 35 / 30 ms | 10.7 MB |

The words to mark for an unfinished word come from the kept text's own words since `89572772` (they came from the whole document's, which lost some
matches). Measured again after that, on `vps`, with a search for whole words too (`d580403c` → `89572772`):

| `vps` | p50 | Postgres | Allocated |
|---|---|---|---|
| `api: search with snippets` | 83.5 → 32.1 ms | 57.2 → 16.3 ms | 13.4 → 8.31 MB |
| `api: search with snippets, titles only` | 79.1 → 20.0 ms | 68.6 → 13.8 ms | 8.26 → 1.36 MB |
| `api: search with snippets, whole words` | 63.9 → 28.1 ms | 41.5 → 15.6 ms | 13.6 → 8.55 MB |
| `api: search`, which this doesn't touch | 34.3 → 25.5 ms | 8.81 → 6.92 ms | 8.91 MB |

The machine was busier in the first run, as the last row shows: about a quarter of the times' difference is that.

Main (`1ca7400f`) allocates what `abb47f80` does; it was measured earlier, on a busier machine (87.6 and 111 ms with snippets on `vps`, where the
other API searches also took 43 and 64 % longer), so its times don't compare.
The texts are 1.4 MB for the 142 documents of the small site (5.8 MB of JSON), about 6 % of its SQLite file; Postgres keeps them compressed, in 0.6 MB
against the documents' 2.0 MB.

**Kept plans (#354).** The Query API's lookups by key are prepared, and Postgres plans them once per connection instead of for every read
([02](../spec/02-architecture.md#kept-plans)). `vps`, three rounds (`ec4a44c5` → `4353255c`, both with
the document heads above), run twice in opposite order:

| | Before | After | The other pair |
|---|---|---|---|
| A page of the site, p50 | 11.8 ms | 7.0 ms | 13.8 → 9.3 ms |
| The front page, p50 | 13.1 ms | 7.0 ms | 16.1 → 12.1 ms |
| Resolve a page, p50 | 6.2 ms | 2.2 ms | 6.9 → 3.7 ms |
| 1 000 pages, 16 at once | 7.1 s | 4.6 s | 8.8 → 5.9 s |
| Search, p50 | 19.6 ms | 15.3 ms | 19.1 → 27.6 ms |

The machine was busy, so search moved both ways and no difference can be told there. The first page after a start takes 104 statements instead of 35, since its
connections prepare theirs then, in about the same time.

The statements it adds cost no round trip of their own: one chooses the plan mode, and Npgsql reset a connection that holds prepared statements with
seven small statements instead of one `DISCARD ALL` (until the reads' connections were no longer reset, below). The harness' "Postgres ms" leaves planning out, so it hardly changes. On
100 000 pages, p50 of `LatencyBenchmark` and the blocks a request's statements read, planning included (`pg_stat_statements`), on an earlier
version that also kept documents by id and lookups for a selection of fields:

| | p50 | Blocks |
|---|---|---|
| Resolve a page | 2.75 → 0.62 ms | 209 → 63 |
| Resolve a page and list ten | 2.37 → 0.71 ms | |
| Newest 20 of a type | 1.46 → 1.37 ms | 124 → 104 |
| Search, a common and a rare word | 6.78 → 6.07 ms | 66 → 46 |
| Preview, resolve a page | 6.39 → 5.64 ms | 344 → 314 |

Listings, searches and previews are still planned each time: with one plan for all values that search read 101 202 blocks.

**Both together (#354).** With kept plans as the starting point, reads that go together still save statements. `vps`, three rounds each, run in the
order before, after, after, before (`81351f0c` → `641371e8`; the later one also has a few fixes from `main` that these actions don't use):

| | First pair | Second pair |
|---|---|---|
| A page of the site, statements | 92.1 → 69.4 | 92.1 → 69.4 |
| The front page, statements | 128 → 101 | 127 → 101 |
| Resolve a page, statements | 52.2 → 29.8 | 52.2 → 29.8 |
| Search, statements | 29.1 → 18.2 | 29.1 → 19.1 |
| 1 000 pages, 16 at once, statements | 92 350 → 69 596 | 92 342 → 69 589 |
| A page of the site, p50 | 6.2 → 6.7 ms | 10.0 → 5.4 ms |
| The front page, p50 | 7.7 → 6.6 ms | 10.3 → 7.0 ms |
| Resolve a page, p50 | 2.3 → 1.5 ms | 2.6 → 2.2 ms |
| 1 000 pages, 16 at once | 6.5 → 4.2 s | 4.7 → 4.9 s |

The statements are steady. The times aren't: the machine was busy, and actions that didn't change (autosave, the admin's search) moved as much, so
these runs alone don't show that a page got faster beside the database.

**Lists read what they show of their entries.** Lists of entries read each one whole, texts included, for a title and an address. Storage now cuts drafts
and versions to the title fields, an asset's file and the reference an address goes by. Allocated per request on the small site, with 60 articles in the changeset
(`5e8fcea2` → `8136f6db`; the sample's Razor host outside a container, one run a side):

| | Postgres | SQLite |
|---|---|---|
| `entries.find`, 50 articles | 10.1 → 1.0 MB | 10.0 → 1.3 MB |
| `entries.search`, 8 hits | 1.2 → 0.3 MB | 3.3 → 2.4 MB |
| Where an entry is used | 4.0 → 0.6 MB | 4.0 → 0.7 MB |
| `sites.tree` | 1.3 → 0.4 MB | 1.3 → 0.4 MB |
| `changesets.compare` | 16.3 → 1.1 MB | 15.9 → 1.4 MB |
| `changesets.get` | 32.0 → 12.3 MB | 31.1 → 12.2 MB |

They send the same statements as before (counted on Postgres).

**A changeset's drafts are read once, and only what they change.** Its content hash reads the changed fields, so storage cuts the drafts to them; planning a
changeset asks for its entry ids instead of its drafts; validating an entry walks its content for required references once instead of twice; and stored JSON
is parsed from Postgres' bytes instead of from a string. Allocated per request on the small site, with 60 articles in the changeset (`5e8fcea2` → `a07513f9`;
the sample's Razor host outside a container, one run a side):

| | Postgres | SQLite |
|---|---|---|
| `changesets.get` | 32.0 → 18.3 MB | 31.1 → 22.2 MB |
| `changesets.diff` | 76.5 → 59.4 MB | 75.3 → 66.3 MB |
| `changesets.validate` | 147 → 88 MB | 146 → 96 MB |
| Publish it, dry run | 287 → 214 MB | 413 → 354 MB |
| Publish it | 404 → 323 MB | 647 → 589 MB |
| `entries.find`, 50 articles | 10.1 → 8.1 MB | 10.0 MB |

Validating sends one statement less; the others send the same (counted on Postgres). Content hashes are the same as before.

**Reads' connections without a reset.** Npgsql reset a connection each time it was given back, sent with the next statement on it. The reads' connections
leave nothing behind to reset ([02](../spec/02-architecture.md#connections-without-a-reset)), so theirs is off. `vps`, three rounds each (`f599abf8`, then this change):

| | Statements |
|---|---|
| A page of the site | 69.5 → 18.1 |
| The front page | 102 → 24.1 |
| Resolve a page | 29.9 → 8.80 |
| Search | 18.2 → 4.00 |
| Search with snippets | 20.2 → 7.30 |
| The first page after a start | 82 → 23 |
| 1 000 pages, 16 at once | 69 618 → 18 091 |

It saves no round trips, and allocations are the same. Times fell too (a page's p50 from 7.4 to 4.2 ms), but the machine was busy and actions that
don't use these connections fell as much, so these runs don't show how much faster a page got.

**Find keys without JIT (#452).** What a transaction's entries are found and sorted by (`refresh_entry_find_keys`, at commit) was estimated at a cost
of 112 000 for 50 pages, so Postgres compiled the statement, 437 functions, before running it: about 60 ms, for 3 to 4 ms of work. The function now runs without JIT. The estimate is just over
`jit_above_cost` there and follows the tables' statistics, so not every run before compiled it. It was the only statement of a publish
over that cost, with 50 pages and with 500.
