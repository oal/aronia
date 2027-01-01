# Deploy Aronia to production

Configure origins, reverse proxies, blob storage, first-admin bootstrap, and health checks for production.

> **At a glance**
>
> Production needs PostgreSQL 18+ (or SQLite for a small single-process site) and blob storage, with no Redis, message broker, or separate search cluster. Startup validators check all options up front and print every failure in one report before stopping.
>
> - Set `Aronia:Identity:Issuer` outside development or a CMS host [refuses to start](/docs/how-to/deploy#1-set-the-environment-and-public-issuer), and set `Aronia:Sites:{site}:Origin` (per-locale `Locales:{locale}:Origin` for host-per-locale sites) on multi-site hosts, so hostname site selection, canonical links, and sitemaps get absolute URLs.
> - Configure `Aronia:ForwardedHeaders` for your proxy instead of `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, which lets callers spoof IPs, and enable [response compression](/docs/how-to/deploy#compress-responses) at the proxy or CDN.
> - Switch to S3 or Azure in [blob storage](/docs/how-to/deploy#4-choose-blob-storage) for multiple replicas or ephemeral containers, and grant an initial admin role before registering a passkey via [`recovery-link`](/docs/how-to/deploy#5-bootstrap-the-first-administrator) or SMTP.
> - Check `/health/ready` and run `dotnet aronia doctor --env production` to [verify the deployment](/docs/how-to/deploy#8-verify-the-deployment).

A production Aronia deployment requires PostgreSQL 18 or later and a place to store blobs (Amazon S3, an S3-compatible store, Azure Blob Storage, or a persistent disk on a single server). No Redis, message broker, or separate search cluster is needed. For a small single-process site, you can [use a SQLite file](/docs/how-to/sqlite) instead of PostgreSQL.

This guide walks through the configuration needed for any production deployment. For memory-constrained VPS or container hosts, also see [Run Aronia on a small server](/docs/how-to/small-server). Headless hosts can be [published with native AOT](/docs/how-to/native-aot) for faster startup and a smaller image. When upgrading to a new release later, see [Upgrade Aronia](/docs/how-to/upgrading).

Before replacing a running host with a new build, [check the schema before you deploy](/docs/how-to/check-before-deploy). The check runs the new build against the database, inspects the schema plan and every published entry's computed values, and reports anything startup would refuse without serving traffic or writing to the database.

## Production settings checklist

Use this list before going live. Before mapping any endpoint surface, the host runs its startup options validators together (hosting, identity, admin, assistant, rate limits, forwarded headers, site origins, and modules' own validators): if one or more values are invalid, it prints every failure in one startup report and stops. The [configuration reference](/docs/ref/configuration) lists every setting and default.

| Setting | Required? | What happens if it is missing or wrong |
| --- | --- | --- |
| PostgreSQL connection (`ConnectionStrings:aronia`) or `UseSqlite(path)` | Yes | The host has no content store and won't start. |
| `Aronia:Environment` | No, but set it explicitly | Defaults from the ASP.NET Core environment name (`Development`, `Staging`, `Test`, and `Testing` map to their kinds; other names map to `production`). Explicit `Aronia:Environment` accepts the four names (case-insensitively) or their numeric forms `0-3`; any other value fails startup. |
| `Aronia:Identity:Issuer` | Yes outside development for a CMS host (not a site-only host) | Startup stops. OAuth metadata, passkey checks, and invitation and recovery links need the public CMS address. |
| `Aronia:Sites:{site}:Origin` (and `Locales:{locale}:Origin` on a host-per-locale site) | Recommended (required for a host-per-locale site named under `Aronia:Sites` outside development and test) | Without origins, multi-site hostname routing fails, canonical links and sitemaps lack absolute URLs, and pages omit share image tags. On a host serving several sites, outside development, missing keys log one startup warning. A single-site host logs none. A host-per-locale site named under `Aronia:Sites` fails startup outside development and test. See [step 2](/docs/how-to/deploy#2-configure-site-origins-and-indexability). |
| `Aronia:Sites:{site}:Aliases` | No | Alias host names don't redirect to the origin. |
| `Aronia:Sites:{site}:Indexable` | No | Defaults to `true` in `production` and `false` elsewhere, so a staging copy stays out of search engines. |
| `Aronia:Media:BaseUrl` | No | Asset URLs are relative (`/api/query/v1/assets/…`) and `og:image` uses the site's origin, so a headless proxy must forward that path to the CMS. If set, use a publicly reachable URL because `og:image` uses it. See [step 3](/docs/how-to/deploy#3-trust-your-reverse-proxy). |
| `Aronia:ForwardedHeaders:KnownProxies` / `KnownNetworks` | Yes behind a reverse proxy | An invalid address or CIDR network fails startup. Without it, rate limits and sign-in throttles see the proxy's address for every visitor, and outside development the first request carrying an unapplied `X-Forwarded-For`, `X-Forwarded-Proto`, or `Forwarded` header logs one warning naming the sender and the key to set. |
| `Aronia:RateLimits:ExemptNetworks` or a read token | Recommended for a server-rendered front end reading from fixed servers | An invalid CIDR network fails startup. Without either, the first refused anonymous Query API reader logs one warning naming the address, `ExemptNetworks`, and a read token. |
| `Aronia:Access:Grants` or OIDC role mappings | Yes to administer the host | No administrator can sign in. The local developer works only in development. |
| Blob storage (`UseS3Blobs()`, `UseAzureBlobs()`, or a persistent local volume) | Yes for multiple replicas or ephemeral containers | Uploads and transforms are lost or differ between replicas. Local disk works for one node with a persistent volume. |
| `Aronia:Sites:{site}:PreviewUrl` | No | Defaults to the site origin's standard preview route. A headless site with no origin and no `PreviewUrl` has no preview, which the admin reports. An invalid value fails startup. |
| `ARONIA_REVALIDATE_SECRET` on a front end, together with a revalidate webhook | Yes to turn on the page cache | The revalidate endpoint returns `404`, the default page cache is off in development and without a secret, and outside development the adapter logs one warning at the first request naming the variable and `cache: null`. Pass `cache: null` when a CDN caches pages to silence it. |
| `ARONIA_URL` on a TanStack Start or Astro front end | Yes | The built server exits with a message naming the variable. A static Astro build, or one with a prerendered page, needs it while building too. |
| `ARONIA_ALLOWED_HOSTS` in an Astro build | Yes for an Astro production build | Astro's `security.allowedDomains` stays empty instead of listing your hosts. See [Trust your reverse proxy](/docs/how-to/deploy#3-trust-your-reverse-proxy). |

## 1\. Set the environment and public issuer

Outside development, a CMS host refuses to start unless `Aronia:Identity:Issuer` is set (a site-only host, `Aronia:Roles=site`, needs no issuer; see [Site-only hosts](/docs/how-to/site-only-hosts)). This prevents OAuth metadata, passkey relying-party checks, and invitation links from depending on an untrusted `Host` header:

```text
Aronia__Environment=production
Aronia__Identity__Issuer=https://cms.example.com
```

If you run staging or QA environments, assign each a distinct `Aronia:Environment` (`staging` or `test`), and a distinct `Aronia:EnvironmentName` (such as `staging-eu`) whenever two deployments share a kind: the name defaults to the kind, so two `staging` hosts without one share one identity. Aronia stamps that identity into the database on first startup.

> **Warning: A production host does not pause outbound work on a restored database**
>
> Restoring a production backup into a non-production environment puts the copy into **restored mode** until you run `dotnet aronia env adopt`. A host configured as `production` still detects a restored database, but keeps outbound work on. See [What restored mode holds back](/docs/how-to/backups#what-restored-mode-holds-back) for the list and how to adopt the copy.

## 2\. Configure site origins and indexability

Site hostnames are always configured via environment settings rather than in code or the database:

```text
Aronia__Sites__main__Origin=https://www.example.com
Aronia__Sites__main__Aliases__0=example.com
Aronia__Sites__main__Indexable=true
```

- `Origin` is the canonical public origin used for absolute URLs, `sitemap.xml`, canonical links, and `GET /api/query/v1/resolve?url=`.
- `Aliases` redirect to `Origin` with `308 Permanent Redirect`.
- `Indexable` defaults to `true` only when `Aronia:Environment=production` and `false` everywhere else, so staging sites emit `noindex` and disallow crawling automatically.

At startup outside `development`, the host logs one warning naming the settings whose connections may go unencrypted beyond a private network: for example a sync source or webhook on `http`, SMTP with `Security` set to `none`, or a PostgreSQL connection string without `SSL Mode=Require` or stricter. Loopback and private addresses are left out.

For sites using `UrlStrategy.HostPerLocale`, configure origins per locale instead (`Aronia__Sites__main__Locales__en__Origin=https://www.example.com` and `…__nb__Origin=https://www.example.no`).

When a host serves multiple sites, set an `Origin` for every site in each environment. Outside development, the host logs a single startup warning naming each missing key (`Aronia:Sites:{site}:Origin`, or `Aronia:Sites:{site}:Locales:{locale}:Origin` on a host-per-locale site).

The host still starts so API-only hosts can run without origins, but without them a front end cannot select sites by hostname, canonical links and sitemaps lack absolute URLs, and pages have no share image tags. A host-per-locale site configured under `Aronia:Sites` without every locale's origin still fails startup outside development and test; an unnamed host-per-locale site only logs the warning.

## 3\. Trust your reverse proxy

Aronia's rate limits and sign-in throttles track client IP addresses. Behind Traefik, nginx, Caddy, or a cloud load balancer, configure `Aronia:ForwardedHeaders` with your proxy's IP or network so the host accepts `X-Forwarded-For` and `X-Forwarded-Proto` only from trusted proxies:

```text
Aronia__ForwardedHeaders__KnownProxies__0=10.0.0.10
Aronia__ForwardedHeaders__KnownNetworks__0=172.20.0.0/14
```

> **Warning: Do not use ASPNETCORE\_FORWARDEDHEADERS\_ENABLED=true**
>
> ASP.NET Core's `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` clears known proxies and trusts `X-Forwarded-For` from any caller, allowing clients that can reach the container to spoof IP addresses and bypass rate limits. Configure `Aronia:ForwardedHeaders` instead.

Your proxy must overwrite `Host` with the public hostname, because site selection, preview routes, and page cache keys depend on `Host`. `X-Forwarded-Host` is ignored by default; set `Aronia:ForwardedHeaders:ForwardHost=true` only when every proxy overwrites it too.

On a headless front end, asset URLs are relative by default (`/api/query/v1/assets/…`), so share images (`og:image`) use the site's origin. Either forward `/api/query/v1/assets/…` to the CMS in your reverse proxy, or set `Aronia:Media:BaseUrl` to a publicly reachable URL (`aronia dev` and Aspire set it to the CMS's local address). A Razor host serves assets under `/__aronia`, so it needs neither.

