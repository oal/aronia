using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>The states of a changeset's lifecycle (docs/spec/03-content-model.md#changeset-lifecycle).</summary>
public static class ChangesetStates
{
    public const string Open = "open";
    public const string InReview = "in_review";
    public const string Approved = "approved";
    public const string Scheduled = "scheduled";
    public const string Publishing = "publishing";
    public const string Published = "published";
    public const string Failed = "failed";
    public const string Abandoned = "abandoned";

    /// <summary>States whose drafts and changes can still be written. Editing an approved changeset drops its approval (v1).</summary>
    public static IReadOnlyList<string> Writable { get; } = [Open, InReview, Approved];

    public static IReadOnlyList<string> All { get; } = [Open, InReview, Approved, Scheduled, Publishing, Published, Failed, Abandoned];

    /// <summary>States a changeset ends in: nothing in it changes any more. Every other state is still under way (a failed one can be unscheduled).</summary>
    public static IReadOnlyList<string> Finished { get; } = [Published, Abandoned];

    /// <summary>The states still under way: every state but <see cref="Finished"/>.</summary>
    public static IReadOnlyList<string> Unfinished { get; } = [.. All.Except(Finished)];
}

/// <summary>The kinds of changeset.</summary>
public static class ChangesetKinds
{
    public const string Named = "named";
    public const string Agent = "agent";
    public const string Migration = "migration";

    /// <summary>A sync's changeset (<c>sync.pull</c>, <c>sync.push</c>): the content it brought from another environment (M10-B).</summary>
    public const string Sync = "sync";

    public static readonly IReadOnlyList<string> All = [Named, Agent, Migration, Sync];
}

/// <summary>The kinds of structural change.</summary>
public static class ChangeKinds
{
    public const string Create = "create";
    public const string Move = "move";
    public const string Unpublish = "unpublish";
    public const string Delete = "delete";
    public const string Restore = "restore";

    /// <summary>The entry's own visibility, applied when the changeset publishes (payload <c>visibility</c>, M20).</summary>
    public const string Visibility = "visibility";

    /// <summary>The end time a part stops being published (payload <c>publishUntil</c>, null clears it), applied when the changeset publishes.</summary>
    public const string PublishUntil = "publishUntil";
}

/// <summary>Loading, locking and checking changesets, shared by the changeset operations and the write targets.</summary>
internal static class ChangesetRules
{
    /// <summary>The layer id of the shared drafts' draft documents: the nil UUID.</summary>
    public static readonly Guid SharedLayer = Guid.Empty;

    /// <summary>
    /// Agent changesets are UUIDv5(this, "{owner key}#{n}"), n being how many the key has had before: a dry run and the
    /// real call that follows name the same changeset, and each new one gets a new id (agent changesets are never deleted).
    /// </summary>
    public static readonly Guid AgentChangesetNamespace = new("3325a6d0-8ffe-4976-8f14-67284438cdbc");

    /// <summary>Deletes an empty changeset, locked by the caller. The comments fixed in it wait for nothing, as when one is abandoned.</summary>
    public static async ValueTask DeleteAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        await Comments.CommentRules.AbandonedAsync(ctx, id, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesetAsync(id, ct).ConfigureAwait(false);
    }

    public static async ValueTask<ChangesetRow> LockAsync(OperationContext ctx, Guid id, bool exclusive, CancellationToken ct)
    {
        EnsureWithin(ctx.Actor, id);
        if (exclusive)
        {
            // Whoever locks it exclusively changes its row: later writes read it again.
            ctx.WritableChangesets.Remove(id);
        }
        var row = await ctx.Content.LockChangesetAsync(id, exclusive, ct).ConfigureAwait(false) ?? throw ChangesetAccess.Unknown(id);
        // Asked under the lock: which entries it has, and so who sees it, is what is true now.
        await ChangesetAccess.RequireSeenAsync(ctx, id, ct).ConfigureAwait(false);
        return Observed(ctx, row);
    }

    /// <summary>
    /// Refuses a content write that leaves the changeset its actor is confined to (<see cref="Actor.ConfinedTo"/>);
    /// <paramref name="changeset"/> is null for the shared drafts and for a change to published content.
    /// </summary>
    public static void EnsureWithin(Actor actor, Guid? changeset)
    {
        if (actor.ConfinedTo is { } only && changeset != only)
        {
            throw Fail.Refused(RefusedReason.OutsideChangeset,
                $"{actor.Client ?? "This client"} writes only in its conversation's changeset, not in {(changeset is null ? "the shared drafts or published content" : $"the changeset '{changeset}'")}.",
                "Make the change with a tool that writes in the conversation's changeset; a person makes the others, and publishes.");
        }
    }

