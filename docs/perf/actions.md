# What everyday work takes

How long common actions take on a small machine, and what they use: the host's CPU, what it allocates, its SQL and its memory. The harness is
`scripts/perf/perf.sh`; its header lists the options. The runs kept over time are in [trend.md](trend.md). Load, crashes and very large
content are other harnesses' work (`scripts/stress`, [sqlite.md](sqlite.md)).

## How to run it

```sh
scripts/perf/perf.sh run small --rounds 1                     # a quick look while working on something
scripts/perf/perf.sh run small vps vps-large                 # what a release is measured with
scripts/perf/perf.sh run tiny small vps --save "What changed" # before and after a change that matters; commit what it writes
scripts/perf/perf.sh compare <before.json> <after.json>       # the two side by side
scripts/perf/perf.sh run vps --project ../my-site             # a real site, with its own packages and seed
```

It needs podman (or docker), Node and Linux. Each round starts with an empty database. The site, the admin and the CMS are one process: the
benchmark site (`scripts/perf/site/Bench.Site`, Release, in Production), with the pinned content below.

| Profile | Storage | Machine | |
|---|---|---|---|
| `tiny` | SQLite | 1 core, 256 MB | The goal. It is reported, and may fail |
| `small` | SQLite | 1 core, 384 MB | Must work |
| `vps` | Postgres, 16 connections | 2 cores, 1 GB for both (Postgres 448 MB, the host 576 MB) | Must work |
| `desktop` | Postgres | No limits | To compare with |

`-large` after any profile adds the large site's 4 800 pages and is always one round: `vps-large` is the release profile for it. `-slow` gives
40 % of the CPU. That is a stand-in for an old or shared processor, not a measurement of one: caches and the disk stay this machine's.

## The pinned site

The site is made up and the same every time for a given version. Its text is real public-domain prose: nonfiction in English and Norwegian,
about 1.85 MB in `scripts/perf/corpus`, with each work's source and what was removed in its [SOURCES.md](../../scripts/perf/corpus/SOURCES.md).
`scripts/perf/content.mjs` turns the corpus into the seed and computes a hash of the site's source and of the generated content; the hash and
the site's version are in `scripts/perf/site/pinned.json`.

The base site has one site, `main`, with `en` (no prefix) and `nb`: a front page and a listing; 48 tree pages in three levels; 150 articles
(a median of about 10 kB, with 12 hero images of 800×600); 40 Norwegian article versions and 2 Norwegian pages; 12 authors; 24 tags; a menu
of 48 links in 6 groups; 10 redirects; and about 300 seed steps, under the 500-step limit for a plan that can be dry-run. The large size adds
800 tree pages, 4 000 articles, 240 Norwegian versions and 200 redirects, applied in plans of 250 steps through `POST /plans/apply`.

After the seed and export actions an unmeasured step called `dress` adds history (older versions of articles), moved slugs, shared drafts
(the 12 newest articles, and 200 more on the large site) and one open changeset. The large part's history and slug changes are published too.
Worked pages are articles 20 to 79, which `dress` never touches.

Search words are chosen from the corpus rather than made up: two real English words each with about 2 (rare), 15 (medium) or 75 (common)
articles in the small site. The current words are `embarrassment` and `mediterranean` (rare), `vicinity` and `whatever` (medium), `thus`
and `left` (common); `node scripts/perf/content.mjs stats` prints them with their counts in both sizes. The choice also checks the words'
stems and prefixes across both sizes, since the full-text search stems. Before measuring, the run waits until the search documents for these
words hold the counts the generator expects in the running host.

## What is measured

