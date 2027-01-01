# Event handlers

React to content events in C#: handlers evaluate events, and background jobs run the work.

> **At a glance**
>
> Event handlers run asynchronously on the background worker after a write commits, so they cannot block or reject the triggering change. Each handler keeps its own cursor in the event log.
>
> - Queue slow or outbound work into a job instead of calling external systems directly; [separating handlers from jobs](/docs/topics/event-handlers#why-separate-handlers-from-jobs) commits the job insert with the cursor move, while handlers themselves run at least once.
> - A new handler starts at the end of the log by default (`HandlerStart.End`); set `HandlerStart.Beginning` when you need to backfill past events.
> - [Writing content from handlers](/docs/topics/event-handlers#writing-content-from-handlers) runs as `system:{name}`, which starts read-only until you grant it roles in `Aronia:Access:Grants`, and needs `context.IdempotencyKey` so retries do not act twice.
> - Failing events retry with backoff and are [parked after five attempts](/docs/topics/event-handlers#failure-handling-and-parked-events) by default so newer events keep moving; inspect or replay them with `dotnet aronia handlers`.
> - A handler does not receive events caused by its own writes or by the jobs it queued unless you set `IncludeOwnEvents = true`.

Your application code can react to lifecycle events in Aronia, such as an article being published, an entry being deleted, or a changeset being scheduled. Keep handlers fast and focused on reacting to the event. Put slow or outbound work into a [job](/docs/topics/jobs), which provides retries, a timeout, and a run record.

This page explains what an event handler is, why it is separate from a job, and how to register one. Every option and limit is in [Event handler and job options](/docs/ref/handlers-and-jobs). To deliver events to another service instead, use [webhooks](/docs/topics/webhooks); the [events reference](/docs/ref/events) lists every event type and its payload record.

## Event handlers

An **event handler** runs asynchronously on the background worker after a transaction commits. It cannot block or change the write that triggered it, because validation rules belong in the domain core. Each handler declares the event types it subscribes to and can filter by site, content type or kind, or locale:

```csharp
public sealed class OnArticlePublished : IEventHandler
{
    public static EventHandlerDefinition Definition =>
        new("articles.published", ["entry.published"]) { Types = ["article"] };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct)
    {
        var published = e.Payload<EntryPublishedPayload>();
        var paths = published.Routes.Select(r => r.Path).ToList();
        await context.Jobs.QueueAsync<AnnounceArticle, AnnounceInput>(
            new(e.Event.EntryId!.Value, paths), new() { ConcurrencyKey = $"article:{e.Event.EntryId}" }, ct);
    }
}
```

`AnnounceArticle` is the job from [Background jobs](/docs/topics/jobs). Register both in your CMS host startup:

```csharp
builder.AddAronia(cms => cms
    // …
    .AddEventHandler<OnArticlePublished>()
    .AddJob<AnnounceArticle, AnnounceInput>());
```

A handler and a job cannot share a name because both act as `system:{name}`. In this example, the payload is `EntryPublishedPayload`, read with `e.Payload<T>()`.

Each handler tracks its own cursor in the event log, so a slow or failing handler does not stall any other handler.

A new handler starts at the end of the event log by default (`HandlerStart.End`). Set `StartAt = HandlerStart.Beginning` when you need to backfill past events; see [Where a handler starts](/docs/ref/handlers-and-jobs#where-a-handler-starts).

A handler does not receive events caused by its own writes or by the jobs it queued. Otherwise, a handler that edits entries on `entry.draftSaved` would trigger itself in a loop. Set `IncludeOwnEvents = true` if it needs to receive its own events, and make sure it stops.

## Why separate handlers from jobs?

Queuing a job and moving past the event are one database transaction. The job runs separately afterward:

```mermaid
flowchart TD
    accTitle: From an event to an outside system
    accDescr: A handler reads an event from the event log. In one transaction it queues a job and its cursor moves past the event. The job runs afterwards and calls the outside system.
    log[(Event log)] --> handler
    subgraph tx [One transaction]
        handler[Handler]
        handler --> queued[Job queued]
        handler --> cursor[Cursor moved]
    end
    queued --> job[Job runs]
    job -->|HTTP, email| outside[Outside system]
```

When a handler queues a job, the job insert commits in the same database transaction that advances the handler's event-log cursor. If the process crashes mid-flight, both roll back and the event is handled again, so the job is queued **exactly once**.

> **Warning: Handlers run at least once; queue side effects as jobs**
>
> A handler itself runs **at least once** per event. Side effects performed directly inside a handler have no transactional guarantee, so an HTTP call could fire twice.

Keep handlers fast. A handler running longer than 5 seconds logs a warning, and one that reaches its timeout fails with a message telling you to move the work into a job. The default timeout is 30 seconds.

## Writing content from handlers

A handler changes content only through the [operation catalog](/docs/topics/apis), using `context.ExecuteAsync(…)` or `context.ExecuteConfirmedAsync(…)` and the operation types from `Aronia.Operations.*`. It runs as `system:{name}`, which can only read content until you grant it roles in `Aronia:Access:Grants` (see [Security](/docs/topics/security)). All core validation rules apply.

The operation commits in its own transaction, so a later handler failure does not roll it back and a retry runs it again. Pass `context.IdempotencyKey` so a repeat returns the first result instead of acting twice. [Changing content from a handler or job](/docs/ref/handlers-and-jobs#changing-content-from-a-handler-or-job) shows the grant configuration, the code for `ExecuteAsync` and `ExecuteConfirmedAsync`, and the confirmation flow.

## Failure handling and parked events

When a handler throws on an event, Aronia retries it with backoff. In `Park` mode (the default), after five attempts the event is **parked** and the handler moves on to newer events; in `Block` mode it retries until the event succeeds or an operator skips it. Inspect, replay or skip parked events with `dotnet aronia handlers`.

[Failure handling and parked events](/docs/ref/handlers-and-jobs#failure-handling-and-parked-events) lists the retry delays, the CLI commands, busy-operation rules and orphaned cursors. [Testing handlers and jobs](/docs/ref/handlers-and-jobs#testing-handlers-and-jobs) shows how to run a handler in a test. On a restored database outside production, handlers wait until `dotnet aronia env adopt` runs, unless `RunsWhenRestored = true`; see [Restoring production databases safely](/docs/how-to/backups#what-restored-mode-holds-back).

Source: https://getaronia.com/docs/topics/event-handlers
