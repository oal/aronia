# Performance on small machines

- `scripts/perf/perf.sh` measures everyday work on small machines (`run [profiles]`, `compare a.json b.json`, `trend`; what each action
  is and how to read it: [docs/perf/actions.md](../../docs/perf/actions.md)): seeding with the CLI, export, the admin's reads, autosave,
  publishing, the Razor site's pages, previews, search, images, starting and idling, as time, host CPU, bytes allocated, SQL statements and
  memory. It runs the pinned benchmark site `scripts/perf/site/Bench.Site` (the model in `Bench.Model`, content and hash from
  `scripts/perf/content.mjs`, the prose corpus in `scripts/perf/corpus`) in containers: `tiny` (SQLite, 256 MB, may fail), `small`
  (SQLite, 384 MB), `vps` (Postgres, 1 GB in all), `desktop`; `-large` adds 4 800 pages and is always one round (`vps-large` is the
  release profile), `-slow` gives any profile 40 % of its CPU. Without a list of profiles it runs `tiny small vps vps-large desktop`. For
  a change meant to make something faster or smaller, run the profile before and after and `compare`: allocations and statements are
  steady, times only on one quiet machine. `--save "label"` writes `docs/perf/history/` and `trend.md`; commit them with the change.
  `--project <folder>` measures a real site (its own packages and seed; never saved in the repository) and takes an extra round for
  allocations, as `desktop` does; a host without `Aronia.Razor.dll` is measured without the site's pages and previews. Reads are warmed until a batch of 20 compiles fewer than 5 methods. `site: a page, first view` must
  come before every other page render on its host. An action a release cannot do is skipped and shown as a dash; any other failure fails
  the run. Exit code 2 means the harness failed, or that the site's hash differs from `scripts/perf/site/pinned.json`. The numbers inside
  .NET come from a startup hook (`scripts/perf/probe`). Ports 5217 to 5219 (`PERF_PORT`), results in `artifacts/perf/<time>/`. A new
  everyday action joins `roundOf` in `perf.mjs` and the table in actions.md.
- **The site is pinned, and every release is measured with it.** `scripts/perf/site/pinned.json` holds the site's `version` and a hash of
  its source, corpus text and generated content. `node scripts/perf/content.mjs pin [version]` writes it. Change the content, model,
  templates or host settings: raise the version and measure every release again. A new Aronia that needs a source fix rendering the same
  HTML: update the hash and keep the version, after the latest release measures within its limits. A new action needs no new version; an
  action that changes meaning gets a new name. Don't compare results of different site versions: `compare` refuses them, and results
  without a `site` field are treated as another site.
- **Before every release, measure it on benchy** (`scripts/perf/release.sh <version>`; the `benchy` skill,
  `.claude/skills/benchy/SKILL.md`, says how and what counts as worse): `perf.sh` on a small old machine kept for that, in `small`, `vps`
  and `vps-large`, compared with the latest release of the same pinned site version and profile. `release.sh` checks out the tag, puts
  today's `scripts/perf/site` on it, and publishes it. Commit `docs/perf/releases`; `nuget.yml` publishes no version without it, and tags
  the commit `v<version>` afterwards. `--try <commit>` measures a branch the same way; `--local` builds and runs here instead of on
  benchy (for checking the scripts, not for numbers).
