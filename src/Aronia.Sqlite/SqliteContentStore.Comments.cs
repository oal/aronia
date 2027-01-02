using Microsoft.Data.Sqlite;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sqlite;

/// <summary>Comments on content (<c>comments</c>, <c>comment_replies</c>): the same statements as PostgresContentStore.Comments.cs.</summary>
internal sealed partial class SqliteContentStore
{
    private const string CommentColumns = "c.id, c.entry_id, c.site_id, c.locale, c.path, c.quote, c.quote_before, c.quote_after, c.body, c.author, c.agent, c.created_at, " +
        "c.fixed_in, c.fixed_by, c.fixed_agent, c.fixed_at, c.resolved_by, c.resolved_at, c.quoted";

    private static CommentRow MapComment(SqliteDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetText(2), r.GetText(3), r.GetText(4), r.GetText(5), r.GetText(6), r.GetText(7), r.GetString(8), r.GetActor(9), r.GetBoolean(10), r.GetTime(11),
            r.GetUuid(12), r.IsDBNull(13) ? null : r.GetActor(13), r.GetBoolean(14), r.GetTimeOrNull(15), r.IsDBNull(16) ? null : r.GetActor(16), r.GetTimeOrNull(17)) { Quoted = r.IsDBNull(18) ? null : r.GetInt32(18) };

    private static (string Where, List<SqliteParameter> Parameters) Matching(CommentFilter filter)
    {
        var parameters = new List<SqliteParameter>();
        string Add(SqliteParameter parameter)
        {
            parameters.Add(parameter);
            return Sql.ParameterName(parameters.Count);
        }
        var where = "e.lifecycle = 'active' AND (e.created_in IS NULL" + (filter.Layer is { } layer ? $" OR e.created_in = {Add(Sql.Uuid(layer))})" : ")");
        if (filter.Sites is { } sites)
        {
            where += $" AND (c.site_id IS NULL OR c.site_id IN (SELECT value FROM json_each({Add(Sql.TextArray(sites))})))";
        }
        if (filter.Site is { } site)
        {
            where += $" AND (c.site_id = {Add(Sql.Text(site))} OR c.site_id IS NULL)";
        }
        if (filter.Entries is { } entries)
        {
            where += $" AND c.entry_id IN (SELECT value FROM json_each({Add(Sql.UuidArray(entries))}))";
        }
        if (filter.Ids is { } ids)
        {
            where += $" AND c.id IN (SELECT value FROM json_each({Add(Sql.UuidArray(ids))}))";
        }
        if (filter.Resolved is { } resolved)
        {
            where += resolved ? " AND c.resolved_at IS NOT NULL" : " AND c.resolved_at IS NULL";
        }
        if (filter.FixedIn is { } changeset)
        {
            where += $" AND c.fixed_in = {Add(Sql.Uuid(changeset))}";
        }
        return (where, parameters);
    }

    public async ValueTask<IReadOnlyList<CommentRow>> ListCommentsAsync(CommentFilter filter, CommentPosition? after, int limit, CancellationToken ct)
    {
        var (sql, parameters) = ListSql(filter, after, limit);
        return await ListAsync(sql, MapComment, ct, [.. parameters]).ConfigureAwait(false);
    }

    internal static (string Sql, List<SqliteParameter> Parameters) ListSql(CommentFilter filter, CommentPosition? after, int limit)
    {
        var (where, parameters) = Matching(filter);
        if (after is not null)
        {
            var at = parameters.Count;
            where += $" AND (c.entry_id, c.created_at, c.id) > (${at + 1}, ${at + 2}, ${at + 3})";
            parameters.AddRange([Sql.Uuid(after.EntryId), Sql.Time(after.CreatedAt), Sql.Uuid(after.Id)]);
        }
        parameters.Add(Sql.Int(limit));
        return ($"SELECT {CommentColumns} FROM comments c JOIN entries e ON e.id = c.entry_id WHERE {where} ORDER BY c.entry_id, c.created_at, c.id LIMIT ${parameters.Count}", parameters);
    }

    public async ValueTask<int> CountCommentsAsync(CommentFilter filter, CancellationToken ct)
    {
        var (where, parameters) = Matching(filter);
        return (await ListAsync($"SELECT count(*) FROM comments c JOIN entries e ON e.id = c.entry_id WHERE {where}", r => r.GetInt32(0), ct, [.. parameters]).ConfigureAwait(false))[0];
    }