| Action | What it is |
|---|---|
| `seed, first` | `aronia seed` on an empty, newly started host. The CLI's own start (about 0.2 s) is in every `seed` and `export` |
| `seed, 4 800 more pages` | The large size's plans, one at a time (`vps-large` only) |
| `seed, nothing changed` | The same seed again |
| `seed, nothing changed, dry run` | What the CLI does before it asks "Go ahead?". A person at a terminal waits for both |
| `seed, one change` | One heading differs |
| `export` | `aronia export --site main` |
| `admin: a list`, `the tree`, `search` | The admin's reads, a request each. `admin: search` asks for a medium search word |
| `editor: open` | The entry and its edit lease |
| `editor: autosave` | One field changed in the shared draft |
| `editor: publish` | One page |
| `publish 50 pages` | A changeset of edits |
| `site: a page, first view` | The 60 worked pages once each, before any page is rendered on the host: each page's first render on a host still compiling |
| `site: a page` | The same 60 pages, warm |
| `site: the front page` | The whole HTML, rendered, with nothing cached |
| `site: a listing by tag` | The listing with `?tag=<tag-0>`, newest first; the 20 cards must be the newest with that tag |
| `site: a listing by title` | The listing with `?sort=title`; the 20 cards must be in title order |
| `site: a listing by tag, page 3` | Follow `rel="next"` twice unmeasured, then measure that address |
| `preview: a draft page` | A drafted article, in preview, with edit marks |
| `preview: a draft listing` | The listing in preview, whose first page holds the 12 drafts |
| `api: resolve a page` | The Query API, as a headless front end asks it |
| `api: search, a rare word`, `a medium word`, `a common word` | The Query API's search for each search word (`limit=20`), as a headless front end asks it |
| `api: search as you type` | The Query API's search as a site's search box asks it (`prefix=true&limit=8`): a medium word with its last three letters missing |
| `api: search with snippets` | The same with `snippet=true` (`Search<T>(q).AsYouType().WithSnippets().Take(8)` in Razor): each hit's excerpt, its matches and the heading it is under |
| `site: 1 000 pages, 16 at once` | The time for all of them, so 10 000 ms is 100 pages a second |
| `image: upload 12 megapixels`, `first rendering` | A PNG of 12 megapixels, then a preset nobody asked for before |
| `start` | From the process' start to `/health/ready`, on a database that has the content |
| `site: first page after a start` | The front page asked for by the first request after `start` |
| `site: a page, cached`, `the front page, cached`, `1 000 pages, 16 at once, cached` | The same pages from the host's [page cache](../spec/07-frontend.md#the-page-cache) (`Aronia:PageCache:Megabytes=32`), on a host started again with it on. Every answer must say `X-Aronia-Cache: hit`. Every other action is with the cache off, as it is until a site turns it on |

`vps-large` leaves out the dry run, images and cached pages, and exports once. The actions `dress` adds are not measured.

**Previews.** The run asks for a shared preview token (`POST /api/authoring/v1/preview-tokens`), posts it to `/__aronia/preview` as a form with
`admin=<base>`, `slot=...` and `Sec-Fetch-Site: same-origin` (expecting 303 and keeping its cookies), then asks for the page with
`aronia_slot=...` and `Sec-Fetch-Dest: iframe`. Creating the token and entering the slot are not measured. Passing `admin` turns on the edit
marks the editor's pane has: each answer must contain `<aronia-preview`, the draft's text and `data-aronia="..."`. Drafts can be read
through the Query API since preview.1, but that is not measured: previews here are the Razor site's actions, and a release without the Razor
front end (before preview.4) shows them as dashes.

**Warm views.** Reads get `warm: true`: before measuring, the run asks them in batches of 20 calls, 200 ms apart, until a batch compiles
fewer than 5 methods (the probe counts them), at most 15 batches.

**What each measured answer must be.** Page contents are checked once before the measured calls, and every call must answer with the
status it expects. Checks include: the worked pages show their headings; the front page shows its heading and newest articles; the listings
show the right 20 cards; previews show their markup, draft text and edit marks; searches return hits, with snippets where asked; a resolve
returns the entry asked for. A failure is never swallowed: an action the current checkout should have fails the run, while an action a release
could not have is recorded as skipped and shown as a dash.

