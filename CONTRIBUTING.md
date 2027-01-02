# Contributing to Aronia

Thanks for helping. A few things to know before you open a pull request.

## Licence and sign-off

Aronia is licensed under the [Mozilla Public License 2.0](LICENSE), and what `dotnet new aronia` writes into a project
is [MIT-0](templates/Aronia.Templates/LICENSE) ([ADR 0027](docs/adr/0027-mpl-2-0-with-mit-0-templates.md)). A
contribution is accepted under the licence of the files it changes: there is no contributor licence agreement.

Instead, every commit carries a sign-off: a `Signed-off-by: Your Name <you@example.com>` line, which `git commit -s`
adds. By signing off you certify the [Developer Certificate of Origin 1.1](https://developercertificate.org/): that
you wrote the change or otherwise have the right to submit it under the project's licence. Use your real name (or the
name you are known by) and an email address you can be reached at. To sign off commits you already made on a branch,
`git rebase --signoff main`.

## Before you start

- Read [README.md](README.md), then the [spec](docs/spec/) page for the area you're changing. The spec describes
  intent and the code behaviour. A change to an invariant, an intended behaviour or a decision updates its spec page in the same pull request.
- Use the domain's words from [GLOSSARY.md](GLOSSARY.md) (entry, variant, changeset, component, …).
- For anything larger than a fix, open an issue first, so we can agree on the shape before you build it. Decisions
  that are hard to reverse get an ADR in [docs/adr/](docs/adr/).

## Building and testing

[AGENTS.md](AGENTS.md) has the rules for the whole repository and lists the notes each area has beside its code (they are written for coding agents, and are just as true for people): how
to build and test, which files are generated and how to regenerate them (OpenAPI, the TypeScript client, the CLI
reference, snapshots), where rules live, and the end-to-end scripts. You need the .NET 10 SDK, Node.js 22.13 or
later with [pnpm](https://pnpm.io) (`dotnet build` builds the admin and the preview script with them), and Podman or Docker. In short:

```sh
dotnet build Aronia.slnx          # must finish with zero warnings
dotnet test Aronia.slnx           # unit, snapshot and integration tests (Postgres 18 through Testcontainers)
pnpm install && pnpm build && pnpm test
```

Content can be kept in Postgres or SQLite, so a change that reads or stores content is tested on both. Without a container, on SQLite:

```sh
for suite in IntegrationTests PropertyTests Razor.Tests Cli.IntegrationTests; do
  ARONIA_TEST_STORAGE=sqlite dotnet test tests/Aronia.$suite
done
```

CI runs the same, plus the end-to-end scripts in `scripts/`. Locally, use the shared gate rather than a gate script of your own. All worktrees of a
clone share its queue and the passes it keeps.

- **For a branch:** build the solution and run the tests of what you changed. A branch needs no gate before its review, and reviewers run only their own
  probing tests.
- **Before merging:** approved branches are merged together into a `gate/<name>` branch, which gets the gate once (`scripts/gate.sh`): the suites on
  both storages, `pnpm test` and the end-to-end scripts of the changed paths. It runs on `main`, `gate/*` and `release/*` branches only, one at a time. After a fix in
  that branch, run the failed steps again (`--only`).
- **Nightly on `main`:** GitHub runs the rest (`.github/workflows/ci.yml`), but the timing tests, which wait for a release. **For a release:** `scripts/gate.sh --all`, then refresh the CLI's bundled docs snapshot before benchy: run the website locally on its docs branch for that version, `node scripts/import-docs.mjs http://localhost:<port>`, and commit `src/Aronia.Cli/Docs/pages/` (the live site can lag behind `main`), then benchy.

Say in the pull request what you ran.

## Dependencies

pnpm takes an npm version only once it has been out for three days (`minimumReleaseAge` in `pnpm-workspace.yaml`), so a release that is withdrawn soon after
never gets here. It checks the lock file too: `pnpm install --frozen-lockfile` fails on a version that is too new. Our own packages are excepted.

An urgent update, a security fix above all, doesn't wait: name that exact version under `minimumReleaseAgeExclude` (`some-package@1.2.3`, never the
package alone), say why in the pull request, and remove the line once the version is three days old.

## Running the sample from source

Start Postgres and the sample host (Halvard Outdoor, a made-up maker of outdoor gear, with a journal of articles, pages,
authors and tags in English and Norwegian):

```sh
podman run -d --name aronia-pg -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=aronia_example -p 127.0.0.1:5432:5432 docker.io/library/postgres:18
ConnectionStrings__aronia="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=aronia_example" \
  dotnet run --project samples/Example.Cms        # http://localhost:5180, Development environment
```

The sample commits no credentials: set `ConnectionStrings__aronia` in the environment.

Or on a SQLite file, with nothing to start first:

```sh
ConnectionStrings__aronia="Data Source=data/aronia.db" dotnet run --project samples/Example.Cms
```

Startup migrates the database and applies the model's schema plan. The admin is at http://localhost:5180/admin; in
development its sign-in page offers the local developer over loopback.

Seed the sample content with the CLI, from `samples/`. From source, the CLI is
`dotnet run --project ../src/Aronia.Cli --` (for example `alias aronia='dotnet run --project ../src/Aronia.Cli --'`):

```sh aronia-test
aronia login                                                      # (the local developer, in development)
aronia seed                                                       # (the sample's pages, articles, authors, menus and redirects)
aronia find article                                               # expect Layering for autumn hikes
aronia get 5d4d1f01-2ed0-5323-bf20-4df46f54f831 --path heading    # expect About Halvard
```

The about page's id is the same everywhere: a seed plan's ids are UUIDv5(namespace, key). A website reads what is
published through the Query API, with no token:

```http aronia-test
GET /api/query/v1/sites/main/resolve?path=/about
# => 200 "heading":"About Halvard"
```

Then build the npm packages and run the sample front end (TanStack Start) against the host:

```sh
pnpm install && pnpm build                       # at the repository root
pnpm --filter example-web dev                    # Vite dev server on port 3000 (ARONIA_URL defaults to http://localhost:5180; a production build needs it set)
```

The sample has two sites, picked by host name: the journal at http://localhost:3000 and its help centre at
http://docs.localhost:3000 (`*.localhost` reaches your own machine in browsers).

The same site is also written in Razor, for .NET teams who don't want Node: the CMS, the admin and the website in one
process ([samples/Example.Razor](samples/Example.Razor/Program.cs)):

```sh
dotnet watch --project samples/Example.Razor     # http://localhost:5190 (and http://docs.localhost:5190), the admin at /admin; the same database
```

Remove the database container when you're done: `podman rm -f aronia-pg`. Code blocks marked `aronia-test` here and in
the docs run against a test host of the sample in the test suite, so they stay true
([11](docs/spec/11-dx-testing.md#docs-as-tested-artifacts)).

## Pull requests

- Keep a pull request to one change, with tests that fail without it.
- Show the change in the description: a small diagram or `diff` sketch of what it does, and before and after screenshots (or a
  short video) when anything a person sees changes. [AGENTS.md](AGENTS.md#pull-requests) says how.
- Commit messages say what changed and why.
- Keep examples generic: made-up hosts (`example.com`) and content (articles, authors, landing pages).
