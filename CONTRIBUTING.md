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
  intent and the code behaviour, and a change that alters behaviour updates its spec page in the same pull request.
- Use the domain's words from [GLOSSARY.md](GLOSSARY.md) (entry, variant, changeset, component, …).
- For anything larger than a fix, open an issue first, so we can agree on the shape before you build it. Decisions
  that are hard to reverse get an ADR in [docs/adr/](docs/adr/).

## Building and testing

[AGENTS.md](AGENTS.md) is the full rulebook (it is written for coding agents, and it is just as true for people): how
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

CI runs the same, plus the end-to-end scripts in `scripts/`; run the ones that cover your change before you open the
pull request, and say in it what you ran.

## Pull requests

- Keep a pull request to one change, with tests that fail without it.
- Commit messages say what changed and why.
- Keep examples generic: made-up hosts (`example.com`) and content (articles, authors, landing pages).
