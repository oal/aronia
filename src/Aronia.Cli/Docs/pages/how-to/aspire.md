# Run with Aspire

Start the host, its database, the seed, codegen, and the front end from an Aspire AppHost, and wire your own services to them.

> **At a glance**
>
> Template projects include an Aspire AppHost that runs the same local stack as `dotnet aronia dev` with logs, traces, and metrics in the Aspire dashboard. You can start it with `aspire run` or plain `dotnet run`.
>
> - Set `ASPIRE_CONTAINER_RUNTIME=podman` if you use Podman before you [start it](/docs/how-to/aspire#start-it); with SQLite storage, no database container starts.
> - Use `AroniaResourceOptions` and the returned `AroniaResources` from [`AddAronia`](/docs/how-to/aspire#what-addaronia-adds) to toggle seeding or codegen and pass extra environment variables to the host.
> - Call `WithAronia(aronia, site: ...)` when you [wire a front end](/docs/how-to/aspire#wire-a-front-end) so preview links and revalidation webhooks connect automatically; omit `site` and previews will not route to it.
> - Keep in mind how Aspire is [compared with `dotnet aronia dev`](/docs/how-to/aspire#compared-with-dotnet-aronia-dev): they use separate PostgreSQL volumes, and on SQLite you must run only one at a time.

Projects created with `aronia new` include an Aspire AppHost alongside the CMS host. Running `aspire run` starts the same local stack as `dotnet aronia dev` using resources from `Aronia.Aspire.Hosting`, with logs, traces, and metrics in the Aspire dashboard. For a default PostgreSQL project with a front end, that stack includes a PostgreSQL container with a persistent volume, the host, seeding an empty database, codegen, and the front end. SQLite projects have no PostgreSQL container, and Razor or headless projects have no front end.

The examples below use the `Example` project from [Create a project](/docs/tutorial/create-a-project). Substitute your own project names where needed.

## Start it

You need Podman or Docker unless your project uses [SQLite storage](/docs/how-to/sqlite). Start the AppHost using the Aspire CLI, or use `dotnet run` directly. The AppHost fetches the dashboard package from NuGet, so the Aspire CLI is optional:

```sh
aspire run
# or
dotnet run --project Example.AppHost
```

If you use Podman, set `ASPIRE_CONTAINER_RUNTIME=podman` before starting. By default, the template opens the dashboard at `http://localhost:15180` (configured in the AppHost's launch profile), runs the CMS host on `http://localhost:5180`, and runs the front end on `http://localhost:5181`.

## The template's AppHost

`Example.AppHost/AppHost.cs` depends on the front end you chose. With TanStack Start:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var aronia = builder.AddAronia<Projects.Example_Cms>("cms");

builder.AddViteApp("web", "../web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.Port = aronia.WebPort)
    .WithAronia(aronia, site: "main");

builder.Build().Run();
```

With Astro, the front end uses `builder.AddJavaScriptApp("web", "../web").WithNpm(install: true).WithHttpEndpoint(port: aronia.WebPort, env: "PORT")`, followed by the same `WithAronia` call. For a Razor site or a headless API without a front end, no front end is registered and codegen is turned off because no TypeScript types need to be generated. The host is still registered, and seeding still runs when the database is empty, with `cms-tools` added when `Cli` is unset:

```csharp
builder.AddAronia<Projects.Example_Cms>("cms", new AroniaResourceOptions { Codegen = false });
```

`Projects.Example_Cms` is the class Aspire generates for the host project. Dots in a project name become underscores, so `Acme.Site` gives `Projects.Acme_Site_Cms`.

## What `AddAronia` adds

`builder.AddAronia<TProject>(name, options)` adds these resources, named after `name` (`cms` in the template):

| Resource | What it is |
| --- | --- |
| `cms-postgres` | A PostgreSQL container using `PostgresTag` (`18`), with a named volume (`{AppHost name}-cms-pgdata`, or `example-apphost-cms-pgdata` here) mounted at `/var/lib/postgresql`. Aspire stores the generated password in the AppHost's user secrets so the volume persists across runs. |
| `cms-db` | Its database, `aronia`, passed to the host as `ConnectionStrings:aronia`. |
| `cms` | The host project. It waits for the database and becomes ready when `/health/ready` responds. |
| `cms-tools` | `dotnet tool restore` in the project root, so the seed and codegen tasks find the local `aronia` tool. Omitted when `Cli` is set, or when `Seed` and `Codegen` are both off. |
| `cms-seed` | `aronia seed --if-empty --text`, run once the host is ready. It applies the plan only when the database has no entries. |
| `cms-codegen` | `aronia codegen --watch`, which rewrites the front end's `aronia.gen.ts` when the model changes. |

When using [SQLite storage](/docs/how-to/sqlite) (`"storage": "sqlite"` under `dev` in `aronia.json`), `cms-postgres` and `cms-db` are omitted and no container starts. The host opens its database file directly.

`AddAronia` also configures two settings on the host:

- `Aronia:Authoring:DevelopmentToken`: a development token starting with `aru_dev_`, regenerated on every run. The seed task uses it, while the CLI signs in directly as the local developer over loopback.
- `Aronia:Media:BaseUrl`: set to the host's endpoint so asset URLs are absolute and a front end on another port can load them.

The seed task runs from the project root on each start with `--if-empty`. It applies the plan configured under `seed` in `aronia.json` only when the database has no entries. Deleted entries count as entries, so deleting everything on purpose does not bring the starter content back. When the database has content, the task skips the seed, logs the command that applies the plan, and leaves local edits alone. To apply the plan again, run `dotnet aronia seed`, or pass `--if-empty` to skip when the database has content.

### Options

Pass `AroniaResourceOptions` to customize what `AddAronia` adds:

| Option | Default | What it does |
| --- | --- | --- |
| `ProjectRoot` | The AppHost's parent folder | Where `aronia.json`, the seed plan, and the local tool manifest are located. |
| `PostgresTag` | `18` | The `postgres` image tag. Aronia needs PostgreSQL 18 or later. |
| `Seed` | `true` | Apply the seed plan once the host is ready, only when the database is empty. |
| `Codegen` | `true` | Run `aronia codegen --watch`. |
| `Cli` | The local tool | The `aronia` executable used by seed and codegen (absolute or relative to the project root, such as a CLI built from source). Without it, they run `dotnet aronia` after `dotnet tool restore`. |

```csharp
var aronia = builder.AddAronia<Projects.Example_Cms>("cms", new AroniaResourceOptions
{
    Seed = false,      // start from an empty database
    Codegen = false,
});
```

### What it returns

`AddAronia` returns an `AroniaResources` object for wiring other resources to the host:

| Member | What it is |
| --- | --- |
| `Host` | The host's resource builder, for adding environment variables or references. |
| `Database` | The database resource, for other services that need the connection string. |
| `Endpoint` | The host's `http` endpoint. |
| `WebPort` | The front end's port from `aronia.json` (see [Ports](/docs/how-to/aspire#ports)). |
| `DevelopmentToken`, `DevelopmentTokenValue` | The token's generated value as a parameter, and the full token (`aru_dev_…`) in the format expected by the host and `ARONIA_TOKEN`. |
| `RevalidateSecret`, `RevalidateSecretValue` | The same for the revalidate webhook's secret (`whsec_…`). |
| `ProjectRoot` | The project root from which `aronia.json` was read. |

> **Note: Accessing Database throws on SQLite**
>
> With SQLite storage, there is no Postgres resource. The host opens its database file directly, and accessing `Database` throws an `InvalidOperationException`.

For example, to pass [vector search](/docs/how-to/semantic-search) settings to the host without storing them in `appsettings.json`:

```csharp
aronia.Host
    .WithEnvironment("Aronia__Search__Vector__Provider", "ollama")
    .WithEnvironment("Aronia__Search__Vector__Model", "nomic-embed-text")
    .WithEnvironment("Aronia__Search__Vector__Dimensions", "768");
```

The host must also call `AddVectorSearch()` in `Program.cs` for these settings to take effect. The template host does not call it by default.

## Ports

Ports are configured in `aronia.json`, which `dotnet aronia dev` and the CLI also read:

```json
{
  "environments": {
    "local": { "url": "http://localhost:5180" }
  },
  "dev": { "host": "Example.Cms", "web": "web", "webPort": 5181 }
}
```

The host listens on the port from `environments.local.url`, overriding its launch profile.

> **Note: A non-loopback local URL is ignored**
>
> If `environments.local.url` is not a loopback address, `AddAronia` ignores it and the host keeps its launch profile port.

The front end uses `dev.webPort` (`5181` by default) via `aronia.WebPort`. Pass this value to the front end's HTTP endpoint, as the template does, so the site's origin and preview URL match.

To change the host port, update it in `aronia.json`, the host's launch profile (used by plain `dotnet run`), `.mcp.json`, and the front end's development fallback for `ARONIA_URL`. To change `dev.webPort`, update only `aronia.json`, plus any site origins you configured manually. The Aspire dashboard port is configured in the AppHost's launch profile. PostgreSQL uses a dynamic port chosen by Aspire. Copy its connection string from the `cms-db` resource in the dashboard.

## Wire a front end

`WithAronia` connects a front-end resource to the host:

```csharp
builder.AddViteApp("web", "../web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.Port = aronia.WebPort)
    .WithAronia(aronia, site: "main");
```

The front end receives these environment variables:

- `ARONIA_URL`: the host's endpoint, for server-side reads.
- `ARONIA_REVALIDATE_SECRET`: the signing secret for the revalidate webhook.
- `ASTRO_TELEMETRY_DISABLED=1`: disables Astro's anonymous telemetry (ignored by other front ends).
- `ARONIA_READ_TOKEN`: set when you pass `readToken`.

The front end starts once the host is ready, and the host receives:

- A [revalidate webhook](/docs/topics/webhooks) (`Aronia:Webhooks:Endpoints:{sanitized resource name}` with `Kind=revalidate`), which posts to `{front end}/__aronia/revalidate` (override the path with `revalidatePath`).
- When `site` is passed, `Aronia:Sites:{site}:Origin` and `Aronia:Sites:{site}:PreviewUrl` are set to the front end's address. This makes canonical and `hreflang` links absolute, and routes the admin preview, MCP preview links, and `dotnet aronia cs preview` to the front end. For host-per-locale sites, also pass `locale` (for example, `WithAronia(aronia, site: "main", locale: "en")`) to set `Aronia:Sites:main:Locales:en:Origin` and `PreviewUrl`. Other locales still resolve by path until you configure separate origins for them.

> **Note: Without site, previews do not route to this front end**
>
> Without `site`, previews do not route to this front end.

Because `WithAronia` sets an origin and preview URL for only the named site, pass `site` for the primary site and configure additional sites in `appsettings.Development.json` using host names such as `docs.localhost` at the same port (see [Add a second site](/docs/how-to/add-a-site)).

Use `endpointName` if your front end's HTTP endpoint is not named `http`. To authenticate front-end reads with a read token instead of reading anonymously, pass a secret parameter as `readToken`:

```csharp
var readToken = builder.AddParameter("read-token", secret: true);

builder.AddViteApp("web", "../web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.Port = aronia.WebPort)
    .WithAronia(aronia, readToken: readToken, site: "main");
```

Create the token with `dotnet aronia op tokens.create kind=read name=web site=main` and store its value in the AppHost's user secrets under `Parameters:read-token`.

Each wired front end gets its own webhook keyed by its sanitized resource name (lowercased, with every non-ASCII-alphanumeric character replaced by `-`), so multiple front ends can revalidate independently.

## Sign in through an identity provider

By default, the host's remote MCP server (`/mcp`) signs in as the local developer. To [sign in with your identity provider](/docs/how-to/sso) instead, pass its authority URL, client ID, and optional client secret:

```csharp
var aronia = builder.AddAronia<Projects.Example_Cms>("cms")
    .WithOidc("https://login.example.com", "aronia", builder.AddParameter("oidc-secret", secret: true));
```

This sets `Aronia:Identity:Oidc:Authority`, `ClientId`, and (when the secret parameter is provided) `ClientSecret` on the host. See [Security](/docs/topics/security) for what authenticated users can do.

## Compared with `dotnet aronia dev`

Both tools read the same `aronia.json` and start the same stack, so either works for local development.

|  | `aspire run` | `dotnet aronia dev` |
| --- | --- | --- |
| Needs | The AppHost project | Only the CLI |
| PostgreSQL | Container `cms-postgres` on a port Aspire picks, volume `{AppHost name}-cms-pgdata` | Container `aronia-dev-{folder}` on `127.0.0.1:55432` (`--pg-port`, or `dev.pgPort` in `aronia.json`, with `--pg-port` winning over it), volume `aronia-dev-{folder}-pgdata` |
| The host | An Aspire project resource | `dotnet watch`, which applies code changes on save (hot reload or restart) |
| Front end | Any resource wired with `WithAronia` | `npm run dev` in `dev.web`, after `npm install` when needed (`--no-web` skips it) |
| Site origin and preview URL | `WithAronia(…, site:)` | Set for a model with exactly one site |
| Codegen | `Codegen` option | Enabled when `aronia.json` has `codegen.output` |
| Agent files | Not touched | Keeps existing skill copies in `.claude/skills/aronia` and `.agents/skills/aronia`, and the `AGENTS.md` block, in sync with the host when present and unedited. Creates no missing files. |
| Output | The Aspire dashboard with logs, traces, and metrics per resource | One terminal, with each process's lines prefixed (`[host]`, `[web]`) |

> **Warning: Aspire and dotnet aronia dev use separate PostgreSQL volumes**
>
> Because `aspire run` and `dotnet aronia dev` store PostgreSQL data in separate volumes, content created in one does not appear in the other, though each fresh volume is seeded separately. With SQLite storage, both tools open the host's local database file directly, so run only one at a time.

Press `Ctrl+C` to stop either tool without deleting its volume.

Use Aspire when you want the dashboard or need to run other services, such as a queue or a second API, in the same AppHost. Use `dotnet aronia dev` when you prefer not to maintain an AppHost or want hot reload on file changes.

Source: https://getaronia.com/docs/how-to/aspire
