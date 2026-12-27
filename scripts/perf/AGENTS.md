# Performance on small machines

- `scripts/perf/perf.sh` measures everyday work on small machines (`run [profiles]`, `compare a.json b.json`, `trend`; what each
  action is and how to read it: [docs/perf/actions.md](../../docs/perf/actions.md)): seeding with the CLI, export, the admin's reads, autosave, publishing, the Razor
  site's pages, images, starting and idling, as time, host CPU, bytes allocated, SQL statements and memory. The sample's Razor host runs in containers: `tiny`
  (SQLite, 256 MB, may fail), `small` (SQLite, 384 MB), `vps` (Postgres, 1 GB in all), `desktop`; `-slow` gives any 40 % of its CPU. For a change
  meant to make something faster or smaller, run the profile before and after and `compare`: allocations and statements are steady, times only on
  one quiet machine. `--save "label"` writes `docs/perf/history/` and `trend.md`; commit them with the change. `--project <folder>` measures a real site,
  whose results are never saved in the repository. The numbers inside .NET come from a startup hook (`scripts/perf/probe`). Ports 5217 to 5219
  (`PERF_PORT`), results in `artifacts/perf/<time>/`. A new everyday action joins `roundOf` in `perf.mjs` and the table in actions.md.
- **Before every release, measure it on benchy** (`scripts/perf/release.sh <version>`; the `benchy` skill, `.claude/skills/benchy/SKILL.md`, says how and what
  counts as worse): `perf.sh` on a small old machine kept for that, compared with the release before. Commit `docs/perf/releases`; `nuget.yml` publishes no
  version without it, and tags the commit `v<version>` afterwards. `--try <commit>` measures a branch the same way.
