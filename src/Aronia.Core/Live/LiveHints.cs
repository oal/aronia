using System.Globalization;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Live;

/// <summary>
/// What the live stream sends for a change: a hint with the event log's position (in the event's SSE id), never the
/// content. <see cref="Locale"/> is the variant (null for the invariant part) and <see cref="Changeset"/> is the layer
/// (null for the shared draft). <see cref="Fields"/> names changed top-level fields, capped at
/// <see cref="EventHint.MaxFields"/>.
/// </summary>
public sealed record LiveHint(Guid Id, string Type, Guid? Entry, string? Locale, IReadOnlyList<string> Fields, ActorRef Actor, Guid? Changeset, DateTimeOffset At);

/// <summary>The names of the live stream's server-sent events.</summary>
public static class LiveEvents
{
    public const string Ready = "ready";
    public const string Change = "change";
    public const string Presence = "presence";
    public const string Claim = "claim";
    public const string Reset = "reset";
    public const string Expired = "expired";
}

/// <summary>
/// A result whose answer over HTTP is a live event stream instead of JSON
/// (<c>live.stream</c>), streamed by the host after the operation ran.
/// </summary>
public interface IEventStreamResult
{
}

/// <summary>live.stream's result: the stream the host opens. When serialized by a surface that doesn't stream, it is the cursor alone.</summary>
public sealed record LiveStream(string? Since) : IEventStreamResult;

[Operation("live.stream", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "The admin's live feed, as server-sent events when the request accepts text/event-stream (otherwise its JSON result): ready, then change (a hint with the event log position: id, type, entry, locale, changed field names, actor, changeset and time, never content), presence, claim, reset and expired. Each hint is filtered by what the caller may see; a revoked token ends the stream.")]
[HttpEndpoint("GET", "live")]
[OperationExample("Watch the live feed", "{}")]
[OperationExample("Resume after a cursor", """{ "since": "0.120" }""")]
[OperationReasons(RefusedReason.LiveOff, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WatchLive : IOperation<LiveStream>
{
    /// <summary>The last event cursor the caller saw (or the SSE Last-Event-ID header). Left out, the stream starts now.</summary>
    public string? Since { get; init; }
}

internal sealed class WatchLiveHandler : IOperationHandler<WatchLive, LiveStream>
{
    public ValueTask<LiveStream> Handle(WatchLive op, OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.Live.Enabled)
        {
            throw Fail.Refused(RefusedReason.LiveOff, "The live stream is turned off on this host (Aronia:Live:Enabled).", "Turn it on in the host's configuration.");
        }
        return ValueTask.FromResult(new LiveStream(op.Since));
    }
}

/// <summary>How a live stream's cursor (an event log position) is written in SSE ids and query strings: <c>{txId}.{position}</c>.</summary>
public static class LiveCursor
{
    public const int MaxLength = 100;

    public static string Format(EventCursor cursor) => string.Create(CultureInfo.InvariantCulture, $"{cursor.TxId}.{cursor.Position}");

    public static bool TryParse(string? text, out EventCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == text.Length - 1)
        {
            return false;
        }
        if (!ulong.TryParse(text.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var tx)
            || !long.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var position))
        {
            return false;
        }
        cursor = new EventCursor(tx, position);
        return true;
    }
}

/// <summary>
/// Who may hear which hint (docs/spec/09-security.md#audit, docs/spec/13-admin.md#live-updates): content events go to
/// readers of the sites and changesets they name; other events need the admin scope and <c>audit.read</c>.
/// </summary>
public static class LiveRules
{
    /// <summary>Whether the actor may hear hints of this kind at all.</summary>
    public static bool MayAsk(Actor actor, string type)
    {
        if (type.StartsWith("entry.", StringComparison.Ordinal) || type.StartsWith("changeset.", StringComparison.Ordinal)
            || type.StartsWith("draft.", StringComparison.Ordinal) || EventTypes.IsComment(type) || type is LiveEvents.Presence or LiveEvents.Claim)
        {
            return actor.ReadsContent;
        }
        return actor.HasScope(Scopes.Admin) && actor.HasPermission(Permissions.AuditRead);
    }

