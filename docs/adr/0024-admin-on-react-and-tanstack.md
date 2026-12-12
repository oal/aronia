# The admin and the review UI are React with TanStack

The admin panel (after v1, with its own specification) and M8's review and approval web UI (a changeset's diff with
rendered rich text, approve and reject with step-up) need one front-end technology, chosen before either is started
(the roadmap's open question 1). We chose **React with TanStack** (TanStack Router and Query, built with Vite) over
Blazor.

The trade-off: Blazor would keep the whole product in one language, and the people who build Aronia know .NET best.
But everything Aronia ships for front ends is already TypeScript and React: `@aronia-cms/client` (the typed query
builder), `@aronia-cms/richtext` (the AST, `toHtml`, Markdown), `@aronia-cms/preview` (the overlay and `editable` attributes)
and `@aronia-cms/react` (`RichText`, `Image`), and the starter is TanStack Start. The admin renders the same rich text, the
same preview and the same visual-editing protocol (`aronia:focus`, `aronia:highlight` between the admin and the
preview iframe); in React it reuses those packages instead of reimplementing them in C#, and the review UI's
"rendered rich text" is `@aronia-cms/react`'s renderer, so a reviewer sees what the site will show. The operation catalog
already produces a typed TypeScript surface (OpenAPI, codegen), so the admin needs no second client. Blazor
WebAssembly's download size and start-up, and Blazor Server's per-user circuits (stateful, which v0 already avoids
outside MCP sessions), weigh against it for a panel that should load fast and scale with the host.

## Considered options

- **Blazor (WebAssembly or Server):** one language and shared C# types, but a second implementation of rich text,
  preview and the editing protocol, a large first download (WebAssembly) or stateful circuits (Server), and a smaller
  pool of editor UI components.
- **React with TanStack (chosen):** the same stack as the front-end packages and the starter;
  TanStack Router's typed routes and Query's caching fit an API-first panel.
- **Another SPA framework (Svelte, Vue):** no reuse of `@aronia-cms/react`, and nothing else in Aronia uses it.

## Consequences

- The admin and the review UI ship as a **static bundle** (HTML, JS and CSS built at release time) that the host
  serves, with no Node process at run time. They talk to the **Authoring API only** (and the Query API through preview
  tokens for previews), with the user's own OAuth tokens, so they can do nothing the CLI and MCP can't, and every rule
  stays in the domain core.
- Their source lives in the npm workspace (`packages/` or an `admin/` project beside it), built and tested with the
  rest (`pnpm build`, `pnpm test`); the .NET package that serves the bundle embeds the built files.
- Contributors to the admin need TypeScript and React as well as C#. The domain stays in C#: the admin holds no rules.

## As built (M8-C)

The review UI is `packages/admin` (private; Vite, React, TanStack Router and Query) on `@aronia-cms/client/authoring`,
whose types and routes are generated from the committed OpenAPI document, so the catalog stays the one definition of
every operation. `Aronia.Admin` embeds the build as resources (not static web assets: one `AddAdmin()` works in any
host without a `wwwroot` or middleware ordering) and serves it at `/admin`. `Aronia.Admin`'s
build runs `packages/admin`'s (so building from source needs Node and pnpm) and embeds its output. Until December 2026
the bundle was committed instead, to keep Node out of the .NET build; it was dropped because each change added about
0.6 MB to the history, conflicted on every merge and couldn't be reviewed. Rich text is rendered by `@aronia-cms/react`'s `RichText`.
