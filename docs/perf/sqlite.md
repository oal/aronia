# SQLite storage: numbers

What [SQLite storage](../spec/02-architecture.md#sqlite-storage) takes, how fast it answers, and what it was put through. Measured in December 2026 on the
machine of [v1.md](v1.md) (Ryzen 9 9950X, 32 threads, a fast NVMe disk), with the sample site. A small machine itself wasn't tested: a container with
little memory has this machine's fast cores and disk.

## How to rerun

```sh
scripts/stress/sqlite.sh                                                # every case, about 15 minutes
scripts/stress/sqlite.sh kill power                                     # some of them
SQLITE_MEMORY=384m SQLITE_CPUS=2 scripts/stress/sqlite.sh small         # another size of machine
SQLITE_DURATION=30m SQLITE_RATE=50 scripts/stress/sqlite.sh load        # a soak
```

It runs the sample host in Production (Release) on a file of its own, and writes `summary.md` and `results.json` to `artifacts/stress/sqlite/<time>/`. The script's header
lists the cases and settings.

## Under load

10 000 pages made and published through the Authoring API (63 s), then 200 reads a second for 3 minutes, while editors save drafts and publish, a changeset of 200 pages is
published every 20 s, an image is uploaded and rendered, the admin reads, and a backup is made. No request failed.

| | p50 | p95 | p99 |
|---|---|---|---|
| Query API reads | 0.7 ms | 3.5 ms | 6.2 ms |

| p50 of | |
|---|---|
| Saving a draft | 7 ms |
| Publishing a page | 11 ms |
| Publishing 200 pages | 194 ms |
| A list in the admin | 15 ms |

The host's memory was 291 MB before and 311 MB after (no .NET setting), 347 MB at most. The log stayed under 8 MB; the database was 186 MB. This is a short run: no soak
of hours has been done.

## In little memory

The same work at 30 reads a second in a container without swap, on 10 000 pages, with images of 12 megapixels uploaded and rendered. "Needed" is the most memory seen
that the kernel can't take back; page cache fills the rest of the container in every run.

| Container, one core | .NET settings | Needed at most | Reads p50 / p95 / p99 | |
|---|---|---|---|---|
| 384 MB | none | 218 MB | 1.7 / 40 / 286 ms | Nothing failed |
| 256 MB | none | 218 MB | 2.2 / 75 / 230 ms | Nothing failed |
| 256 MB | `gcServer=0`, `GCConserveMemory=9` | 217 MB | 1.3 / 31 / 72 ms | Nothing failed |
| 256 MB | the same and `TieredPGO=0` | 188 MB | 1.4 / 154 / 446 ms | Nothing failed |
| 192 MB | each of the three | | | Killed for memory, after the pages were made |
| 160 MB, 128 MB | none | | | Killed for memory |

One run of 60 s each, so small differences in the times mean nothing. Two runs of 3 minutes in 256 MB also went through without a failure. A publish of 200 pages takes about 0.75 s
there. With a hard limit of 100 MB on .NET's heap the host was still killed in 192 MB: what is needed is mostly not the heap, but .NET's compiled code, SQLite's pages and the images being
rendered. A container with one core gets .NET's workstation collector by itself.

The floor depends on the content and the images: 128 MB was enough for the seeded sample site (a dozen pages) under a burst of reads, and not for this.

## Beside Postgres

The sample site, seeded, then 6 000 reads over 16 connections. Memory is the host's resident set, and for Postgres its container's. Without a container's limit.

| After the burst | Host | Postgres | Total | Reads |
|---|---|---|---|---|
| SQLite, `GCConserveMemory=9` | 211 MB | – | 211 MB | 7 100/s |
| SQLite, no setting | 279 MB | – | 279 MB | 8 600/s |
| Postgres cut down (16 MB of buffers, 11 connections), `GCConserveMemory=9` | 205 MB | 133 MB | 338 MB | 3 200/s |
| Postgres and host, no settings | 252 MB | 245 MB | 497 MB | 4 000/s |

So SQLite removes Postgres's share and nothing else. The host itself takes 170 to 200 MB before any load, as native AOT too.

## Killed, copied, cut off

After each kill, copy or cut the harness checks the file (`integrity_check`, foreign keys), the full-text indexes against the text, that every publish the host had confirmed is
there, that every changeset is published whole or not at all, that every file a row names is stored, and that every backup opens and is sound.

| Case | Did | Result |
|---|---|---|
| `kill` | 25 times `SIGKILL` at a random moment, with uploads and a backup under way at each. 661 publishes confirmed | Nothing lost, nothing half done. The host answers again after 0.7 s |
| `copy` | 40 copies of the database and its log, taken with the host stopped for 5 ms, as a file-system snapshot would. 637 publishes | Every copy opens, and is sound and complete |
| `power` | The host's writes and syncs recorded, and the files rebuilt as a power cut at 300 random moments could have left them: what was synced, and any part of what wasn't. 553 publishes | Nothing lost |

With `Durability=Normal` the `power` case loses confirmed publishes, as it should, from a file that is still sound. So the checks do notice a loss. (Only 28 of the 300 moments had writes
that weren't synced yet, since `Full` syncs at every commit.)

**Not shown:** a real power cut, a disk that says it has synced and hasn't, SD cards, network file systems, a small computer's slow disk and cores.

## Commits and backups

One commit, p50: 0.64 ms with `Full`, 0.02 ms with `Normal`.

A backup of 40 000 pages (441 MB) while another connection writes all the time:

| | Takes | Writes meanwhile, p50 / p95 / max |
|---|---|---|
| `VACUUM INTO` (what `storage.backup` does) | 0.40 s, the check 0.2 s more | 2.5 / 6.1 / 25 ms (without a backup: 2.6 / 3.2 / 78) |
| The online backup in one step | 0.25 s | 0.7 / 1.4 / 24 ms |
| The online backup, 2 000 pages a step | not done after 28 s | it starts over at each write |

## Listings

A page of 50 through the Query API, 40 000 pages, p50 in ms:

| Listing | Published site | A preview stack of two changesets |
|---|---|---|
| By date | 1.1 | 2.5 |
| `parent`, the root's children | 0.7 | 1.9 |
| `ancestor`, the root | 1.2 | 3.0 |
| `ancestor`, a section of 4 000 | 2.8 | 5.3 |
| Sorted by a field | 1.8 | 3.1 |
| `ancestor`, a section, sorted by a field | 3.8 | 8.4 |
| Sorted by title (no index, on Postgres neither) | 114 | 106 |

Offsets over 40 000 pages with documents of about 8 KB, p50 in ms on a shared machine (`Offset_benchmark` in `ListingTests`, `ARONIA_PERF=1`):

| Offset | One type | Fallback chain | Several types |
|---|---|---|---|
| 0 | 2.4 | 2.9 | 2.6 |
| 1 000 | 7.3 | 29.8 | 17.0 |
| 10 000 | 41.3 | 286.0 | 204.8 |

Sorted by title at offset 10 000: 181.6 ms. The one-type, one-locale, site-scoped listing reads one statement; the other two
merge their ranges and read the offset in each.

## Text filters

`TextFilterBenchmark` (`ARONIA_PERF=1 ARONIA_TEST_STORAGE=sqlite`, Release, median of 5 runs, milliseconds) reads
5 000, 20 000 and 100 000 landing pages of about 8 KB (150-character summary); both filters scan the type with no
index. The last column is the old exact `startsWith` statement; the folded one and `containsText` fold in process.

| Entries | containsText none | rare | common | common + count | rare, title | rare, title + count | startsWith rare | startsWith common | old startsWith |
|---|---|---|---|---|---|---|---|---|---|
| 5,000 | 50 | 64 | 4 | 85 | 69 | 127 | 57 | 3 | 28 |
| 20,000 | 237 | 241 | 2 | 159 | 144 | 260 | 134 | 1 | 86 |
| 100,000 | 678 | 639 | 1 | 912 | 1 087 | 2 074 | 638 | 1 | 399 |

## Search

40 000 pages of 200 words, p50 in ms, with excerpts (`ARONIA_PERF=1` on `SearchTests.Search_benchmark`):

| Query | The Query API's search | `entries.search` |
|---|---|---|
| A word one page has | 0.1 | 0.1 |
| A word one page in 100 has | 9 | 9 |
| A word every page has | 22 | 25 |
| Two words every page has | 23 | 30 |
| A phrase eight pages have | 1.0 | 1.6 |

Building the search documents of those pages takes 9 s, 50 entries at a time, so editors get their turn in between.
