using System.Text.Json.Serialization;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Who can approve something (docs/spec/09-security.md#who-can-approve): people's names and nothing else about them.
/// </summary>
/// <param name="Names">At most <see cref="MaxNames"/> of those besides whoever asks, by name. Someone without a name, or whose name is an email address, isn't in it.</param>
/// <param name="Count">How many can besides whoever asks, those without a name included.</param>
/// <param name="You">Whether whoever asks can approve it themselves.</param>
public sealed record Approvers(IReadOnlyList<string> Names, int Count, bool You)
{
    public const int MaxNames = 3;
}

/// <summary>Who could approve some entries' unpublished edits.</summary>
/// <param name="Approvers">Null when there is nothing to approve, since none of the entries has an unpublished edit, or when where publishing would leave them can't be worked out. That isn't the same as nobody: then the count is 0.</param>
public sealed record EntryApprovers(Approvers? Approvers);

[Operation("entries.approvers", Effect = Effect.Read, Scope = Scopes.ContentWrite,
    Summary = "Who could approve these entries' unpublished edits, before a changeset has them: the names of at most three people, how many there are besides you, and whether you can yourself. Null when none of them has an unpublished edit: there is nothing to approve. For entries you may change. For a changeset, changesets.get says it (review.approvers).")]
[HttpEndpoint("POST", "entries/approvers")]
[OperationExample("Who could approve an entry", """{ "entries": ["0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"] }""")]
[OperationReasons(NotFoundReason.Entry, RefusedReason.MissingPermission, UsageReason.BadInput)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListApprovers : IOperation<EntryApprovers>, IValidatableOperation
{
    /// <summary>The entries, as the shared draft has them.</summary>
    [MaxItems(PublishEntry.MaxWith + 1)]
    public required IReadOnlyList<Guid> Entries { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Entries.Count == 0)
        {
            yield return new ProblemError("/entries", "badInput", "name at least one entry");
        }
    }
}

internal sealed class ListApproversHandler : IOperationHandler<ListApprovers, EntryApprovers>
{
    public async ValueTask<EntryApprovers> Handle(ListApprovers op, OperationContext ctx, CancellationToken ct)
    {
        var ids = op.Entries.Distinct().ToList();
        var loaded = await EntryLoader.LoadSharedAsync(ctx, ids, ct, lockEntries: false).ConfigureAwait(false);
        if (ids.FirstOrDefault(id => !loaded.ContainsKey(id)) is var missing && missing != default)
        {
            throw EntryLoader.NoEntry(missing);
        }
        var entries = ids.Select(id => loaded[id]).ToList();
        var pending = entries.ToDictionary(e => e.Entry.Id, e => (IReadOnlyList<PartState>)[.. e.AllParts.Where(p => p.HasPending)]);
        var refused = await EntryLimits.RefusedAsync(ctx,
            [.. entries.Select(e => (e, pending[e.Entry.Id] is { Count: > 0 } parts ? [.. parts.SelectMany(EntryLimits.Of)] : EntryLimits.All(e)))], ct).ConfigureAwait(false);
        if (refused.Count > 0)
        {
            throw new ProblemException(refused[0].Refusal);
        }
        // Those without an edit have nothing to approve, so they don't decide who can.
        var edited = entries.Where(e => pending[e.Entry.Id].Count > 0).ToList();
        if (edited.Count == 0)
        {
            return new EntryApprovers(null);
        }
        var coverage = new ApprovalCoverage(ctx, [.. edited.Select(e => e.Entry.SiteId).OfType<string>().Distinct(StringComparer.Ordinal)], async token =>
        {
            // Where the entries are doesn't depend on which sites whoever asks may read.
            using var _ = ctx.ReadEverySite();
            var plans = edited.Select(e => new EntryPlan(e) { Publish = pending[e.Entry.Id] }).ToList();
            return await EntryLimits.PublishPlacesAsync(ctx, Publisher.Prepare(ctx, plans, null), token).ConfigureAwait(false);
        });
        // Moving them into a changeset makes whoever asks its author, and whoever wrote each draft last.
        var writers = edited.SelectMany(e => pending[e.Entry.Id]).Select(p => p.Draft is { } draft ? Forking.SharedWriter(Guid.Empty, draft, ctx.Now) : null).OfType<ChangesetAuthorRow>();
        return new EntryApprovers(await ApproverNames.KnownAsync(ctx, [ChangesetReviews.Writer(ctx, Guid.Empty), .. writers], coverage, ct).ConfigureAwait(false));
    }
}

/// <summary>
/// Finds who can approve: everyone who has signed in, whom the gate would count an approval of now
/// (<see cref="ChangesetReviews.CountsAsync"/>), by their roles as a session of theirs would have them.
/// </summary>
internal static class ApproverNames
{
    /// <summary>
    /// Who can approve the changeset; null when publishing it would change nothing, and when it can't be worked out where a limited
    /// approver's entries would be. The gate has no place to judge a limited grant by in an empty one, so it would let everyone through.
    /// </summary>
    public static async ValueTask<Approvers?> OfAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        // As a list reads entries, without their texts: only a limited approver has the whole entries read and placed.
        try
        {
            using var _ = ctx.ReadEverySite();
            var ids = (await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, int.MaxValue, ct).ConfigureAwait(false)).Ids;
            var inputs = await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false);
            var plans = await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, ids, inputs).ConfigureAwait(false);
            if (plans.TrueForAll(EntryLimits.Unasked))
            {
                return null;
            }
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            // It holds something that can't be read as an entry: those without limits can still be told.
        }
        var authors = ctx.Approvals.Options.FourEyes ? await ChangesetReviews.AuthorsAsync(ctx, changeset.Id, ct).ConfigureAwait(false) : [];
        return await KnownAsync(ctx, authors, new ApprovalCoverage(ctx, changeset), ct).ConfigureAwait(false);
    }

    /// <summary>Who can approve it; null when where a limited approver's entries would be can't be worked out.</summary>
    public static async ValueTask<Approvers?> KnownAsync(OperationContext ctx, IReadOnlyList<ChangesetAuthorRow> authors, ApprovalCoverage coverage, CancellationToken ct)
    {
        try
        {
            return await FindAsync(ctx, authors, coverage, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            return null;
        }
    }

    private static async ValueTask<Approvers> FindAsync(OperationContext ctx, IReadOnlyList<ChangesetAuthorRow> authors, ApprovalCoverage coverage, CancellationToken ct)
    {
        var access = ctx.Access;
        var roles = access.AllRoles.Where(r => AccessRules.Allows(AccessRules.Granted([r.Name], access.AllRoles), Permissions.ChangesetsApprove)).Select(r => r.Name).ToList();
        var users = await ctx.Session.Identity.GetUsersWithRolesAsync(roles, [.. access.GrantedUsers.Keys], ct).ConfigureAwait(false);
        var asks = ChangesetReviews.IsPerson(ctx.Actor);
        // Whoever asks is judged by their own session too, where a provider's roles may count longer; the local developer is no user.
        var you = asks && await CanAsync(ctx, ctx.Actor, authors, coverage, ct).ConfigureAwait(false);
        var names = new List<string>();
        var count = 0;
        // On a development host the local developer can approve too: no stored user, and not a person to name.
        if (access.LocalDeveloperAllowed && !(asks && ctx.Actor.Id == Actor.LocalDeveloperId) &&
            await CanAsync(ctx, Actor.LocalDeveloper("aronia"), authors, coverage, ct).ConfigureAwait(false))
        {
            count++;
        }
        foreach (var (user, grants) in users)
        {
            var approver = new Actor(ActorKind.User, user.Id, user.Name, null, ["*"]).WithAccess(AccessGrants.Of(access, user.Id, user, grants, ctx.Now), access);
            var self = asks && user.Id == ctx.Actor.Id;
            if ((self && you) || !await CanAsync(ctx, approver, authors, coverage, ct).ConfigureAwait(false))
            {
                continue;
            }
            if (self)
            {
                you = true;
                continue;
            }
            count++;
            if (NameOf(user) is { } name)
            {
                names.Add(name);
            }
        }
        return new Approvers([.. names.Order(StringComparer.OrdinalIgnoreCase).ThenBy(n => n, StringComparer.Ordinal).Take(Approvers.MaxNames)], count, you);
    }

    private static async ValueTask<bool> CanAsync(OperationContext ctx, Actor person, IReadOnlyList<ChangesetAuthorRow> authors, ApprovalCoverage coverage, CancellationToken ct) =>
        await ctx.Policy.AuthorizeAsync(person, OperationContext.DescriptorOf(typeof(ApproveChangeset)), IOperationPolicy.NoInput, ct).ConfigureAwait(false) is null &&
        await ChangesetReviews.CountsAsync(ctx, person, authors, coverage, ct).ConfigureAwait(false);

    /// <summary>A person's name, unless it is an address or their id: elsewhere the email stands in for a missing name, and here it is never told.</summary>
    private static string? NameOf(UserRow user) =>
        user.Name?.Trim() is { Length: > 0 } name && !name.Contains('@', StringComparison.Ordinal) && name != user.Id ? name : null;
}
