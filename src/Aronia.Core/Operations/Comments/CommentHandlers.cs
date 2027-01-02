using System.Globalization;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Comments;

internal sealed class ListCommentsHandler : IOperationHandler<ListComments, CommentList>
{
    public async ValueTask<CommentList> Handle(ListComments op, OperationContext ctx, CancellationToken ct)
    {
        var after = DecodeCursor(op.Cursor);
        if (op.Site is { } site && (ctx.Schema.FindSite(site) is null || !ctx.Actor.ReadsSite(site)))
        {
            throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{site}'.", $"The sites are: {ctx.SiteIds}.");
        }
        foreach (var changeset in new[] { op.Changeset, op.FixedIn }.OfType<Guid>().Distinct())
        {
            _ = await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        if (op.Entry is { } reference)
        {
            _ = await CommentRules.ReadableEntryAsync(ctx, reference, op.Changeset, ct).ConfigureAwait(false);
        }
        var filter = new CommentFilter(op.Changeset, ctx.Actor.ReadableSites)
        {
            Site = op.Site,
            EntryId = op.Entry?.Id,
            Ids = op.Ids,
            Resolved = op.State switch { "all" => null, "resolved" => true, _ => false },
            FixedIn = op.FixedIn,
        };
        var limit = op.Limit ?? 50;
        var total = await ctx.Content.CountCommentsAsync(filter, ct).ConfigureAwait(false);
        var rows = await ctx.Content.ListCommentsAsync(filter, after, limit + 1, ct).ConfigureAwait(false);
        var items = await CommentViews.BuildLeadingAsync(ctx, [.. rows.Take(limit)], op.Changeset, ct).ConfigureAwait(false);
        return new CommentList(items, total, rows.Count > items.Count ? EncodeCursor(rows[items.Count - 1]) : null);
    }

    private static string EncodeCursor(CommentRow row) => string.Create(CultureInfo.InvariantCulture, $"{row.EntryId:N}.{row.CreatedAt.UtcTicks}.{row.Id:N}");

    private static CommentPosition? DecodeCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }
        return cursor.Split('.') is [var entry, var ticks, var id] && Guid.TryParseExact(entry, "N", out var entryId) && Guid.TryParseExact(id, "N", out var commentId)
            && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.MaxValue.UtcTicks
            ? new CommentPosition(entryId, new DateTimeOffset(at, TimeSpan.Zero), commentId)
            : throw Fail.Usage(UsageReason.BadCursor, "'cursor' isn't a cursor comments.list gave out.", "Pass the 'next' of the previous page, unchanged.",
                [new ProblemError("/cursor", "badCursor", "not a cursor from comments.list")]);
    }
}

internal sealed class CreateCommentHandler : IOperationHandler<CreateComment, CommentView>
{
    public async ValueTask<CommentView> Handle(CreateComment op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Changeset is { } changeset)
        {
            _ = await ChangesetRules.GetAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: op.Changeset).ConfigureAwait(false);
        var locale = op.Locale is not null || op.Path is not null ? EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale) : null;
        int? quoted = null;
        if (op.Path is { } path)
        {
            // What is inside a value the actor doesn't get isn't told from what isn't.
            var inside = path.AsSpan().ContainsAny('.', '[') && CommentText.Withheld(ctx.Actor, loaded.Type, path);
            if (inside || CommentText.Missing(loaded, locale, path) || CommentText.Find(loaded.Type, loaded.CurrentFields(locale), path) is not var (_, words))
            {
                throw Fail.Usage(UsageReason.BadPath, $"The entry has nothing at the path '{path}'{(locale is null ? "" : $" in '{locale}'")}.",
                    "Use a field's path as entries.get shows it, with components by key, or leave 'path' out to comment on the entry.",
                    [new ProblemError("/path", "badPath", "names no field of the entry")]);
            }
            quoted = op.Quote is null || words is null ? null : CommentText.Count(words, Clean(op.Quote)!);
        }
        if (await ctx.Content.CountOpenCommentsForUpdateAsync(loaded.Entry.Id, ct).ConfigureAwait(false) >= CommentLimits.OpenPerEntry)
        {
            throw CommentRules.TooManyOpen();
        }
        var row = new CommentRow(ctx.NewId(), loaded.Entry.Id, loaded.Entry.SiteId, locale, op.Path, Clean(op.Quote), Clean(op.Before), Clean(op.After), CommentRules.Body(op.Body),
            ctx.Actor.ToRef(), ctx.Actor.Agent, ctx.Now) { Quoted = quoted };
        await ctx.Content.InsertCommentAsync(row, ct).ConfigureAwait(false);
        CommentRules.Emit(ctx, Events.EventTypes.CommentCreated, row, loaded.Entry);
        return await CommentViews.BuildOneAsync(ctx, row, op.Changeset, ct).ConfigureAwait(false);
    }

    private static string? Clean(string? text) => text is null ? null : Content.Stega.Clean(text);
}

internal sealed class ReplyToCommentHandler : IOperationHandler<ReplyToComment, CommentView>
{
    public async ValueTask<CommentView> Handle(ReplyToComment op, OperationContext ctx, CancellationToken ct)
    {
        var (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: true, ct).ConfigureAwait(false);
        await CommentRules.ReplyAsync(ctx, row, entry, op.Body, ct).ConfigureAwait(false);
        return await CommentViews.BuildOneAsync(ctx, row, entry.CreatedIn, ct).ConfigureAwait(false);
    }
}

