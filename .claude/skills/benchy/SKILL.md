---
name: benchy
description: Measure Aronia's speed and memory on benchy, the small old machine kept for benchmarks. Use before every release (nuget.yml publishes no version without its results), to measure a release that is out, or to compare a branch with the latest release.
---

# Benchmarks on benchy

benchy is a VM on the maintainer's private network with 2 cores of a 2015 Intel i5-6500T, 2 GB of memory and nothing else to do. `scripts/perf/release.sh` builds
here, runs `scripts/perf/perf.sh` there over SSH and brings the results back; its header has the options. What each action is:
[docs/perf/actions.md](../../../docs/perf/actions.md).

It takes about 35 to 45 minutes a release (three rounds each of `small` and `vps`, about 4 minutes each, and one round of `vps-large`, 9 to 14
minutes), so run it in the background. Never run two at once. Load on this machine doesn't matter once the build is done.

## Before a release

1. Refresh the CLI's bundled docs snapshot BEFORE measuring: run the website locally on its docs branch for this version, then
   `node scripts/import-docs.mjs http://localhost:<port>` and commit `src/Aronia.Cli/Docs/pages/`. The live site lags behind `main`, and the
   snapshot must describe the version being measured (a later change under `src/` would need `--again`).
2. On the commit to release, with nothing uncommitted: `scripts/perf/release.sh <version>`, the version without a `v`. While the version has no
   tag, this measures HEAD.
3. Read the "Worse than" list at the end of its output, one per profile, by the rules below. **If something is worse for real, stop and show the user before
   publishing**: what, by how much, and the change that likely did it (`git log v<previous>..HEAD`). Shipping it anyway is the user's decision.
4. Commit `docs/perf/releases/<version>/` and `docs/perf/releases.md`, with the README's install command set to the version.
5. Publish with `nuget.yml` (its header says how). It tags the commit `v<version>` when both registries have it.
6. When the website moves to the version, run `scripts/import-performance.py` in the website's repository: its performance page shows these results.

A commit after the measurement that changes only docs needs no new run. One that changes `src/` or `packages/` does: `--again`.

## A branch, or a release that is out

- `scripts/perf/release.sh --try <commit or branch>` compares it with the latest release measured on the same pinned site version and saves
  nothing in `docs/`. The results are in `artifacts/perf/releases/results/try/`. To judge one change, try its base as well: the latest
  release may be many commits back.
- `scripts/perf/release.sh 0.1.0-preview.4` measures a release from its tag. Features it lacks are left out, and shown as a dash (SQLite
  before preview.9, the Razor front end and its pages and previews before preview.4, `prefix` search before preview.6, the page cache
  before preview.19).
- `scripts/perf/release.sh --local --try <tag>` builds and runs here instead of on benchy. It checks the scripts; it is not a
  measurement of a release.

## What counts as worse

- **Allocations and statements** hardly vary. More than 5 % is real, and comes from the code.
- **Memory** more than 10 % up is probably real. Run it again before saying so.
- **Times and CPU on `vps`** stay within 6 % between runs of the same code, and are listed from 10 %. Believe them, after one more run (`--again`) if nothing else moved.
- **Times and CPU on `small`** are mostly as steady, but single actions jump (a list took 31 ms in one run and 50 in the next), and are listed from 20 %.
  Believe one only when it is on the list in two runs, or when allocations moved with it.
- **Times and CPU on `vps-large`** are listed from 20 %: it has one round, until three runs of one release show its real spread. Trust its
  allocations and statements first.
- **The pinned site is the same for every release.** `release.sh` replaces a tag's `scripts/perf/site` with today's, so a change in a
  number comes from Aronia or the machine, not from a sample site. A change to the pinned site's content, model, templates or host
  settings raises its version in `scripts/perf/site/pinned.json` and requires measuring every release again (`docs/perf/actions.md`,
  "Keeping it pinned"). Never compare results of different site versions: `compare` refuses them.
- **Small steps add up**: a few per cent a release never makes the list. Read the columns of `docs/perf/releases.md` downwards too, and say so when
  one has crept up over several releases. `scripts/perf/perf.sh compare <old>.json <new>.json` shows any two.
- A new .NET or Postgres image on benchy moves every number at once. The script keeps the images it has; to update them, `docker pull` there, then
  measure the latest release again with `--again` before the next one.
- A failed round in `small` or `vps` stops a release; in `vps-large` one round is all there is, so a failure there fails the run too.

## When it doesn't run

- **No answer over ssh**: benchy is off, or this machine isn't on its network. Ask the user to start it. `BENCHY=<host>` names another machine, but
  numbers from another processor can't be compared.
- **Containers are running there**: `ssh 192.168.50.21 docker ps`. `aronia-perf-*` is another run, or one that was cut off. Remove those only when no `perf.sh`
  runs there (`pgrep -f perf.sh`).
- **It has been busy for five minutes**: look with `top` there. Don't measure around it.
- **Can't reach it at all and the release can't wait**: that is the user's call. `nuget.yml` has `without_benchmarks` for it.

Only results go in the repository. Never passwords, keys or public addresses.
