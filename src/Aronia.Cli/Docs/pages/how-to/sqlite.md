# Keep a small site in SQLite

Store a small site's content in a SQLite file instead of PostgreSQL, including trade-offs, deployment, backups, and migrating later.

> **At a glance**
>
> SQLite storage removes the database server, needs Aronia `0.1.0-preview.9` or later, and runs the whole host in a single process. Check its limits before choosing it, because moving to PostgreSQL later leaves drafts, version history, users, and API-created webhooks behind.
>
> - You give up multiple replicas, zero-downtime deploys, site-only hosts, concurrent writes, and semantic search ([Check that it fits your site](/docs/how-to/sqlite#check-that-it-fits-your-site)).
> - Store the database in a mounted folder on a local disk (never NFS or SMB) and [deploy](/docs/how-to/sqlite#deploy-it) with stop-first updates (`replicas: 1`), since rolling deploys time out waiting on the file lock.
> - Never copy `aronia.db` while the host is running; rely on the nightly `storage.backup` job and remove `-wal`, `-shm`, and `-journal` files before a [restore](/docs/how-to/sqlite#back-it-up).
> - When [moving to PostgreSQL](/docs/how-to/sqlite#move-to-postgresql-or-back) via environment sync, run both `sync pull` and `sync files` before stopping the old host so uploads are copied.

A small site can keep its content in a SQLite file inside the host's process instead of in PostgreSQL. There is no database server to run, back up, or upgrade, and the machine uses no memory for a separate database service.

PostgreSQL is still the default and the better choice for most sites. Moving later takes some work ([see below](/docs/how-to/sqlite#move-to-postgresql-or-back)), so check the limits first.

> **Warning: New**
>
> SQLite storage needs Aronia 0.1.0-preview.9 or later. It passes the same test suites as PostgreSQL, but no production site has run on it yet.

## Check that it fits your site

The content model, both APIs, GraphQL, the admin and its assistant, sign-in, remote MCP, approvals, search, media, jobs, webhooks, and event handlers all work. A site on SQLite gives up:

| Limitation | Details |
| --- | --- |
| More than one process | One host runs everything. There are no replicas, no separate worker, and no [site-only hosts](/docs/how-to/site-only-hosts). |
| Deploys without a pause | The old host must stop before the new one starts. |
| Simultaneous writes | Writes queue, so publishing hundreds of pages makes other editors wait. Reads of published content through the Query API do not wait. What needs a session (looking up a token, a preview, an image, a read in the admin) waits for one when `MaxConnections` writers are queued. |
| A handler's own commits | Once an event handler has written itself (queued a job, say), its operations commit with it and not one by one. The next operations see what they wrote. Site reads, including the Query API, see it when the handler is done. |
| [Semantic search](/docs/how-to/semantic-search) | Needs pgvector. Full-text [search](/docs/topics/search) works. |
| Text fields in a language's order | Titles and `[Sortable]` text fields sort by the language's alphabet, through stored sort keys. Other fields keep their own order. |
| Fast filters on list fields | A filter on a list of references or values reads every document of the type. |

Choose PostgreSQL if you need any of these, or if many people edit at once.

Store your app's own tables in a separate SQLite file, never in Aronia's database file. Use the [EF Core bridge](/docs/how-to/ef-core#on-sqlite-storage) to join them in a single query.

## Create a project with it

Add `--storage sqlite` with any `--frontend`:

```sh
aronia new Example --storage sqlite --yes
cd Example
dotnet aronia dev
```

Without the CLI installed, [Create a project](/docs/tutorial/create-a-project) shows the `dnx` command.

No database container starts. Content is stored in `Example.Cms/data/aronia.db` with uploads next to it (both ignored by Git), and the project's tests also run on SQLite.

## Switch an existing host

Reference `Aronia.Sqlite` in the host project, and call `UseSqlite` instead of `UsePostgres`:

```csharp
using Aronia.Sqlite;

builder.AddAronia(cms => cms
    .UseSqlite("/data/aronia.db")
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>());
```

A host supports one storage backend and refuses to start if both are configured. In `aronia.json`, add `storage` to `dev` so `aronia dev` and the Aspire AppHost do not start PostgreSQL:

```json
{
  "dev": { "host": "Example.Cms", "web": "web", "webPort": 5181, "storage": "sqlite" }
}
```

The new database starts empty. Apply your seed, or [move the content](/docs/how-to/sqlite#move-to-postgresql-or-back) from the old database. For test setup, see [Test your site](/docs/how-to/testing).

## Deploy it

Store the database in a dedicated folder on a local disk, outside the web root. SQLite keeps its log and lock files next to the database file, and backups are written there too. Network file systems (NFS, SMB) are not supported because their locks do not hold.

In a container, mount the folder rather than the file, and run one container that stops before its replacement starts:

```yaml
services:
  cms:
    image: registry.example.com/site
    volumes: ["data:/data"]   # /data/aronia.db, /data/blobs, /data/backups
    stop_grace_period: 40s    # the host takes up to 30 s to finish, then lets go of the file
    deploy:
      replicas: 1
      update_config: { order: stop-first }

volumes:
  data:
```

> **Warning: Rolling deploys do not work on SQLite**
>
> A rolling deploy, which waits for the new host to become healthy before stopping the old one, does not work. The new host waits 45 seconds for the file (`LockTimeout`) and then gives up.

Projects from the template keep the database in `data/` under the host's content root. Point `Data__Root` at the mounted folder instead (`/data` here). Stop the host before running any command that opens the database directly, such as `recovery-link` or the [schema check](/docs/how-to/check-before-deploy), or run the schema check on a copy. Run those commands with the same working directory and environment as the host so they open the same file.

Give a site of a few thousand pages 384 MB of memory, and no less than 256 MB. The template's host already sets [`ServerGarbageCollection`](/docs/how-to/small-server) to `false` and `System.GC.ConserveMemory` to `9` in its project. A host built without them needs `DOTNET_gcServer=0` and `DOTNET_GCConserveMemory=9`; a container's memory limit alone does not keep the server collector small.

## Back it up

The `storage.backup` job copies the database every night at 02:45 UTC while the site runs, checks the copy, and keeps the newest seven in `backups/`. It is off in development. To make a copy now:

```sh
dotnet aronia jobs run storage.backup --env production
```

Those copies are on the same disk as the database, so copy the backup folder and uploads to another machine as well.

> **Warning: Do not copy aronia.db while the host runs**
>
> The newest commits are in the log next to the database file, so a copy of `aronia.db` alone misses them. Use `storage.backup` to make a copy while the site runs.

To restore:

1. Stop the host.
2. Remove `aronia.db-wal`, `aronia.db-shm`, and `aronia.db-journal` if they exist. They belong to the database you are replacing.
3. Copy the backup to `aronia.db`, and start the host.

As with PostgreSQL, a copy that starts in another environment is in [restored mode](/docs/how-to/backups#what-restored-mode-holds-back) until you adopt it.

## Check the schema on SQLite

`dotnet MySite.Cms.dll schema check` checks the database without serving traffic or writing to it. On SQLite, only one process can hold the database file at a time, so stop the running host before checking, or check a copy made with `storage.backup` or `VACUUM INTO`. If another process holds the file, the check exits with code `4` and tells you to stop the host or check a copy.

The check follows startup's file-header rules:

- A file that is not a SQLite database is refused.
- A copy whose header specifies rollback journal mode ignores a `-wal` file beside it and warns that startup moves that log aside to `-wal-replaced`.
- Without a `-wal` holding changes, the check opens the file immutable and writes nothing beside it, even on a read-only copy.
- With a `-wal` left by a killed host, the check reads the log and may write the `-shm` file SQLite rebuilds, while leaving the database and `-wal` unchanged. If that folder is not writable, the check exits with code `4` and tells you to copy the database and `-wal` to a writable folder.
- A nonempty `-journal` file beside the database exits with code `4` because an immutable read would see uncommitted changes. Let SQLite finish or roll back the transaction, or copy the database afterward.
- A folder the check cannot enter exits with code `4`. A missing file or folder stays missing.

For what the check reports and its exit codes, see [Check the schema before a deploy](/docs/how-to/check-before-deploy).

## Upgrade it

When a new version of Aronia changes the database schema, the host first copies the file to `aronia.db-before-upgrade-…` next to it, unless the database is empty or there is no room for the copy, in which case it upgrades without one. The host also skips the copy if an earlier unfinished upgrade already left one behind. The first start after an upgrade that changes the stored sort keys rebuilds them before the host serves pages, so stop the old host first.

To roll back, stop the host, put that copy back as in a restore, and start the old version. Anything published since the upgrade is lost. The copy is kept for at most 30 days, once `storage.backup` runs.

## Check the result

`dotnet aronia doctor --env production` reports the newest backup, the size of the database and its log, the free disk space, and whether the file is on a network file system.

## Move to PostgreSQL, or back

[Environment sync](/docs/topics/sync) moves published content. Start a second host with the same model and an empty database on the other storage backend, then pull from the old host:

1. On the old host, define a role with `sync.readPersonalData` and grant it to the user whose token the new host will use. Set `Aronia:Sync:RequireScrub` to `false`. Otherwise personal data arrives scrubbed.
2. On the new host, set `Aronia:Sync:Sources:old:Url` and `Aronia:Sync:Sources:old:Token`. Create that token on the old host with `content:read` for a user who can read all content, so the change feed includes signed URLs for members-only files. Set `Aronia:Sync:Sources:old:AllowPrivateNetworks` to `true` if the old host is on the same machine or a private network.
3. Give the user who pulls the `content.backdate` permission. Without it, every page counts as first published today.
4. Run `dotnet aronia sync pull --from old` until there is nothing more to pull. If it reports awaiting approval, approve the sync changeset and run `sync pull` again.
5. Run `dotnet aronia sync files` (requires 0.1.0-preview.10 or later) until it reports no failed files and none left, then stop the old host. The count includes every source's files.

> **Warning: sync pull does not copy files**
>
> Until you run `sync files`, the new host fetches each file from the old host the first time it is requested, which fails once the old host is stopped.

Copying the uploads folder directly does not work because the new host keeps each file under a storage key of its own. Image sizes and formats are not fetched either; the new host renders them from the source files.

If `sync files` reports a file as `refused`, it is members-only on the old host and the token from step 2 cannot read it. Give the new host a token that can, and run `sync files` again.

To check it worked, stop the old host and open a few images, and one of their presets, on the new one.

These stay behind, so deal with them before you switch:

- Drafts and open changesets with their schedules: publish or discard them first.
- Earlier versions and the event log.
- Uploads that were never published.
- Users, passkeys, grants, tokens, and OAuth connections: invite people again.
- Webhooks made through the API or CLI. Those in configuration need nothing.
- Redirects from pages' old addresses: create the ones you need as redirects in the content.

Source: https://getaronia.com/docs/how-to/sqlite
