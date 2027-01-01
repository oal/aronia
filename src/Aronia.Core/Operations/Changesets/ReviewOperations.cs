using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

[McpTool("request_review", Assistant = true, Title = "Request a review", Description = "Ask a person to review and approve a changeset (after validating it): it moves to in_review and a checkpoint of each draft is kept. Returns the changeset with its review, including approvalPath, the page where a person approves it in a browser (agents can't approve).")]
[Operation("changesets.requestReview", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Ask for the changeset to be reviewed: it is validated as publishing would, a checkpoint (reason review) is kept of each of its drafts, and it moves to in_review. A person then approves it (changesets.approve, on the approval page) or rejects it.")]
[HttpEndpoint("POST", "changesets/{changeset}/request-review")]
[OperationExample("Ask for a review", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "comment": "Ready for Monday's launch" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, ValidationReason.RequiredMissing, ValidationReason.FieldInvalid,
    ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.InvariantNotPublished, ValidationReason.BreaksScheduled, ValidationReason.CheckFailed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RequestChangesetReview : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    /// <summary>A note for the reviewer (at most 2000 characters).</summary>
    [MaxLength(2000)]
    public string? Comment { get; init; }

    public long? Version { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Comment is { Length: > 2000 })
        {
            yield return new ProblemError("/comment", "badInput", "'comment' is at most 2000 characters");
        }
    }
}

[Operation("changesets.approve", Effect = Effect.Write, Scope = Scopes.ContentPublish, Permissions = [Access.Permissions.ChangesetsApprove],
    Summary = "Approve a changeset as it is (bound to its content hash): only a person, in a first-party session on the host's pages with a recent step-up (a passkey, or the identity provider's multi-factor sign-in); tokens with API scopes alone can't. Any edit afterwards drops the approval. With four-eyes on, nobody who wrote to it can.")]
[HttpEndpoint("POST", "changesets/{changeset}/approve")]
[OperationExample("Approve what you reviewed", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "contentHash": "sha256:0f1e2d", "comment": "Looks good" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, ConflictReason.ContentChanged, RefusedReason.PersonRequired, RefusedReason.StepUpRequired,
    RefusedReason.AuthorCannotApprove, RefusedReason.MissingPermission, ValidationReason.RequiredMissing, ValidationReason.FieldInvalid, ValidationReason.BreaksScheduled, ValidationReason.CheckFailed)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApproveChangeset : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    /// <summary>The content hash the approver reviewed (from changesets.get or changesets.diff): the approval binds to it.</summary>
    public required string ContentHash { get; init; }

    [MaxLength(2000)]
    public string? Comment { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Comment is { Length: > 2000 })
        {
            yield return new ProblemError("/comment", "badInput", "'comment' is at most 2000 characters");
        }
    }
}

[Operation("changesets.reject", Effect = Effect.Write, Scope = Scopes.ContentPublish, Permissions = [Access.Permissions.ChangesetsApprove],
    Summary = "Send a changeset under review back to open, with a comment saying why. Its approvals stop counting.")]
[HttpEndpoint("POST", "changesets/{changeset}/reject")]
[OperationExample("Ask for changes", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "comment": "The hero image is the old logo." }""")]
[OperationExample("Ask for changes to what you read", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "comment": "The hero image is the old logo.", "contentHash": "sha256:0f1e2d" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RejectChangeset : IOperation<ChangesetView>, IValidatableOperation
{
    public required Guid Changeset { get; init; }

    /// <summary>Why (1 to 2000 characters): the author reads it.</summary>
    [MaxLength(2000)]
    public required string Comment { get; init; }

    /// <summary>
    /// The content hash the reviewer read (from changesets.get or changesets.diff). While it is still the changeset's, the next
    /// changesets.diff says what changed since; otherwise the changeset is sent back all the same, and nothing is recorded as seen.
    /// </summary>
    public string? ContentHash { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (string.IsNullOrWhiteSpace(Comment) || Comment.Length > 2000)
        {
            yield return new ProblemError("/comment", "badInput", "'comment' is 1 to 2000 characters: say what to change");
        }
    }
}

/// <summary>
/// A changeset's review (docs/spec/03-content-model.md#changeset-lifecycle): the last request, the approvals since the
/// last rejection or edit (each with the content hash it binds to and whether that is still the changeset's), the last
/// rejection, and where a person approves it.
/// </summary>
public sealed record ChangesetReview(
    ReviewStep? Requested,
    IReadOnlyList<ApprovalView> Approvals,
    ReviewStep? Rejected,
    bool Approved,
    bool ApprovalStale,
    string ApprovalPath)
{
    /// <summary>Every review step as it happened, oldest first: requests, approvals, rejections, approvals dropped (by an edit, a rebase or a schema rewrite) and approvals voided (by a revoke).</summary>
    public IReadOnlyList<ReviewHistoryStep> History { get; init; } = [];

    /// <summary>Everyone who wrote to the changeset (four-eyes keeps them from approving it), first writer first.</summary>
    public IReadOnlyList<ChangesetAuthorView> Authors { get; init; } = [];

    /// <summary>
    /// Who can approve the changeset: only from <c>changesets.get</c>, while it is open or waits, for someone who may ask for its
    /// approval. Left out otherwise, when publishing it would change nothing, and when where its entries would be can't be worked out.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Approvers? Approvers { get; init; }
}

/// <summary>One step of a changeset's review history: <c>requested</c>, <c>approved</c>, <c>rejected</c>, <c>dropped</c> or <c>voided</c> (an approval whose token was revoked).</summary>
public sealed record ReviewHistoryStep(string Kind, ActorView By, DateTimeOffset At, string ContentHash, string? Method, string? Comment);

/// <summary>Someone who wrote to a changeset: an agent's writes count for its user (<c>agent</c> then true).</summary>
public sealed record ChangesetAuthorView(ActorKind Kind, string Id, bool Agent, DateTimeOffset FirstAt)
{
    /// <summary>Their display name, when Aronia knows one (<see cref="ActorView"/>).</summary>
    public string? Name { get; init; }

    internal static ChangesetAuthorView From(ChangesetAuthorRow row, ActorNames names) => new(row.Kind, row.Id, row.Agent, row.FirstAt) { Name = names.NameOf(row.Kind, row.Id) };
}

/// <summary>A review request or a rejection: who, when, the content hash then, and the comment.</summary>
public sealed record ReviewStep(ActorView By, DateTimeOffset At, string ContentHash, string? Comment);

/// <summary>An approval: the approver, when, how they stepped up, the content hash it binds to, and whether that is still the changeset's.</summary>
public sealed record ApprovalView(ActorView By, DateTimeOffset At, string? Method, string ContentHash, bool Current, string? Comment);

/// <summary><c>changeset.reviewRequested</c>, <c>changeset.approved</c>, <c>changeset.rejected</c> and <c>changeset.approvalDropped</c>.</summary>
public sealed record ChangesetReviewPayload(string Title, string ContentHash, string? Method, string? Comment)
{
    /// <summary>The changeset's kind (<c>agent</c> ones have no title).</summary>
    public string? Kind { get; init; }

    /// <summary>Who owns the changeset, through which client (what names an agent's changeset).</summary>
    public ActorRef? Owner { get; init; }
}

/// <summary>Review states, approvals and the approval gate, shared by the review operations and every publish.</summary>
public static class ChangesetReviews
{
    public const string Requested = "requested";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Dropped = "dropped";
    public const string Voided = "voided";

    /// <summary>The approval page the admin serves for a changeset (M8-C), relative to the host: what the CLI opens and MCP elicits.</summary>
    public static string ApprovalPath(Guid changesetId) => $"/admin/changesets/{changesetId}";

    /// <summary>The step-up page, back to <paramref name="returnPath"/> afterwards.</summary>
    public static string StepUpPath(string returnPath) => "/auth/step-up?return=" + Uri.EscapeDataString(returnPath);

    /// <summary>
    /// The approvals that count for content hash <paramref name="hash"/>: approvals after the last rejection or dropped
    /// approval, of exactly this hash; and whether there are approvals since then of another hash (stale ones).
    /// </summary>
    internal static (IReadOnlyList<ChangesetReviewRow> Valid, bool Stale) Approvals(IReadOnlyList<ChangesetReviewRow> reviews, string hash)
    {
        var since = Since(reviews);
        var approvals = reviews.Skip(since).Where(r => r.Kind == Approved).ToList();
        // A voided approval (its token was revoked) never counts; it leaves the review stale, as an edit does.
        var valid = approvals.Where(r => r.ContentHash == hash && r.VoidedAt is null).ToList();
        // A drop after an approval is what an edit does: the approval is stale (not merely absent) until approved again.
        var stale = valid.Count == 0 && (approvals.Count > 0 || (since > 0 && reviews[since - 1].Kind == Dropped));
        return (valid, stale);
    }

    /// <summary>Where the approvals that may count start: after the last rejection or dropped approval.</summary>
    private static int Since(IReadOnlyList<ChangesetReviewRow> reviews)
    {
        var since = 0;
        for (var i = 0; i < reviews.Count; i++)
        {
            if (reviews[i].Kind is Rejected or Dropped)
            {
                since = i + 1;
            }
        }
        return since;
    }

    /// <summary>
    /// A changeset's review as the publish gate counts it: an approval is current only when it is of the content hash now,
    /// after the last rejection or drop, and its approver can still approve (<see cref="CountingAsync"/>, the same check
    /// <see cref="EnsureApprovedAsync"/> makes).
    /// </summary>
    internal static async ValueTask<ChangesetReview> ViewAsync(OperationContext ctx, ChangesetRow changeset, string hash, CancellationToken ct)
    {
        var changesetId = changeset.Id;
        var reviews = await ctx.Content.GetReviewsAsync(changesetId, ct).ConfigureAwait(false);
        var authors = await AuthorsAsync(ctx, changesetId, ct).ConfigureAwait(false);
        var counting = await CountingAsync(ctx, Approvals(reviews, hash).Valid, authors, new ApprovalCoverage(ctx, changeset), lockAccess: false, ct).ConfigureAwait(false);
        var names = await ActorNames.LoadAsync(ctx, reviews.Select(r => r.Actor.Id).Concat(authors.Select(a => a.Id)), ct).ConfigureAwait(false);
        return View(changesetId, reviews, hash, counting, names) with { Authors = [.. authors.Select(a => ChangesetAuthorView.From(a, names))] };
    }

    /// <summary>
    /// The state each of <paramref name="rows"/> shows (<see cref="ShownState"/>), for a list's page in a few queries: the
    /// approved ones' reviews, authors, drafts and changes are read for all of them at once, and each approver is checked
    /// again once (<see cref="CountingAsync"/>, as <see cref="ViewAsync"/> does for one). Only an approver whose rights depend
    /// on where each entry is costs more: the changesets' entries are then placed, all at once (<see cref="ApprovalPlaces"/>).
    /// </summary>
    internal static async ValueTask<IReadOnlyDictionary<Guid, string>> ShownStatesAsync(OperationContext ctx, IReadOnlyList<ChangesetRow> rows, CancellationToken ct)
    {
        var shown = rows.ToDictionary(r => r.Id, r => r.State);
        var approved = rows.Where(r => r.State == ChangesetStates.Approved).Select(r => r.Id).ToList();
        if (approved.Count == 0)
        {
            return shown;
        }
        var reviews = (await ctx.Content.GetReviewsAsync(approved, ct).ConfigureAwait(false)).ToLookup(r => r.ChangesetId);
        var authors = (await ctx.Content.GetAuthorsAsync(approved, ct).ConfigureAwait(false)).ToLookup(a => a.ChangesetId);
        // A stored approved changeset with no approval left to count since its last rejection or drop shows in_review
        // without reading its entries, routes or anchors.
        var candidates = new List<Guid>();
        foreach (var id in approved)
        {
            if (HasUnvoidedApproval([.. reviews[id]]))
            {
                candidates.Add(id);
            }
            else
            {
                shown[id] = ChangesetStates.InReview;
            }
        }
        if (candidates.Count == 0)
        {
            return shown;
        }
        var drafts = (await ctx.Content.GetChangesetDraftsAsync(candidates, ct).ConfigureAwait(false)).ToLookup(d => d.ChangesetId);
        var changes = (await ctx.Content.GetChangesAsync(candidates, ct).ConfigureAwait(false)).ToLookup(c => c.ChangesetId);
        var entryIds = drafts.SelectMany(g => g).Select(d => d.EntryId).Concat(changes.SelectMany(g => g).Select(c => c.EntryId)).Distinct().ToList();
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, entryIds, ct).ConfigureAwait(false);
        var parents = candidates.SelectMany(id => ChangesetRules.ParentIds(id, drafts[id], changes[id], inputs)).Distinct().Order().ToList();
        var snapshot = await ChangesetRules.SnapshotAsync(ctx, entryIds, parents, inputs, ct).ConfigureAwait(false);
        var states = candidates.ToDictionary(id => id, id => ChangesetRules.EntryStates(id, drafts[id], changes[id], snapshot));
        var approvers = new Dictionary<string, Actor?>(StringComparer.Ordinal);
        var changesets = rows.ToDictionary(r => r.Id);
        var places = new ApprovalPlaces(ctx, [.. candidates.Select(id => changesets[id])],
            id => [.. drafts[id].Select(d => d.EntryId).Concat(changes[id].Select(c => c.EntryId)).Distinct().Order()], inputs);
        var sites = candidates.ToDictionary(id => id,
            id => drafts[id].Select(d => d.EntryId).Concat(changes[id].Select(c => c.EntryId)).Distinct()
                .Select(entry => inputs.GetValueOrDefault(entry)?.Entry.SiteId).OfType<string>().Distinct(StringComparer.Ordinal).ToList());
        foreach (var id in candidates)
        {
            var hash = ChangesetRules.ContentHash(drafts[id], changes[id], states[id]);
            var counting = await CountingAsync(ctx, Approvals([.. reviews[id]], hash).Valid, [.. authors[id]],
                new ApprovalCoverage(ctx, changesets[id], [.. changes[id]], places, sites[id]),
                lockAccess: false, ct, firstOnly: true, approvers).ConfigureAwait(false);
            shown[id] = counting.Count > 0 ? ChangesetStates.Approved : ChangesetStates.InReview;
        }
        return shown;
    }

    /// <summary>
    /// Those of <paramref name="rows"/> an approval by the actor wouldn't count for, by the gate's own rule (<see cref="ApprovalCoverage"/>): they
    /// don't wait for the actor. The sites are read at once, and the entries of those left are placed at once, only for an actor with
    /// limits. One whose entries can't be placed isn't among them: what stops it is for a reviewer to see.
    /// </summary>
    internal static async ValueTask<IReadOnlySet<Guid>> NotCoveredAsync(OperationContext ctx, IReadOnlyList<ChangesetRow> rows, CancellationToken ct)
    {
        var not = new HashSet<Guid>();
        if (rows.Count == 0 || !ctx.Actor.Limited)
        {
            return not;
        }
        var sites = (await ctx.Content.GetChangesetSitesAsync([.. rows.Select(r => r.Id)], ct).ConfigureAwait(false)).ToLookup(s => s.Changeset, s => s.Site);
        not.UnionWith(rows.Where(r => !ChangesetAccess.ReadsAllSites(ctx.Actor, sites[r.Id])).Select(r => r.Id));
        var read = rows.Where(r => !not.Contains(r.Id)).ToList();
        if (read.Count == 0)
        {
            return not;
        }
        var ids = read.Select(r => r.Id).ToList();
        var drafts = (await ctx.Content.GetChangesetDraftsAsync(ids, ct).ConfigureAwait(false)).ToLookup(d => d.ChangesetId, d => d.EntryId);
        var changes = (await ctx.Content.GetChangesAsync(ids, ct).ConfigureAwait(false)).ToLookup(c => c.ChangesetId);
        var entries = ids.ToDictionary(id => id, id => (IReadOnlyList<Guid>)[.. drafts[id].Concat(changes[id].Select(c => c.EntryId)).Distinct().Order()]);
        var inputs = ApprovalCoverage.NeedsNoPlaces(ctx.Actor)
            ? null
            : await EntryLoader.SummaryInputsAsync(ctx, [.. entries.Values.SelectMany(e => e).Distinct()], ct).ConfigureAwait(false);
        var places = new ApprovalPlaces(ctx, read, id => entries[id], inputs);
        foreach (var row in read)
        {
            try
            {
                if (!await new ApprovalCoverage(ctx, row, [.. changes[row.Id]], places, [.. sites[row.Id]]).CoversAsync(ctx.Actor, ct).ConfigureAwait(false))
                {
                    not.Add(row.Id);
                }
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
            }
        }
        return not;
    }

    /// <summary>Whether any approval after the last rejection or drop was not voided (one that can count for some hash).</summary>
    private static bool HasUnvoidedApproval(IReadOnlyList<ChangesetReviewRow> reviews) =>
        reviews.Skip(Since(reviews)).Any(r => r.Kind == Approved && r.VoidedAt is null);

    /// <summary>
    /// The state a view shows: <c>approved</c> only while an approval counts (its approver may have been disabled, lost
    /// the right, or had the token they approved with revoked since), otherwise <c>in_review</c>, as the publish gate sees it.
    /// </summary>
    internal static string ShownState(string state, ChangesetReview review) =>
        state == ChangesetStates.Approved && !review.Approved ? ChangesetStates.InReview : state;

    internal static ChangesetReview View(Guid changesetId, IReadOnlyList<ChangesetReviewRow> reviews, string hash, IReadOnlySet<Guid> counting, ActorNames names)
    {
        var (valid, stale) = Approvals(reviews, hash);
        var requested = reviews.LastOrDefault(r => r.Kind == Requested);
        var rejected = reviews.LastOrDefault(r => r.Kind == Rejected);
        return new ChangesetReview(
            requested is null ? null : new ReviewStep(names.View(requested.Actor.ToRef()), requested.At, requested.ContentHash, requested.Comment),
            // Every approval since the last rejection: the ones an edit dropped, or whose approver can't approve any more, show as not current.
            [.. reviews.Skip(reviews.Select((r, i) => r.Kind == Rejected ? i + 1 : 0).DefaultIfEmpty(0).Max()).Where(r => r.Kind == Approved)
                .Select(r => new ApprovalView(names.View(r.Actor.ToRef()), r.At, r.Method, r.ContentHash, counting.Contains(r.Id), r.Comment))],
            rejected is null ? null : new ReviewStep(names.View(rejected.Actor.ToRef()), rejected.At, rejected.ContentHash, rejected.Comment),
            counting.Count > 0, stale || (valid.Count > 0 && counting.Count == 0), ApprovalPath(changesetId))
        {
            History = [.. History(reviews, names)],
        };
    }

    /// <summary>
    /// Which of the approvals of the current content hash count (docs/spec/09-security.md#approvals): the stored approver
    /// checked again (<see cref="Access.StoredActors.RecheckAsync"/>: the same user, enabled, the token they approved with
    /// not revoked; one that expired, as signing out does, still counts), still holding what approving this changeset asks
    /// where each of its entries is (<paramref name="coverage"/>), and with four-eyes not an author. The publish gate takes each approver's access lock (<paramref name="lockAccess"/>); a view
    /// reads without it. Once the changeset is published or abandoned nothing goes by them any more, and all show as they were given.
    /// </summary>
    private static async ValueTask<IReadOnlySet<Guid>> CountingAsync(OperationContext ctx, IReadOnlyList<ChangesetReviewRow> valid,
        IReadOnlyList<ChangesetAuthorRow> authors, ApprovalCoverage coverage, bool lockAccess, CancellationToken ct, bool firstOnly = false,
        Dictionary<string, Actor?>? approvers = null)
    {
        if (coverage.Settled)
        {
            return valid.Select(a => a.Id).ToHashSet();
        }
        var counting = new HashSet<Guid>();
        foreach (var approval in valid)
        {
            try
            {
                // A list checks each approver once (by who they are and the token they approved with); a refused one is null.
                var key = $"{approval.Actor.Kind}|{approval.Actor.Id}|{approval.Actor.TokenId}";
                Actor? approver;
                if (approvers is null || !approvers.TryGetValue(key, out approver))
                {
                    try
                    {
                        approver = await Access.StoredActors.RecheckAsync(ctx.Session, ctx.Access, approval.Actor, ctx.Now, ct, lockAccess).ConfigureAwait(false);
                    }
                    catch (ProblemException ex) when (approvers is not null && !Fail.IsBusy(ex))
                    {
                        approver = null;
                    }
                    approvers?.Add(key, approver);
                }
                if (approver is null)
                {
                    continue;
                }
                if (await CountsAsync(ctx, approver, authors, coverage, ct).ConfigureAwait(false))
                {
                    counting.Add(approval.Id);
                    if (firstOnly)
                    {
                        break;
                    }
                }
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                // The approver can't act any more: their approval doesn't count.
            }
        }
        return counting;
    }

    /// <summary>
    /// Whether an approval by <paramref name="approver"/>, with their rights as given, counts: they hold what approving asks where each entry
    /// is, and with four-eyes aren't an author. The gate asks it of approvals given, and <see cref="ApproverNames"/> of those who could give one.
    /// </summary>
    internal static async ValueTask<bool> CountsAsync(OperationContext ctx, Actor approver, IReadOnlyList<ChangesetAuthorRow> authors, ApprovalCoverage coverage, CancellationToken ct) =>
        approver.HasPermission(Access.Permissions.ChangesetsApprove) &&
        !(ctx.Approvals.Options.FourEyes && authors.Any(a => a.Kind == approver.Kind && a.Id == approver.Id)) &&
        await coverage.CoversAsync(approver, ct).ConfigureAwait(false);

    /// <summary>
    /// Everyone who wrote to a changeset or to a shared draft it took in, first writer first, this operation's own writes included: they are stored when it
    /// ends (<see cref="FlushWritesAsync"/>), and an operation may publish what it wrote before that (a plan, a migration).
    /// </summary>
    internal static async ValueTask<IReadOnlyList<ChangesetAuthorRow>> AuthorsAsync(OperationContext ctx, Guid changesetId, CancellationToken ct)
    {
        var stored = await ctx.Content.GetAuthorsAsync(changesetId, ct).ConfigureAwait(false);
        if (!ctx.WrittenChangesets.ContainsKey(changesetId))
        {
            return stored;
        }
        var writer = Writer(ctx, changesetId);
        IReadOnlyList<ChangesetAuthorRow> authors = stored.Any(a => a.Kind == writer.Kind && a.Id == writer.Id)
            ? [.. stored.Select(a => a.Kind == writer.Kind && a.Id == writer.Id ? a with { Agent = a.Agent || writer.Agent } : a)]
            : [.. stored, writer];
        return [.. authors, .. Forking.SharedWriters(ctx, changesetId).Where(w => !authors.Any(a => a.Kind == w.Kind && a.Id == w.Id))];
    }

    /// <summary>The operation's actor as the author of a changeset it wrote to.</summary>
    internal static ChangesetAuthorRow Writer(OperationContext ctx, Guid changesetId) =>
        new(changesetId, ctx.Actor.Kind, ctx.Actor.Id, ctx.Actor.Agent, ctx.Now) { Client = ctx.Actor.AuthorClient };

    /// <summary>What a changeset's publish is, for the approval policy: the types and sites it changes, and whether an agent wrote to it.</summary>
    internal static async ValueTask<ApprovalSubject> SubjectAsync(OperationContext ctx, ChangesetRow changeset, Actor publisher, CancellationToken ct)
    {
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        // One read for every entry it changes (a plan's changeset can hold thousands).
        var heads = await ctx.Content.GetEntryHeadsAsync([.. drafts.Select(d => d.EntryId).Concat(changes.Select(c => c.EntryId)).Distinct()], ct).ConfigureAwait(false);
        var types = heads.Values.Select(h => h.Type).ToHashSet(StringComparer.Ordinal);
        var sites = heads.Values.Select(h => h.SiteId).ToHashSet();
        var authors = await AuthorsAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        return new ApprovalSubject(publisher, types, sites, changeset.Kind == ChangesetKinds.Agent || authors.Any(a => a.Agent));
    }

    /// <summary>
    /// Whether <see cref="EnsureApprovedAsync"/> would let the changeset publish now (no approval needed, or a valid one of
    /// <paramref name="hash"/>), read without the approvers' access locks: a sync decides with it whether to publish its
    /// changeset or ask for a review; the publish checks again under the gate.
    /// </summary>
    internal static async ValueTask<bool> MayPublishAsync(OperationContext ctx, ChangesetRow changeset, string hash, CancellationToken ct)
    {
        var subject = await SubjectAsync(ctx, changeset, ctx.Actor, ct).ConfigureAwait(false);
        if (ctx.Approvals.Requires(subject) is null)
        {
            return true;
        }
        return await IsApprovedAsync(ctx, changeset, hash, ct).ConfigureAwait(false);
    }

    /// <summary>Whether an approval of <paramref name="hash"/> counts now, as the gate counts it, read without the approvers' access locks.</summary>
    internal static async ValueTask<bool> IsApprovedAsync(OperationContext ctx, ChangesetRow changeset, string hash, CancellationToken ct)
    {
        var reviews = await ctx.Content.GetReviewsAsync(changeset.Id, ct).ConfigureAwait(false);
        var authors = ctx.Approvals.Options.FourEyes ? await AuthorsAsync(ctx, changeset.Id, ct).ConfigureAwait(false) : [];
        return (await CountingAsync(ctx, Approvals(reviews, hash).Valid, authors, new ApprovalCoverage(ctx, changeset), lockAccess: false, ct, firstOnly: true).ConfigureAwait(false)).Count > 0;
    }

    /// <summary>
    /// The approval gate of a changeset's publish and schedule (docs/spec/09-security.md#approvals), in the domain core for
    /// every surface: when the environment policy needs a person's approval, the changeset must have one of its current
    /// content hash <paramref name="hash"/>, after its last rejection or edit, from an approver who can still approve (the
    /// stored approver checked again: the same user, enabled, still holding what approving asks for every entry in it;
    /// with four-eyes, not an author). Otherwise <c>refused</c>/<c>approvalRequired</c>, or <c>conflict</c>/<c>approvalStale</c> when it was
    /// approved and edited since.
    /// </summary>
    internal static async ValueTask EnsureApprovedAsync(OperationContext ctx, ChangesetRow changeset, string hash, CancellationToken ct)
    {
        ChangesetRules.EnsureWithin(ctx.Actor, null);
        var subject = await SubjectAsync(ctx, changeset, ctx.Actor, ct).ConfigureAwait(false);
        if (ctx.Approvals.Requires(subject) is not { } why)
        {
            return;
        }
        var reviews = await ctx.Content.GetReviewsAsync(changeset.Id, ct).ConfigureAwait(false);
        var (valid, stale) = Approvals(reviews, hash);
        var authors = ctx.Approvals.Options.FourEyes ? await AuthorsAsync(ctx, changeset.Id, ct).ConfigureAwait(false) : [];
        var counting = await CountingAsync(ctx, valid, authors, new ApprovalCoverage(ctx, changeset), lockAccess: true, ct, firstOnly: true).ConfigureAwait(false);
        if (counting.Count > 0)
        {
            ctx.Observe($"approval:{changeset.Id}", counting.First().ToString());
            return;
        }
        var extensions = new JsonObject { ["changeset"] = changeset.Id.ToString(), ["approvalPath"] = ApprovalPath(changeset.Id) };
        if (stale || valid.Count > 0)
        {
            throw Fail.Conflict(ConflictReason.ApprovalStale,
                $"The changeset {ChangesetLabels.Of(changeset)} was approved, but {(valid.Count > 0 ? "its approver can't approve any more"
                    : reviews.Skip(Since(reviews)).Any(r => r.Kind == Approved && r.VoidedAt is not null && r.ContentHash == hash) ? "the approval was voided (the token it was given with was revoked, or the local developer gave it)"
                    : "it changed since (an edit drops an approval)")}; {why}.",
                "Request a review again (changesets.requestReview) and have a person approve it as it is now on the approval page." +
                (valid.Count > 0 && ctx.Access.MappedRolesMaxAge is not null
                    ? " An approver whose role comes from an identity provider they haven't signed in through lately can sign in there again instead: their approval then counts." : ""),
                extensions: extensions);
        }
        throw Fail.Refused(RefusedReason.ApprovalRequired,
            $"Publishing the changeset {ChangesetLabels.Of(changeset)} needs a person's approval: {why}.",
            "Request a review (changesets.requestReview); a person approves it on the approval page (approvalPath). Don't look for another way to publish it.",
            new ProblemFix("changesets.requestReview", new JsonObject { ["changeset"] = changeset.Id.ToString() }), extensions);
    }

    /// <summary>
    /// A change to published state made now, without a changeset (an entry's publish, unpublish, delete or restore): where
    /// the policy needs a person's approval there is nothing to approve, so it is refused; it goes through a changeset.
    /// </summary>
    internal static void EnsureDirectAllowed(OperationContext ctx, IEnumerable<EntryRow> entries)
    {
        ChangesetRules.EnsureWithin(ctx.Actor, null);
        var list = entries.ToList();
        var subject = new ApprovalSubject(ctx.Actor, [.. list.Select(e => e.Type).Distinct(StringComparer.Ordinal)], [.. list.Select(e => e.SiteId).Distinct()], false);
        if (ctx.Approvals.Requires(subject) is { } why)
        {
            throw Fail.Refused(RefusedReason.ApprovalRequired, $"This change to published content needs a person's approval: {why}.",
                "Make it in a changeset (your per-client changeset, or a named one), request a review, and have a person approve and publish it.");
        }
    }

    /// <summary>
    /// After an operation's handler (the executor calls it before appending events, and so does the scheduled publisher):
    /// records who wrote to each changeset it wrote to (an agent's writes count for its user), and drops the approval of
    /// an approved changeset whose content changed (back to <c>in_review</c>, <c>changeset.approvalDropped</c>): by an
    /// edit, or as a side effect (another publish rebased its drafts, a schema plan rewrote them:
    /// <see cref="OperationContext.RecordContentChange"/>), which makes nobody its author. The changeset's lock was taken
    /// exclusively before the write's entry locks when an edit went into it approved (<see cref="ChangesetRules.ForWriteAsync"/>);
    /// a side effect reads and updates its row under the row lock alone (M9-A: read <c>FOR UPDATE</c>, so an approval
    /// committed meanwhile is dropped rather than left showing; one that commits after still counts for nothing, since
    /// approvals are always checked against the current content hash).
    /// </summary>
    public static async ValueTask FlushWritesAsync(OperationContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var shared = ctx.SharedStateEntries.Count > 0;
        var touched = new SortedSet<Guid>(ctx.WrittenChangesets.Keys.Concat(ctx.ChangedChangesets));
        if (shared && await ctx.Content.AnyApprovedChangesetAsync(ct).ConfigureAwait(false))
        {
            // Shared publishing state changed and some changeset is approved: check only approved changesets holding an
            // affected entry or its tree descendant, under their row locks (last in the lock order), and drop approvals
            // that no longer match. With no approved changeset the recursive affected-changeset query is skipped; a
            // concurrent approval committing after this check still binds to the content hash and every read/publish
            // gate refuses it as stale because the shared state changed.
            foreach (var id in await ctx.Content.GetApprovedChangesetIdsAffectedByEntriesAsync(ctx.SharedStateEntries, ct).ConfigureAwait(false))
            {
                touched.Add(id);
            }
        }
        foreach (var id in touched)
        {
            // An edit holds the changeset's lock (shared, or exclusive when it was approved), which an approval takes
            // exclusively: it sees the approval or the approval waits. A side effect holds none, so it reads the row
            // locked: an approval committed meanwhile is seen (and dropped), one still running waits for this to commit.
            var written = ctx.WrittenChangesets.TryGetValue(id, out var approved);
            var side = !written && (ctx.ChangedChangesets.Contains(id) || shared);
            if (await (side ? ctx.Content.GetChangesetForUpdateAsync(id, ct) : ctx.Content.GetChangesetAsync(id, ct)).ConfigureAwait(false) is not { } changeset)
            {
                continue;
            }
            if (written)
            {
                await ctx.Content.RecordAuthorsAsync([Writer(ctx, id), .. Forking.SharedWriters(ctx, id)], ct).ConfigureAwait(false);
            }
            if (!(approved || ctx.ChangedChangesets.Contains(id) || shared) || changeset.State != ChangesetStates.Approved)
            {
                continue;
            }
            var hash = await ChangesetRules.ContentHashAsync(ctx, id, ct).ConfigureAwait(false);
            if (Approvals(await ctx.Content.GetReviewsAsync(id, ct).ConfigureAwait(false), hash).Valid.Count > 0)
            {
                continue;
            }
            var reviewing = ChangesetRules.Touch(ctx, changeset) with { State = ChangesetStates.InReview };
            await ctx.Content.UpdateChangesetAsync(reviewing, ct).ConfigureAwait(false);
            await ctx.Content.InsertReviewAsync(new ChangesetReviewRow(ctx.NewId(), id, Dropped, hash, ctx.Actor, null, null, ctx.Now), ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.ChangesetApprovalDropped, null, id, new ChangesetReviewPayload(changeset.Title, hash, null, null) { Kind = changeset.Kind, Owner = changeset.Owner }, AroniaJson.Context.ChangesetReviewPayload);
        }
    }

    /// <summary>Why a revoke voids an approval (the <c>voided</c> history step's comment).</summary>
    public const string VoidedByRevoke = "The token this approval was given with was revoked.";

    /// <summary>
    /// After a revoke, in its transaction (every path that revokes tokens calls it: <c>tokens.revoke</c>, a connection's or
    /// a client's revoke, recovery signing the others out, deleting or disabling a user, the OAuth revocation endpoint;
    /// <c>retention.expired</c> sweeps again before it removes token rows): every approval given with a token now revoked
    /// is voided for good (docs/spec/09-security.md#approvals: its <c>voided_at</c>, shown as a <c>voided</c> step in the
    /// history), so it never counts again, not even once the token's row is gone; an approved changeset left with no
    /// approval moves back to <c>in_review</c> (<c>changeset.approvalDropped</c>), its row read locked as a side effect's
    /// drop does. Where the transaction holds a user's access lock exclusively (<c>users.disable</c>, <c>users.delete</c>, a recovery that replaces their ways in)
    /// <paramref name="moveState"/> is false: nothing holding that lock may wait for a changeset (ADR 0022's lock order),
    /// so the changeset keeps its stored state until the next sweep, and every view shows it as the gate counts it.
    /// </summary>
    public static ValueTask VoidRevokedAsync(OperationContext ctx, CancellationToken ct, bool moveState = true)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return VoidRevokedAsync(ctx.Session, ctx.Now, moveState, (id, payload) =>
            ctx.Emit(EventTypes.ChangesetApprovalDropped, null, id, payload, AroniaJson.Context.ChangesetReviewPayload), ct);
    }

    /// <inheritdoc cref="VoidRevokedAsync(OperationContext, CancellationToken, bool)"/>
    public static async ValueTask VoidRevokedAsync(IStorageSession session, Actor by, DateTimeOffset now, CancellationToken ct, bool moveState = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(by);
        var events = new List<EventRecord>();
        await VoidRevokedAsync(session, now, moveState, (id, payload) => events.Add(new EventRecord(Guid.CreateVersion7(now), EventTypes.ChangesetApprovalDropped.Name,
            EventTypes.ChangesetApprovalDropped.Retention, null, id, by.ToRef(), JsonSerializer.SerializeToNode(payload, AroniaJson.Context.ChangesetReviewPayload)!.AsObject(), [], now)), ct)
            .ConfigureAwait(false);
        if (events.Count > 0)
        {
            await session.Events.AppendAsync(events, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Why an approval of the local developer is voided (the <c>voided</c> history step's comment).</summary>
    public const string VoidedOutsideDevelopment = "Given by the local developer, an identity of development only, and the database is now used outside development.";

    /// <summary>
    /// At the startup of a host that isn't a development host (<see cref="Hosting.LocalDeveloperSweep"/>): every approval
    /// the local developer gave, in a changeset that may still publish, is voided for good (a development database restored
    /// elsewhere keeps no approval of an identity that exists only in development), and an approved changeset left with
    /// none moves back to <c>in_review</c>, as after a revoke.
    /// </summary>
    public static async ValueTask VoidLocalDeveloperAsync(IStorageSession session, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        var events = new List<EventRecord>();
        await VoidAsync(session, now, true, (id, payload) => events.Add(new EventRecord(Guid.CreateVersion7(now), EventTypes.ChangesetApprovalDropped.Name,
            EventTypes.ChangesetApprovalDropped.Retention, null, id, Actor.System.ToRef(), JsonSerializer.SerializeToNode(payload with { Comment = VoidedOutsideDevelopment },
                AroniaJson.Context.ChangesetReviewPayload)!.AsObject(), [], now)), s => s.Content.VoidLocalDeveloperApprovalsAsync(now, ct), ct).ConfigureAwait(false);
        if (events.Count > 0)
        {
            await session.Events.AppendAsync(events, ct).ConfigureAwait(false);
        }
    }

    private static ValueTask VoidRevokedAsync(IStorageSession session, DateTimeOffset now, bool moveState, Action<Guid, ChangesetReviewPayload> dropped, CancellationToken ct) =>
        VoidAsync(session, now, moveState, dropped, s => s.Content.VoidRevokedApprovalsAsync(now, ct), ct);

    private static async ValueTask VoidAsync(IStorageSession session, DateTimeOffset now, bool moveState, Action<Guid, ChangesetReviewPayload> dropped,
        Func<IStorageSession, ValueTask<IReadOnlyList<ChangesetReviewRow>>> voiding, CancellationToken ct)
    {
        await voiding(session).ConfigureAwait(false);
        if (!moveState)
        {
            return;
        }
        // Every approved changeset with a voided approval: just now, or by a revoke that couldn't move it.
        foreach (var id in await session.Content.GetApprovedWithVoidedApprovalsAsync(ct).ConfigureAwait(false))
        {
            if (await session.Content.GetChangesetForUpdateAsync(id, ct).ConfigureAwait(false) is not { State: ChangesetStates.Approved } changeset)
            {
                continue;
            }
            var reviews = await session.Content.GetReviewsAsync(changeset.Id, ct).ConfigureAwait(false);
            var since = reviews.Skip(Since(reviews)).Where(r => r.Kind == Approved).ToList();
            if (since.Count == 0 || since.Any(r => r.VoidedAt is null))
            {
                continue;
            }
            await session.Content.UpdateChangesetAsync(changeset with { State = ChangesetStates.InReview, Version = changeset.Version + 1, UpdatedAt = now }, ct).ConfigureAwait(false);
            dropped(changeset.Id, new ChangesetReviewPayload(changeset.Title, since[^1].ContentHash, null, VoidedByRevoke) { Kind = changeset.Kind, Owner = changeset.Owner });
        }
    }

    /// <summary>The review history: the steps as stored, with a <c>voided</c> step where an approval was voided (by Aronia, when its token was revoked).</summary>
    private static IEnumerable<ReviewHistoryStep> History(IReadOnlyList<ChangesetReviewRow> reviews, ActorNames names) =>
        reviews.Select(r => new ReviewHistoryStep(r.Kind, names.View(r.Actor.ToRef()), r.At, r.ContentHash, r.Method, r.Comment))
            .Concat(reviews.Where(r => r.VoidedAt is not null).Select(r => new ReviewHistoryStep(Voided, names.View(Actor.System.ToRef()), r.VoidedAt!.Value, r.ContentHash, null,
                r.Actor.Id == Actor.LocalDeveloperId ? VoidedOutsideDevelopment : VoidedByRevoke)))
            .OrderBy(s => s.At);

    /// <summary>A person: a user acting themselves, not an agent working for them (approving needs one).</summary>
    internal static bool IsPerson(Actor actor) => actor.Kind == ActorKind.User && !actor.Agent;

    /// <summary>
    /// Whether the actor may approve changesets at all: a person whom the executor's policy lets run
    /// <c>changesets.approve</c> (its scope and <c>changesets.approve</c>). What approving one also needs is per changeset
    /// (four-eyes: not an author) or per request (a session stepped up): <c>awaitingMyReview</c> checks the first itself
    /// and leaves the second to the approval page.
    /// </summary>
    internal static async ValueTask<bool> MayApproveAsync(Actor actor, IOperationPolicy policy, OperationCatalog catalog, CancellationToken ct) =>
        IsPerson(actor) && await policy.AuthorizeAsync(actor, catalog.Get(typeof(ApproveChangeset)), IOperationPolicy.NoInput, ct).ConfigureAwait(false) is null;

    /// <summary>
    /// Approving needs a person (docs/spec/09-security.md#approvals): a user, not an agent, signed in with a token issued
    /// to a first-party session on the host's pages (a session-bound token), whose session is live and stepped up within
    /// the window. Returns how they stepped up.
    /// </summary>
    internal static async ValueTask<string> RequirePersonAsync(OperationContext ctx, string returnPath, CancellationToken ct)
    {
        var actor = ctx.Actor;
        if (!IsPerson(actor) || actor.SessionId is not { } sessionId)
        {
            throw Fail.Refused(RefusedReason.PersonRequired,
                "Only a person in a session on the host's own pages can approve; a token with API scopes alone (personal, OAuth, service or agent) can't.",
                $"Open the approval page in a browser ({returnPath}) and approve there.", null, new JsonObject { ["approvalPath"] = returnPath });
        }
        var session = await Users.StepUps.RequireAsync(ctx, sessionId, returnPath,
            window => $"Approving needs a step-up within the last {window.TotalMinutes:0} minutes: confirm it's you with your passkey (or your identity provider's multi-factor sign-in).",
            stepUp => $"Confirm it's you ({stepUp}), then approve again.", ct).ConfigureAwait(false);
        var method = session.StepUpMethod!;
        return method;
    }
}

/// <summary>
/// Whether an approver may still approve all of a changeset (docs/spec/09-security.md#approvals): what
/// <c>changesets.approve</c> asks, at every entry where the publish leaves it, and <c>content.delete</c> where it deletes
/// (ADR 0033); and that they read every site it touches, since a changeset of sites they don't read is not there for
/// them (docs/spec/09-security.md#changesets-and-sites). An approver who holds all of it without limits and reads every
/// site is answered without placing the entries, which are read once for any other (with <paramref name="places"/>,
/// together with those of the other changesets of a list; <paramref name="sites"/> when the reads already hold them).
/// </summary>
internal sealed class ApprovalCoverage(OperationContext ctx, ChangesetRow? changeset, IReadOnlyList<ChangeRow>? changes = null, ApprovalPlaces? places = null,
    IReadOnlyList<string>? sites = null)
{
    private static readonly IReadOnlyList<string> Permissions = OperationContext.LimitPermissionsOf(typeof(ApproveChangeset));

    /// <summary>Whether <paramref name="approver"/> holds every permission approving asks for everywhere, so no entry has to be placed to answer.</summary>
    internal static bool NeedsNoPlaces(Actor approver) =>
        Permissions.All(approver.HasPermissionEverywhere) && approver.HasPermissionEverywhere(Access.Permissions.ContentDelete);

    private IReadOnlyList<ChangeRow>? _changes = changes;
    private PublishPlaces? _places;
    private IReadOnlyList<string>? _sites = sites;
    private bool _sitesRead = sites is not null;
    private readonly Func<CancellationToken, ValueTask<PublishPlaces>>? _placesOf;

    /// <summary>For entries in no changeset yet, which delete nothing: the sites they are in, and where publishing them leaves them.</summary>
    public ApprovalCoverage(OperationContext ctx, IReadOnlyList<string> sites, Func<CancellationToken, ValueTask<PublishPlaces>> placesOf)
        : this(ctx, null, [], null, sites) => _placesOf = placesOf;

    /// <summary>Whether the changeset is published or abandoned: there is nothing left to cover.</summary>
    public bool Settled => changeset is not null && ChangesetStates.Finished.Contains(changeset.State);

    public async ValueTask<bool> CoversAsync(Actor approver, CancellationToken ct)
    {
        if (!Permissions.All(approver.HasPermission))
        {
            return false;
        }
        if (!await ReadsAllAsync(approver, ct).ConfigureAwait(false))
        {
            return false;
        }
        if (Permissions.All(approver.HasPermissionEverywhere))
        {
            _changes ??= await ctx.Content.GetChangesAsync(changeset!.Id, ct).ConfigureAwait(false);
            if (approver.HasPermissionEverywhere(Access.Permissions.ContentDelete) || _changes.All(c => c.Kind != ChangeKinds.Delete))
            {
                return true;
            }
        }
        _places ??= await (_placesOf is not null ? _placesOf(ct) : (places ?? new ApprovalPlaces(ctx, [changeset!])).OfAsync(changeset!.Id, ct)).ConfigureAwait(false);
        return EntryLimits.DecidePublish(ctx, approver, Permissions, _places) is null;
    }

    /// <summary>Whether the approver reads every site the changeset's entries belong to; shared entries need no site.</summary>
    private async ValueTask<bool> ReadsAllAsync(Actor approver, CancellationToken ct)
    {
        if (approver.ReadableSites is null)
        {
            return true;
        }
        if (!_sitesRead)
        {
            _sites = [.. (await ctx.Content.GetChangesetSitesAsync([changeset!.Id], ct).ConfigureAwait(false)).Select(s => s.Site).Distinct(StringComparer.Ordinal)];
            _sitesRead = true;
        }
        return ChangesetAccess.ReadsAllSites(approver, _sites!);
    }
}

/// <summary>
/// Where the publishes of some changesets leave their entries, read for all of them at once when the first is asked about:
/// the round trips follow how deep addresses hang under other entries, not how many entries or changesets there are.
/// </summary>
/// <param name="entries">The entries each changeset changes, in id order, when <paramref name="read"/> has them; else they are read.</param>
internal sealed class ApprovalPlaces(OperationContext ctx, IReadOnlyList<ChangesetRow> changesets, Func<Guid, IReadOnlyList<Guid>>? entries = null,
    IReadOnlyDictionary<Guid, EntryInputs>? read = null)
{
    private readonly Dictionary<Guid, IReadOnlyList<EntryOutcome>> _outcomes = [];
    private readonly Dictionary<Guid, ProblemException> _failed = [];
    private ChainReads? _reads;

    public async ValueTask<PublishPlaces> OfAsync(Guid changeset, CancellationToken ct)
    {
        // Where the entries are doesn't depend on which sites whoever asks may read.
        using var _ = ctx.ReadEverySite();
        if (_reads is null)
        {
            _reads = new ChainReads(ctx);
            if (read is not null)
            {
                _reads.Add(read);
            }
            foreach (var row in changesets)
            {
                try
                {
                    var plans = await ChangesetPublishing.LoadPlansAsync(ctx, row, null, lockEntries: false, ct, entries?.Invoke(row.Id), read).ConfigureAwait(false);
                    _outcomes[row.Id] = Publisher.Prepare(ctx, plans, row.Id);
                }
                catch (ProblemException ex) when (!Fail.IsBusy(ex))
                {
                    // That changeset's approvals don't count; the others' do.
                    _failed[row.Id] = ex;
                }
            }
            await EntryLimits.PrefetchAsync(ctx, _outcomes.Values.SelectMany(o => o), _reads, ct).ConfigureAwait(false);
        }
        return _failed.TryGetValue(changeset, out var failure) ? throw failure
            : await EntryLimits.PublishPlacesAsync(ctx, _outcomes[changeset], ct, _reads).ConfigureAwait(false);
    }
}

internal sealed class RequestChangesetReviewHandler : IOperationHandler<RequestChangesetReview, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(RequestChangesetReview op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(changeset, op.Version);
        if (changeset.State is ChangesetStates.InReview or ChangesetStates.Approved)
        {
            return await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        if (changeset.State != ChangesetStates.Open)
        {
            throw ChangesetRules.NotOpen(changeset, "Only an open changeset can be put up for review.");
        }
        var reviewing = await ChangesetScheduling.RequestReviewAsync(ctx, changeset, op.Comment, ct).ConfigureAwait(false);
        return await ChangesetViews.BuildAsync(ctx, reviewing, ct).ConfigureAwait(false);
    }
}

internal sealed class ApproveChangesetHandler : IOperationHandler<ApproveChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(ApproveChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var method = await ChangesetReviews.RequirePersonAsync(ctx, ChangesetReviews.ApprovalPath(op.Changeset), ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        if (changeset.State is not (ChangesetStates.InReview or ChangesetStates.Approved))
        {
            throw ChangesetRules.NotOpen(changeset, changeset.State == ChangesetStates.Open
                ? "Request a review first (changesets.requestReview)."
                : "Only a changeset under review can be approved.");
        }
        await ReviewSeen.LockEntriesAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        var hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, op.ContentHash, ct).ConfigureAwait(false);
        if (ctx.Approvals.Options.FourEyes &&
            (await ctx.Content.GetAuthorsAsync(changeset.Id, ct).ConfigureAwait(false)).Any(a => a.Kind == ctx.Actor.Kind && a.Id == ctx.Actor.Id))
        {
            throw Fail.Refused(RefusedReason.AuthorCannotApprove,
                $"Four-eyes is on: you wrote to the changeset {ChangesetLabels.Of(changeset)}, or to a shared draft it took in (yourself or through an agent), so someone else approves it.",
                "Ask a colleague who didn't write to it to approve.");
        }
        // An approval counts only while its approver reads every site the changeset's entries are in (ApprovalCoverage), so
        // approving is refused before anything is recorded, with no site or entry named.
        if (!await ChangesetAccess.ReadsAllSitesAsync(ctx, changeset.Id, ctx.Actor, ct).ConfigureAwait(false))
        {
            var who = ctx.Actor.Name ?? ctx.Actor.Id;
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"Approving this changeset needs reading every site its entries are in; {who} doesn't read them all.",
                "Ask someone who reads every site the changeset touches to approve it.",
                [new ProblemError("/changeset", "missingPermission", "needs reading every site the changeset's entries are in")]);
        }
        // What is approved must be publishable as it stands (validation runs before approval), and the approver must be able
        // to change every entry where the publish leaves it: four-eyes never means "approved the part I could see" (ADR 0033).
        var outcomes = await ChangesetPublishing.ValidateNowAsync(ctx, changeset, lockEntries: false, ct).ConfigureAwait(false);
        await Entries.EntryLimits.RequirePublishAsync(ctx, outcomes, ct).ConfigureAwait(false);
        var seen = await ReviewSeen.KeepAsync(ctx, changeset, hash, ct).ConfigureAwait(false);
        await ctx.Content.InsertReviewAsync(new ChangesetReviewRow(ctx.NewId(), changeset.Id, ChangesetReviews.Approved, hash, ctx.Actor, method, op.Comment, ctx.Now) { Seen = seen }, ct)
            .ConfigureAwait(false);
        var approved = ChangesetRules.Touch(ctx, changeset) with { State = ChangesetStates.Approved };
        await ctx.Content.UpdateChangesetAsync(approved, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.ChangesetApproved, null, changeset.Id, new ChangesetReviewPayload(changeset.Title, hash, method, op.Comment) { Kind = changeset.Kind, Owner = changeset.Owner }, AroniaJson.Context.ChangesetReviewPayload);
        return await ChangesetViews.BuildAsync(ctx, approved, ct).ConfigureAwait(false);
    }
}

internal sealed class RejectChangesetHandler : IOperationHandler<RejectChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(RejectChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        if (changeset.State is not (ChangesetStates.InReview or ChangesetStates.Approved))
        {
            throw ChangesetRules.NotOpen(changeset, "Only a changeset under review (or approved) can be rejected.");
        }
        await ReviewSeen.LockEntriesAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        // A rejection voids every approval given before it: only someone who could approve every entry decides it
        // (grant limits, docs/spec/09-security.md#grant-limits-m21; M21-B's verification).
        await ChangesetPublishing.RequireLimitsAsync(ctx, changeset, ct).ConfigureAwait(false);
        var hash = await ChangesetRules.ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        // Only what they say they read, and all of it: whoever doesn't read every site was shown some entries without their changes.
        var seen = op.ContentHash == hash && await ChangesetAccess.ReadsAllSitesAsync(ctx, changeset.Id, ctx.Actor, ct).ConfigureAwait(false)
            ? await ReviewSeen.KeepAsync(ctx, changeset, hash, ct).ConfigureAwait(false)
            : null;
        await ctx.Content.InsertReviewAsync(new ChangesetReviewRow(ctx.NewId(), changeset.Id, ChangesetReviews.Rejected, hash, ctx.Actor, null, op.Comment.Trim(), ctx.Now) { Seen = seen }, ct)
            .ConfigureAwait(false);
        var open = ChangesetRules.Touch(ctx, changeset) with { State = ChangesetStates.Open };
        await ctx.Content.UpdateChangesetAsync(open, ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.ChangesetRejected, null, changeset.Id, new ChangesetReviewPayload(changeset.Title, hash, null, op.Comment.Trim()) { Kind = changeset.Kind, Owner = changeset.Owner }, AroniaJson.Context.ChangesetReviewPayload);
        return await ChangesetViews.BuildAsync(ctx, open, ct).ConfigureAwait(false);
    }
}
