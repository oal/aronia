using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Jobs;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Events;

/// <summary>
/// An event handler (docs/spec/10-platform.md#event-handlers, ADR 0030): the site's own code reacting to events after
/// they commit, declared with <c>cms.AddEventHandler&lt;T&gt;()</c>. It never runs before a write and can't veto or
/// change one.
/// <para>
/// <b>A handler decides, a job does.</b> What the handler writes in <see cref="EventHandlerContext.Session"/> (above all a
/// job it queues through <see cref="EventHandlerContext.Jobs"/>) commits in the same transaction as its cursor moving past
/// the event, so it happens exactly once; the handler itself may run more than once (delivery is at least once, and the
/// event's id is the idempotency key). Keep it quick: while its transaction is open after its first write it holds back
/// every consumer of the event log. Slow or outbound work (HTTP calls, emails) goes into a job, which has retries, a
/// timeout and a run record. A handler running longer than 5 s logs a warning; its timeout (default 30 s) fails it.
/// </para>
/// </summary>
public interface IEventHandler
{
    static abstract EventHandlerDefinition Definition { get; }

    /// <summary>Handles one event the definition matches. Throwing fails it: it is retried, then parked (or, with <see cref="HandlerFailureMode.Block"/>, retried until it succeeds).</summary>
    Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken);
}

/// <summary>What a handler does with an event it keeps failing on.</summary>
public enum HandlerFailureMode
{
    /// <summary>After the last attempt the event is parked (kept for a replay) and the handler moves on.</summary>
    Park,

    /// <summary>The handler retries the event until it succeeds (or someone skips it), so strict order holds.</summary>
    Block,
}

/// <summary>Where a new handler starts reading the log.</summary>
public enum HandlerStart
{
    /// <summary>At the end of the log: events from when it is first declared on.</summary>
    End,

    /// <summary>At the beginning: a backfill over every event still in the log.</summary>
    Beginning,
}

/// <summary>
/// An event handler's declaration: its name (its consumer is <c>handler:{name}</c>; renaming makes a new handler), the
/// event types it handles (exactly, by <c>prefix.*</c> or <c>*</c>) and optional sites, content types and locales, as
/// webhooks filter.
/// </summary>
public sealed record EventHandlerDefinition(string Name, IReadOnlyList<string> Events)
{
    /// <summary>Only events about these sites (an event naming no site matches).</summary>
    public IReadOnlyList<string> Sites { get; init; } = [];

    /// <summary>Only events about entries of these content types (an event naming no type matches).</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary>
    /// Only events about entries of these kinds, as the manifest names them: <c>page</c>, <c>entry</c>, <c>component</c>,
    /// <c>asset</c> (an event naming no type matches). Resolved against the schema when an event is matched, so a model
    /// that changes while the host runs is followed. With <see cref="Types"/>, both narrow.
    /// </summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>Only events about these locales (an event naming no locale matches).</summary>
    public IReadOnlyList<string> Locales { get; init; } = [];

    /// <summary>Attempts before an event is parked (default 5), retried after 30 s, doubling.</summary>
    public int MaxAttempts { get; init; } = 5;

    public HandlerFailureMode OnFailure { get; init; } = HandlerFailureMode.Park;

    public HandlerStart StartAt { get; init; } = HandlerStart.End;

    /// <summary>How long handling one event may take (default 30 s): longer fails it, telling it to queue a job.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether it runs on a restored database before adoption (it is outbound by default, so it doesn't).</summary>
    public bool RunsWhenRestored { get; init; }

    /// <summary>
    /// Whether it gets events its own actor (<c>system:{name}</c>) or the jobs it queued through its context caused; off, so
    /// a handler that edits on publish (or queues a job that does) can't feed itself.
    /// </summary>
    public bool IncludeOwnEvents { get; init; }

    public string Description { get; init; } = "";

    /// <summary>The consumer name in the event log.</summary>
    public string Consumer => EventHandlers.ConsumerOf(Name);

