using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("diff_versions", Assistant = true, Title = "Compare an entry's versions", Description = "What changed in an entry between two of its states: a version from its history (get_history), its draft (shared, or in a changeset) or what is published, field by field and component by component.")]
[Operation("entries.diff", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Compare two states of an entry: a version (published or a checkpoint), the layer's draft, or what is published now, per part, field by field (a component list per component by key, and its order), as changesets.diff reports it.")]
[HttpEndpoint("GET", "entries/{entry}/diff")]
[OperationExample("The shared draft against what is published", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("A checkpoint against the draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "from": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70", "to": "draft", "locale": "en" }""")]
[OperationExample("A version against nothing (every field new)", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "from": "none", "to": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a71" }""")]
[OperationExample("Two versions", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "from": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70", "to": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a71" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Version, NotFoundReason.Changeset, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DiffEntry : IOperation<EntryDiff>, IValidatableOperation
{
    public const string Draft = "draft";
    public const string Published = "published";

    /// <summary>No state: the part as it is before it exists (M24-B2: what a published changeset that created a part compares from).</summary>
    public const string None = "none";

    public required EntryRef Entry { get; init; }

    /// <summary>The state to compare from: a version id, <c>draft</c>, <c>published</c> (the default) or <c>none</c> (nothing: every field is new).</summary>
    public string? From { get; init; }

    /// <summary>The state to compare to: a version id, <c>draft</c> (the default), <c>published</c> or <c>none</c>.</summary>
    public string? To { get; init; }

    /// <summary>The changeset whose draft <c>draft</c> means; the shared draft when left out.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>The variant compared with the invariant part (the entry's default locale when left out); a version names its own part.</summary>
    public string? Locale { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var (name, value) in new[] { ("from", From), ("to", To) })
        {
            if (value is not (null or Draft or Published or None) && !Guid.TryParse(value, out _))
            {
                yield return new ProblemError("/" + name, "badInput", $"'{name}' must be a version id, \"draft\", \"published\" or \"none\"");
            }
        }
    }
}

/// <summary>What changed between two states of an entry, per part.</summary>
public sealed record EntryDiff(Guid Entry, string Type, string From, string To, IReadOnlyList<EntryPartDiff> Parts);

/// <summary>
/// One part's changes (<see cref="Locale"/> null for the invariant part): whether each side has the part
/// (<see cref="Before"/>: false for a part never published, compared from <c>published</c>), and the field changes.
/// </summary>
public sealed record EntryPartDiff(string? Locale, bool Before, bool After, IReadOnlyList<FieldChange> Changes);

internal sealed class DiffEntryHandler : IOperationHandler<DiffEntry, EntryDiff>
{
    public async ValueTask<EntryDiff> Handle(DiffEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, includeDeleted: true, layer: op.Changeset).ConfigureAwait(false);
        var from = op.From ?? DiffEntry.Published;
        var to = op.To ?? DiffEntry.Draft;
        var versions = new Dictionary<string, VersionRow>(StringComparer.Ordinal);
        foreach (var side in new[] { from, to })
        {
            if (Guid.TryParse(side, out var id) && !versions.ContainsKey(side))
            {
                versions[side] = await Checkpoints.GetAsync(ctx, loaded.Entry.Id, id, ct).ConfigureAwait(false);
            }
        }
        // A version names its part; two versions must be of the same one.
        var versionParts = versions.Values.Select(v => v.Locale).Distinct(StringComparer.Ordinal).ToList();
        if (versionParts.Count > 1)
        {
            throw Fail.Usage(UsageReason.BadInput, "The two versions are of different parts of the entry.", "Compare versions of the same part (the invariant part, or one locale's variant).",
                [new ProblemError("/to", "badInput", "a version of another part than 'from'")]);
        }
        IEnumerable<PartState> parts = versionParts.Count == 1
            ? loaded.AllParts.Where(p => p.Locale == versionParts[0])
            : loaded.PartsFor(EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale));
        JsonObject? Side(PartState part, string side) => side switch
        {
            DiffEntry.Draft => part.Exists ? part.CurrentFields : null,
            DiffEntry.Published => part.Published is { } published ? Checkpoints.ReadFields(ctx, loaded.Type, published, defaults: true) : null,
            DiffEntry.None => null,
            _ => Checkpoints.ReadFields(ctx, loaded.Type, versions[side], defaults: true),
        };
        var result = new List<EntryPartDiff>();
        foreach (var part in parts)
        {
            var before = Side(part, from);
            var after = Side(part, to);
            var shown = after ?? part.Schema.CreateDefaults();
            var fields = part.Schema.ChangedFields(shown, before ?? part.Schema.CreateDefaults());
            var changes = after is null && before is null ? [] : FieldChanges.Between(part.Schema, before, shown, fields);
            result.Add(new EntryPartDiff(part.IsInvariant ? null : part.Locale, before is not null, after is not null, changes));
        }
        return new EntryDiff(loaded.Entry.Id, loaded.Type.Key, from, to, result);
    }
}

[Operation("entries.events", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "An entry's events, newest first, a page at a time: what happened to it (created, drafts saved, published, moved, discarded, …) and to the changesets that changed it, with who did it (and their display name) and when. Other events naming it need audit.read, unless they are your own.")]
[HttpEndpoint("GET", "entries/{entry}/events")]
[OperationExample("What happened to an entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "limit": 20 }""")]
[OperationReasons(NotFoundReason.Entry, UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListEntryEvents : IOperation<EntryEventList>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>Events per page: 1 to 100, default 20.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 100");
        }
    }
}

