using System.Globalization;
using System.Text.Json.Serialization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Events;

[Operation("handlers.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.HandlersManage],
    Summary = "List the event handlers: each declared one's events, kinds and filters, its cursor and lag, its parked events and the event it waits on (one it failed on, or one whose handling waits for another operation); handlers that have a cursor but are no longer declared are listed too (forget them with handlers.forget).")]
[HttpEndpoint("GET", "handlers")]
[OperationExample("Every event handler", "{}")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListHandlers : IOperation<HandlerList>;

[Operation("handlers.failures", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.HandlersManage],
    Summary = "List the events event handlers failed on: parked (the handler moved on; replay them with handlers.replay), retrying (the handler waits) or waiting to be replayed, with the error and the attempts.")]
[HttpEndpoint("GET", "handlers/failures")]
[OperationExample("Every handler's parked events", """{ "state": "parked" }""")]
[OperationExample("One handler's failures", """{ "handler": "slack.articles" }""")]
[OperationReasons(RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListHandlerFailures : IOperation<HandlerFailureList>
{
    /// <summary>Only this handler's.</summary>
    public string? Handler { get; init; }

    /// <summary>Only failures in this state.</summary>
    [System.ComponentModel.DataAnnotations.AllowedValues(HandlerFailureStates.Parked, HandlerFailureStates.Retrying, HandlerFailureStates.Replay)]
    public string? State { get; init; }

    /// <summary>How many to return (default 100, at most 1000).</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 1000)]
    public int? Limit { get; init; }
}

[Operation("handlers.replay", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.HandlersManage],
    Summary = "Replay a handler's parked events (one, or all of them): the worker handles them again, before the events at its cursor, and a replay that fails is parked again with its new error.")]
[HttpEndpoint("POST", "handlers/{handler}/replay")]
[OperationExample("Replay every parked event of a handler", """{ "handler": "slack.articles" }""")]
[OperationExample("Replay one parked event", """{ "handler": "slack.articles", "event": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Handler, NotFoundReason.HandlerFailure)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplayHandlerEvents : IOperation<HandlerReplayResult>
{
    public required string Handler { get; init; }

    /// <summary>The parked event to replay (its id); all of the handler's parked events when left out.</summary>
    public Guid? Event { get; init; }
}

[Operation("handlers.skip", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.HandlersManage],
    Summary = "Move a handler past the event it is waiting on (one it keeps failing on, a blocking handler's above all, or one whose handling keeps waiting for another operation): the event is parked, so it can still be replayed, and the handler goes on with the next. Needs the confirm token from a dry run.")]
[HttpEndpoint("POST", "handlers/{handler}/skip")]
[OperationExample("Skip the event a handler is stuck on", """{ "handler": "search.mirror" }""")]
[OperationReasons(NotFoundReason.Handler, ConflictReason.HandlerNotBlocked, NeedsConfirmationReason.ConfirmTokenRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SkipHandlerEvent : IOperation<HandlerSkipResult>
{
    public required string Handler { get; init; }
}

[Operation("handlers.forget", Effect = Effect.Write, Scope = Scopes.Admin, Permissions = [Permissions.HandlersManage],
    Summary = "Remove the cursor and the parked events of an event handler that is no longer declared (a renamed or removed handler). A declared handler can't be forgotten.")]
[HttpEndpoint("POST", "handlers/{handler}/forget")]
[OperationExample("Forget a removed handler", """{ "handler": "slack.articles" }""")]
[OperationReasons(NotFoundReason.Handler, ConflictReason.HandlerDeclared)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ForgetHandler : IOperation<HandlerForgetResult>
{
    public required string Handler { get; init; }
}

/// <summary>
/// The event handlers (<see cref="Items"/>), and whether this host runs them (<see cref="RunnerOn"/>: the worker role with
/// <c>Aronia:EventHandlers:Enabled</c>) and whether a restored database holds them back (<see cref="Restored"/>).
/// </summary>
public sealed record HandlerList(IReadOnlyList<HandlerView> Items, bool RunnerOn, bool Restored);

/// <summary>
/// An event handler: its declaration (null fields for one no longer declared), its cursor (<c>{txId}.{position}</c>,
/// null before its first run), its lag (events after the cursor, counted up to 1000, and when the oldest happened), its
/// failures by state, and the event it waits on, if any. Its kinds are the manifest kinds it filters on.
/// </summary>
public sealed record HandlerView(
    string Name,
    bool Declared,
    string? Description,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> Sites,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> Locales,
    string? OnFailure,
    string? StartAt,
    int? MaxAttempts,
    int? TimeoutSeconds,
    bool RunsWhenRestored,
    bool IncludeOwnEvents,
    string? Cursor,
    DateTimeOffset? CursorUpdatedAt,
    long Pending,
    DateTimeOffset? OldestPendingAt,
    int Parked,
    int Retrying,
    int Replaying,
    HandlerFailureView? WaitingOn);

/// <summary>
/// An event a handler failed on: the event, its state, the attempts, the last error and when it is tried again. When the last
/// attempt only waited for another operation, <see cref="Reason"/> says so (<c>changesetBusy</c>, <c>entriesBusy</c>, <c>writeBusy</c>); such a
/// wait isn't counted in <see cref="Attempts"/>.
/// </summary>
public sealed record HandlerFailureView(
    string Handler,
    Guid Event,
    string EventType,
    string State,
    int Attempts,
    string Error,
    DateTimeOffset FirstFailedAt,
    DateTimeOffset LastFailedAt,
    DateTimeOffset? NextAttemptAt,
    string? Reason)
{
    public static HandlerFailureView From(HandlerFailureRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new(row.Handler, row.EventId, row.EventType, row.State, row.Attempts, row.Error, row.FirstFailedAt, row.LastFailedAt, row.NextAttemptAt, row.Reason);
    }
}

public sealed record HandlerFailureList(IReadOnlyList<HandlerFailureView> Items);

/// <summary>How many parked events will be handled again.</summary>
public sealed record HandlerReplayResult(string Handler, int Replaying);

/// <summary>The event skipped (now parked) and the handler's cursor after it.</summary>
public sealed record HandlerSkipResult(string Handler, HandlerFailureView Skipped, string Cursor);

/// <summary>What forgetting removed: the cursor, and how many parked or failing events.</summary>
public sealed record HandlerForgetResult(string Handler, bool Cursor, int Failures);

internal static class HandlerViews
{
    public static string Format(EventCursor cursor) => string.Create(CultureInfo.InvariantCulture, $"{cursor.TxId}.{cursor.Position}");

    /// <summary>A handler that is declared, or has a cursor or failures (so it was once): else not found.</summary>
    public static async ValueTask<EventHandlerRegistration?> FindAsync(EventHandlers handlers, OperationContext ctx, string name, CancellationToken ct)
    {
        if (handlers.Find(name) is { } declared)
        {
            return declared;
        }
        if (await ctx.Session.Events.GetConsumerCursorAsync(EventHandlers.ConsumerOf(name), ct).ConfigureAwait(false) is null
            && (await ctx.Session.Events.ListHandlerFailuresAsync(name, null, 1, ct).ConfigureAwait(false)).Count == 0)
        {
            throw Fail.NotFound(NotFoundReason.Handler, $"There is no event handler '{name}'.",
                handlers.Handlers.Count == 0 ? "This host declares no event handlers." : $"The event handlers are: {string.Join(", ", handlers.Handlers.Select(h => h.Definition.Name))}.");
        }
        return null;
    }

    /// <summary>
    /// The event a handler waits on: its oldest retrying failure after its cursor (the cursor stays before it). A
    /// retrying row the cursor has passed (an event the handler stopped wanting) is no wait.
    /// </summary>
    public static async ValueTask<HandlerFailureRow?> WaitingOnAsync(OperationContext ctx, string name, CancellationToken ct)
    {
        if (await ctx.Session.Events.GetConsumerCursorAsync(EventHandlers.ConsumerOf(name), ct).ConfigureAwait(false) is not { } cursor)
        {
            return null;
        }
        return (await ctx.Session.Events.ListHandlerFailuresAsync(name, HandlerFailureStates.Retrying, 1000, ct).ConfigureAwait(false))
            .FirstOrDefault(f => f.Cursor.IsAfter(cursor));
    }
}

internal sealed class ListHandlersHandler(EventHandlers handlers, HostInfo? host = null, Hosting.EnvironmentState? environment = null)
    : IOperationHandler<ListHandlers, HandlerList>
{
    public async ValueTask<HandlerList> Handle(ListHandlers op, OperationContext ctx, CancellationToken ct)
    {
        var consumers = (await ctx.Session.Events.GetConsumersAsync(1000, ct).ConfigureAwait(false))
            .Where(c => c.Name.StartsWith(EventHandlers.ConsumerPrefix, StringComparison.Ordinal))
            .ToDictionary(c => c.Name[EventHandlers.ConsumerPrefix.Length..], StringComparer.Ordinal);
        var counts = await ctx.Session.Events.CountHandlerFailuresAsync(ct).ConfigureAwait(false);
        // A handler waits on a retrying event only while its cursor is before it.
        var waiting = (await ctx.Session.Events.ListHandlerFailuresAsync(null, HandlerFailureStates.Retrying, 10_000, ct).ConfigureAwait(false))
            .Where(f => consumers.TryGetValue(f.Handler, out var c) && f.Cursor.IsAfter(c.Cursor))
            .GroupBy(f => f.Handler, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var names = handlers.Handlers.Select(h => h.Definition.Name).Concat(consumers.Keys).Concat(counts.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var items = new List<HandlerView>();
        foreach (var name in names)
        {
            var d = handlers.Find(name)?.Definition;
            var lag = consumers.GetValueOrDefault(name);
            var count = counts.GetValueOrDefault(name) ?? new Dictionary<string, int>();
            items.Add(new HandlerView(name, d is not null, d?.Description, d?.Events ?? [], d?.Sites ?? [], d?.Types ?? [], d?.Kinds ?? [], d?.Locales ?? [],
                d is null ? null : Fail.CamelCase(d.OnFailure.ToString()), d is null ? null : Fail.CamelCase(d.StartAt.ToString()), d?.MaxAttempts,
                d is null ? null : (int)d.Timeout.TotalSeconds, d?.RunsWhenRestored ?? false, d?.IncludeOwnEvents ?? false,
                lag is null ? null : HandlerViews.Format(lag.Cursor), lag?.UpdatedAt, lag?.Pending ?? 0, lag?.OldestPendingAt,
                count.GetValueOrDefault(HandlerFailureStates.Parked), count.GetValueOrDefault(HandlerFailureStates.Retrying), count.GetValueOrDefault(HandlerFailureStates.Replay),
                waiting.TryGetValue(name, out var w) ? HandlerFailureView.From(w) : null));
        }
        var restored = environment is not null && !await environment.AllowsOutboundAsync(ctx.Session, ct).ConfigureAwait(false);
        return new HandlerList(items, handlers.Options.Enabled && (host?.Roles ?? ["worker"]).Contains("worker", StringComparer.Ordinal), restored);
    }
}

internal sealed class ListHandlerFailuresHandler : IOperationHandler<ListHandlerFailures, HandlerFailureList>
{
    public async ValueTask<HandlerFailureList> Handle(ListHandlerFailures op, OperationContext ctx, CancellationToken ct) =>
        new([.. (await ctx.Session.Events.ListHandlerFailuresAsync(op.Handler, op.State, Math.Clamp(op.Limit ?? 100, 1, 1000), ct).ConfigureAwait(false))
            .Select(HandlerFailureView.From)]);
}

internal sealed class ReplayHandlerEventsHandler(EventHandlers handlers) : IOperationHandler<ReplayHandlerEvents, HandlerReplayResult>
{
    public async ValueTask<HandlerReplayResult> Handle(ReplayHandlerEvents op, OperationContext ctx, CancellationToken ct)
    {
        if (await HandlerViews.FindAsync(handlers, ctx, op.Handler, ct).ConfigureAwait(false) is null)
        {
            // Nothing would handle them: only a declared handler's loop replays.
            throw Fail.NotFound(NotFoundReason.Handler, $"The event handler '{op.Handler}' is no longer declared, so its parked events can't be replayed.",
                $"Declare it again to replay them, or remove its cursor and parked events with handlers.forget (aronia handlers forget {op.Handler}).");
        }
        if (op.Event is { } id && await ctx.Session.Events.GetHandlerFailureAsync(op.Handler, id, ct).ConfigureAwait(false) is not { State: HandlerFailureStates.Parked or HandlerFailureStates.Replay })
        {
            throw Fail.NotFound(NotFoundReason.HandlerFailure, $"The event handler '{op.Handler}' has no parked event {id}.",
                $"List its parked events with handlers.failures (aronia handlers failures {op.Handler}).");
        }
        // Counts the events this call marked: one already waiting to be replayed isn't counted again.
        var marked = await ctx.Session.Events.MarkHandlerReplayAsync(op.Handler, op.Event, ctx.Now, ct).ConfigureAwait(false);
        return new HandlerReplayResult(op.Handler, marked);
    }
}

internal sealed class SkipHandlerEventHandler(EventHandlers handlers) : IOperationHandler<SkipHandlerEvent, HandlerSkipResult>
{
    public async ValueTask<HandlerSkipResult> Handle(SkipHandlerEvent op, OperationContext ctx, CancellationToken ct)
    {
        await HandlerViews.FindAsync(handlers, ctx, op.Handler, ct).ConfigureAwait(false);
        var consumer = EventHandlers.ConsumerOf(op.Handler);
        // The handler's claim, waiting for an event it is handling now: the cursor and its failures stay as read here.
        await ctx.Session.Events.ClaimConsumerAsync(consumer, ct).ConfigureAwait(false);
        var waiting = await HandlerViews.WaitingOnAsync(ctx, op.Handler, ct).ConfigureAwait(false)
            ?? throw Fail.Conflict(ConflictReason.HandlerNotBlocked, $"The event handler '{op.Handler}' isn't waiting on an event.",
                "See where it is with handlers.list; its parked events are replayed with handlers.replay.");
        ctx.Observe("waitingOn", $"{waiting.EventId}:{waiting.Attempts}");
        var why = waiting.Reason is null
            ? $"it failed on {waiting.Attempts} time(s)"
            : waiting.Attempts == 0
                ? "whose handling waits for another operation"
                : $"whose handling waits for another operation, after failing on it {waiting.Attempts} time(s)";
        ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Skipping an event needs confirming",
            $"The event handler '{op.Handler}' moves past the {waiting.EventType} event {waiting.EventId}{(waiting.Reason is null ? " " : ", ")}{why} ({(ctx.Actor.WithholdsPersonalData ? EntryLoader.WithheldText : waiting.Error)}). The event is parked, so it can be replayed later.");
        var parked = waiting with { State = HandlerFailureStates.Parked, NextAttemptAt = null };
        await ctx.Session.Events.SaveHandlerFailureAsync(parked, ct).ConfigureAwait(false);
        await ctx.Session.Events.MoveConsumerAsync(consumer, waiting.Cursor, ctx.Now, ct).ConfigureAwait(false);
        // As every move does (EventHandlers.PassAsync): nothing retries a row behind the cursor.
        await ctx.Session.Events.DeleteRetryingHandlerFailuresAsync(op.Handler, waiting.Cursor, ct).ConfigureAwait(false);
        return new HandlerSkipResult(op.Handler, HandlerFailureView.From(parked), HandlerViews.Format(waiting.Cursor));
    }
}

internal sealed class ForgetHandlerHandler(EventHandlers handlers) : IOperationHandler<ForgetHandler, HandlerForgetResult>
{
    public async ValueTask<HandlerForgetResult> Handle(ForgetHandler op, OperationContext ctx, CancellationToken ct)
    {
        if (await HandlerViews.FindAsync(handlers, ctx, op.Handler, ct).ConfigureAwait(false) is not null)
        {
            throw Fail.Conflict(ConflictReason.HandlerDeclared, $"The event handler '{op.Handler}' is declared by this host, so it can't be forgotten.",
                "Remove it from the host's code and deploy; then forget it.");
        }
        var consumer = EventHandlers.ConsumerOf(op.Handler);
        await ctx.Session.Events.ClaimConsumerAsync(consumer, ct).ConfigureAwait(false);
        var failures = await ctx.Session.Events.DeleteHandlerFailuresAsync(op.Handler, ct).ConfigureAwait(false);
        var cursor = await ctx.Session.Events.DeleteConsumerAsync(consumer, ct).ConfigureAwait(false);
        return new HandlerForgetResult(op.Handler, cursor, failures);
    }
}
