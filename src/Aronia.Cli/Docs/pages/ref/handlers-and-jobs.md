# Event handler and job options

Options, defaults, schedules, retry behavior, CLI commands, and built-in maintenance jobs for handlers and background jobs.

> **At a glance**
>
> Event handlers react to committed events in C#, and background jobs run scheduled, queued, or manual work with retries, timeouts, and run history.
>
> - [Event handler options](/docs/ref/handlers-and-jobs#event-handler-options) default to `HandlerStart.End`, `MaxAttempts` 5, `OnFailure` `Park`, and `Timeout` 30 seconds.
> - [Job definition options](/docs/ref/handlers-and-jobs#job-definition-options) default to `Timeout` 10 minutes, `MaxAttempts` 3, and `ConcurrencyKey` set to the job name. [Schedules](/docs/ref/handlers-and-jobs#schedules) accept a UTC cron expression or an interval.
> - [Changing content from a handler or job](/docs/ref/handlers-and-jobs#changing-content-from-a-handler-or-job) runs as `system:{name}` and requires role grants in `Aronia:Access:Grants`. Pass an idempotency key so retries do not duplicate writes.
> - [Retries, timeouts and leases](/docs/ref/handlers-and-jobs#retries-timeouts-and-leases) can execute the same run more than once, so keep side effects idempotent.
> - See [Running jobs manually](/docs/ref/handlers-and-jobs#running-jobs-manually), [Aronia's own jobs](/docs/ref/handlers-and-jobs#aronia-s-own-jobs), and [Settings](/docs/ref/handlers-and-jobs#settings) for CLI commands, built-in maintenance jobs, and host configuration keys.

Event handlers react to entries in the event log, and background jobs run scheduled or queued work. For concepts and registration steps, see [Event handlers](/docs/topics/event-handlers) and [Background jobs](/docs/topics/jobs).

## Event handler options

`EventHandlerDefinition(Name, Events)` takes these options:

| Option | Default | What it does |
| --- | --- | --- |
| `Name` | (required) | 1 to 100 characters, with no whitespace or control characters. Its cursor is stored under the name, so renaming a handler creates a new one. |
| `Events` | (required) | Exact event types (`entry.published`), a prefix (`entry.*`), or `*`. |
| `Sites`, `Types`, `Kinds`, `Locales` | empty (all) | Filters. `Types` matches content type keys, and `Kinds` matches manifest kinds (`page`, `entry`, `component`, `asset`). Events without a site, content type, or locale pass the corresponding filter. Setting both `Types` and `Kinds` requires a match on both. See [How filters match](/docs/ref/events#how-filters-match). |
| `StartAt` | `HandlerStart.End` | Where a new handler starts reading the log ([Where a handler starts](/docs/ref/handlers-and-jobs#where-a-handler-starts)). |
| `MaxAttempts` | 5 | Attempts at a failing event before it is parked. |
| `OnFailure` | `HandlerFailureMode.Park` | `Park` moves on after the last attempt. `Block` retries until the event succeeds or is skipped. |
| `Timeout` | 30 seconds | How long handling one event can take. |
| `IncludeOwnEvents` | `false` | Whether the handler receives events its own writes caused. |
| `RunsWhenRestored` | `false` | Whether it runs on a restored database before it is adopted. |
| `Description` | `""` | Shown in the admin and in `handlers.list` JSON output, not in the `handlers ls` text listing. |

`Kinds` is resolved against the current schema at match time, so new types added later are matched automatically. For example, the starter's page handler uses `Kinds = ["page"]` to cover every page type, including ones added later. At startup, the host logs a warning for any `Types` key that matches neither a current key nor a `[RenamedFrom]` or earlier name in the current or stored schema. The host still starts so an older host can run against a newer model. `handlers.list` and the admin's event handler cards display each handler's kinds.

Keep handlers fast. A handler running longer than `Aronia:EventHandlers:SlowAfter` (5 seconds by default) logs a warning, and one that reaches its `Timeout` fails with a message telling you to move the work into a job.

## Where a handler starts

A handler gets its cursor the first time a host that declares it starts. With `StartAt = HandlerStart.End` (the default), it starts at the end of the log and handles only events from then on.

With `StartAt = HandlerStart.Beginning`, it starts at the beginning of the log instead. It backfills over every event still in the log, then continues to new ones. Use this for a handler that builds state from the full history, such as a feed or a custom search index:

```csharp
public static EventHandlerDefinition Definition => new("feed.build", ["entry.published", "entry.unpublished"])
{
    StartAt = HandlerStart.Beginning,
};
```

Audit-class events are retained permanently, while draft-class events (such as `entry.draftSaved`) are deleted after 90 days by default (`Aronia:Retention:DraftEvents`), so a backfill does not see older draft events.

`StartAt` applies only to a handler without a cursor. Changing it later has no effect. Renaming the handler starts a new cursor from where `StartAt` specifies.

## What a handler gets

`HandleAsync` receives the event (`LoggedEvent e`, with the record as `e.Event`) and an `EventHandlerContext`:

| Member | Description |
| --- | --- |
| `Event` and `Definition` | The current event and the handler's declaration. |
| `Jobs` | An `IJobQueue` that queues job runs in the handler's transaction. |
| `Session` | The handler's database transaction. Writes here commit or roll back together with the cursor moving past the event. After its first write, it holds back every consumer of the event log until it commits, so keep subsequent work short. |
| `Services` | The dependency injection scope for this event. The handler itself is resolved from this scope, so its constructor can accept services. |
| `Clock` | The host's `TimeProvider`. |
| `Attempt` | The attempt number for this event, starting at `1`. |
| `IdempotencyKey` | `{handler name}:{event id}` (with hyphens removed from the ID). Remains the same on every attempt. |
| `ExecuteAsync(operation, ct, idempotencyKey)` | Runs an operation as the handler (see [Changing content from a handler or job](/docs/ref/handlers-and-jobs#changing-content-from-a-handler-or-job)). |
| `ExecuteConfirmedAsync(operation, ct, idempotencyKey)` | Runs an operation that needs confirmation by running the dry run and then executing with the returned token. |

## Changing content from a handler or job

An event handler or job changes content only through the [operation catalog](/docs/topics/apis), using `ExecuteAsync(...)` or `ExecuteConfirmedAsync(...)` and the operation types from `Aronia.Operations.*`. A handler acts as `system:{handler name}` and a job as `system:{job name}`. Both can only read content until you grant them roles in `Aronia:Access:Grants` (see [Security](/docs/topics/security)):

```json
{
  "Aronia": {
    "Access": {
      "Grants": {
        "translator": { "User": "system:articles.translate", "Roles": ["editor"] }
      }
    }
  }
}
```

Validation, approvals, and grant limits apply as for any caller. Each operation commits independently, so a later handler failure does not roll it back and a retried run or handler executes it again. Pass an idempotency key that stays the same across attempts so a retry returns the first result instead of acting twice. A handler uses `context.IdempotencyKey`, and a job can use its run ID:

```csharp
public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct)
{
    await context.ExecuteAsync(
        new UpdateEntry { Entry = e.Event.EntryId!.Value, Set = new JsonObject { ["reviewStatus"] = "new" } },
        ct, context.IdempotencyKey);
}
```

```csharp
await context.ExecuteAsync(
    new UpdateEntry { Entry = input.Entry, Locale = "nb", Set = new JsonObject { ["heading"] = translated } },
    cancellationToken, idempotencyKey: $"{context.Run.Id}:heading");
```

When an operation asks for confirmation, such as `changesets.abandon`, `ExecuteAsync` stops with `needs_confirmation` and the reason `confirmTokenRequired`. Call `ExecuteConfirmedAsync` instead. It runs the operation's dry run and then executes the call with the returned token, so your code never handles either. Operations that need no confirmation work through `ExecuteConfirmedAsync` too.

In a handler:

```csharp
await context.ExecuteConfirmedAsync(
    new AbandonChangeset { Changeset = changesetId },
    ct, context.IdempotencyKey);
```

In a job:

```csharp
await context.ExecuteConfirmedAsync(
    new AbandonChangeset { Changeset = changesetId },
    cancellationToken, idempotencyKey: context.Run.Id.ToString());
```

With an idempotency key, a retry returns the first result before the dry run. If the content changes between the dry run and the call, the call fails with `conflict`/`approvalStale` and changes nothing.

The events these writes cause name the handler or job as their actor. When an event handler queued the run, they also include the handler's name as `origin`, so that handler does not receive them again (see [Event handlers](/docs/topics/event-handlers)).

## Failure handling and parked events

When a handler throws on an event, Aronia retries it after 30 seconds, doubling the delay with each attempt (60 s, 120 s, and so on, at most an hour apart). The handler waits at that event so its events stay in order while other handlers continue. In `Park` mode (the default), after `MaxAttempts` attempts (5 by default), the event is parked and the handler moves on to newer events. Inspect and retry parked events from the [CLI](/docs/ref/cli) or in the admin under **System**, **Event handlers**:

```sh
dotnet aronia handlers ls                           # list handlers, cursor lag, and failures
dotnet aronia handlers failures articles.published  # inspect failed events and error details
dotnet aronia handlers replay articles.published    # replay parked events
```

Replayed events are handled before the events at the handler's cursor, so they run out of order. A replay that fails is parked again with its new error.

A handler whose operation waits too long for another operation (`changesetBusy`, `entriesBusy`, or `writeBusy`) does not use an attempt, so a long write by someone else never parks an event. `handlers ls` and the admin show what it waits on, and `handlers skip` moves it on. A replay that waits too long is parked again with the busy error and the same number of attempts, and the replays after it run. Replay it again once the other operation is done.

If a handler must not skip failed events, set `OnFailure = HandlerFailureMode.Block`. It retries until it succeeds or an operator skips it with `dotnet aronia handlers skip`.

Running `dotnet aronia doctor` flags both parked events and orphaned handler cursors left behind after removing or renaming a handler. Use `dotnet aronia handlers forget` to remove orphaned cursors.

## Job definition options

`JobDefinition(Name, Schedule)` takes these options:

| Option | Default | What it does |
| --- | --- | --- |
| `Name` | (required) | The job's name used by the CLI, the admin, and its runs. |
| `Schedule` | (required, can be null) | A cron expression or interval ([Schedules](/docs/ref/handlers-and-jobs#schedules)). When null, the job runs only when queued or triggered manually. |
| `Timeout` | 10 minutes | How long one attempt can take. Its cancellation token is canceled when the timeout expires, and the attempt fails. |
| `MaxAttempts` | 3 | Attempts a run gets before it fails permanently. |
| `ConcurrencyKey` | the job's name | Runs with the same key run one at a time. By default, a job never runs twice at once. |
| `Destructive` | `false` | Marks that the job removes data, so running it manually needs `--allow-destructive` ([Running jobs manually](/docs/ref/handlers-and-jobs#running-jobs-manually)). Scheduled runs are not affected. |
| `InputOptional` | `false` | Allows an `IJob<TInput>` to run without input (`input` is `null`). Scheduled runs pass no input, so a scheduled job with input must set this or registration fails. |
| `Description` | `""` | Shown in the admin and in `jobs ls` JSON output. |

### Schedules

A schedule is one of two formats:

- A five-field cron expression in UTC (`minute hour day-of-month month day-of-week`) with `*`, lists (`1,15`), ranges (`1-5`), and steps (`*/15`). Day of week is `0` to `6` from Sunday, and `7` is Sunday too. When both day fields are restricted, either can match, as in standard cron. `"30 3 * * *"` runs at 03:30 UTC every day.
- An interval made of a whole number and `s`, `m`, `h`, or `d` (`30s`, `5m`, `2h`, `1d`), counted from when the previous slot was taken.

Each due slot queues one run, regardless of how many worker replicas are running. The first replica to take the slot queues it. A worker that was down queues one run for the slots it missed rather than one for each slot.

A scheduled job skips a slot while an earlier scheduled run of the same job is still waiting for its first attempt. The skipped slot is dropped rather than deferred, so slots of a slow job do not pile up. A run that is already running does not stop the next slot from being queued. Runs queued from code or manually are never skipped, and a run waiting for a retry does not make the schedule skip slots.

## Queue options

Outside event handlers, inject `IJobQueue`, which queues the run in its own transaction and wakes the worker. Call `QueueAsync<TJob, TInput>(input, options, ct)` for a job with input, or `QueueAsync<TJob>(options, ct)` for one without.

The input is checked against the job's contract first and throws an `ArgumentException` if it does not match. An unregistered job also throws. Both methods return a `QueuedJobRun` containing the run's ID (`Run`), the job's name, and `Existing` (`true` when an earlier run was returned instead of a new one).

`JobQueueOptions` controls the run:

| Option | What it does |
| --- | --- |
| `Key` | Deduplicates runs. While a run of the job with this key is queued and has not started its first attempt, queuing again returns that run (`Existing` is `true`) and keeps its original input. Once it starts, a new run is queued. |
| `ConcurrencyKey` | Allows one running run per key for this run. Overrides the definition's key. |
| `NotBefore` | Prevents the run from starting before this time. |

Pick `Key` when one run with the first request's input is enough (such as rebuilding an index once after several changes). When the latest input matters, queue without a key. Pick `ConcurrencyKey` when every run must execute in order, one at a time per resource.

## What a run gets

`RunAsync` receives a `JobContext`:

| Member | Description |
| --- | --- |
| `Run` | The run's record. `Run.Id` is the same on every attempt, `Run.Attempts` is the attempt number (starting at `1`), and `Run.Trigger` is `schedule`, `manual`, or `code`. Also provides `Run.Input`, `Run.Key`, `Run.ConcurrencyKey`, and `Run.NotBefore`. |
| `Clock` | The host's `TimeProvider`. |
| `Storage` | For Aronia's built-in jobs. A site's jobs change content only through `ExecuteAsync` or `ExecuteConfirmedAsync`. |
| `Services` | The dependency injection scope for this run. |
| `HeartbeatAsync(ct)` | Extends the run's lease. The scheduler sends a heartbeat automatically every third of the lease, so call this only between long batches if you need an extra extension. |
| `ExecuteAsync(operation, ct, idempotencyKey)` | Runs an [operation](/docs/topics/apis) as the job. |
| `ExecuteConfirmedAsync(operation, ct, idempotencyKey)` | Runs an operation that needs confirmation by running the dry run and then executing with the returned token. |

## Retries, timeouts and leases

An attempt fails if it throws an exception or runs past `Timeout`. When attempts remain, the run is queued again with the same ID and input after a 30-second delay that doubles with each attempt (30 s, 60 s, 120 s, and so on, with no cap). After `MaxAttempts` attempts, the run fails permanently and records the last error.

An [operation](/docs/ref/authoring-api) that waits too long for another operation (`changesetBusy`, `entriesBusy`, or `writeBusy`) does not fail the attempt. The job waits and runs it again until `Timeout`, and the error then names what it waited for. An operation that may already have acted outside Aronia, such as `webhooks.test`, is not run again.

A lease holds an active run (`Aronia:Jobs:Lease`, 1 minute by default) and is extended by heartbeats. If a worker dies mid-run, its lease expires and another worker picks up the run as its next attempt. A worker that loses its lease cancels its own attempt.

A run waits while another run with the same concurrency key is running. Each worker process runs at most `Aronia:Jobs:MaxConcurrent` runs at once (4 by default), across its worker loop and any direct scheduler calls.

The worker keeps queueing due jobs and starting queued runs while other runs are in progress. Each run executes on the thread pool, so a job that blocks synchronously does not stop the worker from starting others. When the host stops, it cancels its running jobs and waits for them to unwind.

> **Warning: Jobs can run more than once for one run**
>
> Because a job can execute more than once for a single run, make its side effects safe to repeat. Pass the run's ID as an idempotency key when the external system supports one.

## Running jobs manually

From the [CLI](/docs/ref/cli):

```sh
dotnet aronia jobs ls                                      # every job: schedule, destructive, next and latest run
dotnet aronia jobs show articles.announce                  # a job's recent runs, and its input schema
dotnet aronia jobs run sitemap.ping                        # queue a run and follow it for up to 10 minutes
dotnet aronia jobs run articles.announce --input @input.json
dotnet aronia jobs run blobs.collect --allow-destructive
```

`--input` takes JSON inline, `@file.json`, or `-` for standard input, checked against the job's input schema. A job whose input is required cannot run without it, and a job without input refuses any. `--no-wait` returns the queued run instead of following it.

In the admin, **System**, **Jobs** lists the same jobs and runs, and runs a job with input from an editor checked against the same schema. Both need the `jobs.run` permission.

A destructive job runs manually only with `--allow-destructive` (`allowDestructive: true` through the API), which nothing else implies. From the admin, it also needs a recent step-up (your passkey, or your identity provider's multi-factor sign-in), just like approvals.

A manual `jobs.run` wakes only the process that handled it, so other replicas pick it up on their next interval check. A run queued from code wakes the others through PostgreSQL notifications.

## Aronia's own jobs

Aronia declares its maintenance as jobs, listed by `dotnet aronia jobs ls` alongside yours:

| Job | Schedule | What it does |
| --- | --- | --- |
| `retention.expired` | `5m` | Removes expired idempotency keys, confirm tokens, sign-in leftovers, lapsed edit leases, and presence. |
| `retention.prune` | `30 3 * * *` | Applies the retention table to draft-class events, webhook deliveries, job runs, and expired redirects. |
| `versions.prune` | `15 3 * * *` | Removes draft checkpoints past their retention (90 days by default), keeping the last checkpoint before each publish (a published version's parent) and a part's newest version. Published versions are kept forever. Destructive. |
| `previews.pruneOverlays` | `45 3 * * *` | Removes stored version overlays no preview token needs any more. |
| `runs.prune` | `20 3 * * *` | Removes finished runs of long operations (such as applied plans), along with the plan each was given, 30 days after they finish (`Aronia:Retention:Runs`). A failed run that is removed cannot be resumed, and the plan starts afresh. Destructive. |
| `assistant.usage.prune` | `45 3 * * *` | Removes admin assistant token usage rows older than 90 days (when `Aronia.Assistant` is registered). Destructive. |
| `blobs.collect` | `0 4 * * *` | Removes uploaded files nothing references anymore, after a day's grace. Destructive. |
| `transforms.cleanup` | `15 4 * * *` | Removes cached image transforms unused for 30 days. |
| `statistics.prune` | `15 4 * * *` | Removes expired [statistics](/docs/topics/statistics) and counts belonging to purged entries or removed sites (when `Aronia.Statistics` is registered). Destructive. |
| `forms.prune` | `25 4 * * *` | Removes [form submissions](/docs/topics/forms) whose time is up, and the recipients of a form a day after it was deleted when it has no submissions left (when `Aronia.Forms` is registered). Destructive. |
| `forms.email` | None (queued when a form is sent) | Emails a form submission to the form's recipients (when `Aronia.Forms` is registered). |
| `storage.backup` | `45 2 * * *` (default when `Aronia:Storage:Sqlite:Backup:Schedule` is unset, or set to another cron, interval, or `off`) | Copies the database and checks the copy, on [SQLite storage](/docs/how-to/sqlite) only. Off in development. |
| `transforms.avif` | `*/15 * * * *` | Generates AVIF renders in the background. |
| `users.recovery` | `5m` | Sends queued account emails, including recovery links people asked for, invitations, and administrator recovery links (with `Aronia.Identity`). |
| `oauth.registrations` | `1h` | Removes dynamically registered OAuth clients that expired unused or whose connections have all ended (with `Aronia.Identity`). |

## Settings

See [Configuration](/docs/ref/configuration) for how to set these.

| Setting | Default | What it controls |
| --- | --- | --- |
| `Aronia:EventHandlers:Enabled` | `true` | Whether this process runs event handlers (in the `worker` role). |
| `Aronia:EventHandlers:Interval` | 5 seconds | How often the loop checks for events when nothing wakes it. |
| `Aronia:EventHandlers:BatchSize` | 100 (clamped to 1 to 1000) | Events read per claim. |
| `Aronia:EventHandlers:SlowAfter` | 5 seconds | Handling one event longer than this logs a warning naming the handler. |
| `Aronia:Jobs:Enabled` | `true` | Whether this process runs jobs (in the `worker` role). |
| `Aronia:Jobs:Interval` | 15 seconds | How often the scheduler looks for due jobs when nothing wakes it, and how long it waits after a failure. |
| `Aronia:Jobs:Lease` | 1 minute | How long a claimed run's lease lasts between heartbeats. |
| `Aronia:Jobs:MaxConcurrent` | 4 | The most runs in progress at once in this process. |

## Testing handlers and jobs

By default, the test host from `Aronia.Testing` runs the `web` role only, so it does not run the background worker. Pass `Aronia:Roles = web,worker` in `configuration` to run the worker loop on the fake clock instead. Tests then run handlers directly with `RunEventHandlersAsync` and run queued jobs separately with `JobScheduler.RunPendingAsync`.

You can also run the scheduler directly. `RunPendingAsync` runs queued jobs until none remain, and `RunDueAsync` queues due jobs and runs them. Both await the runs they start and share `Aronia:Jobs:MaxConcurrent`. When nothing is runnable, they return without waiting for a slot even while the worker loop holds every slot. Calling either from inside a running job throws `InvalidOperationException`. Queue the run with `IJobQueue` instead.

A scheduled job's next run is first set when the scheduler first queues due jobs, using the clock at that moment, so queue once before advancing `host.Clock`:

```csharp
private static CancellationToken Ct => TestContext.Current.CancellationToken;

var scheduler = host.Services.GetRequiredService<JobScheduler>();
await scheduler.RunPendingAsync(Ct);
await scheduler.QueueDueAsync(Ct);      // sets each schedule's next run from now

host.Clock.Advance(TimeSpan.FromDays(1));
await scheduler.RunDueAsync(Ct);
```

[Test your site](/docs/how-to/testing) shows a complete test where an event handler queues a job and the job's run is verified through the Authoring API.

Source: https://getaronia.com/docs/ref/handlers-and-jobs
