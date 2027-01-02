using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Events;

[Operation("events.types", Effect = Effect.Read, Scope = Scopes.Admin,
    Summary = "List every event type: its retention class, the document a webhook delivery of it carries with include: document (published, draft or none), whether it is about an entry (where and select are allowed only on webhooks whose events all are), and its label in English and Norwegian.")]
[HttpEndpoint("GET", "events/types")]
[OperationExample("Every event type", "{}")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListEventTypes : IOperation<EventTypeList>;

/// <summary>Every event type Aronia writes, described.</summary>
public sealed record EventTypeList(IReadOnlyList<EventTypeDescription> Items);

[Operation("events.list", Effect = Effect.Read, Scope = Scopes.Admin, Permissions = [Permissions.AuditRead],
    Summary = "The event log, newest first, a page at a time: what happened on the host (content, changesets, users, tokens, schema, sync, refusals, …), with who did it (and their display name), when and its payload. Filter by type (an exact name, prefix.* or *), actor (an id or me), client, entry, changeset, or since a time. A reader limited to some sites sees only events of changesets and entries they may read.")]
[HttpEndpoint("GET", "events")]
[OperationExample("The newest events", "{}")]
[OperationExample("Refused operations since a time", """{ "type": "operation.refused", "since": "2026-01-01T00:00:00Z" }""")]
[OperationExample("An entry's events", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "limit": 50 }""")]
[OperationReasons(UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListEvents : IOperation<EventList>, IValidatableOperation
{
    /// <summary>An event type, prefix.* or * (every type when left out).</summary>
    [MaxLength(200)]
    public string? Type { get; init; }

    /// <summary>An actor's id, or me for the calling actor.</summary>
    [MaxLength(1000)]
    public string? Actor { get; init; }

    /// <summary>The client the event came through, such as aronia-assistant.</summary>
    [MaxLength(1000)]
    public string? Client { get; init; }

    /// <summary>Only events naming this entry.</summary>
    public Guid? Entry { get; init; }

    /// <summary>Only events naming this changeset.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>Only events at this time or later.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Events per page: 1 to 100, default 20.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Type is not null && !EventPatterns.IsPattern(Type))
        {
            yield return new ProblemError("/type", "badInput", $"'{EventPatterns.Rule}', prefix.* or *");
        }
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 100");
        }
    }
}

/// <summary>A page of the event log, newest first; <see cref="Next"/> continues it.</summary>
public sealed record EventList(IReadOnlyList<EventView> Items, string? Next);

/// <summary>
/// An event in the log: its type and retention class, the entry and changeset it names (null for neither), who did it,
/// when, and its payload.
/// </summary>
public sealed record EventView(Guid Id, string Type, EventRetention Retention, Guid? Entry, Guid? Changeset, ActorView Actor, DateTimeOffset At, JsonObject Payload);

internal sealed class ListEventTypesHandler(EventCatalog catalog) : IOperationHandler<ListEventTypes, EventTypeList>
{
    public ValueTask<EventTypeList> Handle(ListEventTypes op, OperationContext ctx, CancellationToken ct) => ValueTask.FromResult(new EventTypeList(catalog.All));
}

internal sealed class ListEventsHandler : IOperationHandler<ListEvents, EventList>
{
    public async ValueTask<EventList> Handle(ListEvents op, OperationContext ctx, CancellationToken ct)
    {
        var limit = op.Limit ?? 20;
        var before = CursorPosition.Parse(op.Cursor, "events.list");
        string? type = null;
        string? typePrefix = null;
        if (op.Type is { } pattern && pattern != "*")
        {
            if (pattern.EndsWith(".*", StringComparison.Ordinal))
            {
                typePrefix = pattern[..^1];
            }
            else
            {
                type = pattern;
            }
        }
        var filter = new EventListFilter
        {
            Type = type,
            TypePrefix = typePrefix,
            ActorId = op.Actor is { } actor ? (actor == "me" ? ctx.Actor.Id : actor) : null,
            Client = op.Client,
            Entry = op.Entry,
            Changeset = op.Changeset,
            Since = op.Since,
            Audience = ChangesetAccess.AudienceOf(ctx.Actor),
        };
        var rows = await ctx.Content.ListEventsAsync(filter, before, limit + 1, ct).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var shown = await ShownAsync(ctx, page, ct).ConfigureAwait(false);
        var names = await ActorNames.LoadAsync(ctx, shown.Select(r => r.Actor.Id), ct).ConfigureAwait(false);
        return new EventList([.. shown.Select(r => new EventView(r.Id, r.Type, r.Retention, r.EntryId, r.ChangesetId, names.View(r.Actor), r.At, r.Payload))],
            rows.Count > limit ? page[^1].Position.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    /// <summary>
    /// The payloads a reader may see (docs/spec/09-security.md#audit): a <c>changeset.published</c> event keeps only
    /// id and type for entries of sites the reader can't read (or that no longer exist); a <c>changeset.failed</c>
    /// event loses the problem's <c>detail</c> (older versions stored its words) and, for a limited reader, the places
    /// of entries they can't read; a comment's event loses a changeset they don't see. The entries' sites are read once for the whole page.
    /// </summary>
    private static async ValueTask<IReadOnlyList<EventListRow>> ShownAsync(OperationContext ctx, IReadOnlyList<EventListRow> rows, CancellationToken ct)
    {
        await Operations.Comments.CommentRules.HideUnseenAsync(ctx, rows.Select(r => (r.Type, (JsonObject?)r.Payload)), ct).ConfigureAwait(false);
        var limited = ctx.Actor.ReadableSites is not null;
        var ids = new HashSet<Guid>();
        if (limited)
        {
            foreach (var row in rows)
            {
                foreach (var id in EntriesInPayload(row))
                {
                    ids.Add(id);
                }
            }
        }
        var sites = ids.Count == 0
            ? new Dictionary<Guid, string?>()
            : await ctx.Content.GetEntrySitesAsync(ids, ct).ConfigureAwait(false);
        bool Readable(Guid id) => !limited || (sites.TryGetValue(id, out var site) && ctx.Actor.ReadsSite(site));
        return [.. rows.Select(row => row with { Payload = ShownPayload(row, Readable) })];
    }

    private static IEnumerable<Guid> EntriesInPayload(EventListRow row)
    {
        if (row.Type == EventTypes.ChangesetPublished.Name && row.Payload["entries"] is JsonArray published)
        {
            foreach (var item in published.OfType<JsonObject>())
            {
                if (EntryOf(item) is { } id)
                {
                    yield return id;
                }
            }
        }
        else if (row.Type == EventTypes.ChangesetFailed.Name && row.Payload["places"] is JsonArray places)
        {
            foreach (var item in places.OfType<JsonObject>())
            {
                if (EntryOf(item) is { } id)
                {
                    yield return id;
                }
            }
        }
    }

    private static Guid? EntryOf(JsonObject item) =>
        item["entry"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null;

    private static JsonObject ShownPayload(EventListRow row, Func<Guid, bool> readable)
    {
        if (row.Type == EventTypes.ChangesetPublished.Name)
        {
            if (row.Payload["entries"] is not JsonArray published)
            {
                return row.Payload;
            }
            var reduced = false;
            var items = new JsonArray();
            foreach (var item in published)
            {
                if (item is JsonObject entry)
                {
                    var id = EntryOf(entry);
                    if (id is { } entryId && !readable(entryId))
                    {
                        reduced = true;
                        items.Add((JsonNode)new JsonObject { ["entry"] = entryId.ToString(), ["type"] = entry["type"]?.DeepClone() });
                        continue;
                    }
                }
                items.Add((JsonNode?)item?.DeepClone());
            }
            if (!reduced)
            {
                return row.Payload;
            }
            var payload = (JsonObject)row.Payload.DeepClone();
            payload["entries"] = items;
            return payload;
        }
        if (row.Type == EventTypes.ChangesetFailed.Name)
        {
            var hasDetail = row.Payload.ContainsKey("detail");
            var places = row.Payload["places"] as JsonArray;
            var kept = places is null ? null : new JsonArray();
            var dropped = false;
            if (places is not null && kept is not null)
            {
                foreach (var item in places)
                {
                    if (item is JsonObject place && EntryOf(place) is { } id && !readable(id))
                    {
                        dropped = true;
                        continue;
                    }
                    kept.Add((JsonNode?)item?.DeepClone());
                }
            }
            if (!hasDetail && !dropped)
            {
                return row.Payload;
            }
            var payload = (JsonObject)row.Payload.DeepClone();
            payload.Remove("detail");
            if (dropped)
            {
                payload["places"] = kept;
            }
            return payload;
        }
        return row.Payload;
    }
}
