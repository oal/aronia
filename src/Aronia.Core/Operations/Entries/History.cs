using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>How the history of drafts is kept (<c>Aronia:History</c>; docs/spec/03-content-model.md#history).</summary>
public sealed class HistoryOptions
{
    /// <summary>
    /// The autosave history's bucket (default 10 minutes): the first write to a draft in a new bucket first copies the
    /// draft as it stood (the last state of its previous bucket) to a checkpoint, so each bucket a draft was written in
    /// keeps its final state. <see cref="TimeSpan.Zero"/> turns autosave off.
    /// </summary>
    public TimeSpan AutosaveInterval { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>Why a checkpoint was made (<c>versions.reason</c>).</summary>
public static class CheckpointReasons
{
    /// <summary>An explicit save (<c>drafts.checkpoint</c>).</summary>
    public const string Save = "save";

    /// <summary>The time-bucketed autosave history.</summary>
    public const string Autosave = "autosave";

    /// <summary>A review: a request keeps every draft, and an approval or a rejection those that changed since.</summary>
    public const string Review = "review";

    /// <summary>
    /// A draft about to be thrown away (<c>drafts.discard</c>, or moved out of the shared drafts by <c>changesets.addEntry</c>
    /// with <c>move</c>): the work stays in the history, so entries.restoreVersion can bring it back.
    /// </summary>
    public const string Discard = "discard";
}

/// <summary>
/// Draft checkpoints: immutable copies of a draft (the shared draft or a changeset's) in <c>versions</c> with kind
/// <c>checkpoint</c>. They come from explicit saves, from the autosave history (<see cref="AutosaveAsync"/>, called by
/// every draft write), and later from review requests. A publish names the published draft's last checkpoint as a parent
/// of the new version, and <c>versions.prune</c> keeps those (docs/spec/05-storage.md#retention-and-maintenance).
/// </summary>
internal static class Checkpoints
{
    /// <summary>
    /// Copies a part's draft in its layer, as its view reads now (the draft's changed fields over the published version),
    /// to a checkpoint. The caller holds the entry's lock (numbers are a per-part sequence). Its parent is the layer's
    /// previous checkpoint since the layer last published (with the draft's base too when the draft was rebased onto a newer
    /// publish since), else the draft's base.
    /// </summary>
    public static async ValueTask<VersionRow> WriteAsync(OperationContext ctx, PartState part, string reason, string? note, Guid? parentId, ActorRef actor,
        DateTimeOffset at, CancellationToken ct, JsonObject? snapshot = null, LoadedEntry? now = null, long? writeRevision = null)
    {
        var data = snapshot ?? Snapshot(part);
        var previous = await ctx.Content.GetLatestCheckpointAsync(part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false);
        var layerPublished = previous is null ? 0 : await ctx.Content.GetLastLayerPublishNumberAsync(part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false);
        IReadOnlyList<Guid> parents = previous is not null && previous.Number > layerPublished
            ? part.Base is { } rebased && rebased.Number > previous.Number ? [previous.Id, rebased.Id] : [previous.Id]
            : part.Base is { } b ? [b.Id] : [];
        var number = await ctx.Content.GetLastVersionNumberAsync(part.Part.EntryId, part.Locale, ct).ConfigureAwait(false) + 1;
        var version = new VersionRow(ctx.NewId(), part.Part.EntryId, part.Locale, number, VersionRow.Checkpoint, data, part.IsInvariant ? parentId : null, ctx.VersionHash,
            parents, part.Layer, actor, at)
        {
            Reason = reason,
            Note = note,
            // A draft rewritten since at the same revision (a rebase, a schema change) isn't what the other part stood beside.
            DraftRevision = snapshot is null && part.Draft is { Beside: not null } held ? held.Revision : null,
            Beside = now is not null ? Beside(now, part) : snapshot is not null ? null : (JsonObject?)part.Draft?.Beside?.DeepClone(),
            WriteRevision = writeRevision,
        };
        await ctx.Content.InsertVersionAsync(version, ct).ConfigureAwait(false);
        return version;
    }

    /// <summary>What a part's draft stands beside in the entry as it is loaded (<see cref="DraftRow.Beside"/>).</summary>
    private static JsonObject Beside(LoadedEntry now, PartState part) =>
        Beside(now, part, other => other.Draft is { } draft && draft.ChangesetId == part.Layer ? draft.Revision : other.Base?.Id);

    /// <summary><see cref="VersionRow.Beside"/>: the entry's other parts, each as <paramref name="state"/> names it.</summary>
    public static JsonObject Beside(LoadedEntry now, PartState part, Func<PartState, object?> state)
    {
        var beside = new JsonObject();
        foreach (var other in now.AllParts.Where(p => p.Locale != part.Locale && (p.IsInvariant || part.IsInvariant)))
        {
            beside[other.Locale] = state(other) switch { long revision => revision, Guid version => version.ToString(), _ => null };
        }
        return beside;
    }

    /// <summary>
    /// The autosave history, called before a draft write replaces <paramref name="part"/>'s draft: when the draft was last
    /// written in an earlier bucket of <see cref="HistoryOptions.AutosaveInterval"/>, its state (with its author and time)
    /// becomes a checkpoint, unless a checkpoint since then already holds it or it changes nothing. Someone else's draft
    /// does whatever the interval, so what they wrote is found in the history, in their name, when it is written over.
    /// </summary>
    /// <remarks>
    /// The checkpoint records <paramref name="parentId"/>, the page's parent as the write sees it (the invariant part's),
    /// not the parent the old draft row names: an unplaced page's place is its drafted place (draft_places), which moves
    /// without touching its draft.
    /// </remarks>
    public static async ValueTask AutosaveAsync(OperationContext ctx, PartState part, Guid? parentId, CancellationToken ct, long? writeRevision = null)
    {
        var interval = ctx.History.AutosaveInterval;
        if (part.Draft is not { } draft || !part.HasPending)
        {
            return;
        }
        var own = draft.UpdatedBy == ctx.Actor.ToRef();
        if (own && (interval <= TimeSpan.Zero || draft.UpdatedAt.UtcTicks / interval.Ticks == ctx.Now.UtcTicks / interval.Ticks))
        {
            return;
        }
        await KeepAsWrittenAsync(ctx, part, draft, parentId, ct, writeRevision).ConfigureAwait(false);
    }

    /// <summary>
    /// The checkpoint that holds the draft in the name and at the time of its last write: the newest where it does, else one
    /// made now. A version another person saved of the same words doesn't count.
    /// </summary>
    private static async ValueTask<VersionRow> KeepAsWrittenAsync(OperationContext ctx, PartState part, DraftRow draft, Guid? parentId, CancellationToken ct,
        long? writeRevision = null) =>
        await ctx.Content.GetLatestCheckpointAsync(part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false) is { } latest
            && latest.CreatedAt >= draft.UpdatedAt && latest.Actor == draft.UpdatedBy && StoredJson.Same(Stored(ctx, part, latest), Snapshot(part))
            ? latest
            : await WriteAsync(ctx, part, CheckpointReasons.Autosave, null, part.IsInvariant ? parentId : draft.ParentId, draft.UpdatedBy, draft.UpdatedAt, ct,
                writeRevision: writeRevision).ConfigureAwait(false);

    /// <summary>The parts' drafts kept as written (<c>drafts.checkpoint</c>'s <c>asWritten</c>).</summary>
    public static async ValueTask<IReadOnlyList<VersionRow>> KeepAsWrittenAsync(OperationContext ctx, IEnumerable<PartState> parts, Guid? parentId, CancellationToken ct)
    {
        var kept = new List<VersionRow>();
        foreach (var part in parts)
        {
            kept.Add(await KeepAsWrittenAsync(ctx, part, part.Draft!, parentId, ct).ConfigureAwait(false));
        }
        return kept;
    }

    /// <summary>The checkpoint that holds the part's draft as it is: the layer's newest where it does, else one made now.</summary>
    public static async ValueTask<(VersionRow Version, bool Made)> KeepAsync(OperationContext ctx, PartState part, LoadedEntry now, string reason, CancellationToken ct) =>
        await ctx.Content.GetLatestCheckpointAsync(part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false) is { } latest && StoredJson.Same(Stored(ctx, part, latest), Snapshot(part))
            ? (latest, false)
            : (await WriteAsync(ctx, part, reason, null, now.CurrentParent, ctx.Actor.ToRef(), ctx.Now, ct, now: now).ConfigureAwait(false), true);

    private static JsonObject Snapshot(PartState part) => Snapshot(part.Schema, part.RawCurrent);

    private static JsonObject Snapshot(global::Aronia.Schema.PartSchema schema, JsonObject raw) =>
        schema.Carry(schema.Upgrade(raw), raw);

    private static JsonObject Stored(OperationContext ctx, PartState part, VersionRow version) =>
        Snapshot(part.Schema, ctx.Schema.History.Rekey(part.Schema.Type, version.Data, version.SchemaHash));

    /// <summary>
    /// Saves a checkpoint before a matched list removes or replaces content in one language, whatever the autosave
    /// interval: the draft as it stood becomes a checkpoint with reason <see cref="CheckpointReasons.Autosave"/>, unless
    /// a checkpoint already holds it. A part with nothing yet (no published version or draft) has nothing to keep.
    /// </summary>
    public static async ValueTask<VersionRow?> RemovalAsync(OperationContext ctx, PartState part, Guid? parentId, CancellationToken ct, JsonObject? before = null,
        long? writeRevision = null)
    {
        if (part.Draft is not { } draft)
        {
            return null;
        }
        var data = before is null ? Snapshot(part) : part.Schema.Carry(part.Schema.Upgrade(before), part.RawCurrent);
        var latest = await ctx.Content.GetLatestCheckpointAsync(part.Part.EntryId, part.Locale, part.Layer, ct).ConfigureAwait(false);
        if (latest is not null && StoredJson.Same(Stored(ctx, part, latest), data))
        {
            return latest;
        }
        return await WriteAsync(ctx, part, CheckpointReasons.Autosave, null, part.IsInvariant ? parentId : draft.ParentId, draft.UpdatedBy, draft.UpdatedAt, ct,
            before is null ? null : data, writeRevision: writeRevision).ConfigureAwait(false);
    }

    /// <summary>
    /// A version's values in the part's current shape, read through the key history: keys pruned or renamed away since
    /// it was written are dropped or read under their current names. Only the fields the version holds are returned
    /// (<paramref name="defaults"/> fills in the rest with their defaults, as reads do).
    /// </summary>
    public static JsonObject ReadFields(OperationContext ctx, global::Aronia.Schema.ContentTypeSchema type, VersionRow version, bool defaults)
    {
        var part = type.Part(version.Locale == PartRow.Invariant);
        var stored = ctx.Schema.History.Rekey(type, version.Data, version.SchemaHash);
        var upgraded = part.Upgrade(stored);
        if (defaults)
        {
            return upgraded;
        }
        var held = new JsonObject();
        foreach (var field in part.Fields)
        {
            if (field.TryRead(stored, out _))
            {
                held[field.Key] = upgraded[field.Key]?.DeepClone();
            }
        }
        return held;
    }

    /// <summary>A version as results show it, its actor named from <paramref name="names"/> (read once for the result).</summary>
    public static VersionSummary Summary(VersionRow version, IReadOnlyCollection<Guid> current, ActorNames names) =>
        new(version.Id, version.Number, version.Locale == PartRow.Invariant ? null : version.Locale, version.Kind, version.Reason, version.Note, version.ChangesetId,
            names.View(version.Actor), version.CreatedAt, version.ParentVersionIds, current.Contains(version.Id));

    /// <summary>Loads a version of an entry: refused as not found when it isn't one of the entry's (or was pruned).</summary>
    public static async ValueTask<VersionRow> GetAsync(OperationContext ctx, Guid entryId, Guid versionId, CancellationToken ct)
    {
        var version = (await ctx.Content.GetVersionsAsync([versionId], ct).ConfigureAwait(false)).FirstOrDefault();
        if (version is null || version.EntryId != entryId
            || (version.Kind != VersionRow.Published && version.ChangesetId is { } changeset && !await ChangesetAccess.SeesAsync(ctx, changeset, ct).ConfigureAwait(false)))
        {
            throw Fail.NotFound(NotFoundReason.Version, $"The entry '{entryId}' has no version '{versionId}'.",
                "List its versions (entries.versions); checkpoints are removed after the retention period.");
        }
        return version;
    }
}

[Operation("drafts.checkpoint", Effect = Effect.Write, Scope = Scopes.ContentWrite, MaxInputBytes = InputSizes.Content,
    Summary = "Save a checkpoint of an entry's draft (the shared draft, or a changeset's): an immutable copy in its history, with an optional note, that entries.restoreVersion can bring back. With set, the copy has these values in place of the draft's, and the draft itself stays as it is: a text that gave way to someone else's is kept this way. Checkpoints are kept for the retention period (90 days by default).")]
[HttpEndpoint("POST", "entries/{entry}/checkpoints", SuccessStatus = 201)]
[OperationExample("Save the shared draft before a rewrite", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "target": "shared", "note": "Before the rewrite" }""")]
[OperationExample("Save a changeset's draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("Keep a text that wasn't chosen", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "target": "shared", "set": { "summary": "My version of the summary." }, "note": "Not chosen" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Draft, NotFoundReason.Component, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadInput, UsageReason.UnknownField, UsageReason.BadPath, UsageReason.ReadOnlyField, UsageReason.BadRef, ValidationReason.FieldInvalid, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckpointDraft : IOperation<CheckpointResult>, IValidatableOperation
{
    public const int MaxNote = 500;

    public required EntryRef Entry { get; init; }

    /// <summary>The locale whose variant to save with the invariant part (the entry's default locale when left out).</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose draft to save; without it, the shared draft (or an agent's per-client changeset).</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> saves the shared draft even for an agent client, whose writes otherwise go to its per-client changeset.</summary>
    public string? Target { get; init; }

    /// <summary>
    /// Values the checkpoint has in place of the draft's, by path as in <c>entries.update</c>. Nothing is written to the draft,
    /// and only the parts they change are saved.
    /// </summary>
    [MaxItems(UpdateEntry.MaxPaths)]
    public JsonObject? Set { get; init; }

    /// <summary>
    /// Keeps the draft in the name and at the time of its last write, as the autosave history does before it is written over,
    /// unless the history has it already. Can't be used with <c>set</c> or <c>note</c>.
    /// </summary>
    public bool? AsWritten { get; init; }

    /// <summary>A note for the history ("Before the rewrite"), up to 500 characters.</summary>
    public string? Note { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (AsWritten == true && (Set is not null || Note is not null))
        {
            yield return new ProblemError("/asWritten", "badInput", "can't be used with set or note");
        }
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (Note is { Length: > MaxNote })
        {
            yield return new ProblemError("/note", "badInput", $"at most {MaxNote} characters");
        }
        if (Set?.Count is > UpdateEntry.MaxPaths and var paths)
        {
            yield return new ProblemError("/set", "badInput", $"set and unset name {paths} paths, and at most {UpdateEntry.MaxPaths} are allowed");
        }
        if (Entry.Version is not null)
        {
            yield return new ProblemError("/entry", "badRef", "a draft is saved by the entry's plain id");
        }
    }
}

/// <summary>The checkpoints a save made: one per part of the locale that has a draft in the layer.</summary>
public sealed record CheckpointResult(Guid Entry, WriteTarget Target, IReadOnlyList<VersionSummary> Versions) : ICreatedResult
{
    string ICreatedResult.ResourcePath => $"entries/{Entry}/versions/{Versions[0].Id}";
}

/// <summary>
/// One version in an entry's history: a published version or a draft checkpoint (<see cref="Reason"/>: save, autosave or
/// review), the part it is of (<see cref="Locale"/>, null for the invariant part), the layer (<see cref="Changeset"/>: a
/// checkpoint's draft's changeset, null for the shared draft; the publishing changeset for a published version), who
/// made it (with the display name Aronia knows for them now) and when, its parents, and whether it is what the part publishes now (<see cref="Current"/>).
/// </summary>
public sealed record VersionSummary(
    Guid Id,
    int Number,
    string? Locale,
    string Kind,
    string? Reason,
    string? Note,
    Guid? Changeset,
    ActorView Actor,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Guid> Parents,
    bool Current)
{
    /// <summary>
    /// With <c>together</c>: the versions that together are the entry as it was then, this one first; the other part's is the one
    /// it had then, unless this save or publish made it too. A part with none is as the draft has it, or wasn't there yet, unless
    /// <see cref="WholeKnown"/> is false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WholeVersion>? Whole { get; init; }

    /// <summary>With <c>together</c>: false when no version holds what the other part was then, so <see cref="Whole"/> has only the part that is known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WholeKnown { get; init; }
}

/// <summary>
/// One part's version in the entry as it was at a save or publish (<see cref="VersionSummary.Whole"/>): whether that save or publish made it
/// (<see cref="Made"/>), the fields it changed then, and whether it was the part's first (<see cref="First"/>).
/// </summary>
public sealed record WholeVersion(Guid Id, int Number, string? Locale, bool Current, bool Made, bool First, IReadOnlyList<string> ChangedFields);

/// <summary>A page of an entry's history, newest first; <see cref="Next"/> is the cursor of the next page, null on the last.</summary>
public sealed record VersionList(IReadOnlyList<VersionSummary> Items, string? Next);

/// <summary>
/// A version with its values: the part's fields as the version holds them, read through the key history into the
/// current schema's shape (fields added since have their defaults), and the drafted or published tree parent it recorded.
/// </summary>
public sealed record VersionView(Guid Entry, string Type, VersionSummary Version, Guid? Parent, JsonObject Fields)
{
    /// <summary>
    /// The <c>[PersonalData]</c> fields with a value left out of <see cref="Fields"/> for this reader (the admin assistant,
    /// docs/spec/08-agents.md#personal-data); left out when none was.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Withheld { get; init; }
}

internal sealed class CheckpointDraftHandler : IOperationHandler<CheckpointDraft, CheckpointResult>
{
    public async ValueTask<CheckpointResult> Handle(CheckpointDraft op, OperationContext ctx, CancellationToken ct)
    {
        // A checkpoint copies a draft; it writes no content, so it neither makes its actor an author nor drops an approval.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id, writes: false).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        JsonObject? instead = null;
        var parts = loaded.PartsFor(locale).Where(p => p.Draft is not null && (op.AsWritten != true || p.HasPending)).ToList();
        if (op.Set is { Count: > 0 } set)
        {
            // Checked as a write of these values would be; when they change nothing, the draft itself is saved.
            var current = loaded.CurrentFields(locale);
            var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
            var outcome = await EntryWrites.PatchAsync(ctx, loaded, current, FieldOps.Apply(loaded.Type, current, set, null, null), null, rights, ct).ConfigureAwait(false);
            await UpdateEntryHandler.CheckValuesAsync(ctx, loaded, locale, outcome, ct).ConfigureAwait(false);
            if (outcome.Changes.Count > 0)
            {
                instead = outcome.Snapshot;
                parts = [.. loaded.PartsFor(locale).Where(p => outcome.ChangedFields.Any(f => p.Schema.FindField(f) is not null))];
            }
        }
        if (parts.Count == 0)
        {
            throw Fail.NotFound(NotFoundReason.Draft,
                $"The entry '{loaded.Entry.Id}' has no draft {(target.Changeset is { } c ? $"in the changeset '{c.Id}'" : "in the shared draft")}{(locale is null ? "" : $" for '{locale}'")}.",
                "Change the entry first, or name the changeset (or target \"shared\") that holds its draft.");
        }
        // Grant limits: a version of the parts it keeps, where the entry is in that layer (ADR 0033).
        IReadOnlyList<string?> locales = [.. parts.SelectMany(EntryLimits.Of)];
        await EntryLimits.RequireAsync(ctx, loaded, locales, ct, EntryLimits.Take(ctx)).ConfigureAwait(false);
        if (instead is not null)
        {
            await EntryLimits.RequireAnchorAsync(ctx, loaded, loaded.CurrentFields(locale), instead, locales, ct).ConfigureAwait(false);
        }
        if (op.AsWritten == true)
        {
            var kept = await Checkpoints.KeepAsWrittenAsync(ctx, parts, loaded.CurrentParent, ct).ConfigureAwait(false);
            var writers = await ActorNames.LoadAsync(ctx, kept.Select(v => v.Actor.Id), ct).ConfigureAwait(false);
            return new CheckpointResult(loaded.Entry.Id, target.ToResult(), [.. kept.Select(v => Checkpoints.Summary(v, [], writers))]);
        }
        var versions = new List<VersionSummary>();
        var names = await ActorNames.LoadAsync(ctx, [ctx.Actor.Id], ct).ConfigureAwait(false);
        foreach (var part in parts)
        {
            var version = await Checkpoints.WriteAsync(ctx, part, CheckpointReasons.Save, op.Note, loaded.CurrentParent, ctx.Actor.ToRef(), ctx.Now, ct,
                instead is null ? null : part.Schema.Carry(part.Schema.Upgrade(instead), part.RawCurrent), loaded).ConfigureAwait(false);
            versions.Add(Checkpoints.Summary(version, [], names));
            ctx.Emit(EventTypes.EntryCheckpointSaved, loaded.Entry.Id, target.Layer,
                new CheckpointSavedPayload(part.IsInvariant ? null : part.Locale, version.Id, version.Number, version.Reason!, version.Note), AroniaJson.Context.CheckpointSavedPayload);
        }
        return new CheckpointResult(loaded.Entry.Id, target.ToResult(), versions);
    }
}

[McpTool("get_history", Assistant = true, Title = "Entry history", Description = "List an entry's history, newest first: published versions and draft checkpoints (explicit saves and the autosave history), with who made each and when. Read one with get_version; put one back into a draft with restore_version.")]
[Operation("entries.versions", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List an entry's history, newest first: its published versions (kept forever) and draft checkpoints (explicit saves, the autosave history; kept for the retention period), each with its part, layer, actor, time and parents. With together, one item for what one save or publish made of a language and the shared fields: which fields it changed, and the versions that together are the entry as it was then (whole). Read one with entries.getVersion.")]
[HttpEndpoint("GET", "entries/{entry}/versions")]
[OperationExample("Everything, newest first", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("The en variant's published versions", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "kind": "published" }""")]
[OperationExample("The entry in en as it was, a row for each save or publish", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "together": true }""")]
[OperationExample("A changeset's checkpoints", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListVersions : IOperation<VersionList>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>Only one part's versions: <c>invariant</c>, or a locale for that variant. All parts when left out.</summary>
    public string? Locale { get; init; }

    /// <summary><c>published</c> or <c>checkpoint</c>; both when left out.</summary>
    public string? Kind { get; init; }

    /// <summary>Only the checkpoints of this changeset's drafts, reading the entry in that changeset's layer.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>
    /// One item for each save or publish of the entry in <c>locale</c> (its default locale when left out) with its shared
    /// fields, each with its <c>whole</c>. <c>locale</c> can't be <c>invariant</c> then.
    /// </summary>
    public bool? Together { get; init; }

    /// <summary>How many per page: 1 to 100, default 20.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Kind is not (null or VersionRow.Published or VersionRow.Checkpoint))
        {
            yield return new ProblemError("/kind", "badInput", "'kind' must be \"published\" or \"checkpoint\"");
        }
        if (Limit is < 1 or > 100)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 100");
        }
        if (Together == true && Locale == "invariant")
        {
            yield return new ProblemError("/locale", "badInput", "name a locale with 'together': its versions come with the shared fields'");
        }
    }
}

internal sealed class ListVersionsHandler : IOperationHandler<ListVersions, VersionList>
{
    public async ValueTask<VersionList> Handle(ListVersions op, OperationContext ctx, CancellationToken ct)
    {
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry with { Version = null }, lockEntry: false, ct, includeDeleted: true, layer: op.Changeset).ConfigureAwait(false);
        if (op.Changeset is { } changeset)
        {
            await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        string? part = null;
        if (op.Locale is { } locale)
        {
            part = locale == "invariant" ? PartRow.Invariant : EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale) ?? PartRow.Invariant;
        }
        var limit = op.Limit ?? 20;
        if (op.Together == true)
        {
            var (moments, more) = await WholeHistory.ListAsync(ctx, loaded, part ?? EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Entry.Locale), op.Kind, op.Changeset, DecodeCursor(op.Cursor), limit, ct).ConfigureAwait(false);
            return new VersionList(moments, more is null ? null : EncodeCursor(more));
        }
        var rows = await ctx.Content.ListVersionsAsync(loaded.Entry.Id, part, op.Kind, op.Changeset, DecodeCursor(op.Cursor), limit + 1, ct,
            ChangesetAccess.AudienceOf(ctx.Actor)).ConfigureAwait(false);
        var current = loaded.AllParts.Select(p => p.Part.PublishedVersionId).OfType<Guid>().ToHashSet();
        var page = rows.Take(limit).ToList();
        var names = await ActorNames.LoadAsync(ctx, page.Select(v => v.Actor.Id), ct).ConfigureAwait(false);
        var items = page.Select(v => Checkpoints.Summary(v, current, names)).ToList();
        return new VersionList(items, rows.Count > limit ? EncodeCursor(rows[limit - 1]) : null);
    }

    private static string EncodeCursor(VersionRow row) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{row.CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}:{row.Number.ToString(CultureInfo.InvariantCulture)}:{row.Id}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTimeOffset, int, Guid)? DecodeCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }
        try
        {
            var base64 = cursor.Replace('-', '+').Replace('_', '/');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=')));
            var parts = text.Split(':');
            return (new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), int.Parse(parts[1], CultureInfo.InvariantCulture), Guid.Parse(parts[2]));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw Fail.Usage(UsageReason.BadInput, "'cursor' isn't a cursor this operation gave out.", "Pass the 'next' of the previous page, unchanged.",
                [new ProblemError("/cursor", "badInput", "not a cursor from entries.versions")]);
        }
    }
}

[McpTool("get_version", Assistant = true, Title = "Read a version", Description = "Read one version from an entry's history (get_history): a published version or a draft checkpoint, with its fields in the current schema's shape.")]
[Operation("entries.getVersion", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read one version of an entry (published or a checkpoint): the part's fields as it holds them, read through the key history into the current schema's shape.")]
[HttpEndpoint("GET", "entries/{entry}/versions/{version}")]
[OperationExample("Read a checkpoint", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "version": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Version)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetVersion : IOperation<VersionView>
{
    public required EntryRef Entry { get; init; }

    public required Guid Version { get; init; }
}

internal sealed class GetVersionHandler : IOperationHandler<GetVersion, VersionView>
{
    public async ValueTask<VersionView> Handle(GetVersion op, OperationContext ctx, CancellationToken ct)
    {
        var reference = op.Entry with { Version = null };
        LoadedEntry loaded;
        try
        {
            loaded = await EntryLoader.LoadAsync(ctx, reference, lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NotFound && ex.Problem.Reason == "entry")
        {
            // An entry created in a changeset exists only there. The entry is checked first: only a version of this
            // entry in the changeset it was created in is read there; every other failure keeps not_found/entry.
            var head = await ctx.Content.GetEntryAsync(op.Entry.Id, ct).ConfigureAwait(false);
            if (head?.CreatedIn is not { } createdIn || !(ctx.ReadsEverySite || ctx.Actor.ReadsSite(head.SiteId)))
            {
                throw;
            }
            var candidate = (await ctx.Content.GetVersionsAsync([op.Version], ct).ConfigureAwait(false))
                .FirstOrDefault(v => v.EntryId == head.Id);
            if (candidate?.ChangesetId != createdIn)
            {
                throw;
            }
            loaded = await EntryLoader.LoadAsync(ctx, reference, lockEntry: false, ct, includeDeleted: true, layer: createdIn).ConfigureAwait(false);
        }
        var version = await Checkpoints.GetAsync(ctx, loaded.Entry.Id, op.Version, ct).ConfigureAwait(false);
        var current = loaded.AllParts.Select(p => p.Part.PublishedVersionId).OfType<Guid>().ToHashSet();
        var names = await ActorNames.LoadAsync(ctx, [version.Actor.Id], ct).ConfigureAwait(false);
        var fields = Checkpoints.ReadFields(ctx, loaded.Type, version, defaults: true);
        // References come back as stubs here too (a conflict marker's base side is read as a version).
        var locale = version.Locale == PartRow.Invariant ? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId) : version.Locale;
        var restricted = ctx.AssetUrls is not null && ctx.AssetServer is { } server ? await server.RestrictedSignerAsync(ct).ConfigureAwait(false) : null;
        await ReferenceExpander.ExpandAsync(ctx.Schema, loaded.Type, fields, EntryLoader.StubLoader(ctx, loaded.Entry.SiteId, locale),
            new ExpandOptions(DropNotLive: false, ctx.AssetUrls) { RestrictedAssets = restricted }, ct).ConfigureAwait(false);
        return new VersionView(loaded.Entry.Id, loaded.Type.Key, Checkpoints.Summary(version, current, names), version.ParentId, fields)
        {
            Withheld = EntryLoader.Withhold(ctx.Actor, loaded.Type, fields),
        };
    }
}

[McpTool("restore_version", Assistant = true, Title = "Restore a version", Description = "Write an earlier version's values (from get_history) into a draft: your per-client changeset unless you name a changeset or target shared. Nothing is published or changed in place; review the draft and publish it as usual. fields restores only those fields.")]
[Operation("entries.restoreVersion", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Restore an earlier version (published or a checkpoint) into a draft (the shared draft or a changeset's): its values are written as a patch through the normal write path (forking, field permissions, validation, conflicts), never in place. Fields the version doesn't have, and placement, stay as they are. A version holds one part: with names a language's beside the shared fields', and both are restored in one write, or neither.")]
[HttpEndpoint("POST", "entries/{entry}/versions/{version}/restore")]
[OperationExample("Restore a version into the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "version": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70", "target": "shared" }""")]
[OperationExample("Restore a language's text and the shared fields together", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "version": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70", "with": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a71", "target": "shared" }""")]
[OperationExample("Restore two fields into a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "version": "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f6a70", "fields": ["heading", "summary"], "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Version, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.UnknownField, UsageReason.BadRef, ValidationReason.FieldInvalid, ConflictReason.RevisionMismatch,
    ConflictReason.FieldConflict, ConflictReason.ChangesetNotOpen, RefusedReason.MissingPermission, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RestoreVersion : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The version to restore (from entries.versions).</summary>
    public required Guid Version { get; init; }

    /// <summary>
    /// The version of the entry's other part to restore with it, in the same write: the shared fields' beside a language's, or
    /// the other way round (<c>whole</c> in entries.versions names it).
    /// </summary>
    public Guid? With { get; init; }

    /// <summary>Only these top-level fields of the versions' parts; every field they hold when left out.</summary>
    public IReadOnlyList<string>? Fields { get; init; }

    /// <summary>The draft revision the caller last saw, checked like a patch's.</summary>
    [Description(BaseRevisions.Description)]
    public long? BaseRevision { get; init; }

    /// <summary>Restore into this changeset's draft (forking the part when it has none).</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> writes the shared draft even for an agent client, whose writes otherwise go to its per-client changeset.</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (Entry.Version is not null)
        {
            yield return new ProblemError("/entry", "badRef", "name the version in 'version' and the entry by its plain id");
        }
        if (Fields is { Count: 0 })
        {
            yield return new ProblemError("/fields", "badInput", "name at least one field, or leave 'fields' out");
        }
    }
}

internal sealed class RestoreVersionHandler : IOperationHandler<RestoreVersion, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(RestoreVersion op, OperationContext ctx, CancellationToken ct)
    {
        // The target layer decides whether the entry is there (one created in a changeset exists only there), so it is
        // resolved first. The entry, then its version, then the fields are checked: a site or entry refusal says
        // nothing about the version or the fields.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        var versions = new List<VersionRow> { await Checkpoints.GetAsync(ctx, loaded.Entry.Id, op.Version, ct).ConfigureAwait(false) };
        if (op.With is { } with)
        {
            versions.Add(await Checkpoints.GetAsync(ctx, loaded.Entry.Id, with, ct).ConfigureAwait(false));
            if (versions.Count(v => v.Locale == PartRow.Invariant) != 1)
            {
                throw Fail.Usage(UsageReason.BadInput, "The two versions aren't of the shared fields and one language.",
                    "Name one version of the invariant part and one of a locale's variant, or restore them one at a time.",
                    [new ProblemError("/with", "badInput", "a version of the entry's other part")]);
            }
        }
        var locale = versions.Select(v => v.Locale).FirstOrDefault(l => l != PartRow.Invariant);
        var held = new JsonObject();
        foreach (var version in versions)
        {
            foreach (var (key, value) in Checkpoints.ReadFields(ctx, type, version, defaults: false))
            {
                held[key] = value?.DeepClone();
            }
        }

        var set = new JsonObject();
        // Restoring a matched list unions the version's items with the ones added since (rule 8), in the restored
        // language; the carried difference brings back the items it had and keeps the ones added since everywhere.
        // A changeset that forks a variant only in the shared drafts compares with that shared draft, not the defaults
        // its view shows until the fork.
        JsonObject? currentFields = null;
        HashSet<string>? versionKeys = null;
        if (locale is not null && type.HasMatchedList)
        {
            var restorePart = loaded.Variant(locale);
            var source = target.Layer is not null && restorePart is { Draft: null, Published: null, SharedDraft: not null }
                ? await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false)
                : loaded;
            currentFields = source.CurrentFields(locale);
            versionKeys = ComponentKeys.Collect(ctx.Schema, type.Part(invariant: false), held);
        }
        void RestoreField(string key, JsonNode? value)
        {
            if (currentFields is not null && versionKeys is not null && type.FindField(key) is { } matched && matched.IsMatchedList(MatchedContext.Entry))
            {
                set[key] = MatchedLists.Restore(ctx.Schema, matched, MatchedContext.Entry, value as JsonArray, currentFields[key] as JsonArray, versionKeys);
            }
            else
            {
                set[key] = value?.DeepClone();
            }
        }
        if (op.Fields is { } fields)
        {
            var parts = versions.Select(v => type.Part(v.Locale == PartRow.Invariant)).ToList();
            foreach (var key in fields.Distinct(StringComparer.Ordinal))
            {
                if (parts.All(p => p.FindField(key) is null))
                {
                    var invariant = locale is null;
                    throw Fail.Usage(UsageReason.UnknownField,
                        type.FindField(key) is not null
                            ? $"'{key}' isn't in this version: it is of the {(invariant ? "invariant part" : $"'{locale}' variant")}, and '{key}' belongs to the {(invariant ? "variants" : "invariant part")}."
                            : $"'{type.Key}' has no field '{key}'.",
                        $"The version's fields are: {string.Join(", ", parts.SelectMany(p => p.Fields).Select(f => f.Key))}.",
                        [new ProblemError("/fields", "unknownField", key)]);
                }
                if (held.TryGetPropertyValue(key, out var value))
                {
                    RestoreField(key, value);
                }
            }
        }
        else
        {
            foreach (var (key, value) in held)
            {
                RestoreField(key, value);
            }
        }
        if (type.SingletonKey is { } singletonKey)
        {
            // The key names the singleton in its site and never changes.
            set.Remove(singletonKey);
        }

        var update = new UpdateEntry
        {
            Entry = op.Entry,
            Locale = locale,
            Set = set,
            BaseRevision = op.BaseRevision,
            Changeset = op.Changeset,
            Target = op.Target,
        };
        return await UpdateEntryHandler.ApplyAsync(update, ctx, ct, exactRevision: false, stored: held).ConfigureAwait(false);
    }
}
