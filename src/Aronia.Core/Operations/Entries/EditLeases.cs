using System.Globalization;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary><c>Aronia:Leases</c>: how edit leases behave (docs/spec/13-admin.md#edit-leases).</summary>
public sealed class LeaseOptions
{
    /// <summary>How often a form renews its lease (default 30 seconds); <c>drafts.lease</c> tells the caller as <c>renewAfter</c>.</summary>
    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a lease lasts after its last renewal (default 2 minutes).</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a write to a part someone else holds is refused (<c>refused</c>/<c>draftLeased</c>) instead of warned
    /// (<c>leasedBy</c>). Default false: leases are advisory.
    /// </summary>
    public bool Blocking { get; set; }
}

[Operation("drafts.lease", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Take or renew the edit lease on an entry's variant (and its invariant part), or on one of its fields, in a layer (the shared draft, or a changeset's drafts), as an open form does every 30 seconds; it lapses 2 minutes after the last renewal. The same person's other tabs and sessions share it. Field names the top-level field claimed; without it the lease covers the whole part. When someone else holds a conflicting lease, the answer names them (held: false) instead of failing; takeOver: true takes it from them, which is recorded (draft.leaseTakenOver) and which their next renewal is told (takenOver: true).")]
[HttpEndpoint("POST", "entries/{entry}/leases")]
[OperationExample("Take or renew the lease on the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationExample("Claim one field of a changeset draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "field": "title" }""")]
[OperationExample("Take over a changeset draft's lease", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "takeOver": true }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadInput, UsageReason.BadRef, UsageReason.UnknownField, RefusedReason.MissingPermission)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TakeLease : IOperation<LeaseResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The variant the form edits; the site's default locale when left out. Ignored for a type without variants (its only part is the invariant one).</summary>
    public string? Locale { get; init; }

    /// <summary>
    /// The changeset whose drafts the form edits. Without it (and without <c>target</c>), the layer the caller's writes go
    /// to: the shared draft for a person, an agent's per-client changeset for an agent.
    /// </summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> leases the shared draft even for an agent client.</summary>
    public string? Target { get; init; }

    /// <summary>The top-level field claimed; left out (or empty) for the whole part. A claim on a field shared by every language is kept on the invariant part.</summary>
    public string? Field { get; init; }

    /// <summary>Take the conflicting lease or leases from whoever holds them now.</summary>
    public bool? TakeOver { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[Operation("drafts.releaseLease", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Give up an edit lease (or a field claim) the caller holds (a form closing or leaving a field). A lease someone else holds is left alone (released: false).")]
[HttpEndpoint("POST", "entries/{entry}/leases/release")]
[OperationExample("Release the lease on the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationExample("Release a field claim", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "field": "title" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadRef, UsageReason.UnknownField)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReleaseLease : IOperation<LeaseReleased>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The variant; the site's default locale when left out (ignored for a type without variants).</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose drafts; without it (and without <c>target</c>), the layer the caller's writes go to, as for drafts.lease.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c>: the shared draft's lease, even for an agent client.</summary>
    public string? Target { get; init; }

    /// <summary>The top-level field whose claim is released; left out (or empty) for the whole part.</summary>
    public string? Field { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

/// <summary>
/// What <c>drafts.lease</c> answered: the field (null for the whole part), whether the caller holds the lease now
/// (<see cref="Held"/>), the live lease (<see cref="Lease"/>: the caller's, or the first conflicting holder's),
/// every conflicting lease when someone else holds one (<see cref="Others"/>), whether the caller held it and was taken
/// over (<see cref="TakenOver"/>), and when to renew (<see cref="RenewAfter"/>, seconds).
/// </summary>
public sealed record LeaseResult(Guid Entry, string? Locale, Guid? Changeset, string? Field, bool Held, EntryLease Lease,
    IReadOnlyList<EntryLease> Others, bool TakenOver, int RenewAfter);

/// <summary>What <c>drafts.releaseLease</c> did.</summary>
public sealed record LeaseReleased(Guid Entry, string? Locale, Guid? Changeset, string? Field, bool Released);

/// <summary>
/// A live edit lease as reads show it (<c>entries.get</c>'s <c>sys.leases</c>, <c>entries.find</c>'s rows, <c>sites.tree</c>'s
/// pages): the variant (null for a type without variants), the layer (null for the shared draft, else the changeset's
/// id), the field (null for a whole-part lease), the holder and their display name, since when they hold it and when it
/// lapses unless renewed.
/// </summary>
public sealed record EntryLease(string? Locale, Guid? Layer, string? Field, ActorRef Actor, string? Name, DateTimeOffset Since, DateTimeOffset ExpiresAt);

internal sealed class TakeLeaseHandler : IOperationHandler<TakeLease, LeaseResult>
{
    public async ValueTask<LeaseResult> Handle(TakeLease op, OperationContext ctx, CancellationToken ct)
    {
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: true, ct).ConfigureAwait(false);
        var field = EditLeases.FieldOf(op.Field);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct, field: field).ConfigureAwait(false);
        // A lease holds back others' writes (blocking, with Aronia:Leases:Blocking) and a takeover moves it: only someone
        // who may write the part where the layer has it takes one (M21-B's verification).
        await EntryLimits.RequireAsync(ctx, entryId, layer, [EntryLimits.LocaleOf(locale)], ct).ConfigureAwait(false);
        var options = ctx.Leases;
        var actor = ctx.Actor;
        var mine = EditLeases.HolderOf(actor);
        var fresh = new LeaseRow(entryId, locale, layer, field, actor.ToRef(), actor.Agent, actor.SessionId, null, ctx.Now, ctx.Now, ctx.Now + options.Lifetime);
        var rows = await ctx.Content.LockLeasesAsync(entryId, layer, ct).ConfigureAwait(false);
        foreach (var stale in rows.Where(r => r.ExpiresAt <= ctx.Now))
        {
            await ctx.Content.DeleteLeaseAsync(stale.EntryId, stale.Locale, stale.ChangesetId, stale.Field, ct).ConfigureAwait(false);
        }
        var live = rows.Where(r => r.ExpiresAt > ctx.Now).ToList();
        var own = live.FirstOrDefault(r => r.Locale == locale && r.Field == field && EditLeases.HolderOf(r) == mine);
        if (own is not null)
        {
            // Renewing keeps when it was acquired (and a takeover's note); a lapsed lease is taken fresh.
            var renewed = fresh with { AcquiredAt = own.AcquiredAt, TakenOverFrom = own.TakenOverFrom };
            await ctx.Content.UpdateLeaseAsync(renewed, ct).ConfigureAwait(false);
            return await ResultAsync(ctx, renewed, held: true, takenOver: false, [], ct).ConfigureAwait(false);
        }
        // Leases the caller holds that the new one covers (a whole-part lease narrowed to a field, or the other way)
        // are replaced: the new lease inherits whoever they were taken over from.
        var ownCovered = live.Where(r => EditLeases.HolderOf(r) == mine && EditLeases.Overlaps(r, fresh)).ToList();
        var inherited = ownCovered.SelectMany(r => r.TakenOverFrom ?? []).ToList();
        var others = live.Where(r => EditLeases.Conflicts(r, fresh)).ToList();
        if (others.Count == 0)
        {
            foreach (var row in ownCovered)
            {
                await ctx.Content.DeleteLeaseAsync(row.EntryId, row.Locale, row.ChangesetId, row.Field, ct).ConfigureAwait(false);
            }
            var inserted = fresh with { TakenOverFrom = inherited.Count == 0 ? null : inherited };
            if (await ctx.Content.InsertLeaseAsync(inserted, ct).ConfigureAwait(false))
            {
                await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
                return await ResultAsync(ctx, inserted, held: true, takenOver: false, [], ct).ConfigureAwait(false);
            }
            // Another take inserted it meanwhile (cannot happen while the advisory lock holds, kept as a guard): decide against the rows now.
            rows = await ctx.Content.LockLeasesAsync(entryId, layer, ct).ConfigureAwait(false);
            live = rows.Where(r => r.ExpiresAt > ctx.Now).ToList();
            own = live.FirstOrDefault(r => r.Locale == locale && r.Field == field && EditLeases.HolderOf(r) == mine);
            if (own is not null)
            {
                var renewed = fresh with { AcquiredAt = own.AcquiredAt, TakenOverFrom = own.TakenOverFrom };
                await ctx.Content.UpdateLeaseAsync(renewed, ct).ConfigureAwait(false);
                return await ResultAsync(ctx, renewed, held: true, takenOver: false, [], ct).ConfigureAwait(false);
            }
            others = live.Where(r => EditLeases.Conflicts(r, fresh)).ToList();
            if (others.Count == 0)
            {
                throw new InvalidOperationException("Another take inserted a conflicting lease.");
            }
        }
        if (op.TakeOver == true)
        {
            // The holders taken over from, as holders (their agent flag with it): their next renewal is told, nobody else's.
            var takenFromRows = others.GroupBy(r => EditLeases.HolderOf(r)).Select(g => g.OrderBy(r => r.AcquiredAt).First()).ToList();
            foreach (var row in others.Concat(ownCovered))
            {
                await ctx.Content.DeleteLeaseAsync(row.EntryId, row.Locale, row.ChangesetId, row.Field, ct).ConfigureAwait(false);
            }
            var takenFrom = others.Select(r => new LeaseHolder(r.Actor, r.Agent, r.Locale, r.Field)).Distinct().ToList();
            var takenOver = takenFrom.Concat(inherited).Distinct().ToList();
            var taken = fresh with { TakenOverFrom = takenOver.Count == 0 ? null : takenOver };
            await ctx.Content.InsertLeaseAsync(taken, ct).ConfigureAwait(false);
            await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
            foreach (var row in takenFromRows)
            {
                ctx.Emit(EventTypes.DraftLeaseTakenOver, entryId, layer,
                    new LeaseTakenOverPayload(fresh.Locale.Length == 0 ? null : fresh.Locale, fresh.Field.Length == 0 ? null : fresh.Field, row.Actor, row.AcquiredAt),
                    AroniaJson.Context.LeaseTakenOverPayload);
            }
            return await ResultAsync(ctx, taken, held: true, takenOver: false, [], ct).ConfigureAwait(false);
        }
        // Someone else holds a conflicting lease: the answer names them; the holder they took it from (and only that holder,
        // when what they lost overlaps what they ask for now) is told so.
        var takenFromMe = others.Any(row => row.TakenOverFrom?.Any(from =>
            EditLeases.HolderOf(from.Actor, from.Agent) == mine
            && EditLeases.Overlaps(row with { Actor = from.Actor, Agent = from.Agent, Locale = from.Locale, Field = from.Field }, fresh)) == true);
        return await ResultAsync(ctx, others[0], held: false, takenFromMe, others, ct).ConfigureAwait(false);
    }

    private static async ValueTask<LeaseResult> ResultAsync(OperationContext ctx, LeaseRow row, bool held, bool takenOver,
        IReadOnlyList<LeaseRow> others, CancellationToken ct)
    {
        var names = await ActorNames.LoadAsync(ctx, [.. others.Select(r => r.Actor.Id).Prepend(row.Actor.Id).Distinct()], ct).ConfigureAwait(false);
        return new LeaseResult(row.EntryId, row.Locale.Length == 0 ? null : row.Locale, row.ChangesetId, row.Field.Length == 0 ? null : row.Field,
            held, EditLeases.View(row, names), [.. others.Select(r => EditLeases.View(r, names))], takenOver,
            (int)Math.Ceiling(ctx.Leases.RenewInterval.TotalSeconds));
    }
}

internal sealed class ReleaseLeaseHandler : IOperationHandler<ReleaseLease, LeaseReleased>
{
    public async ValueTask<LeaseReleased> Handle(ReleaseLease op, OperationContext ctx, CancellationToken ct)
    {
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: false, ct).ConfigureAwait(false);
        var field = EditLeases.FieldOf(op.Field);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct, writable: false, field: field).ConfigureAwait(false);
        var rows = await ctx.Content.LockLeasesAsync(entryId, layer, ct).ConfigureAwait(false);
        var row = rows.FirstOrDefault(r => r.Locale == locale && r.Field == field);
        // A lapsed lease isn't held any more: the caller's row goes, but nothing was released.
        var mine = row is not null && EditLeases.HolderOf(row) == EditLeases.HolderOf(ctx.Actor);
        var released = mine && row!.ExpiresAt > ctx.Now;
        if (mine)
        {
            await ctx.Content.DeleteLeaseAsync(entryId, locale, layer, field, ct).ConfigureAwait(false);
            if (released)
            {
                await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
            }
        }
        return new LeaseReleased(entryId, locale.Length == 0 ? null : locale, layer, field.Length == 0 ? null : field, released);
    }
}

/// <summary>
/// Edit leases and field claims (docs/spec/13-admin.md#field-claims): who holds what, the views reads show, and the
/// check every write to a part runs. A lease with a <see cref="LeaseRow.Field"/> covers one top-level field; a lease
/// with an empty one covers the whole part. The check is called from the core's draft-writing helpers, never from
/// handlers: a draft save (<see cref="EntryWrites.SaveDraftAsync"/>, every field write), a discard
/// (<see cref="DraftDiscards"/>) and a fork into a changeset (<see cref="Forking.WriteForkAsync"/>). A write to a
/// variant meets the leases on that variant and its invariant part; a write to the invariant part meets every lease on
/// the entry in the layer (each covers it). A claim meets a write only when the write changes its field, or when the
/// operation writes the whole part (<see cref="OperationContext.WholePartWrites"/>). Another holder's lease gives the
/// operation a <c>leasedBy</c> warning, or, with <see cref="LeaseOptions.Blocking"/>, refuses it with
/// <c>draftLeased</c>.
/// </summary>
internal static class EditLeases
{
    /// <summary>The stored field of a lease: empty for the whole part.</summary>
    public static string FieldOf(string? field) => string.IsNullOrEmpty(field) ? "" : field;

    /// <summary>
    /// Who holds a lease: the actor (kind and id), and the client only for an agent. The same person's tabs and sessions
    /// (a browser, the CLI) share one; an agent acting for the person (an MCP host) is a holder of its own, so the
    /// person's open form warns it.
    /// </summary>
    public static string HolderOf(Actor actor) => HolderOf(actor.ToRef(), actor.Agent);

    public static string HolderOf(LeaseRow row) => HolderOf(row.Actor, row.Agent);

    public static string HolderOf(ActorRef actor, bool agent) => $"{actor.Kind}:{actor.Id}|{(agent ? actor.Client : null)}";

    /// <summary>
    /// Whether two leases on the same entry and layer held by different people exclude each other: a whole-part lease
    /// covers its locale and the invariant part (every locale for the invariant part); claims conflict only on the same
    /// locale and field; a holder never conflicts with itself.
    /// </summary>
    public static bool Conflicts(LeaseRow a, LeaseRow b) => HolderOf(a) != HolderOf(b) && Overlaps(a, b);

    /// <summary>Whether two leases cover something in common, whoever holds them (used to narrow one's own lease).</summary>
    public static bool Overlaps(LeaseRow a, LeaseRow b)
    {
        if (a.EntryId != b.EntryId || a.ChangesetId != b.ChangesetId)
        {
            return false;
        }
        var aWhole = a.Field.Length == 0;
        var bWhole = b.Field.Length == 0;
        if (aWhole && bWhole)
        {
            return a.Locale == b.Locale || a.Locale.Length == 0 || b.Locale.Length == 0;
        }
        if (aWhole)
        {
            return a.Locale == b.Locale || b.Locale.Length == 0;
        }
        if (bWhole)
        {
            return b.Locale == a.Locale || a.Locale.Length == 0;
        }
        return a.Locale == b.Locale && a.Field == b.Field;
    }

    /// <summary>
    /// Whether a lease meets a write to a part: a whole-part lease as leases always have; a claim only when the write
    /// changes its field, or when <paramref name="fields"/> is null (the whole part is written).
    /// </summary>
    public static bool ConflictsWithWrite(LeaseRow lease, string partLocale, IReadOnlyCollection<string>? fields)
    {
        if (lease.Field.Length == 0)
        {
            return partLocale.Length == 0 || lease.Locale == partLocale;
        }
        if (fields is not null && !fields.Contains(lease.Field))
        {
            return false;
        }
        if (partLocale.Length == 0)
        {
            return lease.Locale.Length == 0;
        }
        return lease.Locale == partLocale || lease.Locale.Length == 0;
    }

    /// <summary>
    /// The layer a lease is on: the named changeset, the shared draft with <c>target: "shared"</c>, and otherwise the layer
    /// the caller's writes go to (<see cref="WriteTargets.ResolveAsync"/>'s rule): the shared draft for a person, the
    /// per-client changeset for an agent. Taking one makes the agent's changeset as its first write would; releasing
    /// one never does (without a changeset there is nothing of the agent's to release, and the shared draft is named). An
    /// actor confined to a changeset leases there only, as it writes there only.
    /// </summary>
    public static async ValueTask<Guid?> LayerAsync(OperationContext ctx, Guid? changeset, string? target, bool take, CancellationToken ct)
    {
        WriteTargets.Check(changeset, target);
        ChangesetRules.EnsureWithin(ctx.Actor, changeset);
        if (changeset is not null || target == "shared" || !ctx.ChangesetPolicy.WritesToClientChangeset(ctx.Actor))
        {
            return changeset;
        }
        if (take)
        {
            return (await WriteTargets.ResolveAsync(ctx, null, target, ct, writes: false).ConfigureAwait(false)).Layer;
        }
        var existing = await ctx.Content.GetAgentChangesetAsync(ChangesetRules.AgentKey(ctx.Actor), ct).ConfigureAwait(false);
        return existing?.Id;
    }

    public static EntryLease View(LeaseRow row, ActorNames names) =>
        new(row.Locale.Length == 0 ? null : row.Locale, row.ChangesetId, row.Field.Length == 0 ? null : row.Field, row.Actor,
            names.NameOf(row.Actor.Kind, row.Actor.Id), row.AcquiredAt, row.ExpiresAt);

    /// <summary>
    /// The entry and the stored locale of the part a lease names (<c>""</c> for a type without variants); the layer and
    /// the field are checked. A claim on a field shared by every language is on the invariant part.
    /// </summary>
    public static async ValueTask<(Guid Entry, string Locale)> ResolvePartAsync(OperationContext ctx, EntryRef reference, string? locale, Guid? changeset, CancellationToken ct,
        bool writable = true, string? field = null)
    {
        if (reference.Version is not null)
        {
            throw Fail.Usage(UsageReason.BadRef, "A lease is on the entry's plain id, not a version.", "Use the entry's id.");
        }
        if (changeset is { } id)
        {
            var row = await ChangesetRules.GetAsync(ctx, id, ct).ConfigureAwait(false);
            if (writable)
            {
                ChangesetRules.EnsureWritable(row);
            }
        }
        var loaded = await EntryLoader.LoadAsync(ctx, reference, lockEntry: false, ct, layer: changeset).ConfigureAwait(false);
        var resolved = loaded.Type.HasVariants ? EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale ?? reference.Locale) : null;
        if (field is { Length: > 0 })
        {
            var schema = loaded.Type.FindField(field) ?? throw Fail.Usage(UsageReason.UnknownField,
                $"'{loaded.Type.Key}' has no field '{field}'.",
                $"The fields are: {string.Join(", ", loaded.Type.Fields.Select(f => f.Key))}.",
                [new ProblemError("/field", "unknownField", "Not a field of this type")]);
            if (writable && schema.MissingPermission(ctx.Actor) is { } permission)
            {
                throw Fail.Refused(RefusedReason.MissingPermission,
                    $"Claiming '{field}' needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have.",
                    "Leave the field out, or ask for a role that has the permission.");
            }
            // A localized field belongs to the variant; a field every language shares belongs to the invariant part.
            return (loaded.Entry.Id, schema.Localized ? resolved ?? throw Fail.Usage(UsageReason.BadInput, $"'{field}' is localized but this entry has no variant to claim it in.") : PartRow.Invariant);
        }
        return (loaded.Entry.Id, resolved ?? PartRow.Invariant);
    }

    /// <summary>The live leases on these entries, as reads show them, in one read (and one for the holders' names).</summary>
    public static async ValueTask<ILookup<Guid, EntryLease>> LoadAsync(OperationContext ctx, IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        var rows = await ctx.Content.GetLeasesAsync(entryIds, ctx.Now, ct).ConfigureAwait(false);
        // A lease in a changeset the reader doesn't see is left out with the changeset.
        var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. rows.Select(r => r.ChangesetId).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        if (unseen.Count > 0)
        {
            rows = [.. rows.Where(r => r.ChangesetId is not { } id || !unseen.Contains(id))];
        }
        if (rows.Count == 0)
        {
            return Array.Empty<EntryLease>().ToLookup(_ => Guid.Empty);
        }
        var names = await ActorNames.LoadAsync(ctx, rows.Select(r => r.Actor.Id), ct).ConfigureAwait(false);
        return rows.ToLookup(r => r.EntryId, r => View(r, names));
    }

    /// <summary>
    /// Whether a lease is the writer's own, so it neither warns nor refuses the write: the same holder; and for the admin
    /// assistant (<see cref="Actor.AssistantClient"/>, docs/spec/08-agents.md#where-its-writes-go), any lease of the same
    /// user, through any client (their open form): it is the person's own work. Another agent
    /// acting for the person stays a holder of its own.
    /// </summary>
    public static bool Own(Actor writer, LeaseRow lease) =>
        HolderOf(lease) == HolderOf(writer) || (writer.IsAssistant && lease.Actor.Kind == writer.Kind && lease.Actor.Id == writer.Id);

    /// <summary>
    /// The check a write to a part in a layer runs: each live lease it meets held by someone else becomes a
    /// <c>leasedBy</c> warning on the operation's result, or, with blocking leases, refuses the write. Reads the leases
    /// once per operation when none is live anywhere, and once per entry and layer otherwise; an entry this operation
    /// created has none. <paramref name="fields"/> are the fields the write changes; null when it writes the whole
    /// part, and <see cref="OperationContext.WholePartWrites"/> makes that true for structural operations.
    /// </summary>
    public static async ValueTask CheckWriteAsync(OperationContext ctx, Guid entryId, string partLocale, Guid? layer, CancellationToken ct,
        IReadOnlyCollection<string>? fields = null)
    {
        if (ctx.CreatedEntries.Contains(entryId) || ctx.Actor.IsAronia || ctx.LeasesExempt)
        {
            return;
        }
        if (ctx.WholePartWrites.Contains(entryId))
        {
            fields = null;
        }
        var cache = ctx.LeaseCache;
        cache.AnyLive ??= await ctx.Content.AnyLeaseAsync(ctx.Now, ct).ConfigureAwait(false);
        if (cache.AnyLive != true)
        {
            return;
        }
        if (!cache.ByEntry.TryGetValue(entryId, out var leases))
        {
            leases = await ctx.Content.GetLeasesAsync([entryId], ctx.Now, ct).ConfigureAwait(false);
            cache.ByEntry[entryId] = leases;
        }
        var others = leases.Where(l => l.ChangesetId == layer && !Own(ctx.Actor, l) && ConflictsWithWrite(l, partLocale, fields)).ToList();
        if (others.Count == 0)
        {
            return;
        }
        var names = await ActorNames.LoadAsync(ctx, others.Select(l => l.Actor.Id), ct).ConfigureAwait(false);
        foreach (var lease in others)
        {
            var who = names.NameOf(lease.Actor.Kind, lease.Actor.Id) ?? lease.Actor.Id;
            var what = lease.Field.Length == 0 ? "this entry" : $"the field '{lease.Field}' of this entry";
            var where = (lease.Locale.Length == 0 ? "" : $" ('{lease.Locale}')") + (layer is null ? "" : " in this changeset");
            var until = lease.ExpiresAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (ctx.Leases.Blocking)
            {
                throw Fail.Refused(RefusedReason.DraftLeased,
                    $"{who} is editing {what}{where} (an edit lease until {until} UTC), and edit leases are blocking here: only they can write to it.",
                    "Wait until they close it (a lease lapses two minutes after its last renewal), or take it over with drafts.lease and takeOver: true.");
            }
            ctx.Warn(new WriteWarning("leasedBy", null,
                $"{who} is editing {what}{where} (an edit lease until {until} UTC): {(ctx.DryRun ? "the change would be written all the same, and they would see it when their form reads the draft again" : "the change was written; they see it when their form reads the draft again")}."));
        }
    }

    /// <summary>
    /// What publishing notes when its carry writes another language's shared draft someone else holds an edit lease on:
    /// the ordinary <c>leasedBy</c> warning naming that language, never a refusal, even with blocking leases. The
    /// lease holder sees the publish as a new base and gets the ordinary field conflict if they save an older one.
    /// </summary>
    public static async ValueTask WarnCarryAsync(OperationContext ctx, Guid entryId, string partLocale, IReadOnlyCollection<string>? fields, CancellationToken ct)
    {
        if (ctx.CreatedEntries.Contains(entryId) || ctx.Actor.IsAronia || ctx.LeasesExempt)
        {
            return;
        }
        var cache = ctx.LeaseCache;
        cache.AnyLive ??= await ctx.Content.AnyLeaseAsync(ctx.Now, ct).ConfigureAwait(false);
        if (cache.AnyLive != true)
        {
            return;
        }
        if (!cache.ByEntry.TryGetValue(entryId, out var leases))
        {
            leases = await ctx.Content.GetLeasesAsync([entryId], ctx.Now, ct).ConfigureAwait(false);
            cache.ByEntry[entryId] = leases;
        }
        var others = leases.Where(l => l.ChangesetId is null && (partLocale.Length == 0 || l.Locale == partLocale) && !Own(ctx.Actor, l)
            && (fields is null || ConflictsWithWrite(l, partLocale, fields))).ToList();
        if (others.Count == 0)
        {
            return;
        }
        var names = await ActorNames.LoadAsync(ctx, others.Select(l => l.Actor.Id), ct).ConfigureAwait(false);
        foreach (var lease in others)
        {
            var who = names.NameOf(lease.Actor.Kind, lease.Actor.Id) ?? lease.Actor.Id;
            var where = lease.Locale.Length == 0 ? "" : $" ('{lease.Locale}')";
            var until = lease.ExpiresAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            ctx.Warn(new WriteWarning("leasedBy", null,
                $"{who} is editing this entry{where} (an edit lease until {until} UTC): the publish wrote the carried change; they see it when their form reads the draft again."));
        }
    }
}

/// <summary>What <see cref="EditLeases.CheckWriteAsync"/> read in one operation.</summary>
internal sealed class LeaseCache
{
    /// <summary>Whether any lease was live when first asked (null: not asked yet).</summary>
    public bool? AnyLive { get; set; }

    public Dictionary<Guid, IReadOnlyList<LeaseRow>> ByEntry { get; } = [];
}

/// <summary>
/// A result carrying write warnings (<c>warnings</c>): the executor adds those the core noted while the operation ran
/// (<see cref="OperationContext.Warn"/>, <c>leasedBy</c>), whichever handler wrote, so every surface shows them.
/// </summary>
public interface IWarningResult
{
    IReadOnlyList<WriteWarning> Warnings { get; }

    /// <summary>The same result with these warnings instead.</summary>
    object WithWarnings(IReadOnlyList<WriteWarning> warnings);
}

internal static class WarningResults
{
    /// <summary>The result with the operation's noted warnings added (after its own, without repeats).</summary>
    public static object? Attach(object? result, IReadOnlyList<WriteWarning> noted) =>
        noted.Count == 0 || result is not IWarningResult warned ? result : warned.WithWarnings([.. warned.Warnings, .. noted.Where(n => !warned.Warnings.Contains(n))]);
}
