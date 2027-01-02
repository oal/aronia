using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Comments;

/// <summary>
/// Who reaches a comment, and what happens to those fixed in a changeset when it ends (docs/spec/15-comments.md). Locks go after every other:
/// a changeset's, an entry's count of open comments, then the comment (docs/adr/0022-event-consumers-read-in-transaction-order.md).
/// </summary>
internal static class CommentRules
{
    /// <summary>
    /// A comment the actor can read, with its entry. An id names a comment as well in an entry that exists only in a changeset, if the actor sees the
    /// changeset; a deleted entry's comments aren't there.
    /// </summary>
    public static async ValueTask<(CommentRow Comment, EntryRow Entry)> GetAsync(OperationContext ctx, Guid id, bool lockRow, CancellationToken ct)
    {
        if (await ctx.Content.GetCommentAsync(id, lockRow, ct).ConfigureAwait(false) is { } row
            && await ctx.Content.GetEntryAsync(row.EntryId, ct).ConfigureAwait(false) is { Lifecycle: "active" } entry
            && Reads(ctx, entry)
            && (entry.CreatedIn is not { } changeset || await ChangesetAccess.SeesAsync(ctx, changeset, ct).ConfigureAwait(false)))
        {
            return (row, entry);
        }
        throw Fail.NotFound(NotFoundReason.Comment, $"There is no comment '{id}'.", "List an entry's comments with comments.list.");
    }

    public static async ValueTask<EntryRow> ReadableEntryAsync(OperationContext ctx, EntryRef reference, Guid? layer, CancellationToken ct)
    {
        EntryLoader.RefuseVersion(reference);
        return await ctx.Content.GetEntryAsync(reference.Id, ct).ConfigureAwait(false) is { Lifecycle: "active" } entry
            && (entry.CreatedIn is null || entry.CreatedIn == layer) && Reads(ctx, entry)
            ? entry
            : throw EntryLoader.NoEntry(reference.Id);
    }

    private static bool Reads(OperationContext ctx, EntryRow entry) => ctx.ReadsEverySite || ctx.Actor.ReadsSite(entry.SiteId);

    public static string Body(string text) => Stega.Clean(text).Trim();

    /// <summary>Adds a reply to a comment whose row is locked, so its replies are counted one at a time.</summary>
    public static async ValueTask ReplyAsync(OperationContext ctx, CommentRow comment, EntryRow entry, string body, CancellationToken ct)
    {
        if ((await ctx.Content.GetCommentRepliesAsync([comment.Id], ct).ConfigureAwait(false)).Count >= CommentLimits.Replies)
        {
            throw Fail.Conflict(ConflictReason.TooManyComments, $"The comment has {CommentLimits.Replies} replies, the most one takes.",
                "Write a new comment on the entry, or delete replies.");
        }
        var reply = new CommentReplyRow(ctx.NewId(), comment.Id, Body(body), ctx.Actor.ToRef(), ctx.Actor.Agent, ctx.Now);
        await ctx.Content.InsertCommentReplyAsync(reply, ct).ConfigureAwait(false);
        Emit(ctx, EventTypes.CommentReplied, comment, entry, reply: reply.Id);
    }

    public static CommentRow Unmarked(CommentRow row) => row with { FixedIn = null, FixedBy = null, FixedAgent = false, FixedAt = null };

    public static ProblemException TooManyOpen() =>
        Fail.Conflict(ConflictReason.TooManyComments, $"The entry has {CommentLimits.OpenPerEntry} open comments, the most one takes.", "Resolve or delete comments that are dealt with.");

    /// <summary>Whether the actor wrote it, or may delete anyone's. An agent's own are those it wrote through the same client, not the person's it works for.</summary>
    public static bool MayDelete(Actor actor, ActorRef author, bool agent) =>
        actor.HasPermission(Permissions.UsersManage)
        || (author.Kind == actor.Kind && author.Id == actor.Id && (!actor.Agent || (agent && author.Client == actor.Client)));

    public static void RequireDelete(Actor actor, ActorRef author, bool agent)
    {
        if (!MayDelete(actor, author, agent))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, "Only who wrote it deletes it, or somebody who may manage users (users.manage).", "Answer it with comments.reply instead.");
        }
    }

    public static void Emit(OperationContext ctx, EventType type, CommentRow comment, EntryRow entry, Guid? reply = null, Guid? changeset = null) =>
        Emit(ctx, type, new CommentChange(comment.Id, entry.Id, entry.Type, entry.SiteId, comment.Locale, comment.Path, entry.CreatedIn), reply, changeset);

    /// <summary>The event is of the changeset its entry exists only in, so that who doesn't see the changeset doesn't hear of it.</summary>
    private static void Emit(OperationContext ctx, EventType type, CommentChange comment, Guid? reply, Guid? changeset) =>
        ctx.Emit(type, comment.EntryId, comment.CreatedIn, new CommentPayload(comment.Id, comment.Type, comment.SiteId, comment.Locale, comment.Path) { Reply = reply, Changeset = changeset },
            AroniaJson.Context.CommentPayload);

    /// <summary>
    /// Takes the changeset a comment is fixed in out of the payloads of comment events, where the actor doesn't see it: the event isn't one of that
    /// changeset, so whoever may read the entry gets it. Everything that shows payloads to an actor asks here.
    /// </summary>
    public static async ValueTask HideUnseenAsync(OperationContext ctx, IEnumerable<(string Type, JsonObject? Payload)> events, CancellationToken ct)
    {
        var named = new List<(JsonObject Payload, Guid Changeset)>();
        foreach (var (type, payload) in events)
        {
            if (EventTypes.IsComment(type) && payload is not null && EventPayloads.Id(payload["changeset"]) is { } id)
            {
                named.Add((payload, id));
            }
        }
        var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. named.Select(n => n.Changeset).Distinct()], ct).ConfigureAwait(false);
        foreach (var (payload, _) in named.Where(n => unseen.Contains(n.Changeset)))
        {
            payload.Remove("changeset");
        }
    }

    /// <summary>A changeset was published, in this transaction: the comments fixed in it are resolved.</summary>
    public static async ValueTask PublishedAsync(OperationContext ctx, Guid changeset, CancellationToken ct)
    {
        foreach (var comment in await ctx.Content.ResolveCommentsFixedInAsync(changeset, ctx.Actor.ToRef(), ctx.Now, ct).ConfigureAwait(false))
        {
            Emit(ctx, EventTypes.CommentResolved, comment, null, changeset);
        }
    }

    /// <summary>A changeset was abandoned, in this transaction: the comments fixed in it wait for nothing.</summary>
    public static async ValueTask AbandonedAsync(OperationContext ctx, Guid changeset, CancellationToken ct)
    {
        foreach (var comment in await ctx.Content.ReleaseCommentsFixedInAsync(changeset, ct).ConfigureAwait(false))
        {
            Emit(ctx, EventTypes.CommentReopened, comment, null, changeset);
        }
    }
}