### Compress responses

Neither the JavaScript starters (`web/`) nor Aronia's Astro and TanStack Start adapters compress responses, and a Razor host has no response compression middleware. For Razor sites, static files served through `MapStaticAssets()` get precompressed Brotli and gzip variants that the host selects by `Accept-Encoding`; HTML pages and API responses still go out uncompressed. Enable compression at the reverse proxy or CDN.

> **Warning: Do not compress before aroniaHandler in TanStack Start**
>
> Do not compress responses inside a TanStack Start app before `aroniaHandler`: the handler cannot inspect a compressed page, so it sends the response without `contentSecurity`'s policy. It still adds a `Content-Security-Policy` with only `frame-ancestors`, including any configured `frameAncestors` and preview admin origin.

With Caddy:

```text
example.com {
    encode zstd gzip
    reverse_proxy 127.0.0.1:8080
}
```

With nginx:

```text
server {
    listen 443 ssl;
    server_name example.com;
    gzip on;
    gzip_vary on;
    gzip_types text/css text/javascript application/javascript application/json application/xml image/svg+xml;
    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;
    }
}
```

For an Astro front end, set `ARONIA_ALLOWED_HOSTS` in the build environment to the comma-separated public hostnames (include the port if it is not the scheme's default). The template's `astro.config.mjs` passes this list to Astro's `security.allowedDomains`, which is empty by default. Never set `security.allowedDomains` to `[{}]`. A bare `{}` trusts `X-Forwarded-Host` from any caller, which lets a visitor poison a `Host`\-keyed cache with another host's page. See [Which site a request is for](/docs/ref/js/client#which-site-a-request-is-for) for how Astro's probe host and the `Host` header interact.

If you also put a CDN in front of the proxy, see [Put a CDN in front](/docs/how-to/cdn) to preserve visitor IP addresses and purge cached pages on publish.

## 4\. Choose blob storage

In `Program.cs`, switch from local filesystem storage to object storage whenever you run multiple replicas or ephemeral containers:

```csharp
// S3 or S3-compatible (R2, MinIO, DigitalOcean Spaces): package Aronia.Blobs.S3
cms.UseS3Blobs();

// Azure Blob Storage: package Aronia.Blobs.Azure
cms.UseAzureBlobs();
```

Configure `Aronia:Blobs:S3` (at minimum `Bucket`, using IAM roles or `ServiceUrl`, `AccessKey`, and `SecretKey`) or `Aronia:Blobs:Azure` (`Container` plus `ServiceUri` for Managed Identity or `ConnectionString`). On a single-node Docker host, `UseFileSystemBlobs("/data/blobs")` backed by a persistent volume works with no extra services.

See [Store uploads in S3 or Azure Blob Storage](/docs/how-to/blob-storage) for package setup, required permissions, and migrating existing files off disk.

ASP.NET Core Data Protection keys and cursor signing keys are stored in the database by default, so sessions and preview grants survive restarts and work across replicas without extra configuration.

## 5\. Bootstrap the first administrator

Grant the initial administrator role in configuration using a plain grant key (Kubernetes and some shells disallow `@` in environment variable names):

```text
Aronia__Access__Grants__owner__User=admin@example.com
Aronia__Access__Grants__owner__Roles__0=admin
```

Next, register the administrator's first passkey:

- **Without SMTP:** Run the host's `recovery-link` command inside the container to print a single-use passkey registration link valid for 24 hours:

  ```sh
  docker exec <cms container> dotnet MySite.Cms.dll recovery-link admin@example.com
  ```

  Open the printed URL in a browser to register a passkey. On [SQLite storage](/docs/how-to/sqlite), stop the host before running the command because only one process can open the database. You can invite teammates later from `/admin` → People or with `dotnet aronia users invite teammate@example.com --role editor --link`.
- **With SMTP:** Configure `Aronia:Email:From` and `Aronia:Email:Smtp:*` (`Host`, `Port`, `UserName`, `Password`). Visit `/admin`, request a recovery link for `admin@example.com`, and follow the emailed link.
- **For CI or scripts:** Once signed in, create a personal access token with `dotnet aronia token create ci` or an OAuth service client with `dotnet aronia clients create ci --role editor`. To print a token from the server before anyone has signed in, add a custom CLI command to `Program.cs` (similar to `recovery-link`) that calls `app.Services.IssueUserTokenAsync(userId, name, scopes)`.

For enterprise SSO, configure an OIDC provider under `Aronia:Identity:Providers:{name}` and optionally set `Aronia:Identity:BuiltInUsers=false` for OIDC-only sign-in. See [Configuration](/docs/ref/configuration) for all identity and approval settings, and [Sign in with your identity provider](/docs/how-to/sso) for a full walkthrough.

## 6\. Wire up preview and front-end revalidation

Each site previews at its **preview URL**, which defaults to its origin (`Aronia:Sites:{site}:Origin`) plus `/__aronia/preview?path=/#token={token}`. The admin preview, MCP preview links, `dotnet aronia cs preview`, and the assistant all open this URL. Set `Aronia:Sites:{site}:PreviewUrl` only if previews are served at a different URL (see [Live preview](/docs/topics/preview)).

- **In-process Razor (`Aronia.Razor`):** Preview and click-to-edit work on the host with no extra configuration because the site's origin is where previews run.
- **Headless front end (Astro, TanStack Start, React):**
  1. Ensure the site's `Origin` points to the front end so preview links open there. If previews run on a separate host, set `Aronia:Sites:{site}:PreviewUrl` (for example, `https://preview.example.com`).
  2. Register a revalidation webhook pointing at `https://www.example.com/__aronia/revalidate` (`dotnet aronia webhooks create revalidate --kind revalidate --url https://www.example.com/__aronia/revalidate`) and set the printed signing secret as `ARONIA_REVALIDATE_SECRET` on the front end.
  3. If your front end calls the Query API from a fixed IP range, add that range to `Aronia:RateLimits:ExemptNetworks` or authenticate reads with a read token (`arr_…`).
  4. If you use GraphQL, run [`dotnet aronia graphql register`](/docs/ref/cli#aronia-graphql-register-manifest) in your deployment pipeline before rolling out the new front end.

### Allow scripts from other sites

The starters send a `Content-Security-Policy` with every page, so the browser blocks scripts from other sites and logs each one in its console. To add an analytics script or a video player, list its address in one place:

| Front end | Where |
| --- | --- |
| Razor | `site.ContentSecurity` in `Program.cs` |
| TanStack Start | `contentSecurity` in `web/src/server.ts` |
| Astro | `contentSecurity` in `web/astro.config.mjs` |

For example, in TanStack Start:

```ts
const aronia = aroniaHandler({
  contentSecurity: {
    scripts: ["https://plausible.io"],
    connect: ["https://plausible.io"], // where the script sends its data
    frames: ["https://www.youtube-nocookie.com"], // what pages may embed
  },
  frameAncestors: ["https://partner.example.com"], // who may embed your pages
});
```

Test the change in a production build, because development allows more. [The site's own headers](/docs/how-to/cms-hostname#the-site-s-own-headers) describes the full policy and what it doesn't cover.

## 7\. Split roles when scaling (optional)

By default, a single container runs both `web` and `worker` roles (`Aronia:Roles=web,worker`). You can split roles across separate deployments using the same image (except on [SQLite storage](/docs/how-to/sqlite), where one process runs all roles):

| Setting | What it runs |
| --- | --- |
| `Aronia__Roles=web` | Horizontally scaled API, admin, and Razor rendering pods without background worker loops. |
| `Aronia__Roles=worker` | Dedicated background worker for scheduled publishes, chunked plan runs, event handlers, webhooks, jobs, and search indexing. |
| `Aronia__Roles=site` | Read-only `Aronia.Razor` front-end host that serves only the public website (no CMS surfaces at the top level: `/admin`, `/api`, or `/mcp`; the Query API and health checks live under `/__aronia`) and can connect with a read-only PostgreSQL user. See [Serve the site from site-only hosts](/docs/how-to/site-only-hosts). |

## 8\. Verify the deployment

1. Check readiness via the built-in health probes:
   - `GET /health/live`: Process is alive.
   - `GET /health/ready`: Startup completed, the database is reachable, the schema is applied, and no event consumer is lagging. Returns `503` if any check fails, including when a consumer's oldest pending event exceeds `Aronia:Health:MaxOutboxLag` (10 minutes by default). Consumers waiting on external services (such as a vector indexer calling an embedding provider) report degraded instead and stay ready.

   A host with a schema plan to apply waits for a long publish on the older host to finish before it is ready. Give your orchestrator's startup probe or deploy timeout room for that. See [Applying plans and rolling deploys](/docs/topics/schema-migrations).
2. Run the diagnostic check from your workstation against the deployed environment:

   ```sh
   dotnet aronia login --env production
   dotnet aronia doctor --env production
   ```

   `doctor` verifies reachability, sign-in, schema status, site origins, event-consumer lag, parked handler failures, and preview URLs.

For a complete Docker Compose example running PostgreSQL 18 or later and an `Aronia.Razor` host behind a reverse proxy on a single machine, see [the example `docker-compose.yml` in this site's repository](https://github.com/oal/aronia-website/blob/main/docker-compose.yml).

Source: https://getaronia.com/docs/how-to/deploy