    /// <summary>Refuses a declaration that can't work (at registration, so a host doesn't start with it).</summary>
    public static void Validate(EventHandlerDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Name) || definition.Name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || definition.Name.Length > 100)
        {
            throw new InvalidOperationException($"Aronia: the event handler name '{definition.Name}' must be 1-100 characters without spaces.");
        }
        if (definition.Events.Count == 0)
        {
            throw new InvalidOperationException($"Aronia: the event handler '{definition.Name}' handles no event types.");
        }
        if (definition.MaxAttempts < 1)
        {
            throw new InvalidOperationException($"Aronia: the event handler '{definition.Name}' needs at least one attempt.");
        }
        if (definition.Timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"Aronia: the event handler '{definition.Name}' needs a positive timeout.");
        }
        foreach (var kind in definition.Kinds)
        {
            if (kind is not ("page" or "entry" or "component" or "asset"))
            {
                throw new InvalidOperationException($"Aronia: the event handler '{definition.Name}' filters on kind '{kind}', which isn't one of page, entry, component or asset.");
            }
        }
    }
}

/// <summary>A handler the host has: its declaration and its type (resolved from a DI scope per event).</summary>
public sealed record EventHandlerRegistration(EventHandlerDefinition Definition, Type Type);

/// <summary>Settings of the handlers' loop (<c>Aronia:EventHandlers</c>).</summary>
public sealed class EventHandlerOptions
{
    /// <summary>Whether this process runs event handlers (in the worker role; default on).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the loop looks for events when nothing wakes it (default 5 s).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Events read per claim (default 100).</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Handling one event longer than this logs a warning naming the handler (default 5 s).</summary>
    public TimeSpan SlowAfter { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// What a handler gets for one event: the claim's storage session (its writes commit with the cursor), the job queue in
/// that session, its scope's services, and operations to run as itself.
/// </summary>
public sealed class EventHandlerContext
{
    private readonly IServiceProvider _services;

    internal EventHandlerContext(EventHandlerDefinition definition, LoggedEvent e, IStorageSession session, IJobQueue jobs, IServiceProvider services, TimeProvider clock, int attempt)
    {
        Definition = definition;
        Event = e;
        Session = session;
        Jobs = jobs;
        _services = services;
        Clock = clock;
        Attempt = attempt;
    }

    public EventHandlerDefinition Definition { get; }

    public LoggedEvent Event { get; }

    /// <summary>
    /// The claim's transaction: what is written here commits with the handler's cursor moving past the event, or not at
    /// all. Keep it short: after the first write it holds back every event consumer until it commits.
    /// </summary>
    public IStorageSession Session { get; }

    /// <summary>Queues job runs in <see cref="Session"/>'s transaction: queued exactly once, with the cursor.</summary>
    public IJobQueue Jobs { get; }

    /// <summary>The services of this event's scope.</summary>
    public IServiceProvider Services => _services;

    public TimeProvider Clock { get; }

    /// <summary>Which attempt at this event this is (1 the first time).</summary>
    public int Attempt { get; }

    /// <summary>A key for work this event causes, stable across attempts: <c>{handler}:{event id}</c>.</summary>
    public string IdempotencyKey => $"{Definition.Name}:{Event.Event.Id:N}";

    /// <summary>
    /// Runs an operation as the handler (<c>system:{name}</c>, holding only what <c>Aronia:Access:Grants</c> gives that
    /// id, and reading content), in its own transaction, with every rule applying as for any caller. It commits on its
    /// own, so it is at least once: pass an idempotency key (from <see cref="IdempotencyKey"/>) when a repeat must not
    /// repeat it. The events it causes don't come back to this handler unless it sets <c>IncludeOwnEvents</c>. Work that
    /// reaches outside Aronia belongs in a job: on SQLite, an operation begun inside a handler's session that has already
    /// written joins its transaction, so an external operation's claim isn't durable until the handler commits and could
    /// act twice if the transaction rolls back.
    /// </summary>
    public Task<TResult> ExecuteAsync<TResult>(IOperation<TResult> operation, CancellationToken cancellationToken, string? idempotencyKey = null) =>
        CodeActors.ExecuteAsync(_services, Definition.Name, operation, idempotencyKey, cancellationToken);

    /// <summary>
    /// Like <see cref="ExecuteAsync{TResult}"/>, for an operation that needs confirming: it runs the operation's dry
    /// run and then the call with the token that gave, without exposing either. An operation that needs no
    /// confirmation runs too. A retry with the same idempotency key returns its first result without a dry run; a
    /// change between the dry run and the call fails as a conflict and changes nothing. A dry run leaves the handler's
    /// session as it was.
    /// </summary>
    public Task<TResult> ExecuteConfirmedAsync<TResult>(IOperation<TResult> operation, CancellationToken cancellationToken, string? idempotencyKey = null) =>
        CodeActors.ExecuteConfirmedAsync(_services, Definition.Name, operation, idempotencyKey, cancellationToken);
}

/// <summary>Reading an event's payload as its public record.</summary>
public static class LoggedEventExtensions
{
    /// <summary>The payload as <typeparamref name="T"/> (a record in <c>Aronia.Events</c>, such as <see cref="EntryPublishedPayload"/>).</summary>
    public static T Payload<T>(this LoggedEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var info = AroniaJson.Context.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new InvalidOperationException($"{typeof(T).Name} isn't an event payload Aronia knows; read e.Event.Payload as JSON instead.");
        return e.Event.Payload.Deserialize(info) ?? throw new InvalidOperationException($"The event {e.Event.Id} has an empty payload.");
    }

    /// <summary>The payload with a contract of the caller's (a source-generated context of its own).</summary>
    public static T Payload<T>(this LoggedEvent e, JsonTypeInfo<T> info)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.Event.Payload.Deserialize(info) ?? throw new InvalidOperationException($"The event {e.Event.Id} has an empty payload.");
    }
}

/// <summary>Whether an event matches a filter of event types, sites, content types and locales (webhooks and event handlers).</summary>
public static class EventFilters
{
    public static bool Matches(IReadOnlyCollection<string> events, IReadOnlyCollection<string> sites, IReadOnlyCollection<string> types, IReadOnlyCollection<string> locales,
        EventRecord e, IReadOnlyCollection<string>? kinds = null, Func<string, string?>? kindOf = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(e);
        if (!events.Any(pattern => pattern == "*" || pattern == e.Type || (pattern.EndsWith(".*", StringComparison.Ordinal) && e.Type.StartsWith(pattern[..^1], StringComparison.Ordinal))))
        {
            return false;
        }
        var site = e.Payload["site"] is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>() : null;
        if (sites.Count > 0 && site is not null && !sites.Contains(site))
        {
            return false;
        }
        var entryTypes = new List<string>();
        if (e.Payload["type"] is JsonValue t && t.GetValueKind() == JsonValueKind.String)
        {
            entryTypes.Add(t.GetValue<string>());
        }
        entryTypes.AddRange((e.Payload["entries"] as JsonArray ?? []).OfType<JsonObject>().Select(x => (string?)x["type"]).OfType<string>());
        if ((types.Count > 0 || kinds is { Count: > 0 }) && entryTypes.Count > 0)
        {
            var filteredKinds = kinds is { Count: > 0 };
            if (!entryTypes.Any(key => (types.Count == 0 || types.Contains(key))
                && (!filteredKinds || kindOf?.Invoke(key) is { } kind && kinds!.Contains(kind))))
            {
                return false;
            }
        }
        var eventLocales = (e.Payload["locales"] as JsonArray ?? []).Select(l => (string?)l).OfType<string>().ToList();
        if (e.Payload["locale"] is JsonValue l && l.GetValueKind() == JsonValueKind.String)
        {
            eventLocales.Add(l.GetValue<string>());
        }
        return locales.Count == 0 || eventLocales.Count == 0 || eventLocales.Any(locales.Contains);
    }
}

/// <summary>Thrown for a handler that ran past its timeout: its message says what to do instead.</summary>
public sealed class EventHandlerTimeoutException(string message) : TimeoutException(message);

/// <summary>
/// Runs the event handlers (docs/spec/10-platform.md#event-handlers, ADR 0030). Each handler is a consumer of its own,
/// so a slow or broken one holds back only itself. Every event is handled in a transaction of its own that first takes
/// the handler's claim (a transaction-scoped advisory lock), reads its cursor and the events after it, and then holds
/// what the handler writes and the cursor's move past the event (with any events before it the handler doesn't match):
/// both commit, or neither does. A failing event is retried with backoff while the cursor waits, then parked
/// (<c>handler_failures</c>) and passed, unless the handler blocks. Replays of parked events are handled first, out of
/// order. Nothing is claimed on a restored database (but by handlers that run there) until it is adopted.
/// </summary>
public sealed partial class EventHandlers(
    IStorage storage,
    IServiceProvider services,
    IEnumerable<EventHandlerRegistration> registrations,
    EventHandlerOptions options,
    TimeProvider clock,
    ILogger<EventHandlers> logger,
    JobQueue jobs,
    Hosting.EnvironmentState? environment = null,
    Schema.SchemaRegistry? registry = null)
{
    /// <summary>Whether events are handled here: not beside an applied model this host can't work beside (docs/spec/02-architecture.md#hosts-on-an-older-model).</summary>
    private bool AcceptsWork => registry?.AcceptsWork != false;

    /// <summary>The prefix of handlers' consumer names.</summary>
    public const string ConsumerPrefix = "handler:";

    public static string ConsumerOf(string name) => ConsumerPrefix + name;

    private readonly IReadOnlyList<EventHandlerRegistration> _handlers = [.. registrations.OrderBy(r => r.Definition.Name, StringComparer.Ordinal)];

    public EventHandlerOptions Options => options;

    public IReadOnlyList<EventHandlerRegistration> Handlers => _handlers;

    public EventHandlerRegistration? Find(string name) => _handlers.FirstOrDefault(h => h.Definition.Name == name);

    /// <summary>The consumers adopting a restored database moves to the end of the log: every handler that doesn't run there.</summary>
    public IReadOnlyList<string> OutboundConsumers => [.. _handlers.Where(h => !h.Definition.RunsWhenRestored).Select(h => h.Definition.Consumer)];

    /// <summary>Gives each declared handler its cursor if it has none (at the end of the log, or the beginning for a backfill), and warns about type filters the model doesn't have.</summary>
    public async Task EnsureConsumersAsync(CancellationToken cancellationToken = default)
    {
        if (_handlers.Count == 0)
        {
            return;
        }
        if (registry is null && _handlers.Any(h => h.Definition.Kinds.Count > 0))
        {
            throw new InvalidOperationException("Aronia: an event handler filters on Kinds, but no schema registry is registered. Register AddAronia's schema services or remove the handler's Kinds.");
        }
        WarnUnknownTypes();
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        foreach (var handler in _handlers)
        {
            await session.Events.EnsureConsumerAsync(handler.Definition.Consumer, handler.Definition.StartAt == HandlerStart.End, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Warns once for each handler type key the model doesn't have by key or an earlier name (a warning, not a refusal: an older host may meet a newer model).</summary>
    private void WarnUnknownTypes()
    {
        if (registry is null)
        {
            return;
        }
        var view = registry.View;
        var schema = view.Schema;
        var stored = view.StoredSchema;
        foreach (var handler in _handlers)
        {
            foreach (var key in handler.Definition.Types)
            {
                if (schema.FindTypeOrAlias(key) is null && stored.FindTypeOrAlias(key) is null && _warnedUnknownTypes.TryAdd((handler.Definition.Name, key), true))
                {
                    LogUnknownType(logger, handler.Definition.Name, key);
                }
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Handler, string Type), bool> _warnedUnknownTypes = new();

    /// <summary>Runs every handler over what it hasn't handled yet. Returns how many events were handled (successfully).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var handled = 0;
        foreach (var handler in _handlers)
        {
            handled += await RunAsync(handler, cancellationToken).ConfigureAwait(false);
        }
        return handled;
    }

    /// <summary>Runs one handler (by name) over what it hasn't handled yet.</summary>
    public Task<int> RunAsync(string name, CancellationToken cancellationToken = default) =>
        RunAsync(Find(name) ?? throw new ArgumentException($"There is no event handler '{name}'.", nameof(name)), cancellationToken);

    private async Task<int> RunAsync(EventHandlerRegistration handler, CancellationToken cancellationToken)
    {
        if (!handler.Definition.RunsWhenRestored && environment is not null && !await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }
        if (!AcceptsWork)
        {
            return 0;
        }
        var handled = await ReplayAsync(handler, cancellationToken).ConfigureAwait(false);
        while (!cancellationToken.IsCancellationRequested && AcceptsWork)
        {
            var step = await StepAsync(handler, cancellationToken).ConfigureAwait(false);
            if (step == Step.Handled)
            {
                handled++;
            }
            else if (step == Step.Stop)
            {
                break;
            }
        }
        return handled;
    }

    private enum Step
    {
        Handled,
        Moved,
        Stop,
    }

    /// <summary>One transaction: the claim, the next event the handler matches (passing the ones it doesn't), handled and passed.</summary>
    private async Task<Step> StepAsync(EventHandlerRegistration handler, CancellationToken cancellationToken)
    {
        var definition = handler.Definition;
        var consumer = definition.Consumer;
        LoggedEvent? target = null;
        EventCursor? before = null;
        HandlerFailureRow? failure = null;
        Exception? failed = null;
        EventCursor from;
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await session.Events.TryClaimConsumerAsync(consumer, cancellationToken).ConfigureAwait(false))
            {
                // Another worker has it.
                await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Step.Stop;
            }
            // The database cancels any one statement running past the handler's timeout (a lock wait, a sleep): a handler
            // that ignores its token can't keep the transaction, and so the claim and the horizon, past it.
            await session.LimitStatementsAsync(definition.Timeout, cancellationToken).ConfigureAwait(false);
            from = await session.Events.GetConsumerCursorAsync(consumer, cancellationToken).ConfigureAwait(false)
                ?? await session.Events.EnsureConsumerAsync(consumer, definition.StartAt == HandlerStart.End, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            var events = await session.Events.ReadEventsAsync(from, Math.Clamp(options.BatchSize, 1, 1000), cancellationToken).ConfigureAwait(false);
            foreach (var e in events)
            {
                if (Wants(definition, e))
                {
                    target = e;
                    break;
                }
                before = e.Cursor;
            }
            if (target is null)
            {
                if (before is { } passed)
                {
                    await PassAsync(session, definition, passed, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return Step.Moved;
                }
                await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Step.Stop;
            }
            failure = await session.Events.GetHandlerFailureAsync(definition.Name, target.Event.Id, cancellationToken).ConfigureAwait(false);
            if (failure is { State: HandlerFailureStates.Retrying, NextAttemptAt: { } next } && next > clock.GetUtcNow())
            {
                // Waiting to retry: the cursor stays before the event (but passes what came before it).
                if (before is { } passed)
                {
                    await PassAsync(session, definition, passed, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                return Step.Stop;
            }
            try
            {
                await HandleAsync(handler, session, target, (failure?.Attempts ?? 0) + 1, cancellationToken).ConfigureAwait(false);
                if (failure is not null)
                {
                    await session.Events.DeleteHandlerFailureAsync(definition.Name, target.Event.Id, cancellationToken).ConfigureAwait(false);
                }
                await PassAsync(session, definition, target.Cursor, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                return Step.Handled;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                failed = ex;
                await EndFailedAsync(session).ConfigureAwait(false);
            }
        }
        if (!AcceptsWork)
        {
            // Another host applied a model this one can't work beside meanwhile: the event waits for a host that has it, with no
            // attempt counted.
            return Step.Stop;
        }
        // Recorded after the attempt's session is gone: its claim (and anything a stuck statement held) is released.
        return await FailAsync(handler, from, before, target, failure, failed!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a failure in a transaction of its own (the handler's rolled back), under the claim again and only while the
    /// cursor is where the attempt found it: retrying (the cursor stays before the event), or parked after the last attempt
    /// (the cursor passes it).
    /// </summary>
    private async Task<Step> FailAsync(EventHandlerRegistration handler, EventCursor from, EventCursor? before, LoggedEvent target, HandlerFailureRow? failure, Exception ex,
        CancellationToken cancellationToken)
    {
        var definition = handler.Definition;
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!await session.Events.TryClaimConsumerAsync(definition.Consumer, cancellationToken).ConfigureAwait(false)
            || await session.Events.GetConsumerCursorAsync(definition.Consumer, cancellationToken).ConfigureAwait(false) != from)
        {
            await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Step.Stop;
        }
        var now = clock.GetUtcNow();
        // Another operation holding what the handler's needs is no attempt of the handler's, so a long writer never parks an
        // event. It is recorded all the same: a handler that waits for itself would otherwise look merely behind, with nothing
        // to skip.
        var busy = storage.IsBusy(ex);
        var attempts = (failure?.Attempts ?? 0) + (busy ? 0 : 1);
        var park = !busy && definition.OnFailure == HandlerFailureMode.Park && attempts >= definition.MaxAttempts;
        // 30 s, doubling; a blocking handler waits at most an hour between attempts.
        var backoff = TimeSpan.FromSeconds(busy ? 30 : Math.Min(30 * Math.Pow(2, Math.Min(attempts - 1, 20)), 3600));
        var error = Describe(ex);
        await session.Events.SaveHandlerFailureAsync(new HandlerFailureRow(definition.Name, target.Event.Id, target.Cursor, target.Event.Type,
            park ? HandlerFailureStates.Parked : HandlerFailureStates.Retrying, attempts, error, failure?.FirstFailedAt ?? now, now, park ? null : now + backoff, WaitReason(ex)),
            cancellationToken).ConfigureAwait(false);
        if (park)
        {
            await PassAsync(session, definition, target.Cursor, cancellationToken).ConfigureAwait(false);
        }
        else if (before is { } passed)
        {
            await PassAsync(session, definition, passed, cancellationToken).ConfigureAwait(false);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (park)
        {
            LogParked(logger, ex, definition.Name, target.Event.Type, target.Event.Id, attempts);
            return Step.Moved;
        }
        if (busy)
        {
            LogBusy(logger, ex, definition.Name, target.Event.Type, target.Event.Id);
        }
        else
        {
            LogFailed(logger, ex, definition.Name, target.Event.Type, target.Event.Id, attempts, now + backoff);
        }
        return Step.Stop;
    }

    /// <summary>
    /// Moves the cursor forward, and drops every retrying failure at or behind it: one of an event the handler stopped
    /// matching after a deploy would stay for good, since nothing retries it. Every move does so (<c>handlers.skip</c>'s
    /// too), so a row left behind earlier goes with the next one.
    /// </summary>
    private async Task PassAsync(IStorageSession session, EventHandlerDefinition definition, EventCursor passed, CancellationToken cancellationToken)
    {
        await session.Events.MoveConsumerAsync(definition.Consumer, passed, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await session.Events.DeleteRetryingHandlerFailuresAsync(definition.Name, passed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Handles the parked events a person asked to replay, oldest first, each in its own transaction with its row's removal.</summary>
    private async Task<int> ReplayAsync(EventHandlerRegistration handler, CancellationToken cancellationToken)
    {
        var definition = handler.Definition;
        var handled = 0;
        IReadOnlyList<HandlerFailureRow> replays;
        await using (var read = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            replays = await read.Events.ListHandlerFailuresAsync(definition.Name, HandlerFailureStates.Replay, 1000, cancellationToken).ConfigureAwait(false);
            await read.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var replay in replays)
        {
            HandlerFailureRow? row;
            LoggedEvent? e;
            Exception? failed = null;
            await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await session.Events.TryClaimConsumerAsync(definition.Consumer, cancellationToken).ConfigureAwait(false))
                {
                    await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    break;
                }
                await session.LimitStatementsAsync(definition.Timeout, cancellationToken).ConfigureAwait(false);
                row = await session.Events.GetHandlerFailureAsync(definition.Name, replay.EventId, cancellationToken).ConfigureAwait(false);
                if (row is not { State: HandlerFailureStates.Replay })
                {
                    await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                e = await session.Events.GetEventAsync(row.EventId, cancellationToken).ConfigureAwait(false);
                if (e is null)
                {
                    await session.Events.SaveHandlerFailureAsync(row with
                    {
                        State = HandlerFailureStates.Parked, Error = "The event is no longer in the log (retention removed it), so it can't be replayed.", LastFailedAt = clock.GetUtcNow(),
                        Reason = null,
                    }, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await HandleAsync(handler, session, e, row.Attempts + 1, cancellationToken).ConfigureAwait(false);
                    await session.Events.DeleteHandlerFailureAsync(definition.Name, row.EventId, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                    handled++;
                    continue;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    failed = ex;
                    await EndFailedAsync(session).ConfigureAwait(false);
                }
            }
            if (!AcceptsWork)
            {
                // The row stays a replay, for a host that has the applied model.
                break;
            }
            // A replay that fails is parked again, with the new error; replaying it is a person's call again. One that waited for
            // another operation is too, with no attempt counted: kept a replay, it would be tried on every run, hold up the replays
            // behind it, and could wait for itself for ever with nothing to show why. Recorded as FailAsync records: under the
            // claim again, and only while the row is still the replay this attempt took.
            var busy = storage.IsBusy(failed!);
            var attempts = row.Attempts + (busy ? 0 : 1);
            await using var record = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            if (!await record.Events.TryClaimConsumerAsync(definition.Consumer, cancellationToken).ConfigureAwait(false)
                || await record.Events.GetHandlerFailureAsync(definition.Name, row.EventId, cancellationToken).ConfigureAwait(false) is not { State: HandlerFailureStates.Replay } current
                || current.Attempts != row.Attempts)
            {
                await record.RollbackAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            await record.Events.SaveHandlerFailureAsync(
                row with { State = HandlerFailureStates.Parked, Attempts = attempts, Error = Describe(failed!), LastFailedAt = clock.GetUtcNow(), Reason = WaitReason(failed!) },
                cancellationToken).ConfigureAwait(false);
            await record.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (busy)
            {
                LogReplayBusy(logger, failed!, definition.Name, e.Event.Type, e.Event.Id);
            }
            else
            {
                LogParked(logger, failed!, definition.Name, e.Event.Type, e.Event.Id, attempts);
            }
        }
        return handled;
    }

    /// <summary>
    /// Whether the handler gets an event: its filters match, and (unless it asks for them) neither its own actor nor a job
    /// it queued (an actor whose <see cref="ActorRef.Origin"/> is the handler) caused it.
    /// </summary>
    public bool Wants(EventHandlerDefinition definition, LoggedEvent e)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(e);
        if (!definition.IncludeOwnEvents && e.Event.Actor.Kind == ActorKind.System
            && (e.Event.Actor.Id == Actor.CodePrefix + definition.Name || e.Event.Actor.Origin == definition.Name))
        {
            return false;
        }
        var view = registry?.View;
        if (definition.Kinds.Count > 0 && view is null)
        {
            throw new InvalidOperationException($"Aronia: the event handler '{definition.Name}' filters on Kinds, but no schema registry is registered.");
        }
        return EventFilters.Matches(definition.Events, definition.Sites, definition.Types, definition.Locales, e.Event, definition.Kinds,
            key => (view?.Schema.FindTypeOrAlias(key) ?? view?.StoredSchema.FindTypeOrAlias(key))?.Manifest.Kind);
    }

    private async Task HandleAsync(EventHandlerRegistration handler, IStorageSession session, LoggedEvent e, int attempt, CancellationToken cancellationToken)
    {
        var definition = handler.Definition;
        using var activity = WorkerTelemetry.ActivitySource.StartActivity($"aronia handler {definition.Name}");
        activity?.SetTag("aronia.handler", definition.Name);
        activity?.SetTag("aronia.event", e.Event.Id.ToString());
        activity?.SetTag("aronia.event.type", e.Event.Type);
        await using var scope = services.CreateAsyncScope();
        var instance = (IEventHandler)scope.ServiceProvider.GetRequiredService(handler.Type);
        var context = new EventHandlerContext(definition, e, session, jobs.In(session, queuedBy: new ActorRef(ActorKind.System, Actor.CodePrefix + definition.Name, null)),
            scope.ServiceProvider, clock, attempt);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Real time, not the host's clock: a handler's duration is the database's concern (its transaction is open).
        timeout.CancelAfter(definition.Timeout);
        var started = Stopwatch.GetTimestamp();
        // A handler over a storage that keeps its thread would come back here when it is done, however long that takes.
        var work = storage.KeepsCallersThread ? Task.Run(() => instance.HandleAsync(context, e, timeout.Token), CancellationToken.None) : instance.HandleAsync(context, e, timeout.Token);
        using (var waits = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var deadline = Task.Delay(definition.Timeout, waits.Token);
            if (options.SlowAfter < definition.Timeout && await Task.WhenAny(work, Task.Delay(options.SlowAfter, waits.Token), deadline).ConfigureAwait(false) != work
                && !work.IsCompleted && !deadline.IsCompleted)
            {
                LogSlow(logger, definition.Name, e.Event.Type, e.Event.Id, options.SlowAfter.TotalSeconds);
            }
            if (!work.IsCompleted && await Task.WhenAny(work, deadline).ConfigureAwait(false) != work)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A handler that ignores its token is left behind: its transaction is rolled back under it.
                throw new EventHandlerTimeoutException(TimedOut(definition));
            }
            await waits.CancelAsync().ConfigureAwait(false);
        }
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new EventHandlerTimeoutException(TimedOut(definition));
        }
        catch (Exception ex) when (storage.IsStatementTimeout(ex) && Stopwatch.GetElapsedTime(started) >= definition.Timeout && !cancellationToken.IsCancellationRequested)
        {
            // The database's own limit on the attempt's statements is the same time, and can end one just before the deadline here.
            throw new EventHandlerTimeoutException(TimedOut(definition));
        }
        WorkerTelemetry.HandlerEvents.Add(1, new KeyValuePair<string, object?>("handler", definition.Name));
        WorkerTelemetry.HandlerDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("handler", definition.Name));
    }

    /// <summary>The message of a handler that ran past its timeout.</summary>
    public static string TimedOut(EventHandlerDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return $"The event handler '{definition.Name}' took longer than its timeout ({definition.Timeout.TotalSeconds:0.#} s). A handler decides, a job does: " +
            "queue a job (context.Jobs.QueueAsync) for slow or outbound work such as HTTP calls and emails, and keep the handler quick, since its transaction holds back every event consumer.";
    }

    /// <summary>The typed reason of a wait for another operation, else null: what <see cref="HandlerFailureRow.Reason"/> records.</summary>
    private string? WaitReason(Exception ex) => !storage.IsBusy(ex) ? null
        : ex is ProblemException problem ? problem.Problem.Reason
        : ReasonRef.From(storage.IsEntriesBusy(ex) ? UnavailableReason.EntriesBusy : UnavailableReason.WriteBusy).Reason;

    private static string Describe(Exception ex) => StoredText.Of(ex is EventHandlerTimeoutException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Ends a failed attempt's session: rolled back, or (when it can't be, a timed-out handler's statement still running
    /// on it) its connection ended server side, so the claim and whatever the statement held are released either way.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The handler's own failure is what is reported; a rollback that fails ends the connection instead.")]
    private static async Task EndFailedAsync(IStorageSession session)
    {
        try
        {
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await session.AbortAsync().ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event handler {Handler} has been handling {Type} event {Event} for more than {Seconds} s. A handler decides, a job does: queue a job for slow or outbound work, since the handler's transaction holds back every event consumer")]
    private static partial void LogSlow(ILogger logger, string handler, string type, Guid @event, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event handler {Handler} failed on {Type} event {Event} (attempt {Attempt}); it retries at {Next}")]
    private static partial void LogFailed(ILogger logger, Exception exception, string handler, string type, Guid @event, int attempt, DateTimeOffset next);

    [LoggerMessage(Level = LogLevel.Information, Message = "Event handler {Handler} waited too long for another operation on {Type} event {Event}; it tries again with no attempt counted")]
    private static partial void LogBusy(ILogger logger, Exception exception, string handler, string type, Guid @event);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event handler {Handler} waited too long for another operation while replaying {Type} event {Event}; it is parked again with no attempt counted")]
    private static partial void LogReplayBusy(ILogger logger, Exception exception, string handler, string type, Guid @event);

    [LoggerMessage(Level = LogLevel.Error, Message = "Event handler {Handler} parked {Type} event {Event} after {Attempts} attempt(s) and moved on; replay it with aronia handlers replay")]
    private static partial void LogParked(ILogger logger, Exception exception, string handler, string type, Guid @event, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event handler {Handler} filters on content type {Type}, which the content model doesn't have (by key or an earlier name); it won't match events of that type until the model has it")]
    private static partial void LogUnknownType(ILogger logger, string handler, string type);
}

/// <summary>Gives declared event handlers their cursors at startup, so a new handler starts where the log is when it is first deployed.</summary>
public sealed class EventHandlerStartup(EventHandlers handlers) : Webhooks.IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken) => handlers.EnsureConsumersAsync(cancellationToken);
}
