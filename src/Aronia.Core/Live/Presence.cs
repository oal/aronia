using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Live;

/// <summary>
/// Someone at an entry, as presence reads show them: a person with the entry open in an editing form, or an agent
/// that wrote to it recently. <see cref="Locale"/> is the variant (null for a type without variants) and
/// <see cref="Changeset"/> is the layer (null for the shared draft). No content is carried.
/// </summary>
public sealed record EntryPresence(Guid Entry, string? Locale, Guid? Changeset, ActorRef Actor, bool Agent, string? Name, DateTimeOffset Since, DateTimeOffset ExpiresAt);

/// <summary>Who is present, at most 500, and whether there are more.</summary>
public sealed record PresenceList(IReadOnlyList<EntryPresence> Items, bool More);

[Operation("presence.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Who has an entry open in an editing form, and which agents wrote to it in the last minute, across the sites and changesets the caller may see. Expired presence is left out.")]
[HttpEndpoint("GET", "presence")]
[OperationExample("Who is at an entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Who is in a changeset", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(RefusedReason.LiveOff)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListPresence : IOperation<PresenceList>
{
    /// <summary>Only this entry's presence; all entries when left out.</summary>
    public Guid? Entry { get; init; }

    /// <summary>Only this changeset's presence; left out, every layer.</summary>
    public Guid? Changeset { get; init; }
}

[Operation("presence.report", Effect = Effect.Write, Scope = Scopes.ContentWrite, NoAgents = true,
    Summary = "Say that the caller has an entry open in an editing form, in a layer (the shared draft, or a changeset's drafts). The form reports every 15 seconds and the row lapses 45 seconds after the last report. An agent's presence comes from its writes, so agents cannot report or leave presence.")]
[HttpEndpoint("POST", "entries/{entry}/presence")]
[OperationExample("Report presence in a shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationExample("Report presence in a changeset's drafts", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadInput, UsageReason.BadRef, RefusedReason.MissingPermission, RefusedReason.AgentNotAllowed, RefusedReason.LiveOff)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReportPresence : IOperation<PresenceReported>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The variant the form edits; the site's default locale when left out (ignored for a type without variants).</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose drafts the form edits; without it (and without target), the layer the caller's writes go to.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> reports presence in the shared draft even for an agent client (agents are refused this operation).</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

/// <summary>What presence.report did.</summary>
public sealed record PresenceReported(Guid Entry, string? Locale, Guid? Changeset, DateTimeOffset ExpiresAt, int ReportAfter);

[Operation("presence.leave", Effect = Effect.Write, Scope = Scopes.ContentWrite, NoAgents = true,
    Summary = "Say that the caller no longer has an entry open in an editing form. Someone else's presence is left alone (left: false).")]
[HttpEndpoint("POST", "entries/{entry}/presence/leave")]
[OperationExample("Leave presence in a shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadRef, RefusedReason.AgentNotAllowed, RefusedReason.LiveOff)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LeavePresence : IOperation<PresenceLeft>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The variant; the site's default locale when left out (ignored for a type without variants).</summary>
    public string? Locale { get; init; }

    /// <summary>The changeset whose drafts; without it (and without target), the layer the caller's writes go to.</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c>: the shared draft's presence, even for an agent client (agents are refused this operation).</summary>
    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate() => WriteTargets.Validate(Target);
}

/// <summary>What presence.leave did.</summary>
public sealed record PresenceLeft(Guid Entry, string? Locale, Guid? Changeset, bool Left);

/// <summary>
/// Presence and field claims' companion rules (docs/spec/13-admin.md#presence). Presence is state that expires, not
/// history: it has its own table and writes no events.
/// </summary>
public static class Presence
{
    /// <summary>The most entries presence.list answers with.</summary>
    public const int PageLimit = 500;

    /// <summary>
    /// Who a presence row belongs to: an agent is one holder per client (all its writes share it); a person is one holder
    /// per first-party session (or token), so closing one tab or browser does not take the person's other ones away.
    /// </summary>
    public static string HolderOf(Actor actor) => actor.Agent
        ? $"agent:{actor.Kind}:{actor.Id}|{actor.Client}"
        : $"person:{actor.Kind}:{actor.Id}|{actor.SessionId?.ToString("D") ?? actor.TokenId?.ToString("D") ?? ""}";
}

internal sealed class ListPresenceHandler : IOperationHandler<ListPresence, PresenceList>
{
    public async ValueTask<PresenceList> Handle(ListPresence op, OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.Live.Enabled)
        {
            throw Fail.Refused(RefusedReason.LiveOff, "Presence is turned off on this host (Aronia:Live:Enabled).", "Turn it on in the host's configuration.");
        }
        // Pages through the live rows so the limit counts what this reader may see, not rows hidden from them.
        const int pageSize = 200;
        var page = new List<PresenceRow>();
        var more = false;
        var offset = 0;
        while (page.Count <= Presence.PageLimit)
        {
            var rows = await ctx.Content.GetPresenceAsync(ctx.Now, op.Entry, op.Changeset, offset, pageSize, ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                break;
            }
            offset += rows.Count;
            var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. rows.Select(r => r.ChangesetId).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
            var sites = await ctx.Content.GetEntrySitesAsync([.. rows.Select(r => r.EntryId).Distinct()], ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                var hidden = (row.ChangesetId is { } id && unseen.Contains(id))
                    || (!ctx.ReadsEverySite && !(sites.TryGetValue(row.EntryId, out var site) && ctx.Actor.ReadsSite(site)));
                if (hidden)
                {
                    continue;
                }
                if (page.Count == Presence.PageLimit)
                {
                    more = true;
                    break;
                }
                page.Add(row);
            }
            if (more || rows.Count < pageSize)
            {
                break;
            }
        }
        var names = await ActorNames.LoadAsync(ctx, page.Select(r => r.Actor.Id).Distinct(), ct).ConfigureAwait(false);
        return new PresenceList(
            [.. page.Select(r => new EntryPresence(r.EntryId, r.Locale.Length == 0 ? null : r.Locale, r.ChangesetId, r.Actor, r.Agent,
                names.NameOf(r.Actor.Kind, r.Actor.Id), r.Since, r.ExpiresAt))],
            more);
    }
}

internal sealed class ReportPresenceHandler : IOperationHandler<ReportPresence, PresenceReported>
{
    public async ValueTask<PresenceReported> Handle(ReportPresence op, OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.Live.Enabled)
        {
            throw Fail.Refused(RefusedReason.LiveOff, "Presence is turned off on this host (Aronia:Live:Enabled).", "Turn it on in the host's configuration.");
        }
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: true, ct).ConfigureAwait(false);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct).ConfigureAwait(false);
        await EntryLimits.RequireAsync(ctx, entryId, layer, [EntryLimits.LocaleOf(locale)], ct).ConfigureAwait(false);
        var row = new PresenceRow(entryId, locale, layer, Presence.HolderOf(ctx.Actor), ctx.Actor.ToRef(), ctx.Actor.Agent, ctx.Now, ctx.Now + ctx.Live.PresenceLifetime);
        var fresh = await ctx.Content.ReportPresenceAsync(row, ctx.Now, ct).ConfigureAwait(false);
        if (fresh)
        {
            await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
        }
        return new PresenceReported(entryId, locale.Length == 0 ? null : locale, layer, row.ExpiresAt,
            (int)Math.Ceiling(ctx.Live.PresenceInterval.TotalSeconds));
    }
}

internal sealed class LeavePresenceHandler : IOperationHandler<LeavePresence, PresenceLeft>
{
    public async ValueTask<PresenceLeft> Handle(LeavePresence op, OperationContext ctx, CancellationToken ct)
    {
        if (!ctx.Live.Enabled)
        {
            throw Fail.Refused(RefusedReason.LiveOff, "Presence is turned off on this host (Aronia:Live:Enabled).", "Turn it on in the host's configuration.");
        }
        var layer = await EditLeases.LayerAsync(ctx, op.Changeset, op.Target, take: false, ct).ConfigureAwait(false);
        var (entryId, locale) = await EditLeases.ResolvePartAsync(ctx, op.Entry, op.Locale, layer, ct, writable: false).ConfigureAwait(false);
        var left = await ctx.Content.LeavePresenceAsync(entryId, locale, layer, Presence.HolderOf(ctx.Actor), ctx.Now, ct).ConfigureAwait(false);
        if (left)
        {
            await ctx.Session.Platform.NotifyAsync(WakeChannels.Presence, ct).ConfigureAwait(false);
        }
        return new PresenceLeft(entryId, locale.Length == 0 ? null : locale, layer, left);
    }
}
