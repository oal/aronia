using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Schema;

namespace Aronia.Events;

// Typed event payloads. They are serialised with the source-generated JSON context and are part of the public
// contract (webhook schemas later): add members freely, never rename or remove one.

/// <summary>Where event payloads name an actor.</summary>
public static class EventPayloadActors
{
    /// <summary>
    /// The top-level payload members that hold an actor reference (<see cref="Operations.ActorRef"/>: a changeset's
    /// <c>owner</c>, a takeover's <c>from</c>). Deleting a user pseudonymises the references here whose kind is
    /// <c>user</c> and whose id is theirs, and nothing else in a payload (docs/spec/09-security.md#audit). A payload type
    /// that adds an actor member adds its name here, and an index for it in the event store
    /// (<c>events_payload_{member}</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> Members = ["owner", "from"];
}

/// <summary><c>entry.created</c>.</summary>
public sealed record EntryCreatedPayload(string Type, string? Site, Guid? Parent, string? Locale);

/// <summary>
/// <c>entry.draftSaved</c>: one part's draft changed. <c>Locale</c> is null for the invariant part. <c>Fields</c> are the
/// part's top-level fields the write changed (field keys, never paths inside a field); <c>ChangedFields</c> those the
/// draft changes relative to its base.
/// </summary>
public sealed record DraftSavedPayload(string? Locale, long Revision, IReadOnlyList<string> ChangedFields, IReadOnlyList<string> Fields);

/// <summary><c>entry.checkpointSaved</c>: an explicit save copied a part's draft (in the event's changeset, or the shared draft) to a checkpoint.</summary>
public sealed record CheckpointSavedPayload(string? Locale, Guid Version, int Number, string Reason, string? Note);

/// <summary><c>entry.draftDiscarded</c>: a part's draft (in the event's changeset, or the shared draft) was thrown away; <c>Checkpoint</c> holds it.</summary>
public sealed record DraftDiscardedPayload(string? Locale, IReadOnlyList<string> ChangedFields, Guid? Checkpoint);

/// <summary>
/// <c>draft.leaseTakenOver</c>: someone took the edit lease on a part (<c>Locale</c>, null for a type without variants; in
/// the event's changeset, or the shared draft) from <c>From</c>, who had held it since <c>Since</c>. The event's actor is the new holder.
/// </summary>
public sealed record LeaseTakenOverPayload(string? Locale, string? Field, Operations.ActorRef From, DateTimeOffset Since);

/// <summary><c>entry.variantCreated</c>: a variant was added, empty or copied from another locale.</summary>
public sealed record VariantCreatedPayload(string Locale, string? From);

/// <summary>A part a publish wrote a version of. <c>Locale</c> is null for the invariant part.</summary>
public sealed record PublishedPart(string? Locale, Guid Version, int Number, IReadOnlyList<string> ChangedFields);

/// <summary>A route a publish set.</summary>
public sealed record PublishedRoute(string Site, string Locale, string Path);

/// <summary><c>entry.published</c>: the parts published, where the entry is live now, its routes, and the entries whose URLs moved.</summary>
public sealed record EntryPublishedPayload(
    string Type,
    string? Site,
    IReadOnlyList<PublishedPart> Parts,
    IReadOnlyList<string> Locales,
    IReadOnlyList<PublishedRoute> Routes,
    IReadOnlyList<Guid> Moved);

/// <summary><c>entry.moved</c>: a tree page's new parent (null for a root), its routes, and the descendants whose URLs moved with it.</summary>
public sealed record EntryMovedPayload(string Type, string? Site, Guid? Parent, IReadOnlyList<PublishedRoute> Routes, IReadOnlyList<Guid> Moved);

