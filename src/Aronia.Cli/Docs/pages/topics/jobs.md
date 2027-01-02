# Background jobs

Run custom code on the worker on a schedule, from an event handler, or manually, with retries, timeouts, and execution history.

> **At a glance**
>
> A job runs your own code in the background on the worker, on a schedule, queued by code or triggered manually. Each run records its input, attempts and result or error.
>
> - Implement `IJob` or `IJob<TInput>` and register it in the CMS host with a name unique across jobs and event handlers; see [Defining a job](/docs/topics/jobs#defining-a-job).
> - [Queuing a run from code](/docs/topics/jobs#queuing-a-run-from-code) accepts `Key` to collapse duplicate queued requests into one run, or `ConcurrencyKey` to serialize runs per item.
> - To [change content from a job](/docs/topics/jobs#change-content-from-a-job), call `context.ExecuteAsync` with an idempotency key and grant roles to `system:{job name}` in `Aronia:Access:Grants`.
> - A failed attempt retries with backoff, and a dead worker's run is picked up again, so a job can run more than once for one run; see [retries, timeouts and concurrency](/docs/topics/jobs#retries-timeouts-and-concurrency).
> - Jobs run on replicas with the `worker` role; outside `production`, they pause on restored databases until you run `dotnet aronia env adopt`; see [Where jobs run](/docs/topics/jobs#where-jobs-run).

A **job** runs your own code in the background on the worker. A job can run on a schedule, when code queues it (usually from an [event handler](/docs/topics/event-handlers)), or manually from the CLI or the admin. Each run records its input, attempts, and result or error. Failing runs are retried, runs that exceed their timeout are stopped, and two runs with the same concurrency key do not run at the same time. Slow or outbound work, such as HTTP calls, emails, and external syncs, belongs in a job.

Use one for work that is too slow, or too likely to fail, for a request or an event handler to wait for. Every option, schedule rule, retry, timeout, lease, CLI command and built-in job is in [Event handler and job options](/docs/ref/handlers-and-jobs).

## Defining a job

A job implements `IJob` and declares itself in a static `Definition`. `RunAsync` returns a small JSON summary, recorded with the run, or null:

```csharp
using System.Text.Json.Nodes;
using Aronia.Jobs;

public sealed class PingSearchEngines(IHttpClientFactory http) : IJob
{
    public static JobDefinition Definition => new("sitemap.ping", "0 6 * * *")
    {
        Description = "Tells search engines the sitemap changed.",
        Timeout = TimeSpan.FromMinutes(1),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var response = await http.CreateClient().GetAsync(
            "https://search.example.com/ping?sitemap=https://www.example.com/sitemap.xml", cancellationToken);
        response.EnsureSuccessStatusCode();
        return new JsonObject { ["status"] = (int)response.StatusCode };
    }
}
```

A job that takes input implements `IJob<TInput>` instead. The input is a record in a source-generated JSON serializer context, named by `InputType`. It is stored on the run, and its JSON schema is what input from the CLI and the admin is checked against:

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Aronia.Jobs;

public sealed record AnnounceInput(Guid Entry, IReadOnlyList<string> Paths);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AnnounceInput))]
public sealed partial class SiteJson : JsonSerializerContext;

public sealed class AnnounceArticle(IHttpClientFactory http) : IJob<AnnounceInput>
{
    public static JobDefinition Definition => new("articles.announce", null) { Description = "Posts a published article to the team chat." };

    public static JsonTypeInfo<AnnounceInput> InputType => SiteJson.Default.AnnounceInput;

    public async Task<JsonNode?> RunAsync(JobContext context, AnnounceInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var response = await http.CreateClient().PostAsJsonAsync("https://chat.example.com/hooks/news",
            new { text = $"New article: https://www.example.com{input.Paths[0]}" }, cancellationToken);
        response.EnsureSuccessStatusCode();
        return null;
    }
}
```

Register jobs in the CMS host. A job is resolved from dependency injection for each run, so its constructor takes services:

```csharp
builder.Services.AddHttpClient();
builder.AddAronia(cms => cms
    // …
    .AddJob<PingSearchEngines>()
    .AddJob<AnnounceArticle, AnnounceInput>());
```

Each job's name is unique in the host. A job and an event handler can't share a name either, because both act as `system:{name}`.

`RunAsync` receives a `JobContext` with the run record, the host clock, the dependency injection scope, and the operations to change content. [What a run gets](/docs/ref/handlers-and-jobs#what-a-run-gets) lists every member.

## Queuing a run from code

An event handler queues runs through `context.Jobs`. The run is inserted in the handler's transaction, which also moves its place in the event log, so it is queued exactly once per event:

```csharp
public sealed class OnArticlePublished : IEventHandler
{
    public static EventHandlerDefinition Definition =>
        new("articles.published", ["entry.published"]) { Types = ["article"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct)
    {
        var published = e.Payload<EntryPublishedPayload>();
        await context.Jobs.QueueAsync<AnnounceArticle, AnnounceInput>(
            new(e.Event.EntryId!.Value, [.. published.Routes.Select(r => r.Path)]),
            new() { ConcurrencyKey = $"article:{e.Event.EntryId}" }, ct);
    }
}
```

Outside event handlers, inject `IJobQueue`, which queues the run in its own transaction and wakes the worker. Call `QueueAsync<TJob, TInput>(input, options, ct)` for a job with input, or `QueueAsync<TJob>(options, ct)` for one without.

Use `Key` to collapse duplicate requests while a run with that key is waiting to start. Later calls return the waiting run and its input. Use `ConcurrencyKey` when every run must happen, in order, one at a time per thing. [Queue options](/docs/ref/handlers-and-jobs#queue-options) lists every option, what `QueueAsync` returns, and the errors it throws.

## Change content from a job

A job changes content only through `context.ExecuteAsync(…)` or `context.ExecuteConfirmedAsync(…)`, with the operation types from `Aronia.Operations.*`. It acts as `system:{job name}`, which can read content and nothing more until you grant it roles in configuration (see [Security](/docs/topics/security)). Pass an idempotency key that stays the same across attempts, such as the run's ID, so a retry returns the first result instead of acting twice.

[Changing content from a handler or job](/docs/ref/handlers-and-jobs#changing-content-from-a-handler-or-job) shows the grant configuration, the code for both calls, and the confirmation flow.

## Retries, timeouts and concurrency

An attempt fails if it throws an exception or runs past its timeout. When attempts remain, the run is queued again with the same ID and input after a delay that doubles with each attempt. After `MaxAttempts` attempts, the run fails permanently and records the last error.

A lease holds an active run. If a worker dies mid-run, its lease expires and another worker picks up the run as its next attempt, so a job can run more than once for one run. Make its side effects safe to repeat, and pass the run's ID as an idempotency key when the external system supports one. Runs with the same concurrency key run one at a time.

[Retries, timeouts and leases](/docs/ref/handlers-and-jobs#retries-timeouts-and-leases) lists the exact delays, defaults and errors. To run a job by hand, see [Running jobs manually](/docs/ref/handlers-and-jobs#running-jobs-manually).

## Where jobs run

Jobs run in the `worker` role (`Aronia:Roles`), with `Aronia:Jobs:Enabled` on by default. A host with both roles (the default) runs them itself. A deployment can run them on dedicated worker replicas instead (see [Deploy to production](/docs/how-to/deploy)), except on [SQLite storage](/docs/how-to/sqlite), where one process does everything.

Any number of workers can run, and each run is claimed by one worker. A web-only host still accepts `jobs.run` and queues from code; a worker runs what it queues. A worker checks for due work every `Aronia:Jobs:Interval` (15 seconds), when a run is queued, and when one of its running runs ends. `Aronia:Jobs:MaxConcurrent` (4) is the most runs one process runs at once. [Settings](/docs/ref/handlers-and-jobs#settings) lists every scheduler and handler setting.

Outside production, a database restored from another environment holds jobs back until you run `dotnet aronia env adopt`; see [Restoring production databases safely](/docs/how-to/backups#what-restored-mode-holds-back). Aronia's own maintenance jobs are listed in [Aronia's own jobs](/docs/ref/handlers-and-jobs#aronia-s-own-jobs), and [Testing handlers and jobs](/docs/ref/handlers-and-jobs#testing-handlers-and-jobs) shows how to run a job in a test.

Source: https://getaronia.com/docs/topics/jobs
