# Upgrade Aronia

Update every Aronia package together, regenerate generated files, and deploy the CMS host first.

> **At a glance**
>
> There is no automated upgrade command, and system migrations are forward-only with no down migrations. Always read the release notes for every version you cross and back up production before starting the new host.
>
> - On PostgreSQL, a database last started on `0.1.0-preview.18` or earlier cannot jump straight to `0.1.0-preview.20` or later; start `0.1.0-preview.19` once first. On SQLite, only a database last started on `0.1.0-preview.16` or earlier (schema version below 9) needs `0.1.0-preview.19` first; preview.17 and preview.18 already reach version 9 and can go straight to `0.1.0-preview.20` or later. If you reused a renamed field's or enum member's key on `0.1.0-preview.16` or earlier and then skipped preview.17 and preview.18, start `0.1.0-preview.18` first, then preview.19 (see [Read the release notes](/docs/how-to/upgrading#1-read-the-release-notes)).
> - Match the exact version across `Directory.Packages.props`, `.config/dotnet-tools.json`, and `@aronia-cms/*` packages (plus `aronia-cms` if you use the JavaScript CLI), then commit updated lockfiles and regenerated schema files (`aronia.schema.json` and `aronia.graphql`), TypeScript (JavaScript front ends), and skill files (if you use an agent skill) ([Build, regenerate, and test](/docs/how-to/upgrading#4-build-regenerate-and-test)).
> - Wait until the CMS host's `/health/ready` is healthy before rolling out site-only hosts or headless front ends, and run `dotnet aronia graphql register` before deploying a GraphQL front end that sends trusted-document ids ([Deploy the CMS host first](/docs/how-to/upgrading#5-deploy-the-cms-host-first)).
> - To [roll back](/docs/how-to/upgrading#if-you-need-to-roll-back), restore the pre-upgrade database and blob backup and deploy the previous build; an older host from `0.1.0-preview.9` onward refuses to start against a newer database unless `Aronia:Storage:AllowNewerDatabase` is set to `true`.

Every Aronia package shares one version number across the NuGet packages, the `aronia` CLI, and the `@aronia-cms/*` npm packages. To upgrade, update all of them to the new version together, regenerate build and CLI artifacts, and deploy the CMS host before anything that reads its database.

There is no automatic upgrade command. Update the version numbers yourself by following these steps.

## 1\. Read the release notes

Recent entries in the [Release notes](https://getaronia.com/release-notes) include an **Upgrade** section with version-specific steps. Releases with breaking changes also include a **Breaking changes** section explaining who is affected and what to update. Because Aronia is in preview, any release can introduce breaking changes. If you skip versions, read every release in between, oldest first.

> **Warning: Start preview.19 first on some older databases**
>
> On PostgreSQL, a database last started on 0.1.0-preview.18 or earlier cannot upgrade straight to 0.1.0-preview.20 or later. Start 0.1.0-preview.19 on it once first to run the older migrations. On SQLite, only databases last started on 0.1.0-preview.16 or earlier need preview.19 first, because their schema version is below 9. Preview.17 and preview.18 already reach version 9 and can upgrade straight to preview.20 or later.

If you [reused the key of a renamed field](/docs/topics/schema-migrations/edge-cases#reusing-a-renamed-field-s-key) or enum member on 0.1.0-preview.16 or earlier, and then skipped preview.17 and preview.18, start preview.18 first and then preview.19. Preview.19 removed the fix for reused keys. Later versions start on that database without an error or warning, so step through preview.18 first to fix the history. The same rule applies when you restore an older backup.

## 2\. Back up production

> **Warning: Back up before the new version starts**
>
> The host migrates the database when it starts on the new version, and there are no down migrations. Back up the database and blob store first, as in [Back up, restore, and copy production to staging](/docs/how-to/backups).

You also need that backup if you have to roll back. See [If you need to roll back](/docs/how-to/upgrading#if-you-need-to-roll-back).

## 3\. Move every package to the new version

A project made with `aronia new` sets the version in three places. Update all three to the same version.

### NuGet packages

In `Directory.Packages.props`, every Aronia package takes its version from one property:

```xml
<AroniaVersion>0.1.0-preview.28</AroniaVersion>
```

### The CLI

The CLI is a local tool pinned in `.config/dotnet-tools.json`. Update it with:

```sh
dotnet tool update --local aronia.cli --version 0.1.0-preview.28
```

### npm packages

If you have a JavaScript front end, install every `@aronia-cms/*` package listed in `package.json` at the same exact version, for example:

```sh
npm install --save-exact @aronia-cms/client@0.1.0-preview.28 @aronia-cms/preview@0.1.0-preview.28 @aronia-cms/react@0.1.0-preview.28 @aronia-cms/richtext@0.1.0-preview.28 @aronia-cms/tanstack-start@0.1.0-preview.28
```

Include `@aronia-cms/forms` if you draw editor-built forms, and `@aronia-cms/testing` and `aronia-cms` (the CLI for JavaScript projects) if you use them. See the [JavaScript packages reference](/docs/ref/js) for the full list.

Then restore:

```sh
dotnet tool restore
dotnet restore
```

Template projects restore NuGet packages with lockfiles, and CI runs in locked mode (`ContinuousIntegrationBuild=true`). Commit the updated `packages.lock.json` files along with your npm lockfile.

### Comparing changes with older packages

The admin compares a changeset with the live site through the site's own packages, so a site left on an older version shows less. This goes by the version of `@aronia-cms/preview` in a headless front end, and of `Aronia.Razor` in a Razor site:

| Version | What the comparison shows |
| --- | --- |
| 0\.1.0-preview.21 or later | Outlines around each changed block, table row and list item. |
| 0\.1.0-preview.12 to 0.1.0-preview.20 | Outlines around the whole changed field, with both sides scrolling together. |
| 0\.1.0-preview.11 or earlier | One side at a time, with the selected entry highlighted and a note to update the site's packages. |

## 4\. Build, regenerate, and test

1. **Build.** `dotnet build` also writes the model project's `aronia.schema.json` and `aronia.graphql`. A new version can change them even when your model didn't change. Commit any changes.
2. **Fix what the build reports.** Breaking changes to the C# API and new analyzer rules show up here. Check the release notes' breaking changes section for what to change.
3. **Regenerate the front end's types**, if you have a JavaScript front end. `dotnet aronia codegen` rewrites `aronia.gen.ts` for the new version. When `codegen.graphql` is configured, or you pass `--graphql` / `--graphql-documents`, it also rewrites the introspection and trusted documents. In CI, `dotnet aronia codegen --check` fails when the module is out of date.
4. **Refresh the agent files**, if you use them. The skill comes from the host's operation catalog and your schema, and the `AGENTS.md` block from the CLI. Both can change between versions. Run `dotnet aronia skill install` to update them ([Add agent files to an existing project](/docs/how-to/agent-files)): the copies in `.claude/skills/aronia` and `.agents/skills/aronia`, the block in `AGENTS.md`, and a missing `CLAUDE.md`. Add `--user` for the copies in your home folder. Existing copies or blocks with local edits are kept unless you pass `--force`.
5. **Run your tests.** `dotnet test` runs against the new packages and a real database, using PostgreSQL 18 or SQLite if your tests are [set up for it](/docs/how-to/testing).

### Verify locally with doctor

Next, start the host locally with `dotnet aronia dev` and run `dotnet aronia doctor`. It checks the manifest, `aronia.gen.ts`, and any installed agent skill or `AGENTS.md` block. It checks `aronia.gen.ts` when `codegen.output` is configured or the default `src/aronia.gen.ts` exists, and otherwise reports that the project has no codegen. It also warns when the CLI and host versions differ, including the preview number while ignoring build metadata after `+`, and prints the fix for each issue.

When the host is the older one, the fix says to update the host. When the CLI is older, the fix command updates it the way it was installed, as the project's local tool, a global tool, or the `aronia-cms` npm package.

Other commands warn when the versions differ too, except `dotnet aronia codegen --from`, which doesn't sign in to the host. The stdio MCP server includes the version warning once in its `initialize` instructions, and `dotnet aronia dev` prints the warnings it collects while seeding and writing the skill once.

## 5\. Deploy the CMS host first

When the host starts on the new version, it runs the system migrations before it serves anything:

- Each migration runs in its own transaction. Replicas that start at once wait for each other, so only one applies them.
- Migrations are forward-only, with no down migrations.
- A migration may rewrite a large table, requiring extra free disk space and time, and sometimes requiring all older hosts to stop first. The release notes call this out (for example, 0.1.0-preview.17).
- A migration that builds an index on a large table blocks writes while it runs, so a large site's first startup on the new version can take longer. Check the release notes for what each migration does.
- With [SQLite storage](/docs/how-to/sqlite), the host copies the database file before running migrations. It skips the copy if the file is fresh or empty, or if an unfinished upgrade already left a backup beside it. If free disk space is too low, it upgrades without a copy and logs a warning.

If you added custom views, indexes, or triggers to Aronia's tables, keep their SQL definitions handy. A release that rewrites a table may require dropping and recreating them.

### Schema plans and derived data

After running system migrations, the host applies the schema plan if your model changed, just as on any deploy (see [Schema migrations](/docs/topics/schema-migrations)). The server accepts no requests until startup finishes. `/health/ready` stays unhealthy until the schema plan is applied, so a load balancer waiting on `/health/ready` keeps traffic on the old version. If a destructive plan is waiting for confirmation, `/health/ready` also stays unhealthy, though the server accepts read requests and refuses writes.

Some releases also rebuild derived data at startup, such as the sort keys for language-aware sorting. On the first start on the new version, the host rebuilds them before it is ready. Cursors issued before the upgrade for a listing sorted by a title or a `[Sortable]` text field are refused. The Query API returns `badCursor`. `entries.find` returns `badInput` for its title sort. Cursors for other sorts still work.

Because an older host writing during the rollout would leave stale keys, stop all older hosts, including site-only hosts, before starting the new version.

Deploy the host before updating front ends or tools that rely on new fields or formats. For example, a host on 0.1.0-preview.14 or earlier rejects rich-text internal links with `anchor` or `query`, and does not include the resolved `url` beside `ref`.

### Deploy order

Deploy in this order.

> **Warning: Stopping older hosts first takes the site down**
>
> If the release notes require stopping older hosts first, stop all of them, including site-only hosts, before starting the new version. The site stays unavailable until the new host is ready.

1. **The host with the CMS** (the `web` and `worker` roles). Wait until `/health/ready` is healthy.
2. **Site-only hosts**, if you run any. A newer site-only host returns `503` until the CMS host finishes migrating the database, applying the schema plan, preparing system keys, and rebuilding sort keys. Deploy it second (see [Serve the site from site-only hosts](/docs/how-to/site-only-hosts)).
3. **A headless front end.** If it uses GraphQL, run [`dotnet aronia graphql register`](/docs/ref/graphql#trusted-documents) against the environment before rolling it out, so the host knows its trusted documents. Registering a document again changes nothing.
4. [**Purge your CDN**](/docs/how-to/cdn) if the release changed how pages render.

Editors can leave the admin open during an upgrade. When an older tab navigates to a screen it has not loaded yet, it reloads automatically or shows a **Reload** button. Unsaved changes are never discarded.

Finally, run `dotnet aronia doctor --env production` from your workstation.

## If you need to roll back

> **Warning: Rolling back loses content written after the backup**
>
> Because migrations are forward-only, rolling back means restoring the database and blob store backup from step 2 and deploying the previous build against them. Any content written on the new version after the backup is lost.

An older host refuses to start against a database migrated by a newer version and names the unknown migrations on PostgreSQL or the file's `user_version` on SQLite. If you know those migrations do not affect tables the older version uses (for example, they only add a new table), set `Aronia:Storage:AllowNewerDatabase` to `true` to bypass the check. Older versions are not tested against newer schemas, so remove that setting once the newer version is running again.

`dotnet aronia doctor` prints a warning whenever a running, reachable host it can sign in to reports a database upgraded by a newer version, whether or not the setting was used to start it. Versions before 0.1.0-preview.9 do not perform this check and start without warning.

In a rolling deploy, replicas of the older version that are already running keep running until they are replaced. Any replica that restarts during the deploy is refused.

Source: https://getaronia.com/docs/how-to/upgrading