/// <summary>
/// <c>entry.visibilityChanged</c> (M20): the entry's own visibility (<c>["public"]</c>, <c>["signedIn"]</c> or group names)
/// and its effective visibility (requirements that must all hold, each a list of names any of which admits a reader; empty
/// for public), as published now. A page's descendants whose effective visibility it changed get one each.
/// <see cref="Previous"/> is the effective visibility it was last live with before, null when it never was live: the change feed
/// tells a reader an entry went only when they could read it. An event without the property is an older host's, and doesn't say.
/// </summary>
public sealed record EntryVisibilityChangedPayload(string Type, string? Site, IReadOnlyList<string> Visibility, IReadOnlyList<IReadOnlyList<string>> Effective,
    IReadOnlyList<IReadOnlyList<string>>? Previous = null);

/// <summary>A part whose end time changed. <see cref="Locale"/> is null for the invariant part (the whole entry).</summary>
public sealed record PublishedPartUntil(string? Locale, DateTimeOffset? PublishUntil);

/// <summary><c>entry.publishUntilChanged</c>: the parts whose end time changed, with their times now (null when cleared).</summary>
public sealed record EntryPublishUntilChangedPayload(string Type, string? Site, IReadOnlyList<PublishedPartUntil> Parts);

/// <summary><c>entry.publishUntilFailed</c>: the worker could not take the entry down at its end time; the entry stays live and keeps its time.</summary>
public sealed record EntryPublishUntilFailedPayload(string Type, string? Site, IReadOnlyList<string?> Locales, string Code, string? Reason);

/// <summary><c>entry.unpublished</c>: the parts unpublished and where the entry is still live.</summary>
public sealed record EntryUnpublishedPayload(string Type, string? Site, IReadOnlyList<string?> Parts, IReadOnlyList<string> Locales);

/// <summary><c>entry.deleted</c> and <c>entry.restored</c>.</summary>
public sealed record EntryLifecyclePayload(string Type, string? Site);

/// <summary>
/// <c>comment.created</c>, <c>comment.replied</c>, <c>comment.fixed</c>, <c>comment.resolved</c>, <c>comment.reopened</c> and <c>comment.deleted</c>:
/// which comment, on the event's entry, and what of it. Never the text or the quote: deleting a comment deletes every copy of them, and a
/// receiver reads them with <c>comments.list</c> as somebody who may.
/// </summary>
public sealed record CommentPayload(Guid Comment, string Type, string? Site, string? Locale, string? Path)
{
    /// <summary>The reply written or deleted; null when the event is about the comment itself.</summary>
    public Guid? Reply { get; init; }

    /// <summary>The changeset it was marked as fixed in, or whose publish resolved it.</summary>
    public Guid? Changeset { get; init; }
}

/// <summary><c>schema.applied</c>.</summary>
public sealed record SchemaAppliedPayload(int Revision, string? FromHash, string ToHash, IReadOnlyList<SchemaStep> Steps);

/// <summary><c>operation.refused</c>.</summary>
public sealed record OperationRefusedPayload(string Operation, string? Reason);

/// <summary>
/// <c>entry.draftRebased</c>: a publish changed the published version under a draft (the shared draft, or a
/// changeset's, named by the event's changeset). <c>Dropped</c> left the draft because the new published value equals
/// the draft's; <c>Conflicts</c> got a conflict marker.
/// </summary>
public sealed record DraftRebasedPayload(string? Locale, long Revision, IReadOnlyList<string> Dropped, IReadOnlyList<string> Conflicts, IReadOnlyList<string> ViewChanged);

/// <summary>
/// <c>changeset.created</c>, <c>changeset.updated</c>, <c>changeset.scheduled</c>, <c>changeset.unscheduled</c> and
/// <c>changeset.abandoned</c>: the changeset after the change. An agent's changeset has an empty title: its owner (the
/// person or service, and the client) names it, as each surface does.
/// </summary>
public sealed record ChangesetPayload(string Title, string Kind, string State, long Version)
{
    /// <summary>The real publish time while scheduled or failed; null otherwise.</summary>
    public DateTimeOffset? PublishAt { get; init; }

    /// <summary>The wished time while open, in review or approved; null otherwise.</summary>
    public DateTimeOffset? WantedPublishAt { get; init; }