    /// <summary>The hints this actor may hear, filtered by the changesets and sites they see.</summary>
    public static async ValueTask<IReadOnlyList<LiveHint>> ShownAsync(IContentStore content, Actor actor, IReadOnlyList<LiveHint> hints, CancellationToken ct)
    {
        if (hints.Count == 0)
        {
            return hints;
        }
        var allowed = hints.Where(h => MayAsk(actor, h.Type)).ToList();
        if (allowed.Count == 0)
        {
            return [];
        }
        var (hidden, sites) = await AccessAsync(content, actor,
            allowed.Select(h => h.Changeset).OfType<Guid>(), allowed.Select(h => h.Entry).OfType<Guid>(), ct).ConfigureAwait(false);
        return [.. allowed.Where(h => Shows(actor, hidden, sites, h.Entry, h.Changeset))];
    }

    /// <summary>The holds this actor may hear about, filtered by the changesets and sites they see.</summary>
    public static async ValueTask<IReadOnlyList<LiveHold>> ShownHoldsAsync(IContentStore content, Actor actor, IReadOnlyList<LiveHold> holds, CancellationToken ct)
    {
        if (holds.Count == 0 || !MayAsk(actor, LiveEvents.Claim))
        {
            return [];
        }
        var (hidden, sites) = await AccessAsync(content, actor, holds.Select(h => h.ChangesetId).OfType<Guid>(), holds.Select(h => h.EntryId), ct).ConfigureAwait(false);
        return [.. holds.Where(h => Shows(actor, hidden, sites, h.EntryId, h.ChangesetId))];
    }

    private static async ValueTask<(HashSet<Guid> Hidden, Dictionary<Guid, string?>? Sites)> AccessAsync(IContentStore content, Actor actor,
        IEnumerable<Guid> changesets, IEnumerable<Guid> entries, CancellationToken ct)
    {
        var askedChangesets = changesets.Distinct().ToList();
        var hidden = new HashSet<Guid>();
        if (askedChangesets.Count > 0 && ChangesetAccess.AudienceOf(actor) is { } audience)
        {
            var seen = await content.GetSeenChangesetsAsync(askedChangesets, audience, ct).ConfigureAwait(false);
            foreach (var id in askedChangesets)
            {
                if (!seen.Contains(id))
                {
                    hidden.Add(id);
                }
            }
        }
        Dictionary<Guid, string?>? sites = null;
        if (actor.ReadableSites is not null)
        {
            var askedEntries = entries.Distinct().ToList();
            sites = askedEntries.Count == 0 ? new Dictionary<Guid, string?>() : new Dictionary<Guid, string?>(await content.GetEntrySitesAsync(askedEntries, ct).ConfigureAwait(false));
        }
        return (hidden, sites);
    }

    private static bool Shows(Actor actor, HashSet<Guid> hidden, Dictionary<Guid, string?>? sites, Guid? entry, Guid? changeset) =>
        (changeset is not { } cs || !hidden.Contains(cs))
        && (entry is not { } id || actor.ReadableSites is null || (sites!.TryGetValue(id, out var site) && actor.ReadsSite(site)));
}

/// <summary>What a live subscriber receives, already filtered for it.</summary>
public sealed record LiveMessage(string Kind, string Data, string? Id = null)
{
    public static LiveMessage Reset { get; } = new(LiveEvents.Reset, "{}");
}

/// <summary>
/// One open live stream: the actor it is filtered for, where it starts, and a bounded queue of messages. A full queue
/// becomes one <c>reset</c>, so a slow reader never makes the follower wait.
/// </summary>
public sealed class LiveSubscriber
{
    public const int Capacity = 256;

    private readonly object _gate = new();
    private readonly Queue<LiveMessage> _queue = new();
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile Actor _actor;
    private int _waiting;

    public LiveSubscriber(Actor actor, EventCursor? start, bool startInvalid = false)
    {
        _actor = actor;
        Start = start;
        StartInvalid = startInvalid;
    }

    /// <summary>The actor as last checked; the follower filters hints for it and the stream re-checks it.</summary>
    public Actor Actor
    {
        get => _actor;
        set => _actor = value;
    }

    /// <summary>The cursor the stream asked to resume from; null to start now.</summary>
    public EventCursor? Start { get; }

    /// <summary>The requested cursor couldn't be parsed.</summary>
    public bool StartInvalid { get; }

    /// <summary>The last event cursor this subscriber has been given; null until the follower first sees it.</summary>
    public EventCursor? Delivered { get; set; }

