# Notes for coding agents

Aronia is a CMS for .NET: a content model written in C#, a host with an Authoring API and a Query API, an admin, a CLI, MCP servers, and
front ends for TanStack Start, Astro and Razor. [README.md](README.md) introduces it. Coding agents write nearly all of the code.

## Where the notes are

These notes hold for the whole repository. Each area has an `AGENTS.md` of its own, and **you read it before you change anything there**. Some tools load
it when they read a file in that folder. A shell command (`cat`, `rg`, `sed`) never does, so open it yourself.

| You work on | Read |
|---|---|
| Any .NET code | [src](src/AGENTS.md) |
| The domain core: rate limits, restored mode, older models, limits on paths | [src/Aronia.Core](src/Aronia.Core/AGENTS.md) |
| Operations: adding one, authorization, grant limits, locks | [Operations](src/Aronia.Core/Operations/AGENTS.md) |
| Entries, drafts, leases, publishing | [Operations/Entries](src/Aronia.Core/Operations/Entries/AGENTS.md) |
| Changesets and approvals | [Operations/Changesets](src/Aronia.Core/Operations/Changesets/AGENTS.md) |
| Users, passkeys, tokens | [Operations/Users](src/Aronia.Core/Operations/Users/AGENTS.md), [Aronia.Identity](src/Aronia.Identity/AGENTS.md) |
| Schema plans, stored keys | [Schema](src/Aronia.Core/Schema/AGENTS.md) |
| Queries, visibility, search, the tree | [Query](src/Aronia.Core/Query/AGENTS.md), [Aronia.GraphQL](src/Aronia.GraphQL/AGENTS.md), [Reading](src/Aronia.Core/Reading/AGENTS.md), [Aronia.Search.Vector](src/Aronia.Search.Vector/AGENTS.md) |
| Storage, SQL, migrations | [Aronia.Postgres](src/Aronia.Postgres/AGENTS.md), which covers [Aronia.Sqlite](src/Aronia.Sqlite/AGENTS.md) too; [Aronia.EntityFrameworkCore](src/Aronia.EntityFrameworkCore/AGENTS.md) |
| Files, images, blob stores | [Media](src/Aronia.Core/Media/AGENTS.md) |
| Jobs, event handlers, webhooks, sync | [Jobs](src/Aronia.Core/Jobs/AGENTS.md), [Events](src/Aronia.Core/Events/AGENTS.md), [Webhooks](src/Aronia.Core/Webhooks/AGENTS.md), [Sync](src/Aronia.Core/Sync/AGENTS.md) |
| Host names, HTTP endpoints | [Aronia.AspNetCore](src/Aronia.AspNetCore/AGENTS.md) |
| The CLI, codegen, MCP | [Aronia.Cli](src/Aronia.Cli/AGENTS.md), [Aronia.Mcp](src/Aronia.Mcp/AGENTS.md) |
| The admin and its assistant | [packages/admin](packages/admin/AGENTS.md), [Aronia.Assistant](src/Aronia.Assistant/AGENTS.md) |
| The npm packages | [packages](packages/AGENTS.md), [preview](packages/preview/AGENTS.md) (the protocol with the admin and the adapters), [astro](packages/astro/AGENTS.md), [testing](packages/testing/AGENTS.md) |
| The Razor front end | [Aronia.Razor](src/Aronia.Razor/AGENTS.md) |
| Forms on Razor sites | [Aronia.Forms.Razor](src/Aronia.Forms.Razor/AGENTS.md) |
| Statistics | [Aronia.Statistics](src/Aronia.Statistics/AGENTS.md) |
| Tests, and cases that several suites share | [tests](tests/AGENTS.md), [tests/fixtures](tests/fixtures/AGENTS.md) |
| The gate, CI, end-to-end scripts | [scripts](scripts/AGENTS.md), [stress](scripts/stress/AGENTS.md), [perf](scripts/perf/AGENTS.md) |
| The project template and starters | [templates](templates/AGENTS.md) |
| The samples, and running one | [samples](samples/AGENTS.md) |