    /// <summary>Who owns the changeset, through which client (what names an agent's changeset).</summary>
    public Operations.ActorRef? Owner { get; init; }
}

/// <summary><c>changeset.entryAdded</c> and <c>changeset.entryRemoved</c>: the parts forked into (or removed from) the changeset; null is the invariant part.</summary>
public sealed record ChangesetEntryPayload(Guid Entry, IReadOnlyList<string?> Parts, string? From)
{
    /// <summary>The entry's revision the added parts' drafts were written at, in the changeset.</summary>
    public long? Revision { get; init; }

    /// <summary>Whether a removed entry's drafts were moved into the shared draft (<c>changesets.removeEntry</c> with <c>move</c>); null when they were thrown away, and for an entry added.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? MovedToShared { get; init; }
}

/// <summary><c>changeset.changeAdded</c>: a structural change recorded in the changeset.</summary>
public sealed record ChangesetChangePayload(Guid Entry, string Kind, string? Locale);

/// <summary>One entry a changeset publish changed: the parts it published and unpublished (null is the invariant part).</summary>
public sealed record ChangesetPublishedEntry(Guid Entry, string Type, IReadOnlyList<PublishedPart> Published, IReadOnlyList<string?> Unpublished, string Lifecycle, IReadOnlyList<string> Locales);

/// <summary><c>changeset.published</c>: every entry the changeset changed, with the cache tags of the whole publish on the event.</summary>
public sealed record ChangesetPublishedPayload(string Title, string ContentHash, IReadOnlyList<ChangesetPublishedEntry> Entries)
{
    /// <summary>The changeset's kind (<c>agent</c> ones have no title).</summary>
    public string? Kind { get; init; }

    /// <summary>Who owns the changeset, through which client (what names an agent's changeset).</summary>
    public Operations.ActorRef? Owner { get; init; }
}

/// <summary>A place a changeset's failure is about: the JSON Pointer and code of one of the problem's errors, with the entry and locale where the error names them.</summary>
public sealed record ChangesetFailedPlace(string Pointer, string Code, Guid? Entry, string? Locale);

/// <summary>
/// <c>changeset.failed</c>: a scheduled changeset couldn't publish when it came due; it keeps its drafts. The problem's code
/// and reason and the places it is about; its words, which may name values, are in the changeset's <c>failure</c>
/// (<c>changesets.get</c>).
/// </summary>
public sealed record ChangesetFailedPayload(string Title, string Code, string? Reason)
{
    /// <summary>The most places one event names.</summary>
    public const int MaxPlaces = 100;

    /// <summary>The first <see cref="MaxPlaces"/> places the problem names; empty when it names none.</summary>
    public IReadOnlyList<ChangesetFailedPlace> Places { get; init; } = [];

    /// <summary>The changeset's kind (<c>agent</c> ones have no title).</summary>
    public string? Kind { get; init; }

    /// <summary>Who owns the changeset, through which client (what names an agent's changeset).</summary>
    public Operations.ActorRef? Owner { get; init; }
}

/// <summary>Helpers for payloads that aren't records yet.</summary>
public static class EventPayloads
{
    public static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    /// <summary>
    /// A payload member as text only when it is a JSON string; any other kind is absent. A module's payload may hold anything,
    /// so consumers never cast a value or assume the kind of a reserved name
    /// (docs/spec/10-platform.md#event-log).
    /// </summary>
    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A payload member as a UUID only when it is a JSON string with that form; any other kind is absent.</summary>
    public static Guid? Id(JsonNode? node) => Guid.TryParse(Text(node), out var id) ? id : null;

    /// <summary>A payload member's array items, or none when it isn't a JSON array.</summary>
    public static IReadOnlyList<JsonNode?> Items(JsonNode? node) => node is JsonArray array ? [.. array] : [];

    /// <summary>A payload member's strings, taking any item that isn't a JSON string as absent.</summary>
    public static IReadOnlyList<string> Texts(JsonNode? node) => [.. Items(node).Select(Text).OfType<string>()];
}