    public static async ValueTask<ChangesetRow> GetAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        var row = await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) ?? throw ChangesetAccess.Unknown(id);
        await ChangesetAccess.RequireSeenAsync(ctx, id, ct).ConfigureAwait(false);
        return Observed(ctx, row);
    }

    /// <summary>A confirm token binds to the changeset's state and row version as the operation read them.</summary>
    private static ChangesetRow Observed(OperationContext ctx, ChangesetRow changeset)
    {
        ctx.Observe($"changeset:{changeset.Id}", $"{changeset.State}:{changeset.Version}");
        return changeset;
    }

    /// <summary>
    /// A write into a changeset (its drafts or structural changes), after its shared lock and before any entry lock: the
    /// write is noted (its author recorded, an approval it no longer matches dropped, when the operation ends:
    /// <see cref="ChangesetReviews.FlushWritesAsync"/>). An approved changeset's lock is taken exclusively first, since
    /// dropping its approval changes its row; a concurrent write to it waits (or deadlocks and is retried).
    /// </summary>
    public static async ValueTask<ChangesetRow> ForWriteAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        if (changeset.State == ChangesetStates.Approved)
        {
            changeset = await LockAsync(ctx, changeset.Id, exclusive: true, ct).ConfigureAwait(false);
            EnsureWritable(changeset);
        }
        ctx.RecordChangesetWrite(changeset.Id, changeset.State == ChangesetStates.Approved);
        return changeset;
    }

    /// <summary>Refuses a write into a changeset that isn't open.</summary>
    public static void EnsureWritable(ChangesetRow changeset)
    {
        if (!ChangesetStates.Writable.Contains(changeset.State))
        {
            throw NotOpen(changeset, changeset.State switch
            {
                ChangesetStates.Scheduled => "Unschedule it first (changesets.unschedule), or write to another changeset.",
                ChangesetStates.Failed => "Unschedule it to reopen it (changesets.unschedule), then fix it.",
                _ => "Create a new changeset, or write to the shared draft.",
            });
        }
    }

    public static ProblemException NotOpen(ChangesetRow changeset, string hint) =>
        Fail.Conflict(ConflictReason.ChangesetNotOpen, $"The changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}) is {changeset.State.Replace('_', ' ')}.", hint,
            extensions: new JsonObject { ["changeset"] = changeset.Id.ToString() });

    /// <summary>Refuses a stale row version (optimistic concurrency on the changeset row).</summary>
    public static void CheckVersion(ChangesetRow changeset, long? expected)
    {
        if (expected is { } version && version != changeset.Version)
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The changeset is at version {changeset.Version}, not {version}.",
                "Read the changeset again and send its current version.",
                extensions: new JsonObject { ["version"] = changeset.Version });
        }
    }

    /// <summary>The changeset after a change to its row: the next version and the time.</summary>
    public static ChangesetRow Touch(OperationContext ctx, ChangesetRow changeset) =>
        changeset with { Version = changeset.Version + 1, UpdatedAt = ctx.Now };

    /// <summary>
    /// The times a changeset shows by its state: a real publish time only while scheduled or failed, and a wished time
    /// only while open, in review or approved; every other state shows neither.
    /// </summary>
    public static (DateTimeOffset? PublishAt, DateTimeOffset? WantedPublishAt) ShownTimes(ChangesetRow changeset) =>
        ShownTimes(changeset.State, changeset.PublishAt);

    /// <inheritdoc cref="ShownTimes(ChangesetRow)"/>
    public static (DateTimeOffset? PublishAt, DateTimeOffset? WantedPublishAt) ShownTimes(string state, DateTimeOffset? publishAt) =>
        state is ChangesetStates.Scheduled or ChangesetStates.Failed ? (publishAt, null)
        : ChangesetStates.Writable.Contains(state) ? (null, publishAt)
        : (null, null);

    /// <summary>
    /// The hash of exactly what publishing the changeset would apply: each draft's changed fields with their values,
    /// each structural change, and the shared state publishing reads for each entry in its layer: its lifecycle and base
    /// published versions, own/effective visibility, placement or drafted/created place, its published routes and the
    /// site's route anchors, and its parent's published placement, routes and visibility facts. Titles, descriptions,
    /// conflicts and unchanged fields don't count; shared state publishing reads does, so a direct write to it after
    /// approval changes the hash and makes the approval stale.
    /// </summary>
    public static ValueTask<string> ContentHashAsync(OperationContext ctx, Guid changesetId, CancellationToken ct) =>
        ContentHashAsync(ctx, changesetId, null, null, null, ct);

    /// <inheritdoc cref="ContentHashAsync(OperationContext, Guid, CancellationToken)"/>
    public static async ValueTask<string> ContentHashAsync(OperationContext ctx, Guid changesetId, IReadOnlyList<DraftRow>? drafts,
        IReadOnlyList<ChangeRow>? changes, IReadOnlyDictionary<Guid, EntryInputs>? inputs, CancellationToken ct) =>
        (await ContentAsync(ctx, changesetId, drafts, changes, inputs, ct).ConfigureAwait(false)).Hash;

    /// <summary>
    /// A changeset's content hash with a hash of each entry's own share of it apart from its drafts: its structural changes
    /// and the shared state publishing reads for it.
    /// </summary>
    internal sealed record ChangesetContent(string Hash, IReadOnlyDictionary<Guid, string> Around);

    /// <inheritdoc cref="ContentHashAsync(OperationContext, Guid, CancellationToken)"/>
    public static async ValueTask<ChangesetContent> ContentAsync(OperationContext ctx, Guid changesetId, IReadOnlyList<DraftRow>? drafts,
        IReadOnlyList<ChangeRow>? changes, IReadOnlyDictionary<Guid, EntryInputs>? inputs, CancellationToken ct)
    {
        drafts ??= await ctx.Content.GetChangesetDraftsAsync(changesetId, ct).ConfigureAwait(false);
        changes ??= await ctx.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false);
        var ids = draftIds(drafts, changes);
        inputs = await InputsAsync(ctx, ids, inputs, ct).ConfigureAwait(false);
        var parents = ParentIds(changesetId, drafts, changes, inputs);
        var snapshot = await SnapshotAsync(ctx, ids, parents, inputs, ct).ConfigureAwait(false);
        var states = EntryStates(changesetId, drafts, changes, snapshot);
        var byEntry = changes.ToLookup(c => c.EntryId);
        return new ChangesetContent(ContentHash(drafts, changes, states), states.ToDictionary(s => s.EntryId, s => ContentHash([], byEntry[s.EntryId], [s])));
    }

    /// <summary>One entry's shared state that publishing applies in a changeset's layer, written into the content hash.</summary>
    internal sealed record ContentState(Guid EntryId, string Text);

    /// <summary>The shared reads publishing makes for the entries a content hash covers.</summary>
    internal sealed record HashSnapshot(
        IReadOnlyDictionary<Guid, EntryInputs> Inputs,
        ILookup<Guid, RouteRow> Routes,
        IReadOnlyDictionary<string, IReadOnlyList<RouteRow>> Anchors,
        ContentSchema Schema);

    private static List<Guid> draftIds(IEnumerable<DraftRow> drafts, IEnumerable<ChangeRow> changes) =>
        [.. drafts.Select(d => d.EntryId).Concat(changes.Select(c => c.EntryId)).Distinct().Order()];

    private static async ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> InputsAsync(OperationContext ctx, IEnumerable<Guid> ids,
        IReadOnlyDictionary<Guid, EntryInputs>? known, CancellationToken ct)
    {
        var result = known is null
            ? new Dictionary<Guid, EntryInputs>()
            : known.ToDictionary(p => p.Key, p => p.Value);
        var missing = ids.Where(id => !result.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var (id, input) in await EntryLoader.SummaryInputsAsync(ctx, missing, ct).ConfigureAwait(false))
            {
                result[id] = input;
            }
        }
        return result;
    }

    /// <summary>The ids of entries whose published state a changeset's draft/change reads, after computing its layer state.</summary>
    internal static List<Guid> ParentIds(Guid changesetId, IEnumerable<DraftRow> drafts, IEnumerable<ChangeRow> changes,
        IReadOnlyDictionary<Guid, EntryInputs> inputs)
    {
        var parents = new SortedSet<Guid>();
        foreach (var id in draftIds(drafts, changes))
        {
            if (inputs.TryGetValue(id, out var input) && PlaceOf(changesetId, input).Parent is { } parent)
            {
                parents.Add(parent);
            }
        }
        return [.. parents];
    }

    /// <summary>Loads the shared reads the content hash needs: entries (and parents), entry routes, and route anchors for sites using them.</summary>
    internal static async ValueTask<HashSnapshot> SnapshotAsync(OperationContext ctx, IReadOnlyCollection<Guid> entryIds,
        IReadOnlyCollection<Guid> parentIds, IReadOnlyDictionary<Guid, EntryInputs>? known, CancellationToken ct)
    {
        var inputs = await InputsAsync(ctx, entryIds.Concat(parentIds), known, ct).ConfigureAwait(false);
        var routeIds = entryIds.Concat(parentIds).Distinct().Where(inputs.ContainsKey).Order().ToList();
        var routes = routeIds.Count == 0
            ? Array.Empty<RouteRow>().ToLookup(r => r.EntryId)
            : await ctx.Content.GetEntryRoutesAsync(routeIds, ct).ConfigureAwait(false);
        var anchorSites = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var id in entryIds)
        {
            if (!inputs.TryGetValue(id, out var input) || !UsesAnchors(ctx.Schema, input.Entry.Type))
            {
                continue;
            }
            if (input.Entry.SiteId is { } site)
            {
                anchorSites.Add(site);
            }
            else
            {
                foreach (var declared in ctx.Schema.Sites)
                {
                    anchorSites.Add(declared.Id);
                }
            }
        }
        var anchors = new Dictionary<string, IReadOnlyList<RouteRow>>(StringComparer.Ordinal);
        foreach (var site in anchorSites)
        {
            anchors[site] = await ctx.Content.GetAnchorsAsync(site, ct).ConfigureAwait(false);
        }
        return new HashSnapshot(inputs, routes, anchors, ctx.Schema);
    }

    private static bool UsesAnchors(ContentSchema schema, string entryType)
    {
        var type = schema.FindType(entryType);
        // An unknown type (a host on an older schema) stays conservative and binds every anchor of its sites.
        return type is null || type.Route is { AnchorKey: not null };
    }

    private static JsonArray? AnchorsFor(Guid changesetId, EntryInputs input, HashSnapshot snapshot)
    {
        var type = snapshot.Schema.FindType(input.Entry.Type);
        IEnumerable<RouteRow> anchors = input.Entry.SiteId is { } site
            ? snapshot.Anchors.GetValueOrDefault(site) ?? []
            : snapshot.Anchors.Values.SelectMany(a => a);
        if (type is null)
        {
            return AnchorsJson(anchors);
        }
        if (type.Route is not { AnchorKey: { } key } route)
        {
            return null;
        }
        anchors = anchors.Where(a => a.AnchorKey == key);
        if (route.Reference is { Field: { } field })
        {
            var targets = ReferenceTargets(changesetId, input, snapshot.Schema.History, type, field);
            if (targets.Count > 0)
            {
                anchors = anchors.Where(a => a.AnchorEntryId is { } target && targets.Contains(target));
            }
        }
        return AnchorsJson(anchors);
    }

    /// <summary>The referenced entries a reference-prefix route's field names in this layer, when it can be read.</summary>
    private static HashSet<Guid> ReferenceTargets(Guid changesetId, EntryInputs input, SchemaHistory history, ContentTypeSchema type, string field)
    {
        var targets = new HashSet<Guid>();
        foreach (var part in input.Parts)
        {
            var draft = input.Drafts.FirstOrDefault(d => d.ChangesetId == changesetId && d.Locale == part.Locale);
            var value = draft is not null && draft.ChangedFields.Contains(field)
                ? draft.Data[field]
                : (part.PublishedVersionId is { } published
                    ? Stored(input.Versions.FirstOrDefault(v => v.Id == published))
                    : part.FirstPublishedAt is not null
                        ? Stored(input.LastVersions.FirstOrDefault(v => v.Locale == part.Locale))
                        : null);
            if (value is JsonObject reference && Guid.TryParse((string?)reference["id"], out var target))
            {
                targets.Add(target);
            }
        }
        return targets;

        JsonNode? Stored(VersionRow? version) => version is null ? null : history.Rekey(type, version.Data, version.SchemaHash)[field];
    }

    internal static IReadOnlyList<ContentState> EntryStates(Guid changesetId, IEnumerable<DraftRow> drafts, IEnumerable<ChangeRow> changes,
        HashSnapshot snapshot)
    {
        var states = new List<ContentState>();
        foreach (var id in draftIds(drafts, changes))
        {
            if (snapshot.Inputs.TryGetValue(id, out var input))
            {
                states.Add(StateOf(changesetId, input, snapshot));
            }
        }
        return states;
    }

    private sealed record PlaceInfo(PlacementRow? Placement, DraftPlaceRow? SharedPlace, CreatedPlace? Created, Guid? Parent);

    /// <summary>
    /// Where publishing would place the entry as <see cref="EntryLoader"/> reads it in the changeset's layer: a recorded
    /// move over the stored placement, the shared drafted place when unplaced, a create or drafted place's key, and the
    /// current parent.
    /// </summary>
    private static PlaceInfo PlaceOf(Guid changesetId, EntryInputs input)
    {
        var entry = input.Entry;
        var changes = input.Changes.Where(c => c.ChangesetId == changesetId).ToList();
        var move = changes.FirstOrDefault(c => c.Kind == ChangeKinds.Move);
        var moved = move is not null;
        var placement = moved
            ? new PlacementRow(entry.Id, Guid.TryParse((string?)move!.Payload["parent"], out var movedParent) ? movedParent : null,
                (string?)move.Payload["sortKey"] ?? "", entry.SiteId ?? "")
            : input.Placement;
        var sharedPlace = placement is null ? input.Place : null;
        CreatedPlace? created = null;
        if (!moved && changes.FirstOrDefault(c => c.Kind == ChangeKinds.Create) is { } create &&
            ((string?)create.Payload["sortKey"] ?? (string?)create.Payload["order"]) is not null)
        {
            created = new CreatedPlace(Guid.TryParse((string?)create.Payload["parent"], out var createdParent) ? createdParent : null,
                (string?)create.Payload["sortKey"], (string?)create.Payload["order"]);
        }
        if (created is null && !moved && sharedPlace is { SortKey.Length: > 0 } draftPlace)
        {
            created = new CreatedPlace(draftPlace.ParentId, draftPlace.SortKey, null);
        }
        var invariantDraft = input.Drafts.FirstOrDefault(d => d.ChangesetId == changesetId && d.Locale == PartRow.Invariant);
        var sharedDraft = input.Drafts.FirstOrDefault(d => d.ChangesetId is null && d.Locale == PartRow.Invariant);
        var invariantPart = input.Parts.FirstOrDefault(p => p.Locale == PartRow.Invariant);
        var baseVersion = invariantPart?.PublishedVersionId is { } published
            ? input.Versions.FirstOrDefault(v => v.Id == published)
            : invariantPart is { FirstPublishedAt: not null }
                ? input.LastVersions.FirstOrDefault(v => v.Locale == PartRow.Invariant)
                : null;
        var parent = placement?.ParentId ?? sharedPlace?.ParentId ?? invariantDraft?.ParentId ?? sharedDraft?.ParentId ?? baseVersion?.ParentId;
        return new PlaceInfo(placement, sharedPlace, created, parent);
    }

    private static ContentState StateOf(Guid changesetId, EntryInputs input, HashSnapshot snapshot)
    {
        var entry = input.Entry;
        var place = PlaceOf(changesetId, input);
        var visibility = input.Changes.FirstOrDefault(c => c.ChangesetId == changesetId && c.Kind == ChangeKinds.Visibility) is { } visibilityChange
            ? (string?)visibilityChange.Payload["visibility"] ?? VisibilityRule.PublicName
            : entry.Visibility;
        var parts = new JsonArray();
        foreach (var part in input.Parts.OrderBy(p => p.Locale, StringComparer.Ordinal))
        {
            // Only parts that have a published (or last published) version are shared publishing state; a part added
            // to a shared draft for a locale never published doesn't change what this changeset would publish.
            if (part.PublishedVersionId is null && part.FirstPublishedAt is null)
            {
                continue;
            }
            var published = part.PublishedVersionId is { } publishedId ? input.Versions.FirstOrDefault(v => v.Id == publishedId) : null;
            var last = part.PublishedVersionId is null && part.FirstPublishedAt is not null
                ? input.LastVersions.FirstOrDefault(v => v.Locale == part.Locale)
                : null;
            var partState = new JsonObject
            {
                ["locale"] = part.Locale,
                ["publishedVersion"] = part.PublishedVersionId,
                ["lastPublishedVersion"] = last?.Id,
                ["baseVersion"] = published?.Id ?? last?.Id,
                ["firstPublishedAt"] = Time(part.FirstPublishedAt),
                ["publishedAt"] = Time(part.PublishedAt),
            };
            // Written only when set, so approvals recorded before end times existed keep their content hash.
            if (part.PublishUntil is not null)
            {
                partState["publishUntil"] = Time(part.PublishUntil);
            }
            parts.Add((JsonNode)partState);
        }
        JsonObject? parentState = null;
        if (place.Parent is { } parentId && snapshot.Inputs.TryGetValue(parentId, out var parentInput))
        {
            parentState = new JsonObject
            {
                ["entry"] = EntryJson(parentInput.Entry),
                ["placement"] = PlacementJson(parentInput.Placement),
                ["place"] = PlaceJson(parentInput.Place),
                ["routes"] = RoutesJson(snapshot.Routes[parentId]),
            };
        }
        var anchors = AnchorsFor(changesetId, input, snapshot);
        var state = new JsonObject
        {
            ["entry"] = EntryJson(entry),
            ["visibility"] = visibility,
            ["effective"] = entry.EffectiveVisibility,
            ["parts"] = parts,
            ["placement"] = PlacementJson(place.Placement),
            ["place"] = PlaceJson(place.SharedPlace),
            ["created"] = place.Created is null ? null : new JsonObject
            {
                ["parent"] = place.Created.Parent,
                ["sortKey"] = place.Created.SortKey,
                ["order"] = place.Created.Order,
            },
            ["parent"] = place.Parent,
            ["parentState"] = parentState,
            ["routes"] = RoutesJson(snapshot.Routes[entry.Id]),
            ["anchors"] = anchors,
        };
        return new ContentState(entry.Id, state.ToJsonString());
    }

    private static JsonObject EntryJson(EntryRow entry) => new()
    {
        ["type"] = entry.Type,
        ["site"] = entry.SiteId,
        ["lifecycle"] = entry.Lifecycle,
        ["createdIn"] = entry.CreatedIn,
        ["singletonKey"] = entry.SingletonKey,
        ["visibility"] = entry.Visibility,
        ["effective"] = entry.EffectiveVisibility,
        ["originalPublishedAt"] = Time(entry.OriginalPublishedAt),
    };

    private static string? Time(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static JsonObject? PlacementJson(PlacementRow? placement) => placement is null ? null : new JsonObject
    {
        ["parent"] = placement.ParentId,
        ["sortKey"] = placement.SortKey,
        ["site"] = placement.SiteId,
        ["treePath"] = placement.TreePath,
    };

    private static JsonObject? PlaceJson(DraftPlaceRow? place) => place is null ? null : new JsonObject
    {
        ["parent"] = place.ParentId,
        ["sortKey"] = place.SortKey,
    };

    private static JsonArray RoutesJson(IEnumerable<RouteRow>? routes) =>
        new([.. (routes ?? []).OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.SiteId, StringComparer.Ordinal)
            .ThenBy(r => r.Locale, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).Select(r => (JsonNode)new JsonObject
            {
                ["kind"] = r.Kind,
                ["site"] = r.SiteId,
                ["locale"] = r.Locale,
                ["path"] = r.Path,
                ["anchorKey"] = r.AnchorKey,
                ["anchorEntry"] = r.AnchorEntryId,
                ["anchorPath"] = r.AnchorPath,
            })]);

    private static JsonArray AnchorsJson(IEnumerable<RouteRow>? anchors) =>
        new([.. (anchors ?? []).OrderBy(a => a.SiteId, StringComparer.Ordinal).ThenBy(a => a.Locale, StringComparer.Ordinal)
            .ThenBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.AnchorKey, StringComparer.Ordinal)
            .ThenBy(a => a.AnchorEntryId).ThenBy(a => a.EntryId).ThenBy(a => a.Path, StringComparer.Ordinal)
            .Select(a => (JsonNode)new JsonObject
            {
                ["kind"] = a.Kind,
                ["site"] = a.SiteId,
                ["locale"] = a.Locale,
                ["key"] = a.AnchorKey,
                ["entry"] = a.AnchorEntryId,
                ["page"] = a.EntryId,
                ["path"] = a.Path,
            })]);

    /// <summary>The content hash of one changeset's drafts, structural changes and entry states (<see cref="ContentHashAsync"/>).</summary>
    public static string ContentHash(IEnumerable<DraftRow> drafts, IEnumerable<ChangeRow> changes, IEnumerable<ContentState> states)
    {
        var text = new StringBuilder();
        foreach (var draft in drafts.OrderBy(d => d.EntryId).ThenBy(d => d.Locale, StringComparer.Ordinal))
        {
            text.Append("draft ").Append(draft.EntryId).Append(' ').Append(draft.Locale).Append(' ').Append(draft.ParentId).Append('\n');
            foreach (var field in draft.ChangedFields.Order(StringComparer.Ordinal))
            {
                text.Append(field).Append('=').Append(draft.Data[field]?.ToJsonString() ?? "null").Append('\n');
            }
        }
        foreach (var change in changes.OrderBy(c => c.EntryId).ThenBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Locale, StringComparer.Ordinal))
        {
            text.Append("change ").Append(change.EntryId).Append(' ').Append(change.Kind).Append(' ').Append(change.Locale).Append(' ')
                .Append(change.Payload.ToJsonString()).Append('\n');
        }
        foreach (var state in states.OrderBy(s => s.EntryId))
        {
            text.Append("state ").Append(state.EntryId).Append(' ').Append(state.Text).Append('\n');
        }
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Refuses when the content changed since the hash the caller saw.</summary>
    public static async ValueTask<string> CheckContentHashAsync(OperationContext ctx, ChangesetRow changeset, string? expected, CancellationToken ct)
    {
        var hash = await ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        if (expected is not null && expected != hash)
        {
            throw Fail.Conflict(ConflictReason.ContentChanged,
                $"The changeset's content changed since you saw it (its hash is now {hash}).",
                "Review the changeset again (changesets.diff), then send its current contentHash.",
                extensions: new JsonObject { ["contentHash"] = hash });
        }
        return hash;
    }

    /// <summary>The owner key of an actor's per-client changeset.</summary>
    public static string AgentKey(Actor actor) => $"{actor.Kind}:{actor.Id}|{actor.Client}";

    /// <summary>
    /// The actor's open per-client changeset ("Claude's changes for Kari"), locked for a draft write, created on first
    /// use. <paramref name="entry"/>, the entry the write goes to, is locked too: before the changeset is created, since
    /// creating it is a write and every entry lock must come before the first write (ADR 0022).
    /// </summary>
    public static async ValueTask<ChangesetRow> AgentChangesetAsync(OperationContext ctx, Guid? entry, CancellationToken ct, bool writes = true)
    {
        var actor = ctx.Actor;
        var key = AgentKey(actor);
        if (await ctx.Content.GetAgentChangesetAsync(key, ct).ConfigureAwait(false) is { } existing)
        {
            var locked = await LockAsync(ctx, existing.Id, exclusive: false, ct).ConfigureAwait(false);
            if (ChangesetStates.Writable.Contains(locked.State))
            {
                locked = writes ? await ForWriteAsync(ctx, locked, ct).ConfigureAwait(false) : locked;
                await LockEntryAsync(ctx, entry, ct).ConfigureAwait(false);
                return locked;
            }
        }

        // No open changeset yet: serialise this agent's first writes, so two of them can't each lock their entry and
        // then wait for the other's new changeset (an inverted lock order). Under the agent lock, a changeset another
        // write created meanwhile has committed, so it is found here and locked in the usual order (changeset, entry).
        await ctx.Content.LockAgentKeyAsync(key, ct).ConfigureAwait(false);
        if (await ctx.Content.GetAgentChangesetAsync(key, ct).ConfigureAwait(false) is { } meanwhile)
        {
            var locked = await LockAsync(ctx, meanwhile.Id, exclusive: false, ct).ConfigureAwait(false);
            EnsureWritable(locked);
            locked = writes ? await ForWriteAsync(ctx, locked, ct).ConfigureAwait(false) : locked;
            await LockEntryAsync(ctx, entry, ct).ConfigureAwait(false);
            return locked;
        }

        await LockEntryAsync(ctx, entry, ct).ConfigureAwait(false);
        var earlier = await ctx.Content.CountAgentChangesetsAsync(key, ct).ConfigureAwait(false);
        var candidate = new ChangesetRow(
            Plans.DeterministicId.Create(AgentChangesetNamespace, $"{key}#{earlier}"), "", null, ChangesetKinds.Agent, actor.ToRef(), key,
            ChangesetStates.Open, null, null, null, null, 1, ctx.Now, ctx.Now, null);
        var changeset = await ctx.Content.EnsureAgentChangesetAsync(candidate, ct).ConfigureAwait(false);
        if (changeset.Id == candidate.Id)
        {
            // Nobody else sees it before this transaction commits, so it needs no lock. A dry run reports the id the real
            // call will create; its confirm token still names it by role, since the dry run's own row was rolled back.
            ctx.ObserveAs(changeset.Id, "agent-changeset");
            ctx.CreatedChangesets.Add(changeset.Id);
            EmitCreated(ctx, changeset);
            ctx.RecordChangesetWrite(changeset.Id, approved: false);
            return changeset;
        }
        // Unreachable while the agent lock is held, unless an older replica without it created one meanwhile; taking
        // the changeset's lock after the entry's could deadlock, so the write is retried instead.
        throw Fail.Conflict(ConflictReason.ConcurrentChange, "Another write created the agent's changeset meanwhile.", "Retry the write.");
    }

    private static async ValueTask LockEntryAsync(OperationContext ctx, Guid? entry, CancellationToken ct)
    {
        if (entry is { } id)
        {
            // The lock alone: the caller loads the entry (a lock the transaction holds already is taken without a statement).
            await ctx.Content.LockEntriesAsync([id], ct).ConfigureAwait(false);
        }
    }

    public static void EmitCreated(OperationContext ctx, ChangesetRow changeset) =>
        ctx.Emit(EventTypes.ChangesetCreated, null, changeset.Id, Payload(changeset), AroniaJson.Context.ChangesetPayload);

    public static void EmitTransition(OperationContext ctx, EventType type, ChangesetRow changeset, IReadOnlyList<string>? cacheTags = null) =>
        ctx.Emit(type, null, changeset.Id, Payload(changeset), AroniaJson.Context.ChangesetPayload, cacheTags);

    private static ChangesetPayload Payload(ChangesetRow changeset)
    {
        var (publishAt, wantedPublishAt) = ShownTimes(changeset);
        return new ChangesetPayload(changeset.Title, changeset.Kind, changeset.State, changeset.Version)
        {
            PublishAt = publishAt,
            WantedPublishAt = wantedPublishAt,
            Owner = changeset.Owner,
        };
    }
}