internal sealed class MarkCommentFixedHandler : IOperationHandler<MarkCommentFixed, CommentView>
{
    public async ValueTask<CommentView> Handle(MarkCommentFixed op, OperationContext ctx, CancellationToken ct)
    {
        // The changeset before the comment (ADR 0022): a publish that holds it resolves the comment after this, or this finds it published.
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: false, ct).ConfigureAwait(false);
        var (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: true, ct).ConfigureAwait(false);
        if (!await ChangesetAccess.MayWorkAsync(ctx, changeset, typeof(MarkCommentFixed), ct).ConfigureAwait(false))
        {
            throw Fail.Refused(RefusedReason.MissingPermission, $"Your grants don't let you write into the changeset {ChangesetLabels.Of(changeset)}.",
                "Name a changeset you may write into, or answer the comment with comments.reply.");
        }
        ChangesetRules.EnsureWritable(changeset);
        if (row.ResolvedAt is not null)
        {
            throw Fail.Conflict(ConflictReason.CommentResolved, "The comment is resolved already.", "A person opens it again with comments.reopen if it still holds.");
        }
        row = row with { FixedIn = changeset.Id, FixedBy = ctx.Actor.ToRef(), FixedAgent = ctx.Actor.Agent, FixedAt = ctx.Now };
        await ctx.Content.UpdateCommentAsync(row, ct).ConfigureAwait(false);
        if (op.Reply is { } reply)
        {
            await CommentRules.ReplyAsync(ctx, row, entry, reply, ct).ConfigureAwait(false);
        }
        CommentRules.Emit(ctx, Events.EventTypes.CommentFixed, row, entry, changeset: changeset.Id);
        return await CommentViews.BuildOneAsync(ctx, row, entry.CreatedIn ?? changeset.Id, ct).ConfigureAwait(false);
    }
}

internal sealed class ResolveCommentHandler : IOperationHandler<ResolveComment, CommentView>
{
    public async ValueTask<CommentView> Handle(ResolveComment op, OperationContext ctx, CancellationToken ct)
    {
        var (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: true, ct).ConfigureAwait(false);
        if (row.ResolvedAt is null)
        {
            row = CommentRules.Unmarked(row) with { ResolvedBy = ctx.Actor.ToRef(), ResolvedAt = ctx.Now };
            await ctx.Content.UpdateCommentAsync(row, ct).ConfigureAwait(false);
            CommentRules.Emit(ctx, Events.EventTypes.CommentResolved, row, entry);
        }
        return await CommentViews.BuildOneAsync(ctx, row, entry.CreatedIn, ct).ConfigureAwait(false);
    }
}

internal sealed class ReopenCommentHandler : IOperationHandler<ReopenComment, CommentView>
{
    public async ValueTask<CommentView> Handle(ReopenComment op, OperationContext ctx, CancellationToken ct)
    {
        var (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: false, ct).ConfigureAwait(false);
        // Whoever counts an entry's open comments waits for the others before it locks one of them.
        var open = await ctx.Content.CountOpenCommentsForUpdateAsync(row.EntryId, ct).ConfigureAwait(false);
        (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: true, ct).ConfigureAwait(false);
        if (row.ResolvedAt is not null || row.FixedIn is not null)
        {
            if (row.ResolvedAt is not null && open >= CommentLimits.OpenPerEntry)
            {
                throw CommentRules.TooManyOpen();
            }
            row = CommentRules.Unmarked(row) with { ResolvedBy = null, ResolvedAt = null };
            await ctx.Content.UpdateCommentAsync(row, ct).ConfigureAwait(false);
            CommentRules.Emit(ctx, Events.EventTypes.CommentReopened, row, entry);
        }
        return await CommentViews.BuildOneAsync(ctx, row, entry.CreatedIn, ct).ConfigureAwait(false);
    }
}

internal sealed class DeleteCommentHandler : IOperationHandler<DeleteComment, CommentDeleted>
{
    public async ValueTask<CommentDeleted> Handle(DeleteComment op, OperationContext ctx, CancellationToken ct)
    {
        var (row, entry) = await CommentRules.GetAsync(ctx, op.Comment, lockRow: true, ct).ConfigureAwait(false);
        if (op.Reply is { } id)
        {
            var reply = (await ctx.Content.GetCommentRepliesAsync([row.Id], ct).ConfigureAwait(false)).FirstOrDefault(r => r.Id == id)
                ?? throw Fail.NotFound(NotFoundReason.Comment, $"The comment has no reply '{id}'.", "Read its replies with comments.list and 'ids'.");
            CommentRules.RequireDelete(ctx.Actor, reply.Author, reply.Agent);
            await ctx.Content.DeleteCommentReplyAsync(id, ct).ConfigureAwait(false);
        }
        else
        {
            CommentRules.RequireDelete(ctx.Actor, row.Author, row.Agent);
            await ctx.Content.DeleteCommentAsync(row.Id, ct).ConfigureAwait(false);
        }
        CommentRules.Emit(ctx, Events.EventTypes.CommentDeleted, row, entry, reply: op.Reply);
        return new CommentDeleted(row.Id, op.Reply);
    }
}
