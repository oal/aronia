# Check the schema before a deploy

Run the site's own build against its database to catch a refused schema plan or a throwing computed getter before the new build starts.

> **At a glance**
>
> `dotnet MySite.Cms.dll schema check` runs the site's own build against its database and reports what startup would do, without serving traffic or writing.
>
> - Run it [in CI before deploying](/docs/how-to/check-before-deploy#run-it-in-ci) with a read-only database user (PostgreSQL needs `GRANT USAGE ON SCHEMA aronia` plus `SELECT` on all tables in that schema, and default privileges for future tables, and nothing else; on SQLite, check a copy or stop the running host first).
> - It checks [configuration, the schema plan, approvals, and computed values for live entries](/docs/how-to/check-before-deploy#what-it-checks) (active entries when the plan adds variants to a type, and only after an applied model has been read), catching a changed getter that now throws.
> - The report goes to stdout, progress and logs to stderr, and the [exit code](/docs/how-to/check-before-deploy#exit-codes) tells you what to fix (`3` refused, `4` unchecked, `5` getter threw, `6` approval needed).

A schema change or a changed `[Computed]` getter can stop a host from starting. `dotnet MySite.Cms.dll schema check` runs the site's own build against its database and reports what startup would do, without serving traffic or writing to the database. Run it before deploying a new build or starting a replacement host.

```sh
dotnet MySite.Cms.dll schema check
dotnet MySite.Cms.dll schema check --json
```

### How the host runs it

`AddAronia` reads `schema check` from the command-line arguments, so your `Program.cs` needs no changes. Only `schema` followed by `check` (and their options) trigger the check. Any other arguments start the host as usual.

During the check, `MapAronia` maps no endpoints, and no hosted services or background workers are resolved or started. Code in `Program.cs` before `Run()` still runs, and code after `Run()` does not. Guard your own pre-start work so it runs only when `schema check` is followed by options only (the first extra token starting with `-`); a bare third word starts the host instead. Or move the work into a hosted service.

If your program registers its own host lifetime after `AddAronia`, `MapAronia` runs the check itself before the host starts. If it never calls `MapAronia`, the check exits with an error instead of serving. Published hosts run the check the same way, including ReadyToRun builds and native AOT binaries.

### Configuration sources

The check reads configuration from the host's usual sources: `appsettings.json`, environment variables, and `--Section:Key=value` options after the command. Put `--json` last.

Use the same configuration the deployed host uses, especially `Aronia:Access` grants, because a schema approval counts only while its approver still has permission to apply schema plans. The check validates configuration the same way startup does. A missing or invalid setting exits with code `1` and prints a report without stack traces or connection string passwords.

## Run it in CI

Run the check after building the host and before replacing the running one, pointed at the target database.

```yaml
- name: Check the schema before deploying
  env:
    ConnectionStrings__aronia: ${{ secrets.DATABASE_URL }}
    Aronia__Environment: production
  run: dotnet MySite.Cms.dll schema check --json
```

Any non-zero exit code fails the CI step. Save the JSON report as a CI artifact so a failed step shows which plan steps, entries, computed values, or settings need attention.

### PostgreSQL

On PostgreSQL, the check only reads and takes no lock that a running host waits for. You can run it beside the live host using a database user granted `USAGE ON SCHEMA aronia` plus `SELECT` on all tables in that schema (with default privileges for future tables) and no other privileges. If that user cannot read every table Aronia reads, the check reports `checkIncomplete` instead of guessing.

### SQLite

On [SQLite](/docs/how-to/sqlite), only one process can hold the database file at a time. Stop the running host before checking, or check a copy made with `storage.backup` or `VACUUM INTO`. If another process holds the file, the check exits with code `4` and tells you to stop the host or check a copy. [Keep a small site in SQLite](/docs/how-to/sqlite#check-the-schema-on-sqlite) lists the file-header rules the check follows.

## What it checks

### Configuration

The check runs the host's options validators and reads the storage configuration as startup does. Any configuration error that stops the host from starting exits with code `1` and sets `invalidConfiguration` in the JSON envelope. Only a database connection string that fails to parse is reported as an invalid connection string. Other configuration exceptions keep their own message with passwords redacted.

### System schema

- A missing or empty database passes with a warning, because startup creates it and there is no content to check.
- A site-only host (`Aronia:Roles=site`) does not create or migrate the database. Its warning notes that the `web,worker` host handles that, and this host waits and returns `503` until then.
- An older system schema is read as-is and passes with a warning. If the new build needs tables or columns that are missing, the check exits with code `4` because startup upgrades the schema first (or the `web,worker` host does, for a site-only host).
- A system schema upgraded by a newer version is refused with code `3`, unless `Aronia:Storage:AllowNewerDatabase` allows startup, which produces a warning.
- An unreachable database or rejected sign-in exits with code `4`.
- A database stamped by another environment passes with a warning that the host would start in restored mode (see [What restored mode holds back](/docs/how-to/backups#what-restored-mode-holds-back)). The schema plan is the same.

### Schema plan and destructive steps

The check runs the same analysis as `schema.plan` and `schema.apply`. In the normal applied-model case, the reported steps, `supported`, `planHash`, and approval path match what the host would give for the same database and build. A compatible older build (and a database with no applied model) reports no plan, `planHash`, or approval path.

If a `[Computed]` getter throws on a type the plan projects, the report shows the refused step. The exit code is `5` if that is the only refusal, or `3` if another step or check also refuses the plan. A plan that recomputes page addresses warns that route collisions are found only when it applies.

Outside development, destructive steps need a person's approval of `planHash`, recorded with `schema.approve`. Without one, the outcome is `needsApproval` (code `6`), and the report names the plan hash and approval page. In development, destructive steps only warn. A build older than the database's applied model passes when the changes since are expand-compatible, and is refused otherwise.

### Computed values on published entries

For every content type with `[Computed]` properties, the check computes the values of live entries, or active entries when the plan adds variants to the type, even when no plan step touches that type. The sweep runs only after an applied model has been read. This catches a getter whose body changed and now throws, which changes no schema manifest.

For each failing type and field, the report lists how many entries failed, the first five entry IDs, and the first exception truncated to 200 characters.

### Read-only guarantees

The check writes nothing: no migrations, no environment stamp, no schema plan, no jobs, no temporary tables, and no locks that block a running host. It does not create a missing blob folder, and warns when the folder is missing and cannot be created by the current user. `Ctrl+C` and `SIGTERM` stop it promptly with exit code `130`.

## Exit codes

The report goes to stdout. Progress, errors, and logs go to stderr.

Without `--json`, the report prints the outcome, and, when present, the applied and code hashes and plan steps with their marks (`breaking`, `not expand-compatible`, `destructive`, `refused`) and affected entries, computed failures, approval status, unchecked items, and warnings.

With `--json`, the report is a single-line [CLI output envelope](/docs/ref/cli) with `ok`, `data` (outcome and details), and `meta` (environment, version, and warnings). When the outcome is `unchecked` and nothing could be checked, `ok` is `false` with `code: unavailable` and `reason` set to `databaseLocked`, `databaseUnreachable`, or `checkIncomplete`. When a more severe outcome (such as a refusal or a throwing getter) wins over unchecked items, `ok` is `true` and the unchecked items appear only in `data.unchecked` (the non-zero exit code still fails CI). A configuration error uses `code: usage` and `reason: invalidConfiguration`.

A passing check prints:

```text
Schema check: the deploy would go through.
Applied model sha256:…, this build's sha256:….
Plan: nothing to apply.
```

When multiple problems occur, the report prints all of them. The exit code reflects the most severe problem, from least to most severe: `ok`, `needsApproval`, `unchecked`, `getterThrew`, `refused`.

| Exit code | Outcome | Meaning and what to do |
| --- | --- | --- |
| `0` | `ok` | The deploy would go through. Warnings may still note a restored database, older system schema, empty database, or destructive plan in development. |
| `3` | `refused` | A plan step cannot apply, the applied model is too far ahead, the system schema is newer, or starting content is invalid. Fix the model or content, or follow [expand and contract](/docs/topics/schema-migrations#safe-schema-evolution-expand-contract), then check again. |
| `4` | `unchecked` | The check could not finish (`databaseLocked`, `databaseUnreachable`, `checkIncomplete`, nonempty `-journal`, inaccessible folder, or database changed during an immutable read). Fix the cause and run it again. |
| `5` | `getterThrew` | A computed getter threw on published entries and that is the only refusal. Fix and republish those entries on the current model, or update the getter to handle the value, then check again. |
| `6` | `needsApproval` | Destructive steps need human approval outside development. Start a host with this build, have a person approve the plan there, and [apply it](/docs/how-to/apply-a-schema-change) with `dotnet aronia schema apply --allow-destructive --plan <hash>`. |
| `1` | usage, configuration, or internal | Bad arguments, an invalid configuration (`invalidConfiguration`), or an internal failure. The error is on stderr, or in the JSON error envelope. |
| `130` | cancelled | `Ctrl+C` or `SIGTERM` stopped the check. |

On exit code `6`, starting a host with the new build leaves the plan pending: reads work, and writes are refused until the plan is applied. A host running a different build has a different plan and hash, so it cannot approve this one.

Exit codes `3`, `4`, `5`, and `6` match the CLI's codes: refused, unreachable, conflict or validation, and needs confirmation. Any non-zero exit code means do not deploy yet, except code `6`, where you deploy when a reviewer is ready to approve and apply the plan.

For the rules behind schema plans and computed values, see [Schema migrations](/docs/topics/schema-migrations). For production settings, see [Deploy Aronia to production](/docs/how-to/deploy).

Source: https://getaronia.com/docs/how-to/check-before-deploy
