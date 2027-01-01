# Create a project

Install the template, start the dev loop, and tour the generated solution.

> **At a glance**
>
> Aronia runs inside your ASP.NET Core app and stores content in Postgres, or in a SQLite file for a small site. Local development with Postgres requires Podman or Docker, and a headless front end requires Node.js.
>
> - Pick `--frontend` (`tanstack`, `astro`, `razor`, or `none`) and pass `--skill` when you [install the template](/docs/tutorial/create-a-project#install-the-template) so coding agents get the project skill.
> - Run `dotnet aronia dev` (or `aspire run`) to [start the dev loop](/docs/tutorial/create-a-project#start-the-dev-loop) on `http://localhost:5180` (and `5181` for a headless front end), with no local sign-in required.
> - Run `git init` and commit everything, including `aronia.schema.json` and `aronia.graphql` and, for headless sites, `web/src/aronia.gen.ts`, from the [project layout](/docs/tutorial/create-a-project#project-layout), and add `dotnet aronia codegen --check` to CI, since committing alone does not check `aronia.gen.ts`.
> - If a port is busy or the host refuses to start after editing the starter model, see [Fix a local host that does not start](/docs/how-to/troubleshoot-aronia-dev) for custom port flags and `dotnet aronia dev --reset`.

Aronia runs as a library inside your own ASP.NET Core app. It stores content in Postgres, or in [a SQLite file](/docs/how-to/sqlite) for a small site. Local development with Postgres requires Podman or Docker, and a headless front end requires Node.js. The project template sets up the content model, the host, the front end, and starter content.

## Install the template

Install the template package and scaffold a new project. Choose a front end with `--frontend`: `tanstack` (the default), `astro`, `razor`, or `none`. With `none`, you get the host, the model, and the tests, and no front end. Razor renders inside the host and does not need Node.js.

Every project includes [`.mcp.json` to connect coding agents to the host's MCP server](/docs/how-to/connect-an-mcp-client). Add `--skill` to include the agent skill in `.claude/skills/aronia`, which this tutorial uses.

The project starts with one page type and two pages. Pass `--starter blog` for a full starter blog to explore instead, or `--storage sqlite` to store content in [a SQLite file](/docs/how-to/sqlite) instead of Postgres. This tutorial uses neither:

> **TanStack Start**
>
> ```sh
> dotnet new install Aronia.Templates@0.1.0-preview.27
> dotnet new aronia -n Example --skill
> cd Example
> dotnet tool restore
> ```

> **Astro**
>
> ```sh
> dotnet new install Aronia.Templates@0.1.0-preview.27
> dotnet new aronia -n Example --frontend astro --skill
> cd Example
> dotnet tool restore
> ```

> **Razor**
>
> ```sh
> dotnet new install Aronia.Templates@0.1.0-preview.27
> dotnet new aronia -n Example --frontend razor --skill
> cd Example
> dotnet tool restore
> ```

## Start the dev loop

> **TanStack Start and Astro**
>
> One command starts the local stack: Postgres in a container with a persistent volume, the CMS host under `dotnet watch`, the starter seed when the database is empty, TypeScript codegen in watch mode, and the front-end dev server (running `npm install` on the first start).
>
> ```sh
> dotnet aronia dev        # or: aspire run
> ```
>
> The host listens on `http://localhost:5180`, with the admin UI at `/admin`. The front end runs on `http://localhost:5181`. Open the front end in your browser to see the starter page seeded from `seed/plan.yaml`.

> **Razor**
>
> One command starts the local stack: Postgres in a container with a persistent volume, the CMS host under `dotnet watch`, and the starter seed when the database is empty. The host renders the site itself, so there is no separate front-end server.
>
> ```sh
> dotnet aronia dev        # or: aspire run
> ```
>
> The host listens on `http://localhost:5180`, with the site at `/` and the admin UI at `/admin`. Open the site in your browser to see the starter page seeded from `seed/plan.yaml`.

## Check the setup

Leave `aronia dev` running and open a second terminal to verify that everything is wired up:

```sh
dotnet aronia doctor
```

You don't need to sign in locally. Against a development host, the CLI authenticates as the local developer on first use without a password.

## Project layout

> **TanStack Start**
>
> ```text
> Example.Model/      content types, aronia.schema.json, aronia.graphql
> Example.Cms/        the host (Program.cs)
> Example.Tests/      integration tests on a real Postgres
> Example.AppHost/    the Aspire app model
> web/                the front end (TanStack Start, with npm)
> seed/plan.yaml      the starter content
> aronia.json         environments, codegen, and the dev loop
> Example.slnx        the solution
> .config/            the aronia CLI as a local tool
> .claude/, .mcp.json the agent skill and the MCP server, for coding agents
> ```

> **Astro**
>
> ```text
> Example.Model/      content types, aronia.schema.json, aronia.graphql
> Example.Cms/        the host (Program.cs)
> Example.Tests/      integration tests on a real Postgres
> Example.AppHost/    the Aspire app model
> web/                the front end (Astro, with npm)
> seed/plan.yaml      the starter content
> aronia.json         environments, codegen, and the dev loop
> Example.slnx        the solution
> .config/            the aronia CLI as a local tool
> .claude/, .mcp.json the agent skill and the MCP server, for coding agents
> ```

> **Razor**
>
> ```text
> Example.Model/      content types, aronia.schema.json, aronia.graphql
> Example.Cms/        the host, which renders the site too:
>   Program.cs          the host's setup, with AddRazorSite<App>()
>   App.razor           the document around every page
>   Layouts/            the layout (MainLayout.razor)
>   Templates/          a component per page type
>   wwwroot/            CSS and other static files
> Example.Tests/      integration tests on a real Postgres
> Example.AppHost/    the Aspire app model
> seed/plan.yaml      the starter content
> aronia.json         environments and the dev loop
> Example.slnx        the solution
> .config/            the aronia CLI as a local tool
> .claude/, .mcp.json the agent skill and the MCP server, for coding agents
> ```

Every Aronia project has four main pieces:

- **The model**: content types declared as C# records. Building the project writes `aronia.schema.json` alongside them.
- **The host**: an ASP.NET Core app calling `AddAronia(...)` and `MapAronia()`.
- **The front end**: any server-rendering framework, or in-process Razor (see [Front ends](/docs/topics/front-ends)). The template ships with TanStack Start, Astro, Razor, and `none` options. With `none`, the project has no front end.
- **The seed**: a [plan](/docs/topics/plans) file defining the initial content for a fresh database.

> **Tip: Commit the generated files**
>
> The template does not initialize a Git repository, so run `git init` first. Commit everything, including `aronia.schema.json`, `aronia.graphql`, and, with a headless front end, the generated `web/src/aronia.gen.ts`. The template ships no CI workflow. With `ContinuousIntegrationBuild=true` in CI, a stale `aronia.schema.json` or `aronia.graphql` fails the build. Add `dotnet aronia codegen --check` to CI to fail on a stale `web/src/aronia.gen.ts`.

If `dotnet aronia dev` reports a conflict or a busy port, or the host will not start after a model change, see [Fix a local host that does not start](/docs/how-to/troubleshoot-aronia-dev).

Next, you will [add a custom content type](/docs/tutorial/model-a-content-type) to the model.

Source: https://getaronia.com/docs/tutorial/create-a-project