/// <summary>Where a write goes: a changeset (locked for sharing, so it can't be scheduled or published meanwhile) or the shared drafts.</summary>
internal sealed record ResolvedTarget(ChangesetRow? Changeset)
{
    public static ResolvedTarget Shared { get; } = new((ChangesetRow?)null);

    /// <summary>The layer the write goes to: the changeset's id, or null for the shared drafts.</summary>
    public Guid? Layer => Changeset?.Id;

    public WriteTarget ToResult() => Changeset is { } c ? WriteTarget.For(c) : WriteTarget.Shared;
}

/// <summary>How English problem details name a changeset.</summary>
internal static class ChangesetLabels
{
    /// <summary>
    /// The changeset's title in quotes, or, for an agent's changeset (which has none: each surface names it from its owner,
    /// docs/spec/13-admin.md), its client's and owner's: <c>the changeset of Claude Code for kari@example.com</c>.
    /// </summary>
    public static string Of(ChangesetRow changeset) => changeset.Title.Length > 0
        ? $"'{changeset.Title}'"
        : $"of {changeset.Owner.Client ?? "an agent"}{(changeset.Owner.Kind == ActorKind.Service ? "" : " for " + changeset.Owner.Id)}";
}

/// <summary>
/// A changeset's name in English for surfaces that print one (the MCP server's texts): its title, or for an agent's
/// changeset (no title) its client's and owner's, from a view's JSON (<c>title</c>, <c>kind</c>, <c>owner</c>). The
/// admin translates the same rule; the CLI keeps its own copy (it references no Aronia assembly).
/// </summary>
public static class ChangesetNames
{
    /// <summary>The same name from a stored changeset, for log lines: the owner by id (logs read no display names).</summary>
    public static string English(ChangesetRow changeset)
    {
        ArgumentNullException.ThrowIfNull(changeset);
        if (changeset.Title.Length > 0)
        {
            return changeset.Title;
        }
        var client = changeset.Owner.Client ?? "An agent";
        return changeset.Owner.Kind == ActorKind.Service ? $"{client}'s changes" : $"{client}'s changes for {changeset.Owner.Id}";
    }