    public void Deliver(LiveMessage message)
    {
        TaskCompletionSource fired;
        lock (_gate)
        {
            if (_queue.Count >= Capacity)
            {
                _queue.Clear();
                _queue.Enqueue(LiveMessage.Reset);
            }
            else
            {
                _queue.Enqueue(message);
            }
            fired = _signal;
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        fired.TrySetResult();
    }

    /// <summary>How many <see cref="WaitAsync"/> calls haven't ended (for tests): a stream keeps one at most.</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Ends when a message is queued. A caller with something else to do keeps the task and awaits it again: each call stays until then.</summary>
    public async Task WaitAsync(CancellationToken ct)
    {
        Task wait;
        lock (_gate)
        {
            if (_queue.Count > 0)
            {
                return;
            }
            wait = _signal.Task;
        }
        Interlocked.Increment(ref _waiting);
        try
        {
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    public bool TryDequeue(out LiveMessage message)
    {
        lock (_gate)
        {
            return _queue.TryDequeue(out message!);
        }
    }
}

/// <summary>The live stream's subscribers in this process, shared by its streams and fed by the live follower.</summary>
public sealed class LiveFeed
{
    private readonly object _gate = new();
    private readonly List<LiveSubscriber> _subscribers = [];

    /// <summary>The subscribers right now, in the order they joined.</summary>
    public IReadOnlyList<LiveSubscriber> Subscribers()
    {
        lock (_gate)
        {
            return [.. _subscribers];
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>Adds a subscriber; disposing the answer removes it.</summary>
    public IDisposable Subscribe(LiveSubscriber subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        lock (_gate)
        {
            _subscribers.Add(subscriber);
        }
        return new Registration(this, subscriber);
    }

    private void Remove(LiveSubscriber subscriber)
    {
        lock (_gate)
        {
            _subscribers.Remove(subscriber);
        }
    }

    private sealed class Registration(LiveFeed owner, LiveSubscriber subscriber) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(subscriber);
            }
        }
    }
}

/// <summary>
/// Follows the event log and the live holds for the open live streams of this process, and delivers filtered messages
/// to their subscribers (docs/spec/13-admin.md#live-updates). One follower per process; every replica reads the log
/// for its own streams.
/// </summary>
internal sealed class LiveFeedFollower(
    LiveFeed feed,
    IStorage storage,
    TimeProvider clock)
{
    /// <summary>The most events a subscriber may be behind before it is told to read everything again.</summary>
    public const int MaxCatchUp = 500;

    private const int Batch = 200;

    private readonly SemaphoreSlim _one = new(1, 1);
    private HashSet<LiveHold>? _holds;

    /// <summary>
    /// Takes the baseline of live holds if none is taken yet, so a new stream starts from what is there now and every
    /// presence or claim change after it is a difference. True when it took one.
    /// </summary>
    public async ValueTask<bool> EnsureHoldsAsync(CancellationToken ct)
    {
        if (_holds is not null)
        {
            return false;
        }
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_holds is not null)
            {
                return false;
            }
            await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
            _holds = (await session.Content.GetLiveHoldsAsync(clock.GetUtcNow(), ct).ConfigureAwait(false)).ToHashSet();
            return true;
        }
        finally
        {
            _one.Release();
        }
    }

