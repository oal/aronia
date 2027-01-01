# Fix a local host that does not start

Resolve common aronia dev startup failures: busy ports, running instances, container name clashes, and stale starter databases.

> **At a glance**
>
> Match the error message from `dotnet aronia dev` to the fix below.
>
> - Only one `dotnet aronia dev` instance can run per project. Stop it with `Ctrl+C` and wait for it to exit before starting another or running `--reset` ([`dotnet aronia dev` says it is already running](/docs/how-to/troubleshoot-aronia-dev#dotnet-aronia-dev-says-it-is-already-running)).
> - An occupied host or Postgres port reports `usage`/`portInUse`. Pass `--cms-port`, `--web-port`, or `--pg-port`, or set `dev.pgPort` ([A port is already in use](/docs/how-to/troubleshoot-aronia-dev#a-port-is-already-in-use)).
> - Two projects with the same folder name share the Postgres container name `aronia-dev-<folder>`. Rename one folder or give each its own `dev.pgPort` ([Another dotnet aronia dev is already running with the Postgres container](/docs/how-to/troubleshoot-aronia-dev#another-dotnet-aronia-dev-is-already-running-with-the-postgres-container)).
> - If your first model change removes or renames the starter's seeded site or page type, run `dotnet aronia dev --reset`. That deletes all content, local users, passkeys, and API tokens while keeping uploaded files ([The host won't start after changing the starter's model](/docs/how-to/troubleshoot-aronia-dev#the-host-won-t-start-after-changing-the-starter-s-model)).

Use this guide when `dotnet aronia dev` stops with a conflict or busy port, when two projects clash, or when the host will not start after you change the starter model. For normal setup and your first run, see [Create a project](/docs/tutorial/create-a-project).

## The CLI was signed in again: the stored token isn't valid

When the CLI prints `The stored token isn't valid on <environment> (a token from an earlier project on the same URL): signed in again as the local developer.`, it found a stored token from an earlier project on the same port. On a local development host, the CLI replaces it automatically. You do not need to take any action.

## `dotnet aronia dev` says it is already running

Starting a second `dotnet aronia dev` process for the same project prints `dotnet aronia dev is already running for this project (<folder>). Stop it first, then run dotnet aronia dev again.` and reports `conflict`/`devAlreadyRunning`.

Only one `dotnet aronia dev` process can run per project at a time. Stop the active one with `Ctrl+C` and wait for it to exit before starting another or running `--reset`. Stopping the database container takes a few seconds. Pressing `Ctrl+C` a second time exits immediately, which can leave the container running.

Starting a second `dev` instance for the same project fails with `conflict`/`devAlreadyRunning` before changing anything, even if you pass `--reset`, `--dry-run`, or `--confirm`. The lock file lives under `aronia/dev` in your local application data directory. The OS releases it automatically if the process is killed, even with `kill -9`. If that folder is unavailable, `dev` prints a warning and falls back to port checks.

On Postgres, two projects with the same folder name would share a container, so `dev` refuses the second one too. See [Another dotnet aronia dev is already running with the Postgres container](/docs/how-to/troubleshoot-aronia-dev#another-dotnet-aronia-dev-is-already-running-with-the-postgres-container).

## A port is already in use

An occupied host port prints `Port <port> is already in use by something else, so the host can't listen at <url>.` and reports `usage`/`portInUse`. An occupied Postgres port prints `Something else is using port <port> on 127.0.0.1, so Postgres can't listen on it.` and reports the same code.

`dev` checks the host port before starting anything. It checks the Postgres port whenever it is about to start or take over a container that is not already running on that port. During `--reset`, an occupied host port fails with `usage`/`portInUse` before confirmation, again after confirmation, and on Postgres once more after starting or taking over the container before the reset runs. An occupied Postgres port returns the same error with a hint pointing to `dev.pgPort` and `--pg-port`.

If something else answers on the host's port after the check, it never counts as `Host: ready`. When `/health/ready` keeps answering 200 for 10 seconds without being the host this run started, `dev` ends with `conflict`/`hostNotOurs` and says what it saw:

```text
The server at <url> kept answering /health/ready with 200 for <seconds> seconds, but it isn't the host this dotnet aronia dev run started
```

Stop the process using the port and run `dotnet aronia dev` again.

To avoid port clashes when creating a project, pass `--cms-port 5190` for the host and `--web-port 5191` for a headless front end. For Postgres, set `dev.pgPort` in `aronia.json` or pass `--pg-port` to `dotnet aronia dev`. Valid port numbers are 1 to 65535. Out-of-range values return `usage`/`badConfig` for `dev.pgPort` when `aronia.json` loads, and `usage`/`badInput` for `--pg-port` during the port check.

## Another dotnet aronia dev is already running with the Postgres container

`dotnet aronia dev` names each project's Postgres container after its folder (`aronia-dev-<folder>`). Two projects with the same folder name would share that container, and the second is refused with `conflict`/`devAlreadyRunning`:

```text
Another dotnet aronia dev is already running with the Postgres container <containerName>, which is named after the project folder. Stop it first, then run dotnet aronia dev again.
```

There is no setting to change the container name, so rename one of the project folders. When running a second project with a different folder name, give it its own `dev.pgPort` in `aronia.json` or via `--pg-port`. Also pass separate `--cms-port` and, for a headless front end, `--web-port` values when creating it.

The template updates the CMS port across `aronia.json`, `.mcp.json`, the host's launch profile, and the front end's development default for `ARONIA_URL`. In development, the host also includes its port in the sign-in cookie name, so signing in to one project doesn't sign you out of the other.

## The host won't start after changing the starter's model

A new project seeds entries for its starter site and page type. If your first model change removes or renames either of them, the database still holds live entries for the old model and the development host refuses to start. The message starts with `Aronia can't start:` and ends with:

```text
If `aronia dev` runs this database, `aronia dev --reset` starts over, losing all content, users, passkeys and tokens.
```

Run `dotnet aronia dev --reset` to start from an empty database and seed again.

> **Warning: Resetting deletes more than the starter seed**
>
> Resetting removes all content, local users, passkeys, and API tokens. By contrast, [`dotnet aronia reset`](/docs/ref/cli#aronia-reset) keeps users, passkeys, and tokens. Uploaded files stay on disk.

### What --reset deletes

On Postgres, `--reset` drops and recreates the `aronia` database in the project's container. The container and its volume stay.

On SQLite, `--reset` deletes the configured database file along with its `-wal` and `-shm` logs. If the file does not exist yet, there is nothing to delete.

For SQLite, `--reset` looks up `ConnectionStrings:aronia` in `appsettings.Development.json` first, then `appsettings.json`. If neither sets a connection string, it uses `Data:Root` from those files, or `data/aronia.db` under the host project. It follows symlinks when resolving the path, and refuses to delete any file outside the project folder, naming that path in the error. If a connection string omits a SQLite `Data Source`, the command refuses and asks you to delete the file yourself or pass its path.

If Postgres's container is running and its database can be read, the command shows counts of entries, drafts, users, and API tokens. Otherwise it lists what will be lost without counts, and for SQLite it shows the database file's path and size.

### Before you reset

Stop `dotnet aronia dev` before running `--reset`. If another process holds the lock file for a SQLite database, `--reset` fails with `conflict`/`databaseInUse` and prints `The SQLite database <file> is in use by another process (its lock file <file>-lock is held).`. If the host port is occupied, `--reset` fails with `usage`/`portInUse` before confirmation, again after confirmation, and on Postgres once more after starting or taking over the container before the reset runs.

### Confirming a reset

In an interactive terminal, `--reset` shows what will be lost and prompts before changing anything or starting Postgres. In a pipe, from an agent, or with `--json`, the first call stops without making changes or starting Postgres. It lists what will be lost, prints a `--confirm <token>` command, and returns `needs_confirmation`/`confirmTokenRequired` with the message `aronia dev --reset empties the database, losing all content, local users, passkeys and API tokens, so it needs confirming. Nothing changed yet.`. Pass `--dry-run` to get that token without an error.

The token is a confirmation check, not a security boundary. It lasts 10 minutes and matches the same database and its current state, so it stops working once the reset runs. Pass `--no-seed` to skip seeding after the reset. Staging and production hosts never suggest resetting.

Source: https://getaronia.com/docs/how-to/troubleshoot-aronia-dev