    public async ValueTask<IReadOnlyList<CommentReplyRow>> GetCommentRepliesAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken ct) =>
        commentIds.Count == 0 ? [] : await ListAsync("SELECT id, comment_id, body, author, agent, created_at FROM comment_replies WHERE comment_id IN (SELECT value FROM json_each($1)) ORDER BY comment_id, created_at, id",
            r => new CommentReplyRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetActor(3), r.GetBoolean(4), r.GetTime(5)), ct, Sql.UuidArray(commentIds)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyDictionary<Guid, long>> GetCommentReplySizesAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken ct) =>
        (await ListAsync("SELECT comment_id, sum(length(body)) FROM comment_replies WHERE comment_id IN (SELECT value FROM json_each($1)) GROUP BY comment_id",
            r => (Id: r.GetGuid(0), Size: r.GetInt64(1)), ct, Sql.UuidArray(commentIds)).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Size);

    public async ValueTask<CommentRow?> GetCommentAsync(Guid id, bool lockRow, CancellationToken ct)
    {
        if (lockRow)
        {
            await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        }
        return await SingleAsync($"SELECT {CommentColumns} FROM comments c WHERE c.id = $1", MapComment, ct, Sql.Uuid(id)).ConfigureAwait(false);
    }

    public async ValueTask<int> CountOpenCommentsForUpdateAsync(Guid entryId, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return (await ListAsync("SELECT count(*) FROM comments WHERE entry_id = $1 AND resolved_at IS NULL", r => r.GetInt32(0), ct, Sql.Uuid(entryId)).ConfigureAwait(false))[0];
    }

    public async ValueTask InsertCommentAsync(CommentRow comment, CancellationToken ct)
    {
        // SQLite checks the foreign key at commit, so the one writer asks first.
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        if (await GetEntryAsync(comment.EntryId, ct).ConfigureAwait(false) is null)
        {
            throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{comment.EntryId}'.", "It was deleted for good meanwhile.");
        }
        await ExecuteAsync("INSERT INTO comments (id, entry_id, site_id, locale, path, quote, quote_before, quote_after, body, author, agent, created_at, quoted) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)",
            ct, Sql.Uuid(comment.Id), Sql.Uuid(comment.EntryId), Sql.Text(comment.SiteId), Sql.Text(comment.Locale), Sql.Text(comment.Path), Sql.Text(comment.Quote),
            Sql.Text(comment.Before), Sql.Text(comment.After), Sql.Text(comment.Body), Sql.Actor(comment.Author), Sql.Bool(comment.Agent), Sql.Time(comment.CreatedAt), Sql.Int(comment.Quoted)).ConfigureAwait(false);
    }

    public async ValueTask UpdateCommentAsync(CommentRow comment, CancellationToken ct) =>
        await ExecuteAsync("UPDATE comments SET fixed_in = $2, fixed_by = $3, fixed_agent = $4, fixed_at = $5, resolved_by = $6, resolved_at = $7 WHERE id = $1", ct,
            Sql.Uuid(comment.Id), Sql.Uuid(comment.FixedIn), OptionalActor(comment.FixedBy), Sql.Bool(comment.FixedAgent), Sql.Time(comment.FixedAt), OptionalActor(comment.ResolvedBy),
            Sql.Time(comment.ResolvedAt)).ConfigureAwait(false);

    public async ValueTask DeleteCommentAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM comments WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);

    public async ValueTask InsertCommentReplyAsync(CommentReplyRow reply, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO comment_replies (id, comment_id, body, author, agent, created_at) VALUES ($1, $2, $3, $4, $5, $6)", ct,
            Sql.Uuid(reply.Id), Sql.Uuid(reply.CommentId), Sql.Text(reply.Body), Sql.Actor(reply.Author), Sql.Bool(reply.Agent), Sql.Time(reply.CreatedAt)).ConfigureAwait(false);

    public async ValueTask DeleteCommentReplyAsync(Guid id, CancellationToken ct) =>
        await ExecuteAsync("DELETE FROM comment_replies WHERE id = $1", ct, Sql.Uuid(id)).ConfigureAwait(false);

    public async ValueTask<IReadOnlyList<CommentChange>> ResolveCommentsFixedInAsync(Guid changesetId, ActorRef by, DateTimeOffset at, CancellationToken ct)
    {
        var comments = await LockFixedInAsync(changesetId, ct).ConfigureAwait(false);
        if (comments.Count > 0)
        {
            await ExecuteAsync("UPDATE comments SET resolved_by = $2, resolved_at = $3 WHERE fixed_in = $1 AND resolved_at IS NULL", ct,
                Sql.Uuid(changesetId), Sql.Actor(by), Sql.Time(at)).ConfigureAwait(false);
        }
        return comments;
    }

    public async ValueTask<IReadOnlyList<CommentChange>> ReleaseCommentsFixedInAsync(Guid changesetId, CancellationToken ct)
    {
        var comments = await LockFixedInAsync(changesetId, ct).ConfigureAwait(false);
        if (comments.Count > 0)
        {
            await ExecuteAsync("UPDATE comments SET fixed_in = NULL, fixed_by = NULL, fixed_agent = false, fixed_at = NULL WHERE fixed_in = $1 AND resolved_at IS NULL", ct,
                Sql.Uuid(changesetId)).ConfigureAwait(false);
        }
        return comments;
    }

    private static SqliteParameter OptionalActor(ActorRef? actor) => actor is null ? Sql.Text(null) : Sql.Actor(actor);

    private async ValueTask<IReadOnlyList<CommentChange>> LockFixedInAsync(Guid changesetId, CancellationToken ct)
    {
        await Session.BecomeWriterAsync(ct).ConfigureAwait(false);
        return await ListAsync("SELECT c.id, c.entry_id, e.type, c.site_id, c.locale, c.path, e.created_in FROM comments c JOIN entries e ON e.id = c.entry_id WHERE c.fixed_in = $1 AND c.resolved_at IS NULL ORDER BY c.id",
            r => new CommentChange(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetText(3), r.GetText(4), r.GetText(5), r.GetUuid(6)), ct, Sql.Uuid(changesetId)).ConfigureAwait(false);
    }
}