- **Host CPU, allocated, statements, Postgres ms:** per action. Work that follows in the background (search documents) is waited for
  before the measured call and so is not counted.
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
runs of the same code (the host is one core that also compiles and collects), and say nothing across machines: run both sides twice before believing one.
`desktop` and `--project` take an extra, unmeasured round for allocations alone, because .NET may then run more than one heap and its counter
loses some when it changes their number; the pinned host runs with `ServerGarbageCollection=false`, one heap, so `small`, `vps` and `vps-large`
count allocations in their measured rounds. `vps-large` has one round, so its times are less certain: trust its allocations and statements
first.

## Keeping it pinned

`scripts/perf/site/pinned.json` holds `{ "version": 1, "hash": "…" }`. The hash covers the site's model, host, templates and project
files, the corpus's text files, and the generated content (the base seed, the large plans, the dress steps and the chosen search words and
counts). `node scripts/perf/content.mjs pin [version]` writes it; `perf.mjs` stops with exit code 2 when the hash differs from the file.

- **Content, model, templates or host settings change:** raise the version and measure every release again.
- **A new Aronia needs a source fix that renders the same HTML:** update the hash and keep the version, after the latest release measures
  within its limits.
- **A new action:** no new version. **An action that changes meaning:** give it a new name.

## Releases

Every release is measured on the same small machine, a VM with 2 cores of an Intel i5-6500T (2015) and 2 GB of memory, in the profiles
`small`, `vps` and `vps-large`, before it is published: [releases.md](releases.md). `scripts/perf/release.sh` does it, with today's harness
and today's benchmark site whatever the release's age: after checking out a tag, it replaces the checkout's `scripts/perf/site` with
today's.

The pinned site is the same for every release, so a change in a number is a change in Aronia's code or in the machine, not in a sample site.
What a release didn't have is left out and shown as a dash: SQLite came in preview.9 (so `small` is left out before it), the Razor front
end and so the `site:`, `preview:` and first-view actions came in preview.4, `prefix` search came in preview.6, snippets and the three
searches by search word came in preview.1, and the page cache came in preview.19. A release from before preview.4 is the CMS alone, so it
has no pages of a site to measure.

Releases before the pinned site ran their own sample site, which had its own model and seed: their numbers are history and are not compared
with the pinned site's. Results from before the pinned site have no `site` field, and `compare` treats them as another site.

Releases before preview.10 look better in memory than their own sample results did, because the pinned host sets `ServerGarbageCollection=false`
and `System.GC.ConserveMemory` 9 from the start, settings the samples got only in preview.10.

preview.16 was measured three times, hours apart. In `vps` no action's time or CPU was more than 6 % off, and memory not more than 8 %; in `small` the same held for
most, but a list in the admin took 31 ms once and 50 ms once, with the same allocations. What the script calls worse than the release before is
set by that (`worse` in `report.mjs`), and how to read it is in [the skill](../../.claude/skills/benchy/SKILL.md). `vps-large` gets a
wider limit for times and CPU (20 %) until three runs of one release show its real spread.

## How representative it is

To check the pinned site against a real one, run `scripts/perf/perf.sh run vps --project ../aronia-website` and the benchmark on the same
Aronia version, then `perf.sh compare`: allocations and statements should be within a factor of 2 for a page, the front page, resolve,
autosave, publish and the admin list. A project whose host has no `Aronia.Razor.dll` (one whose front end runs elsewhere) is measured
without the site's pages and previews, which show as dashes. `compare` marks differences beyond a factor of 2 in bold when one side is a
project, and refuses to compare results of two different pinned site versions.

## Results

Results are JSON files: `artifacts/perf/<time>/<profile>.json`, and for releases `docs/perf/releases/<version>/{small,vps,vps-large}.json`,
with `summary.md` beside them. `release.sh` writes `docs/perf/releases.md` again. The website's import needs `actions[*].p50`,
`actions[*].peakMB`, `actions[*].postgresPeakMB`, and `memory` for "started, empty" and "after the work"; a result also names its `site`
version, `size` (or `project <name>`) and, for the large site, `pages`. An action a result skipped is named in its `skipped` list.