    public static string English(System.Text.Json.Nodes.JsonNode? changeset)
    {
        if ((string?)changeset?["title"] is { Length: > 0 } title)
        {
            return title;
        }
        var owner = changeset?["owner"];
        var client = (string?)owner?["client"] ?? "An agent";
        var who = (string?)owner?["name"] ?? (string?)owner?["id"];
        return (string?)owner?["kind"] == "service" || who is null ? $"{client}'s changes" : $"{client}'s changes for {who}";
    }
}

/// <summary>
/// Resolves a write's target: the named changeset, the shared draft (<c>target: "shared"</c>), or, with neither, what
/// the environment policy says (agent clients go to their per-client changeset, people to the shared draft).
/// </summary>
internal static class WriteTargets
{
    /// <summary>
    /// Resolves the target and takes the write's locks in the order every writer uses (the changeset, shared, then the
    /// entry), all before anything is written (ADR 0022). With <paramref name="entry"/>, that entry is locked; the
    /// caller then loads it without locking again.
    /// </summary>
    public static async ValueTask<ResolvedTarget> ResolveAsync(OperationContext ctx, Guid? changeset, string? target, CancellationToken ct, Guid? entry = null, bool writes = true)
    {
        Check(changeset, target);
        ChangesetRules.EnsureWithin(ctx.Actor, changeset);
        if (changeset is { } id)
        {
            if (writes && ctx.WritableChangesets.TryGetValue(id, out var ready))
            {
                // An earlier write of this operation locked it for sharing (held to the end of the transaction), found it
                // writable and noted the write: a plan's later steps, say.
                await LockAsync(ctx, entry, ct).ConfigureAwait(false);
                return new ResolvedTarget(ready);
            }
            var row = await ChangesetRules.LockAsync(ctx, id, exclusive: false, ct).ConfigureAwait(false);
            ChangesetRules.EnsureWritable(row);
            if (writes)
            {
                row = await ChangesetRules.ForWriteAsync(ctx, row, ct).ConfigureAwait(false);
                if (row.State != ChangesetStates.Approved)
                {
                    // An approved changeset's lock is taken exclusively for each write, which drops its approval.
                    ctx.WritableChangesets[id] = row;
                }
            }
            await LockAsync(ctx, entry, ct).ConfigureAwait(false);
            return new ResolvedTarget(row);
        }
        if (target != "shared" && ctx.ChangesetPolicy.WritesToClientChangeset(ctx.Actor))
        {
            return new ResolvedTarget(await ChangesetRules.AgentChangesetAsync(ctx, entry, ct, writes).ConfigureAwait(false));
        }
        await LockAsync(ctx, entry, ct).ConfigureAwait(false);
        return ResolvedTarget.Shared;
    }

