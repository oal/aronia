# Back up, restore, and copy production to staging

What to back up, how to restore it, and how to safely copy production into staging from a backup or with environment sync.

> **At a glance**
>
> Aronia keeps its state in the database and the blob store, by default including Data Protection keys (unless the host chooses its own repository, such as `PersistKeysTo...`), signing keys (unless `Aronia:Query:CursorKey` or `Aronia:Media:SigningKey` is set), and API-created webhook secrets, while configuration secrets stay in your secret store, except that `Aronia:Webhooks:Endpoints` secrets are synced into the `webhooks` table at startup. Use a database dump for disaster recovery, and environment sync to keep staging content current; by default outside development, sync scrubs users and personal data, so pass `--scrub` when personal data must not travel.
>
> - Back up the [blob store after the database dump](/docs/how-to/backups#back-up-the-blob-store) and match their retention, or `blobs.collect` can delete files referenced by older backups.
> - Set `Aronia:Environment` explicitly on non-production hosts before starting on a production dump; hosts treated as `production` keep outbound work on and will keep sending webhooks and email.
> - On a non-production host, in restored mode, outbound webhooks, jobs, email, and embeddings are held back until you run `dotnet aronia env adopt` to [adopt the copy](/docs/how-to/backups#adopt-the-copy), which also drops pending deliveries, revokes copied tokens, and disables API-created webhooks; adopting on a production host only re-stamps the database, leaving webhooks, jobs, and credentials untouched.
> - Moving to [another database server](/docs/how-to/backups#restore-on-another-database-server) may renumber the event log at startup and can require resetting change-feed and sync cursors.

An Aronia deployment stores its state in two places: the database and the blob store. Use these steps to back up and restore your deployment, or to create a staging copy from production with a database dump or environment sync.

The database commands below target PostgreSQL. If you use SQLite, see [Keep a small site in SQLite](/docs/how-to/sqlite) for database backup and restore commands. Blob storage, restored mode, and staging copies work the same way on both.

## What to back up

| What | Where it lives | Why |
| --- | --- | --- |
| The PostgreSQL database | Your database server | Content, drafts, history, changesets, the schema, users, passkeys, tokens, webhooks, jobs, the event log, and the search index. |
| The blob store | The S3 bucket, Azure container, or folder you configured | Uploaded files and cached image transforms. The database refers to them but does not contain them. |
| Configuration secrets | Your deployment's environment or secret store | Values Aronia reads from configuration, apart from configured webhooks, whose endpoint rows (including their `Secret`) are synced into the `webhooks` table at startup. |

Everything Aronia stores lives in one PostgreSQL schema (`aronia` by default), including keys you might expect to find elsewhere:

- The ASP.NET Core Data Protection key ring, which protects sign-in cookies and form tokens. If you configured a different store with `PersistKeysTo…`, back that up as well.
- Signing keys for pagination cursors and image transform URLs, unless you set `Aronia:Query:CursorKey` or `Aronia:Media:SigningKey`.
- Signing secrets for webhooks created via the API or CLI.

Back up the entire database rather than just the `aronia` schema so your own tables (if you keep any alongside Aronia's) are included.

Keep the following configuration secrets in your secret store (see the [Configuration reference](/docs/ref/configuration)):

- the connection string
- blob store credentials (`Aronia:Blobs:S3`, `Aronia:Blobs:Azure`)
- `Aronia:Email:Smtp:Password`
- OIDC providers' client secrets (`Aronia:Identity:Oidc:ClientSecret` and `Aronia:Identity:Providers:{name}:ClientSecret`)
- the `Secret` of webhooks declared under `Aronia:Webhooks:Endpoints`
- sync source tokens (`Aronia:Sync:Sources:{name}:Token`)
- the vector search `ApiKey` (`Aronia:Search:Vector:ApiKey`)
- assistant model keys (`Aronia:Assistant:Models:{name}:ApiKey`)
- `Aronia:Query:CursorKey` and `Aronia:Media:SigningKey`, if you set them
- a headless front end's `ARONIA_REVALIDATE_SECRET`

## Back up the database

Use `pg_dump` to take a consistent snapshot while the host is running. The custom format compresses the dump and supports selective restores with `pg_restore`:

```sh
pg_dump --format=custom --file=aronia-$(date +%F).dump "postgresql://aronia:…@db.example.com/aronia"
```

If PostgreSQL runs in a container, run `pg_dump` inside it:

```sh
docker exec <postgres container> pg_dump -U aronia -d aronia --format=custom > aronia-$(date +%F).dump
```

Use `pg_dump` version 18 or newer to match the server's major version. Managed database snapshots and point-in-time recovery also work because they capture the entire database.

## Back up the blob store

> **Warning: Copy blobs after the database dump**
>
> Copy the blob store after taking the database dump, not before. Any file uploaded between the two steps is present in the blob copy, whereas copying blobs first can leave the database pointing to a file missing from the backup.

Keep blob backups at least as long as database backups. The `blobs.collect` job deletes unreferenced files older than `Aronia:Media:BlobGracePeriod` (one day by default, measured from the last upload). Without matching retention, restoring an older database backup can reference blobs that have since been deleted. S3 bucket versioning or Azure soft delete covers this without separate file copies.

For local disk storage, back up the directory passed to `UseFileSystemBlobs` (or the mounted volume in Docker).

## Restore

Restore the dump into an empty database before starting the host:

```sh
createdb -h db.example.com -U postgres --owner=aronia aronia_restored
pg_restore --no-owner --role=aronia --dbname="postgresql://postgres:…@db.example.com/aronia_restored" aronia-2026-12-14.dump
```

The `--owner` and `--role` flags assign the database and restored tables to the host's database user (`aronia` here). `--no-owner` strips the original ownership from the dump so restores work across servers with different usernames. If you use vector search, either create the [`pgvector`](/docs/how-to/semantic-search#what-it-needs) extension in the system schema first or grant the host permission to create it at startup. If site-only hosts connect as a read-only user, reapply their grants afterward (see [Serve the site from site-only hosts](/docs/how-to/site-only-hosts)).

Next, restore the blob store to its configured location and start the host. On startup, Aronia runs any pending system migrations and applies the schema plan. If the schema plan has destructive steps awaiting confirmation, the host starts with the schema pending. Reads work and writes are refused until an explicit `schema.apply`.

> **Note: A newer database needs AllowNewerDatabase**
>
> If the backup came from a newer version of Aronia than the host binary and that version upgraded the system schema (added system migrations), startup fails unless `Aronia:Storage:AllowNewerDatabase` is enabled (see [Configuration](/docs/ref/configuration)).

When you restore into the original environment, such as recovering production after an outage, normal operation resumes immediately, including webhooks and jobs. [Purge your CDN](/docs/how-to/cdn) afterward so visitors do not see stale cached pages.

### Restore on another database server

Use the same steps to move a database to another PostgreSQL server. Stop all hosts before taking the final dump so no new writes occur, and keep every host stopped until `pg_restore` finishes.

On first startup, the CMS host renumbers the event log for the new server so webhooks, event handlers, and search resume where the dump left off. On a large event log, this adds startup time.

External consumers that track their own cursors must reset, because the change feed rejects cursors from the old server with `badCursor`:

- Static builds reading the [change feed](/docs/ref/query-api) need one full rebuild (the Astro loader handles this automatically).
- Environments pulling from this one need `dotnet aronia sync pull --reset` once.
- Run `dotnet aronia sync push --reset` once from this (source) environment for each environment this one pushes to.

Aronia skips renumbering only when every restored event and consumer ID is below the new server's snapshot `xmax`. Even then, external cursors are verified against their event before being accepted.

## Copy production to staging from a backup

Every database records the environment it belongs to. On first startup against a new database, the host stamps it with `Aronia:Environment` (`development`, `test`, `staging`, or `production`) and `Aronia:EnvironmentName`. The environment name defaults to the environment kind and accepts up to 63 lowercase letters, digits, and dashes, starting with a letter or digit. When a host starts against a database whose stamp does not match its own identity, it enters **restored** mode and logs a warning naming both identities.

You can restore a production dump directly into staging as long as the staging host is configured with a staging identity:

```text
Aronia__Environment=staging
Aronia__EnvironmentName=staging-eu
Aronia__Identity__Issuer=https://cms.staging.example.com
Aronia__Sites__main__Origin=https://staging.example.com
```

Site origins, the identity issuer, and webhooks declared under `Aronia:Webhooks:Endpoints` come from staging's configuration, not the database. API-created webhook URLs remain in the database until you adopt the copy.

> **Warning: Set the environment on every non-production host**
>
> If you omit `Aronia:Environment` and the ASP.NET Core environment is not `Development`, `Staging`, `Test`, or `Testing`, the host treats itself as production. A production host enters `restoredOutboundOn` mode and logs a warning about the mismatched stamp, yet keeps outbound work running. Webhooks, jobs, email, and embedding and vector work continue until you adopt it. Check `Aronia:Environment` before starting any non-production host on a copy of production.

### What restored mode holds back

Restored mode pauses outbound work so a staging restore does not email live users or trigger production webhooks. Until you adopt the copy, a non-production host runs in restored mode:

- Webhooks (both configured and API-created) send nothing.
- The jobs scheduler queues and runs nothing. A job triggered manually with `jobs.run` queues a run that waits until adoption.
- Event handlers wait unless their definition sets `RunsWhenRestored = true`.
- Email is disabled. Email invitations are rejected, and recovery requests are held until adoption, when they are dropped.
- The embedding provider is not called and the vector indexer does not run, so vector searches rank by full text alone.
- Environment sync's blob fall-through fetches nothing, and `sync files` is refused.
- `sync pull` is refused (`unavailable`/`restoredDatabase`).
- The admin assistant is off.
- Statistics counting is off.

Content reads, the Query API, publishing, scheduled publishing, plan runs, and full-text search continue working normally because they only touch the local database.

`/health/ready` becomes unhealthy if a held-back event for a non-advisory consumer, such as webhooks or event handlers, waits longer than `Aronia:Health:MaxOutboxLag` (10 minutes by default). Lag on the advisory vector indexer only degrades readiness, so the host stays ready. `dotnet aronia doctor` also reports lag under "outbox", using its own thresholds instead of `MaxOutboxLag`. It flags a consumer with 1,000 or more pending events or an event waiting longer than 5 minutes.

Because a load balancer checking `/health/ready` removes the instance once non-advisory lag passes `Aronia:Health:MaxOutboxLag`, adopt the copy promptly or point the probe at `/health/live`. Vector-indexer lag alone does not fail readiness. Run `dotnet aronia env status` to compare the database stamp with the host's identity, or run `dotnet aronia doctor` to check for restored-mode warnings.

On a non-production host, restored mode blocks outbound work, not authentication. Until you adopt the copy, it still accepts production tokens and sessions, so restrict network access to authorized users.

### Sign in to the copy

Adopting a database requires the `settings.manage` permission (included in `admin`) and a token with the `admin` scope. Because production passkeys are bound to the production domain, print a recovery link on the staging server using the host command from [Deploy Aronia to production](/docs/how-to/deploy):

```sh
docker exec <staging cms container> dotnet MySite.Cms.dll recovery-link you@example.com
```

Open the printed link, register a passkey on the staging domain, and sign in with the CLI using the admin scope:

```sh
dotnet aronia login --env staging --admin
```

Alternatively, you can sign in with a production personal access token that has the `admin` scope (`dotnet aronia login --env staging --token -`), since restored copies accept production tokens until adopted. Revoke that token on staging after signing in another way.

### Adopt the copy

Run `dotnet aronia env adopt` to stamp the database with the host's identity, generate a new environment ID, and resume outbound work. On non-production hosts, adoption first clears and disables state copied from production:

- API-created webhooks are disabled because their URLs belong to production. Review each webhook and re-enable the ones you want with `dotnet aronia webhooks update <id> --enabled true`.
- Unsent webhook deliveries are marked dead. The webhook consumer and all outbound handlers without `RunsWhenRestored` advance to the end of the event log. Recorded failures, stored job-run inputs, and finished plan runs' inputs and checkpoints are cleared, and stored plans are deleted. No pre-adoption work runs.
- Queued and running job runs are marked failed, and pending recovery requests are cleared.
- Copied credentials are revoked, including API tokens, OAuth connections, sessions, service client secrets, and unused invitations or recovery links. The caller's token and its ancestry, connection, session, and client remain active so you stay signed in. Passkeys and passwords remain intact so users can sign in again.

Pass `--keep-credentials` if the same users and services should retain their copied tokens and sessions.

Adopting outside production requires confirmation. Interactive terminals prompt directly. In scripts, run a dry run first to inspect counts and get a confirmation token:

```sh
dotnet aronia env adopt --env staging --dry-run
dotnet aronia env adopt --env staging --confirm <token>
```

Running `adopt` on a production host only updates the database stamp and leaves webhooks, jobs, and credentials untouched.

### Personal data

A database dump contains all production data, including `[PersonalData]` fields and user accounts with email addresses. Aronia does not scrub restored dumps. If staging must not contain personal data, use environment sync instead of restoring a dump.

## Copy content with environment sync

[Environment sync](/docs/topics/sync) copies content without copying users, secrets, or infrastructure state. A staging host with its own database pulls content from production's change feed. The `--from` value must match a source name in the target host's `Aronia:Sync:Sources`. Replace `production` below if staging configures the source under a different name:

```sh
dotnet aronia sync pull --env staging --from production --scrub
```

Compared with restoring a dump:

- `--scrub` instructs production to redact `[PersonalData]` values before sending them. Outside development, `Aronia:Sync:RequireScrub` is enabled by default, and unscrubbed reads also require the `sync.readPersonalData` permission (not included in `admin`).
- Users, tokens, identity records, and secrets are excluded from the feed, so staging keeps its own users and requires no adoption step.
- Blobs are downloaded on demand when first requested instead of upfront. Run `dotnet aronia sync files --env staging --from production` to fetch all files immediately.
- Subsequent pulls are incremental, resuming from where the previous pull stopped.

Use a database dump for disaster recovery and reproducing exact database state. Use environment sync to keep staging content up to date.

Source: https://getaronia.com/docs/how-to/backups