/// <summary>A page of an entry's events, newest first; <see cref="Next"/> continues it.</summary>
public sealed record EntryEventList(IReadOnlyList<EntryEventView> Items, string? Next);

/// <summary>An event: its type, the changeset it happened in (null: the shared drafts or publishing), who and when, and its payload (docs/spec/10-platform.md#event-log).</summary>
public sealed record EntryEventView(Guid Id, string Type, Guid? Changeset, ActorView Actor, DateTimeOffset At, JsonObject Payload);

/// <summary>
/// entries.events (docs/spec/09-security.md#audit): everyone who may read content sees what happened to the content (entry
/// and changeset events name nothing more than the entry and its changesets do); the rest of what the log records about an
/// entry (a refused operation, say) is the audit trail, read with <c>audit.read</c>, or by the actor who did it.
/// </summary>
internal sealed class ListEntryEventsHandler : IOperationHandler<ListEntryEvents, EntryEventList>
{
    public async ValueTask<EntryEventList> Handle(ListEntryEvents op, OperationContext ctx, CancellationToken ct)
    {
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry with { Version = null }, lockEntry: false, ct, includeDeleted: true,
            layer: (await ctx.Content.GetEntryAsync(op.Entry.Id, ct).ConfigureAwait(false))?.CreatedIn).ConfigureAwait(false);
        var limit = op.Limit ?? 20;
        var before = CursorPosition.Parse(op.Cursor, "entries.events");
        var rows = await ctx.Content.ListEntryEventsAsync(loaded.Entry.Id, before, limit + 1, ctx.Actor.HasPermission(Access.Permissions.AuditRead), ctx.Actor.Id, ct,
            ChangesetAccess.AudienceOf(ctx.Actor)).ConfigureAwait(false);
        var page = rows.Take(limit).ToList();
        var names = await ActorNames.LoadAsync(ctx, page.Select(r => r.Actor.Id), ct).ConfigureAwait(false);
        // A comment's event names the changeset it is fixed in, which the event itself isn't of.
        static Guid? FixedIn(System.Text.Json.Nodes.JsonObject payload, string type) =>
            Events.EventTypes.IsComment(type) && Guid.TryParse((string?)payload["changeset"], out var id) ? id : null;
        var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. page.Select(r => FixedIn(r.Payload, r.Type)).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        foreach (var row in page.Where(r => FixedIn(r.Payload, r.Type) is { } id && unseen.Contains(id)))
        {
            row.Payload.Remove("changeset");
        }
        return new EntryEventList([.. page.Select(r => new EntryEventView(r.Id, r.Type, r.ChangesetId, names.View(r.Actor), r.At, r.Payload))],
            rows.Count > limit ? page[^1].Position.ToString(CultureInfo.InvariantCulture) : null);
    }
}
