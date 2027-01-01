# Tests

- Integration tests start Postgres 18 with Testcontainers. Without `DOCKER_HOST`, `Aronia.Testing` finds the rootless
  Podman socket under `$XDG_RUNTIME_DIR`, and with that socket runs the servers on the host's network on a free
  loopback port (published ports stall 8–32 KB results by ~40 ms there; `ARONIA_TEST_HOST_NETWORK=0` turns it off,
  as `ARONIA_DEV_HOST_NETWORK=0` does for `aronia dev`). Each test clones its own database from a template, so tests run in
  parallel; build on `AroniaTestHost` (see [11 DX](../docs/spec/11-dx-testing.md#net-aroniatesting)). A new test container takes
  `.WithCreateParameterModifier(ContainerRuntime.KeepLog)`: journald, often Podman's default, drops log lines on a busy machine.
- `AroniaTestHost.RestartAsync()` starts a new host over the same database (a deploy), and `RemoteAddress` sets the
  address requests come from (loopback by default; an unknown one isn't loopback).
- A test's logger providers reach its host only, not the template database's startup (`TestDatabase.PrepareTemplate`
  removes them): a warning logged once per startup appears once in the test's logs, even when the test makes the template.
- `AroniaTestHost` runs the `web` role only: call `ScheduledPublisher.RunDueAsync` after advancing the fake clock (and
  `RunProcessor.RunPendingAsync` for runs), or pass `Aronia:Roles = web,worker` to run the worker loops.
- The same goes for the job and webhook loops: tests call `JobScheduler.RunPendingAsync` (or `RunDueAsync` after advancing the
  clock), `WebhookDispatcher.RunAsync` and `WebhookSender.RunAsync` (webhook tests poll, like event log tests, and use
  `FakeReceiver` on a loopback port). A host that takes uploads needs a blob store: `cms.UseFileSystemBlobs(dir)`, plus
  `UseNetVips()` for dimensions and transforms (the CLI integration tests' hosts share one temp folder
  per run). NetVips loads libvips from `NetVips.Native`; nothing needs installing.
- Event log tests poll: the consumer horizon is cluster-wide, so other tests' transactions on the shared Postgres
  container can hold events back for a moment (they are delayed, never skipped).
- Don't poll `pg_locks` for a wait that ends by itself: a busy machine misses it. Measure that it lasted its lock timeout
  in a timing test, and set a long `deadlock_timeout` on the other connection so that only the watched one can find a deadlock.
- `tests/Aronia.PropertyTests` is the property-based suite (CsCheck): random programs over localized `note`
  entries (draft and changeset writes in two locales with component lists and nulls, publishes, conflict resolutions,
  abandons, unpublish, delete, restore, delete and restore recorded in changesets, scheduling and the worker, review
  requests), checked against an in-memory model (`NoteModel`,
  which predicts every refusal's reason) and storage invariants after every step; route programs (moves, renames,
  mounts) checked against the route invariants; and concurrent rounds of both (`ConcurrentProperties`), where the model
  must explain each round in some order (linearizability). `UrlHistoryProperties` moves reference prefixes and a mount over a few
  paths and checks that every URL a page ever had leads to the page that had it last, published and in the changeset's preview. Its `Join` brings a
  category and the mount to one path, where the model says whether two pages would share a URL (`AnchorCollisions`, `Invariants.SharedUrlsSql`). The note programs also make throwaway entries in changesets
  (`CreateIn`) and run the search indexer after every step, checking the draft search documents against the draft
  documents (`Invariants.CheckDraftSearchAsync`), so a removal path that forgets a derived table fails there.
  `ARONIA_PROPERTY_ITERATIONS=300` runs them longer; a failure
  prints a seed that `ARONIA_PROPERTY_SEED` replays. Extend `Programs` and `NoteModel` when a change adds a way to
  change content. In `MatchedListPublishingProperties`, a single-language publish of a never-live language carries
  its whole list from the empty default into the other languages' shared drafts, as a changeset publish does
  (`MatchedListFirstPublishTests` holds the product's side). `SyncProperties` runs short random source operations and
  reviewer work in open sync changesets, both push and pull, with a dry run before every sync, several syncs and
  `--theirs`, then publishes and compares the source's item with the target's; reviewer work may not disappear
  without `--theirs`.
- `ARONIA_TEST_LOG=<file>` makes test hosts append their warnings and errors to a file: the cause of a 500 a test sees.
- `LatencyBenchmark` is the Query API latency harness: `ARONIA_PERF=1` (and `ARONIA_PERF_ENTRIES`, `ARONIA_PERF_SAMPLES`, `ARONIA_PERF_PADDING`,
  `ARONIA_PERF_OUT`) runs it against a seeded read model; otherwise it is skipped. New numbers go in the pull request.
- Docs as tests: a fenced block whose info string has `aronia-test` (` ```sh aronia-test `, `http`, `graphql`, `yaml`)
  in the README or under `docs/` runs in `DocExampleTests` (Aronia.Cli.IntegrationTests) against a fresh, seeded sample
  host per document; the formats are in [11](../docs/spec/11-dx-testing.md#docs-as-tested-artifacts). Mark an example
  `aronia-test` only when it runs against the sample model; a changed CLI verb or Query API shape fails them.
- If `dotnet test Aronia.slnx` hangs at the end on such a setup, MSBuild nodes it left behind (orphaned, parent
  `conmon`) hold the output pipe: run the test projects one by one, and kill only those nodes by PID.
