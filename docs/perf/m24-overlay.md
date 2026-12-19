# M24-B version overlay measurements

What a version overlay ([ADR 0037](../adr/0037-a-stored-version-overlay-for-published-changesets.md)) costs: building it when a
preview token with `versions` is made, and reading through it, by the number of entries the changeset changed.

## How to reproduce

```sh
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
dotnet build tests/Aronia.IntegrationTests -c Release
ARONIA_PERF=1 ARONIA_PERF_OUT=perf.md dotnet test tests/Aronia.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~VersionOverlayBenchmark"
ARONIA_TEST_STORAGE=sqlite ARONIA_PERF=1 ARONIA_PERF_OUT=perf-sqlite.md dotnet test tests/Aronia.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~VersionOverlayBenchmark"
```

`VersionOverlayBenchmark` (skipped unless `ARONIA_PERF=1`) starts a host per size, publishes a root page, on Postgres seeds
`ARONIA_PERF_OVERLAY_SITE` (default 20 000) landing pages straight into the read model as `LatencyBenchmark` does (none on
SQLite), publishes N pages through the Authoring API (`ARONIA_PERF_OVERLAID`, default 1, 50 and 500), and publishes a changeset
that edits all N. It then makes five preview tokens for each side (every one builds and stores the overlay again; the median is
reported as the build), and reads 24 times each through no token (published), an ordinary preview stack of the shared drafts
with one draft (for reference: what reading through a preview costs anyway), the before side and the after side, reporting the
median of the last 21. Times are server time in process, one request at a time, as in [m4.md](m4.md). Measured on an AMD Ryzen
9 9950X (32 threads), Postgres 18 in rootless Podman on the host's network, Release build, 2026-12-19.

## Postgres, over 20 000 seeded pages

| overlaid entries | token (build) before | token (build) after | read | published | shared drafts (a stack, for reference) | before | after |
|---|---|---|---|---|---|---|---|
| 1 | 5.5 | 5.4 | resolve an overlaid page | 2.8 | 6.5 | 8.4 | 8.8 |
| 1 |  |  | resolve / | 3.1 | 6.7 | 9.1 | 9.3 |
| 1 |  |  | listing: newest 20 | 2.2 | 34.6 | 19.3 | 19.2 |
| 1 |  |  | listing: filtered and sorted | 1.9 | 38.3 | 44.7 | 44.2 |
| 1 |  |  | tree: root, depth 1, 50 | 8.6 | 18.4 | 14.0 | 12.4 |
| 50 | 8.3 | 7.0 | resolve an overlaid page | 2.3 | 7.2 | 7.8 | 7.3 |
| 50 |  |  | resolve / | 2.6 | 6.7 | 7.4 | 8.1 |
| 50 |  |  | listing: newest 20 | 1.0 | 33.6 | 21.1 | 19.8 |
| 50 |  |  | listing: filtered and sorted | 1.5 | 46.9 | 49.0 | 49.7 |
| 50 |  |  | tree: root, depth 1, 50 | 7.1 | 13.3 | 13.8 | 13.5 |
| 500 | 43.6 | 51.9 | resolve an overlaid page | 2.3 | 6.6 | 8.4 | 7.8 |
| 500 |  |  | resolve / | 2.2 | 6.5 | 9.0 | 9.1 |
| 500 |  |  | listing: newest 20 | 1.2 | 36.3 | 20.4 | 21.9 |
| 500 |  |  | listing: filtered and sorted | 1.2 | 43.6 | 45.8 | 46.1 |
| 500 |  |  | tree: root, depth 1, 50 | 7.1 | 14.7 | 16.8 | 15.9 |

## SQLite (no seeded pages)

| overlaid entries | token (build) before | token (build) after | read | published | shared drafts (a stack, for reference) | before | after |
|---|---|---|---|---|---|---|---|
| 1 | 1.2 | 0.9 | resolve an overlaid page | 0.5 | 0.6 | 0.5 | 0.5 |
| 1 |  |  | resolve / | 0.5 | 0.7 | 0.6 | 0.6 |
| 1 |  |  | listing: newest 20 | 0.4 | 0.7 | 0.7 | 0.7 |
| 1 |  |  | listing: filtered and sorted | 0.4 | 0.6 | 0.6 | 0.6 |
| 1 |  |  | tree: root, depth 1, 50 | 0.6 | 0.8 | 0.7 | 0.6 |
| 50 | 11.4 | 10.0 | resolve an overlaid page | 0.5 | 0.7 | 0.7 | 0.7 |
| 50 |  |  | resolve / | 0.5 | 0.6 | 0.8 | 0.8 |
| 50 |  |  | listing: newest 20 | 1.8 | 2.0 | 2.2 | 2.2 |
| 50 |  |  | listing: filtered and sorted | 2.2 | 2.2 | 2.7 | 2.7 |
| 50 |  |  | tree: root, depth 1, 50 | 4.9 | 5.2 | 5.2 | 5.5 |
| 500 | 76.0 | 81.2 | resolve an overlaid page | 0.5 | 0.5 | 2.6 | 2.5 |
| 500 |  |  | resolve / | 0.4 | 0.4 | 2.5 | 2.6 |
| 500 |  |  | listing: newest 20 | 1.1 | 1.3 | 2.8 | 3.1 |
| 500 |  |  | listing: filtered and sorted | 1.4 | 1.8 | 7.2 | 6.7 |
| 500 |  |  | tree: root, depth 1, 50 | 3.0 | 3.4 | 6.6 | 8.1 |

## What they show

- **On Postgres a read costs what any preview read costs, whatever the changeset's size.** Both sides read within a few
  milliseconds of an ordinary stack at 1, 50 and 500 overlaid entries: the overlay is rows of its own, read by its layer id
  through the indexes publishing's draft documents use (`overlay_documents`' key, `overlay_routes_path`), not projected per
  request. The step up from published (a listing from about 1–2 ms to 20–45 ms over 20 000 pages) is the preview relation's
  union with the published documents, the same as for a stack ([m4.md](m4.md)'s preview listings, 44 and 56 ms over 100 000).
  A projection per request would grow with the changeset; this doesn't.
- **On SQLite a read grows a little with the overlay.** Every read copies the overlay's rows into the connection's temporary
  overlay tables (as a stack's projected rows are), so 500 entries add about 2 ms to a resolve and 5 ms to a filtered listing;
  1 and 50 read as an ordinary stack does.
- **Building is linear and paid once per token**: about 0.1 ms per entry on Postgres and 0.15 ms on SQLite (500 entries: 44–52
  ms and 76–81 ms), once when the admin makes the token (about once an hour per frame), never per read.
