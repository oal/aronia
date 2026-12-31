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
    Summary = "Take or renew the edit lease on an entry's variant (and its invariant part) in a layer (the shared draft, or a changeset's drafts), as an open form does every 30 seconds; it lapses 2 minutes after the last renewal. The same person's other tabs and sessions share it. When someone else holds it, the answer names them (held: false) instead of failing; takeOver: true takes it from them, which is recorded (draft.leaseTakenOver) and which their next renewal is told (takenOver: true).")]
[HttpEndpoint("POST", "entries/{entry}/leases")]
[OperationExample("Take or renew the lease on the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationExample("Take over a changeset draft's lease", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "takeOver": true }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadInput, UsageReason.BadRef)]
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

    /// <summary>Take the lease from whoever holds it now.</summary>
    public bool? TakeOver { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

[Operation("drafts.releaseLease", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Give up an edit lease the caller holds (a form closing). A lease someone else holds is left alone (released: false).")]
[HttpEndpoint("POST", "entries/{entry}/leases/release")]
[OperationExample("Release the lease on the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadRef)]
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

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

/// <summary>
/// What <c>drafts.lease</c> answered: whether the caller holds the lease now (<see cref="Held"/>), the live lease
/// (<see cref="Lease"/>: the caller's, or the holder's when someone else has it), whether the caller held it and was
/// taken over (<see cref="TakenOver"/>), and when to renew (<see cref="RenewAfter"/>, seconds).
/// </summary>
public sealed record LeaseResult(Guid Entry, string? Locale, Guid? Changeset, bool Held, EntryLease Lease, bool TakenOver, int RenewAfter);

/// <summary>What <c>drafts.releaseLease</c> did.</summary>
public sealed record LeaseReleased(Guid Entry, string? Locale, Guid? Changeset, bool Released);

/// <summary>
/// A live edit lease as reads show it (<c>entries.get</c>'s <c>sys.leases</c>, <c>entries.find</c>'s rows, <c>sites.tree</c>'s
/// pages): the variant (null for a type without variants), the layer (null for the shared draft, else the changeset's
/// id), the holder and their display name, since when they hold it and when it lapses unless renewed.
/// </summary>
public sealed record EntryLease(string? Locale, Guid? Layer, ActorRef Actor, string? Name, DateTimeOffset Since, DateTimeOffset ExpiresAt);

internal sealed class TakeLeaseHandler : IOperationHandler<TakeLease, LeaseResult>
{
    public async ValueTask<LeaseResult> Handle(TakeLease op, OperationContext ctx, CancellationToken ct)
    {
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: true, ct).ConfigureAwait(false);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct).ConfigureAwait(false);
        // A lease holds back others' writes (blocking, with Aronia:Leases:Blocking) and a takeover moves it: only someone
        // who may write the part where the layer has it takes one (M21-B's verification).
        await EntryLimits.RequireAsync(ctx, entryId, layer, [EntryLimits.LocaleOf(locale)], ct).ConfigureAwait(false);
        var options = ctx.Leases;
        var actor = ctx.Actor;
        var mine = EditLeases.HolderOf(actor);
        var fresh = new LeaseRow(entryId, locale, layer, actor.ToRef(), actor.Agent, actor.SessionId, null, ctx.Now, ctx.Now, ctx.Now + options.Lifetime);
        var row = await ctx.Content.LockLeaseAsync(entryId, locale, layer, ct).ConfigureAwait(false);
        if (row is null)
        {
            if (await ctx.Content.InsertLeaseAsync(fresh, ct).ConfigureAwait(false))
            {
                return await ResultAsync(ctx, fresh, held: true, takenOver: false, ct).ConfigureAwait(false);
            }
            // Another take inserted it meanwhile: decide against its row.
            row = await ctx.Content.LockLeaseAsync(entryId, locale, layer, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The lease row vanished.");
        }
        var live = row.ExpiresAt > ctx.Now;
        if (!live || EditLeases.HolderOf(row) == mine)
        {
            // Renewing keeps when it was acquired (and a takeover's note); a lapsed lease is taken fresh.
            var renewed = live ? fresh with { AcquiredAt = row.AcquiredAt, TakenOverFrom = row.TakenOverFrom } : fresh;
            await ctx.Content.UpdateLeaseAsync(renewed, ct).ConfigureAwait(false);
            return await ResultAsync(ctx, renewed, held: true, takenOver: false, ct).ConfigureAwait(false);
        }
        if (op.TakeOver == true)
        {
            // The holder taken over from, as a holder (its agent flag with it): their next renewal is told, nobody else.
            var taken = fresh with { TakenOverFrom = new LeaseHolder(row.Actor, row.Agent) };
            await ctx.Content.UpdateLeaseAsync(taken, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.DraftLeaseTakenOver, entryId, layer,
                new LeaseTakenOverPayload(locale.Length == 0 ? null : locale, row.Actor, row.AcquiredAt), AroniaJson.Context.LeaseTakenOverPayload);
            return await ResultAsync(ctx, taken, held: true, takenOver: false, ct).ConfigureAwait(false);
        }
        // Someone else holds it: the answer names them; the holder they took it from (and only that holder) is told so.
        var takenFromMe = row.TakenOverFrom is { } from && EditLeases.HolderOf(from.Actor, from.Agent) == mine;
        return await ResultAsync(ctx, row, held: false, takenFromMe, ct).ConfigureAwait(false);
    }

    private static async ValueTask<LeaseResult> ResultAsync(OperationContext ctx, LeaseRow row, bool held, bool takenOver, CancellationToken ct)
    {
        var names = await ActorNames.LoadAsync(ctx, [row.Actor.Id], ct).ConfigureAwait(false);
        return new LeaseResult(row.EntryId, row.Locale.Length == 0 ? null : row.Locale, row.ChangesetId, held, EditLeases.View(row, names), takenOver,
            (int)Math.Ceiling(ctx.Leases.RenewInterval.TotalSeconds));
    }
}

internal sealed class ReleaseLeaseHandler : IOperationHandler<ReleaseLease, LeaseReleased>
{
    public async ValueTask<LeaseReleased> Handle(ReleaseLease op, OperationContext ctx, CancellationToken ct)
    {
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: false, ct).ConfigureAwait(false);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct, writable: false).ConfigureAwait(false);
        var row = await ctx.Content.LockLeaseAsync(entryId, locale, layer, ct).ConfigureAwait(false);
        // A lapsed lease isn't held any more: the caller's row goes, but nothing was released.
        var mine = row is not null && EditLeases.HolderOf(row) == EditLeases.HolderOf(ctx.Actor);
        var released = mine && row!.ExpiresAt > ctx.Now;
        if (mine)
        {
            await ctx.Content.DeleteLeaseAsync(entryId, locale, layer, ct).ConfigureAwait(false);
        }
        return new LeaseReleased(entryId, locale.Length == 0 ? null : locale, layer, released);
    }
}

/// <summary>
/// Edit leases (docs/spec/13-admin.md#edit-leases): who holds what, the views reads show, and the check every write to
/// a part runs. The check is called from the core's draft-writing helpers, never from handlers: a draft save
/// (<see cref="EntryWrites.SaveDraftAsync"/>, every field write), a discard (<see cref="DraftDiscards"/>) and a fork
/// into a changeset (<see cref="Forking.WriteForkAsync"/>). A write to a variant meets the leases on that variant; a
/// write to the invariant part meets every lease on the entry in the layer (each covers it). Another holder's lease
/// gives the operation a <c>leasedBy</c> warning, or, with <see cref="LeaseOptions.Blocking"/>, refuses it with
/// <c>draftLeased</c>.
/// </summary>
internal static class EditLeases
{
    /// <summary>
    /// Who holds a lease: the actor (kind and id), and the client only for an agent. The same person's tabs and sessions
    /// (a browser, the CLI) share one; an agent acting for the person (an MCP host) is a holder of its own, so the
    /// person's open form warns it.
    /// </summary>
    public static string HolderOf(Actor actor) => HolderOf(actor.ToRef(), actor.Agent);

    public static string HolderOf(LeaseRow row) => HolderOf(row.Actor, row.Agent);

    public static string HolderOf(ActorRef actor, bool agent) => $"{actor.Kind}:{actor.Id}|{(agent ? actor.Client : null)}";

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
        new(row.Locale.Length == 0 ? null : row.Locale, row.ChangesetId, row.Actor, names.NameOf(row.Actor.Kind, row.Actor.Id), row.AcquiredAt, row.ExpiresAt);

    /// <summary>The entry and the stored locale of the part a lease names (<c>""</c> for a type without variants); the layer is checked.</summary>
    public static async ValueTask<(Guid Entry, string Locale)> ResolvePartAsync(OperationContext ctx, EntryRef reference, string? locale, Guid? changeset, CancellationToken ct,
        bool writable = true)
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
    /// The check a write to a part in a layer runs: each live lease on it held by someone else becomes a
    /// <c>leasedBy</c> warning on the operation's result, or, with blocking leases, refuses the write. Reads the leases
    /// once per operation when none is live anywhere, and once per entry and layer otherwise; an entry this operation
    /// created has none.
    /// </summary>
    public static async ValueTask CheckWriteAsync(OperationContext ctx, Guid entryId, string partLocale, Guid? layer, CancellationToken ct)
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
        var others = leases.Where(l => l.ChangesetId == layer && (partLocale.Length == 0 || l.Locale == partLocale) && !Own(ctx.Actor, l)).ToList();
        if (others.Count == 0)
        {
            return;
        }
        var names = await ActorNames.LoadAsync(ctx, others.Select(l => l.Actor.Id), ct).ConfigureAwait(false);
        foreach (var lease in others)
        {
            var who = names.NameOf(lease.Actor.Kind, lease.Actor.Id) ?? lease.Actor.Id;
            var where = (lease.Locale.Length == 0 ? "" : $" ('{lease.Locale}')") + (layer is null ? "" : " in this changeset");
            var until = lease.ExpiresAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (ctx.Leases.Blocking)
            {
                throw Fail.Refused(RefusedReason.DraftLeased,
                    $"{who} is editing this entry{where} (an edit lease until {until} UTC), and edit leases are blocking here: only they can write to it.",
                    "Wait until they close it (a lease lapses two minutes after its last renewal), or take it over with drafts.lease and takeOver: true.");
            }
            ctx.Warn(new WriteWarning("leasedBy", null,
                $"{who} is editing this entry{where} (an edit lease until {until} UTC): {(ctx.DryRun ? "the change would be written all the same, and they would see it when their form reads the draft again" : "the change was written; they see it when their form reads the draft again")}."));
        }
    }

    /// <summary>
    /// What publishing notes when its carry writes another language's shared draft someone else holds an edit lease on:
    /// the ordinary <c>leasedBy</c> warning naming that language, never a refusal, even with blocking leases. The
    /// lease holder sees the publish as a new base and gets the ordinary field conflict if they save an older one.
    /// </summary>
    public static async ValueTask WarnCarryAsync(OperationContext ctx, Guid entryId, string partLocale, CancellationToken ct)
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
        var others = leases.Where(l => l.ChangesetId is null && (partLocale.Length == 0 || l.Locale == partLocale) && !Own(ctx.Actor, l)).ToList();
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