    public async Task FollowAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FollowOnceAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task FollowOnceAsync(CancellationToken ct)
    {
        var subscribers = feed.Subscribers();
        if (subscribers.Count == 0)
        {
            return;
        }
        // Log reads come before the content session opens: each log read opens its own connection and the content
        // session holds one, so holding one while waiting for another could exhaust a small pool (#427).
        var log = storage.EventLog;
        var end = await log.GetEndAsync(ct).ConfigureAwait(false);

        // New subscribers: choose where they start. A bad or unknown cursor is told to reset instead of failing.
        var groups = new Dictionary<EventCursor, List<LiveSubscriber>>();
        foreach (var subscriber in subscribers)
        {
            if (subscriber.Delivered is null)
            {
                if (subscriber.StartInvalid || (subscriber.Start is { } asked && (!await log.KnowsAsync(asked, ct).ConfigureAwait(false) || asked.IsAfter(end))))
                {
                    subscriber.Deliver(LiveMessage.Reset);
                    subscriber.Delivered = end;
                    continue;
                }
                subscriber.Delivered = subscriber.Start ?? end;
            }
            if (subscriber.Delivered.Value == end)
            {
                continue;
            }
            if (subscriber.Delivered.Value.IsAfter(end))
            {
                subscriber.Deliver(LiveMessage.Reset);
                subscriber.Delivered = end;
                continue;
            }
            if (!groups.TryGetValue(subscriber.Delivered.Value, out var group))
            {
                groups[subscriber.Delivered.Value] = group = [];
            }
            group.Add(subscriber);
        }

        // Catch each group up from where it is, up to the settled end of the log. A subscriber further behind than
        // MaxCatchUp events is told to reset.
        var read = new List<(EventCursor From, List<LiveSubscriber> Group, List<(EventHint Event, LiveHint View, EventCursor Cursor)>? Pairs)>();
        foreach (var (from, group) in groups)
        {
            read.Add((from, group, await ReadHintsAsync(log, from, end, MaxCatchUp, ct).ConfigureAwait(false)));
        }

        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        foreach (var (_, group, pairs) in read)
        {
            if (pairs is null)
            {
                foreach (var subscriber in group)
                {
                    subscriber.Deliver(LiveMessage.Reset);
                    subscriber.Delivered = end;
                }
                continue;
            }
            if (pairs.Count == 0)
            {
                foreach (var subscriber in group)
                {
                    subscriber.Delivered = end;
                }
                continue;
            }
            var views = pairs.Select(p => p.View).ToList();
            foreach (var subscriber in group)
            {
                var shown = await LiveRules.ShownAsync(session.Content, subscriber.Actor, views, ct).ConfigureAwait(false);
                var shownIds = shown.Select(h => h.Id).ToHashSet();
                foreach (var (_, view, cursor) in pairs)
                {
                    if (shownIds.Contains(view.Id))
                    {
                        subscriber.Deliver(new LiveMessage(LiveEvents.Change, System.Text.Json.JsonSerializer.Serialize(view, Aronia.Json.AroniaJson.Context.LiveHint), LiveCursor.Format(cursor)));
                    }
                }
                subscriber.Delivered = end;
            }
        }

        // Holds (claims, whole-part leases and presence) have no events of their own: compare with the last pass.
        var holds = (await session.Content.GetLiveHoldsAsync(now, ct).ConfigureAwait(false)).ToHashSet();
        if (_holds is not null)
        {
            var changed = new List<LiveHold>();
            changed.AddRange(holds.Except(_holds));
            changed.AddRange(_holds.Except(holds));
            if (changed.Count > 0)
            {
                foreach (var subscriber in subscribers)
                {
                    var shown = await LiveRules.ShownHoldsAsync(session.Content, subscriber.Actor, changed, ct).ConfigureAwait(false);
                    foreach (var hold in shown)
                    {
                        var kind = hold.Presence ? LiveEvents.Presence : LiveEvents.Claim;
                        var data = System.Text.Json.JsonSerializer.Serialize(new LiveHoldMessage(hold.EntryId, hold.Locale.Length == 0 ? null : hold.Locale, hold.ChangesetId,
                            hold.Presence ? null : hold.Field is { Length: > 0 } ? hold.Field : null), Aronia.Json.AroniaJson.Context.LiveHoldMessage);
                        subscriber.Deliver(new LiveMessage(kind, data));
                    }
                }
            }
        }
        _holds = holds;
    }

    /// <summary>
    /// Reads settled hints after <paramref name="from"/> up to <paramref name="end"/>, at most <paramref name="limit"/>.
    /// Null when there are more than <paramref name="limit"/> events in that range.
    /// </summary>
    private static async ValueTask<List<(EventHint Event, LiveHint View, EventCursor Cursor)>?> ReadHintsAsync(IEventLog log, EventCursor from, EventCursor end, int limit, CancellationToken ct)
    {
        var result = new List<(EventHint, LiveHint, EventCursor)>();
        var cursor = from;
        while (cursor != end)
        {
            var batch = await log.ReadHintsAsync(cursor, Batch, ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }
            var took = 0;
            foreach (var hint in batch)
            {
                if (hint.Cursor.IsAfter(end))
                {
                    break;
                }
                result.Add((hint, ToHint(hint), hint.Cursor));
                took++;
                if (result.Count > limit)
                {
                    return null;
                }
            }
            if (took == 0)
            {
                break;
            }
            cursor = batch[took - 1].Cursor;
            if (took < batch.Count)
            {
                break;
            }
        }
        return result;
    }

    public static LiveHint ToHint(EventHint hint) =>
        new(hint.Id, hint.Type, hint.EntryId, hint.Locale, hint.Fields, hint.Actor, hint.ChangesetId, hint.At);
}

/// <summary>The data of a presence or claim change message.</summary>
public sealed record LiveHoldMessage(Guid Entry, string? Locale, Guid? Changeset, string? Field);
