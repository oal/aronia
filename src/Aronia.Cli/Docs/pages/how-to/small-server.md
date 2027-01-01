# Run Aronia on a small server

Tune the host and Postgres to run comfortably within a few hundred megabytes of RAM.

> **At a glance**
>
> Default .NET, Npgsql, and Postgres settings assume plentiful RAM, and a container memory limit alone does not keep the host small. Publishing and large image uploads set the memory peak, not idle traffic.
>
> - Enable the [workstation GC and `ConserveMemory`](/docs/how-to/small-server#switch-to-the-workstation-garbage-collector-and-conserve-memory) (`DOTNET_gcServer=0`, `DOTNET_GCConserveMemory=9`), which cuts memory the most; projects created on `0.1.0-preview.10` or later already set both.
> - Cap Npgsql's [connection pool](/docs/how-to/small-server#cap-the-connection-pool) (for example, `Maximum Pool Size=6`) and [tune Postgres](/docs/how-to/small-server#tune-postgres-for-low-memory) (`shared_buffers=16MB`, `max_connections=20`, parallel workers and JIT off) so a burst is less likely to push Postgres past its memory limit.
> - Set `MALLOC_ARENA_MAX=2` so glibc [returns memory after image transforms](/docs/how-to/small-server#return-memory-after-image-transforms), and limit [image decoding](/docs/how-to/small-server#images) to one concurrent transform and one libvips thread.
> - Measure real spikes with `memory.peak` while publishing and uploading ([Verify under load](/docs/how-to/small-server#verify-under-load)), and leave `DOTNET_GCHeapHardLimit` unset. It doesn't help, since most of what is needed isn't the heap.

An Aronia host and its Postgres database can run in a few hundred megabytes of RAM or less. By default, .NET, Npgsql, and Postgres assume memory is plentiful. This guide shows the settings that reduce memory usage on a small server, what each setting changes, and the trade-offs.

Your front end plays a role too. Its tag-indexed page cache (see [Caching](/docs/topics/caching#a-headless-front-end-s-page-cache)) activates by default only when a revalidation secret is configured, outside development; then, after the first render, repeat reads can be served without hitting the host, and each publish purges only the affected pages. For a Razor site, enable the in-process page cache with [`Aronia:PageCache:Megabytes`](/docs/ref/configuration#razor-page-cache-aronia-pagecache) and include that size in the host's memory budget.

If one process serves your site, a SQLite file can replace Postgres altogether: see [Keep a small site in SQLite](/docs/how-to/sqlite).

## What to expect

Actual memory use depends on your content model, traffic, and image sizes, and Aronia's memory defaults have improved since early previews. Measure with your own site (see [Verify under load](/docs/how-to/small-server#verify-under-load)) or run the repository's `perf.sh` benchmark, which uses a made-up site of 60 articles and 13 pages. As a rough guide for a small, mostly-read site:

- With the settings below applied, a read-only site fits in a small container alongside Postgres.
- Publishing and large photo uploads set the peak, so budget extra headroom or swap (see [Images](/docs/how-to/small-server#images)).
- If you run a separate Node.js front end, budget memory for that process separately (an in-process Razor front end shares the host's memory budget).

## Switch to the workstation garbage collector and conserve memory

These two settings make the biggest difference. The workstation collector maintains one heap and returns memory to the OS sooner, while `ConserveMemory` tells it to compact instead of growing. ASP.NET Core defaults to the server garbage collector, which allocates a heap per CPU core and grows for throughput.

A container memory limit alone does not have the same effect. On a two-core machine with Postgres alongside it and a 576 MB host limit, everyday traffic left the host at 187 MB with these settings versus 292 MB without them.

Projects made from the template set both starting in 0.1.0-preview.10. For an older project, add them to the host's `.csproj` file:

```xml
<PropertyGroup>
  <ServerGarbageCollection>false</ServerGarbageCollection>
</PropertyGroup>
<ItemGroup>
  <RuntimeHostConfigurationOption Include="System.GC.ConserveMemory" Value="9" />
</ItemGroup>
```

Alternatively, set `DOTNET_gcServer=0` and `DOTNET_GCConserveMemory=9` in the environment to apply them without rebuilding.

Single requests are as fast with these settings. Many readers at once are slower: 16 at once took a sixth longer on two cores, and twice as long on 32.

> **Tip: Use the server collector on a large burst machine**
>
> On a large machine that serves bursts of readers, set `ServerGarbageCollection` to `true` and leave out `ConserveMemory`.

## Cap the connection pool

By default, the host can open 6 Postgres connections per processor, with a minimum of 10 and a maximum of 65. On a 2-core server that is 12 connections: 9 for reads and 3 for authoring operations. Each connection spawns a Postgres backend process with its own memory footprint until the connection closes (idle connections close after a minute).

> **Warning: A large pool can push Postgres out of memory**
>
> Under traffic bursts, a large pool can push Postgres past its memory limit and trigger an OOM kill.

Set `Maximum Pool Size` in your connection string. The host treats that number as its total budget, reserving roughly a quarter for operations (at least 2) and the rest for reads:

```text
Host=postgres;Database=aronia;Username=aronia;Password=…;Maximum Pool Size=6
```

A pool of 6 allocates 2 connections for operations and 4 for reads. You can also configure this in code:

```csharp
cms.UsePostgres(connectionString, o => o.MaxConnections = 6)
```

When all connections are busy, incoming requests wait for a free connection instead of failing immediately. Outside that pool budget, the host also keeps one dedicated `LISTEN` connection to wake background loops and a small claim pool (`ClaimConnections`, default `3`). It logs a startup warning if the pool plus those outside-budget connections exceed Postgres's `max_connections` minus its reserved slots (`superuser_reserved_connections` plus `reserved_connections`). `Aronia.Search.Vector` and `Aronia.Assistant` each keep a separate pool of at most 2 beside that budget, and the warning does not count them.

## Tune Postgres for low memory

Postgres's defaults assume it can claim a substantial share of the machine. These settings keep its footprint small:

| Setting | Value | Why |
| --- | --- | --- |
| `shared_buffers` | `16MB` | Shared page cache (default is 128 MB). |
| `max_connections` | `20` | Each connection reserves memory. |
| `work_mem` | `2MB` | Per-sort and per-hash memory budget in queries. |
| `maintenance_work_mem` | `16MB` | Memory limit for `VACUUM` and index builds. |
| `wal_buffers` | `1MB` | Keeps WAL buffer overhead minimal. |
| `max_wal_size` | `64MB` | Reduces WAL files retained on disk. |
| `max_worker_processes` | `2` | Caps background worker processes. |
| `max_parallel_workers`, `max_parallel_workers_per_gather` | `0` | Disables parallel queries so no extra worker processes spawn. |
| `autovacuum_max_workers` | `1` | Limits autovacuum to a single worker. |
| `jit` | `off` | JIT compilation adds memory overhead without helping small queries. |
| `effective_cache_size` | `64MB` | Planner hint reflecting how much the OS caches. |

Set `max_connections` above the sum of the host's pool, its `LISTEN` connection, its `ClaimConnections` pool (3 by default), a few maintenance slots (`psql`, backups), and Postgres's superuser reserve (3 by default). With a pool size of 6, `20` leaves enough headroom.

## Return memory after image transforms

Image transforms run through libvips, which allocates memory via glibc's `malloc`. By default, glibc keeps an allocation arena per thread and holds onto memory after a burst of transforms, so host memory stays near its peak. Set:

```text
MALLOC_ARENA_MAX=2
```

This is general glibc/libvips advice, not an Aronia measurement: it may help, but measure `memory.peak` under your own uploads (see [Verify under load](/docs/how-to/small-server#verify-under-load)) before relying on memory returning to baseline.

## Images

Image rendering consumes memory in proportion to source dimensions. On a small server, your largest source images, not your traffic, set the memory floor.

Limit transforms to one image at a time on a single libvips thread:

```text
Aronia__Media__MaxConcurrentTransforms=1
Aronia__Media__LibvipsThreads=1
```

Then combine one or more of the following safeguards:

- Lower [`Aronia:Media:MaxPixels`](/docs/ref/configuration#media-and-blob-storage) (64 megapixels by default) so the host rejects uploads larger than you can afford to decode. The limit is checked from image headers before decoding begins.
- Restrict [`Aronia:Media:Widths`](/docs/ref/configuration#media-and-blob-storage), the list of widths allowed in [unsigned image URLs](/docs/how-to/signed-image-urls). Removing `2560` and `3840` prevents visitors from requesting the heaviest transforms.
- Add a small swap file so an occasional peak slows down briefly instead of crashing the container.

Rendered variants are cached, so each image size incurs this cost only once.

> **Tip: Resize large photos before uploading**
>
> If editors upload full-resolution camera photos, exporting them at 2,000–3,000 pixels on the long edge saves more memory than any server setting.

## Publish a leaner build

Two .NET publish options trim memory usage and startup time further:

- **ReadyToRun** compiles the host ahead of time, so it starts faster and uses less memory for compiling. The published files run only on the platform you name: `linux-x64`, `linux-arm64` for ARM servers, or `linux-musl-x64` for Alpine.
- **Invariant globalization** omits ICU culture data.

```xml
<PropertyGroup>
  <ServerGarbageCollection>false</ServerGarbageCollection>
  <InvariantGlobalization>true</InvariantGlobalization>
  <RuntimeIdentifiers>linux-x64</RuntimeIdentifiers>
  <RuntimeIdentifier Condition="'$(PublishFor)' != ''">$(PublishFor)</RuntimeIdentifier>
  <PublishReadyToRun Condition="'$(RuntimeIdentifier)' != '' And '$(PublishAot)' != 'true'">true</PublishReadyToRun>
</PropertyGroup>
```

Projects made from the template since 0.1.0-preview.22 already have the last two lines. Name the platform when you publish:

```sh
dotnet publish -c Release -p:PublishFor=linux-x64
```

Without `PublishFor`, the published files run on any platform and aren't compiled ahead.

Template projects restore in locked mode when `ContinuousIntegrationBuild` is enabled. Because adding `RuntimeIdentifiers` updates the lockfile, run `dotnet restore` once locally and commit the updated `packages.lock.json`.

> **Warning: Invariant globalization and localized host pages**
>
> The host's built-in sign-in pages, admin, and emails support English, Norwegian Bokmål, Danish, Swedish, German, and French. Under invariant globalization, .NET cannot construct those cultures, so leave `InvariantGlobalization` disabled if anyone uses the host in a language other than English. Razor pages also render in the host's culture under invariant globalization, since no locale's culture can be found.

If your front end runs outside the host, you can go further and [publish a native AOT host](/docs/how-to/native-aot), which has no JIT compiler at all. It replaces ReadyToRun and doesn't support Razor sites.

## Optional runtime knobs

These settings save a small amount of memory if needed:

- `DOTNET_TieredPGO=0` disables dynamic profile-guided optimization, avoiding the memory cost of instrumented code and profile data.
- `DOTNET_GCHeapHardLimit` sets a hard cap on the managed heap in hexadecimal bytes (`0x2000000` \= 32 MB). It does not help on a small server: most of what is needed isn't the heap, so leave it unset.

## Complete Docker Compose example

This Compose file brings together all of the settings above for Postgres and the CMS host, assuming your host `.csproj` includes the settings from [Publish a leaner build](/docs/how-to/small-server#publish-a-leaner-build):

```yaml
services:
  postgres:
    image: docker.io/library/postgres:18
    restart: unless-stopped
    mem_limit: 64m
    environment:
      POSTGRES_USER: aronia
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?set POSTGRES_PASSWORD}
      POSTGRES_DB: aronia
    command:
      - postgres
      - -c
      - shared_buffers=16MB
      - -c
      - max_connections=20
      - -c
      - work_mem=2MB
      - -c
      - maintenance_work_mem=16MB
      - -c
      - wal_buffers=1MB
      - -c
      - max_wal_size=64MB
      - -c
      - max_worker_processes=2
      - -c
      - max_parallel_workers=0
      - -c
      - max_parallel_workers_per_gather=0
      - -c
      - autovacuum_max_workers=1
      - -c
      - jit=off
      - -c
      - effective_cache_size=64MB
    volumes:
      - pgdata:/var/lib/postgresql

  cms:
    build:
      context: .
      dockerfile: deploy/cms.Dockerfile
    restart: unless-stopped
    mem_limit: 128m
    depends_on: [postgres]
    environment:
      ConnectionStrings__aronia: Host=postgres;Database=aronia;Username=aronia;Password=${POSTGRES_PASSWORD};Maximum Pool Size=6
      Aronia__Environment: production
      # The project file sets these; this does the same without a rebuild.
      DOTNET_gcServer: "0"
      DOTNET_GCConserveMemory: "9"
      DOTNET_TieredPGO: "0"
      MALLOC_ARENA_MAX: "2"
      Aronia__Media__MaxConcurrentTransforms: "1"
      Aronia__Media__LibvipsThreads: "1"
      # Refuse uploads over 30 megapixels.
      Aronia__Media__MaxPixels: "30000000"
      Blobs__Root: /data/blobs
    volumes:
      - blobs:/data/blobs

volumes:
  pgdata:
  blobs:
```

The 64 MB Postgres and 128 MB host limits above are an untested starting point, not a proven-safe setting: no shipped perf run uses them. In preview.20, the `vps` run's largest median action peak was 231 MB for the host and 297 MB for Postgres under 576 MB / 448 MB limits, and the `small` SQLite run's largest median action peak was 212 MB under a 384 MB limit.

The tighter pool, transform, and `MaxPixels` settings here reduce load, but do not prove these limits hold. Measure `memory.peak` under your own publishing and uploads (see [Verify under load](/docs/how-to/small-server#verify-under-load)) and raise the limits if the peak approaches them. A full production deployment also needs settings like the site's public origin, initial admin bootstrap, and revalidation webhooks. See [Deploy Aronia to production](/docs/how-to/deploy) and [the example Compose file in this site's repository](https://github.com/oal/aronia-website/blob/main/docker-compose.yml) for a complete reference.

In your Dockerfile, pass `PublishFor` to both `dotnet restore` and `dotnet publish`. This is [the Dockerfile in this site's repository](https://github.com/oal/aronia-website/blob/main/deploy/cms.Dockerfile) with that addition, keeping `$BUILD_PROPS`:

```dockerfile
RUN dotnet restore MySite.Cms/MySite.Cms.csproj -p:PublishFor=linux-x64 $BUILD_PROPS
RUN dotnet publish MySite.Cms/MySite.Cms.csproj -c Release -o /app --no-restore -p:PublishFor=linux-x64 $BUILD_PROPS
```

## Verify under load

Monitor memory while browsing pages, publishing a changeset, and uploading an image:

```sh
docker stats
```

`docker stats` reports current usage. To check the high-water mark since container startup, read the cgroup's `memory.peak` file:

```sh
docker exec <cms container> cat /sys/fs/cgroup/memory.peak
```

If a container gets OOM-killed, `docker inspect` reports `"OOMKilled": true` and the host logs end abruptly without a shutdown message.

The host responds on `/health/ready` once startup completes, Postgres is reachable, and the schema has been applied. It turns unhealthy again if an event consumer's oldest pending event is older than `Aronia:Health:MaxOutboxLag` (10 minutes by default). A lagging advisory consumer only makes it degraded:

```sh
curl -fsS http://localhost:8080/health/ready
```

Check `/health/ready` after restarts and keep an eye on `memory.peak` after lowering any limit. Memory spikes happen during publishes and image transforms, not while idle.

Source: https://getaronia.com/docs/how-to/small-server