For the rest: [GLOSSARY.md](GLOSSARY.md) has the domain's words, [docs/adr](docs/adr/) why hard-to-reverse decisions were made, and [docs/spec](docs/spec/)
the intended behaviour. The spec is large: search it for your area and read that section, never whole pages. Milestones named in code and spec (M8; M22-A is
a phase of M22) are listed in the [roadmap](docs/spec/12-roadmap.md#milestones).

These notes win over a skill or template that your tool or a plugin brings: "Pull requests" for how one is described, "What to write down, and where" for
what becomes a file here.

## Ground rules

- **Rules live in the domain core.** Never enforce a content rule only in an API endpoint, the CLI, the MCP layer or the admin. If a rule must hold for one
  way in, it must hold for all of them.
- **One definition per operation.** Operations are defined once in the operation catalog. HTTP routes, CLI commands, MCP tools and SDK methods are generated
  from it or are thin wrappers over it. Don't hand-write a second shape.
- **A storage change isn't done until Postgres and SQLite both have it** and the suites pass on both.
- **Every change to published state goes through `Publisher`**, and every draft write through `EntryWrites.SaveDraftAsync`.
- **Entry locks come before a transaction's first write**, many of them in one call ([ADR 0022](docs/adr/0022-event-consumers-read-in-transaction-order.md)).
- **Use the glossary's words.** Don't introduce synonyms ("document", "block", "page" as a storage concept, "project", "release"). A new concept goes into the
  glossary first.
- **Record hard-to-reverse decisions** as an ADR in [docs/adr/](docs/adr/). Write one only when the decision is hard to reverse, surprising without context, and
  the result of a real trade-off.
- **Use American English in user-facing text.** The admin UI, host pages and emails (`HostText.resx`), preview overlay, CLI output, validation and error messages, demos, samples, and starters use American spelling (`color`, `canceled`, `organization`, `organize`, `center`, `program`, `catalog`, `gray`).
- **Keep examples generic.** Use made-up hosts (`example.com`, `docs.example.org`) and generic content (articles, authors, landing pages). Never name a client
  or real site.
- **Out of scope unless the spec changes:** commerce, GraphQL mutations, conversations stored by the host (the admin assistant keeps them in the browser tab),
  web analytics beyond the statistics module's totals, admin-authored scripts, runtime-defined content types, and hard multi-tenant isolation. See
  [01 Vision and scope](docs/spec/01-vision-scope.md#non-goals).

## What to write down, and where

- **The spec changes only when an invariant, an intended behaviour or a decision does**, and then in the same pull request as the code. Write the rule and, where it isn't obvious, the reason. Leave out how
  the code does it, what a phase built, "as built" notes, test names and measurements. When you change a section that has those, take them out.
- **What users see** (a feature, an option, a command) is documented on the website, in the `aronia-website` repository's `seed/docs`.
- **A trap for the next agent** goes into the area's `AGENTS.md`: what to do, in a line or two. This file takes only what holds everywhere.
- **History and measurements** go in the pull request and the commit message, progress in the issue. The exception is what `scripts/perf` writes under `docs/perf`,
  which is committed ([perf](scripts/perf/AGENTS.md)). A plan's file in `docs/plans` is deleted when its work is done, after
  what still holds has moved to the spec or an ADR.

`AgentNotesTests` holds these notes, the docs, the glossary and the admin's DESIGN.md to a size: 16 kB here, 8 for an area's notes, 10 for an ADR, 15 for a plan, 30 for a new spec page, and a limit of its own for each file that was larger. A
file at its limit gets shorter before it gets longer: cut the stale and the obvious from the section you are in. **Never raise a limit or add one to get a change
through**; that is the maintainer's decision. Lower it when a file shrinks; the test asks for that once it is 20 kB too high. Don't start new kinds of documents either: no reports, summaries, research or progress files.

## Rules written more than once

Each of these has several implementations on purpose, held together by shared cases. Change the cases, then every copy
([details](tests/fixtures/AGENTS.md)).

| Rule | Cases in `tests/fixtures` | Copies |
|---|---|---|
| An entry's title | `titles` | core, admin |
| Slugs | `slugs` | core, admin |
| UI language | `languages` | core, admin |
| Visibility group names | `visibility` | core, `client` |
| Safe links | `links` | core, `richtext` |
| Markdown | `richtext/markdown` | core, `richtext` |
| Stega marks; marks in text only | `stega` | core, `preview`, `client`; `Aronia.Razor`, `preview` |
| Addresses for editing on the page | `addresses` | core, `Aronia.Razor`, `preview` |
| Structured data | `jsonld` | core, `client` |
| Page cache limits; protective headers | `cache`; `security` | `client`, `Aronia.Razor` |
| Preview, images, head, rich text | `preview`, `images`, `seo`, `richtext` | npm packages, `Aronia.Razor` |
| Text filters (`startsWith`, `containsText`) | `text-filter` | core, Postgres, SQLite |
| What looks automated | `statistics/bots.json` | core, `client` |
| Admin section names and icons | `admin-sections` | `Aronia.AspNetCore`, admin, `admin-extensions` |

## Build and test

- `dotnet build Aronia.slnx` must finish with zero warnings (warnings are errors). `dotnet test Aronia.slnx` runs the
  unit, generator snapshot and integration tests; on a branch, run only the ones you touch (the gate, below).
- `dotnet build` needs Node (22.13 or later) and pnpm: `src/Aronia.Admin` embeds the build of `packages/admin`, `src/Aronia.Forms` that of
  `packages/forms-admin`, and `src/Aronia.Razor` the build of `packages/razor`. `src/EmbeddedUi.targets` makes all three, only when the package's `dist` is missing or older than the sources
  under `packages/`, and through `scripts/build-embedded-ui.mjs`, whose lock makes builds that run at once take turns over pnpm.
  `src/Aronia.Admin.Demo` uses the same targets for the [admin demonstration](packages/admin/AGENTS.md), shipped as static web assets.
  `-p:BuildEmbeddedUi=false` embeds a `dist` built elsewhere. Never commit built files.
- The npm side is one pnpm workspace (`packages/*` and `samples/web`): `pnpm install`, then `pnpm build` (the
  packages build to `dist/` with `tsc`, the front end with Vite) and `pnpm test` (typecheck + Vitest in each
  project; it needs `pnpm build` first, because the front end typechecks against the packages' `dist/`). Commit
  `pnpm-lock.yaml`.
- Generator output is snapshot-tested. After an intended change to generated code, run the generator tests with
  `ARONIA_UPDATE_SNAPSHOTS=1`, review the `.verified.txt` diff, and commit it.
- A model project's build rewrites its committed `aronia.schema.json`. Commit the manifest with the model change;
  CI builds (`ContinuousIntegrationBuild=true`) fail on a stale manifest and restore in locked mode.
- Committed files that are generated: snapshots, OpenAPI, what `scripts/perf` writes under `docs/perf`, `authoring.gen.ts`, the CLI reference, the sample's skill and codegen output. Never edit them by hand:
  regenerate them (`ARONIA_UPDATE_SNAPSHOTS=1` on their tests, or the command the area's notes name), review the diff and commit it.
- On some Linux setups (rootless Podman, a source-built SDK), set `MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0` in shells that run dotnet (the
  E2E script does), and run `dotnet build-server shutdown` when done.

**The local gate is `scripts/gate.sh`** ([scripts](scripts/AGENTS.md) has the rest):

- **While working**, run the tests you touch (`dotnet test tests/X --filter …`, one Vitest file).
- **Before its review, a branch runs no gate:** the solution builds, the tests of what it changed pass, and the pull request says which ran. Never run
  `scripts/gate.sh`, a whole suite by hand or every E2E script for it. A change to one flow runs that flow (`E2E_ONLY=… scripts/e2e-admin.sh`).
- **A review** relies on those tests and runs only its own probing tests.
- **Approved branches** get one gate together, in `gate/<name>`, run by whoever coordinates, never by an implementer or a reviewer. Nothing goes to
  `main` before it.
- **Never write a gate script or a lock of your own**, and never rename a branch to `gate/…` to get a gate on it.

## Pull requests

Every pull request shows its change; prose alone isn't enough. Put both of these in the description:

- **An overview, in every pull request.** Open with the smallest visual that makes the change clear: a `diff` sketch of a
  call tree, component tree or file layout, pseudocode, or a Mermaid diagram, with a sentence or two beside it. Use
  the `show-me` skill ([.claude/skills/show-me](.claude/skills/show-me/SKILL.md); read the file if your tool doesn't load skills
  from there). GitHub doesn't render HTML files, so use its Markdown forms, or attach a screenshot of the HTML.
- **Screenshots, when anything a person sees changes** (the admin, the host's pages and emails, the preview overlay, the
  sample sites, the starters, the CLI's output): before and after, of the same state at the same size, or only after for something new.
  Add dark mode, a phone or Norwegian where the change differs there. Attach a short video when a still can't show it: motion,
  dragging, a flow over several steps. Take them from the running change, never a mock-up, and look at each one before you attach it.

Good sources for the pictures are Storybook, the admin demonstration's scenes (`?scene=`), and the shots the E2E scripts leave in
`artifacts/`. Never commit them: upload them with `--attach` (`gh pr create`, `gh pr edit` and `gh pr comment` take it, in recent
versions of `gh`), which rewrites the body's references to local files:

```sh
gh pr create --title "…" --body-file body.md --attach before.png --attach after.png   # body.md has ![Before: …](before.png)
```

The repository is public, so pictures show sample content only: no real sites, names, email addresses or tokens. When a
later push changes what a picture or the overview shows, replace it.