    /// <summary>
    /// The pairing every target takes: a changeset with no target or <c>target: "changeset"</c>; <c>target: "changeset"</c>
    /// only with a changeset; <c>target: "shared"</c> only without one.
    /// </summary>
    public static void Check(Guid? changeset, string? target)
    {
        if (changeset is not null && target is not null and not "changeset")
        {
            throw Fail.Usage(UsageReason.BadInput, "Name either a changeset or target \"shared\", not both.", "Leave out one of them.",
                [new ProblemError("/target", "badInput", "not both 'changeset' and target \"shared\"")]);
        }
        if (changeset is null && target == "changeset")
        {
            throw Fail.Usage(UsageReason.BadInput, "target \"changeset\" needs the changeset's id in 'changeset'.", "Add 'changeset', or use target \"shared\".",
                [new ProblemError("/changeset", "badInput", "required with target \"changeset\"")]);
        }
    }

    private static async ValueTask LockAsync(OperationContext ctx, Guid? entry, CancellationToken ct)
    {
        if (entry is { } id)
        {
            // The lock alone: the caller loads the entry (a lock the transaction holds already is taken without a statement).
            await ctx.Content.LockEntriesAsync([id], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Input validation for a write's <c>target</c>.</summary>
    public static IEnumerable<ProblemError> Validate(string? target)
    {
        if (target is not null and not "shared" and not "changeset")
        {
            yield return new ProblemError("/target", "badInput", "'target' must be \"shared\" (or \"changeset\" with 'changeset')");
        }
    }
}
