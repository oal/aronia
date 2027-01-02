using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>That the comments on the entries a page shows are found by index. Postgres' counterpart is in <c>CommentReviewTests</c>.</summary>
public sealed class CommentListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("main")]
    public async Task Two_hundred_entries_comments_are_found_by_index(string? site)
    {
        await using var host = await SqliteHost.StartAsync();
        await EntryListTests.SeedAsync(host, 5000);
        await using (var write = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await write.BecomeWriterAsync(Ct);
            write.Db.Execute("""
                INSERT INTO comments (id, entry_id, site_id, body, author, agent, created_at)
                SELECT printf('01990000-0000-7000-a000-%011x%d', e.rowid, n.value), e.id, e.site_id, 'Shorter.', e.created_by, 0, e.created_at FROM entries e, json_each('[1,2,3,4]') n
                """);
            await write.CommitAsync(Ct);
        }
        var entries = Enumerable.Range(1, 200).Select(n => Guid.Parse($"01990000-0000-7000-8000-{n * 20:x12}")).ToList();
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var filter = new CommentFilter(null, null) { Entries = entries, Resolved = false, Site = site };
        ManyPagesTests.Steps(session.Db);
        Assert.Equal(101, (await session.Content.ListCommentsAsync(filter, null, 101, Ct)).Count);
        // A scan of the 20,000 takes at least a step for each.
        Assert.InRange(ManyPagesTests.Steps(session.Db).Values.Sum(), 1, 15_000);
        Assert.InRange(await session.Content.CountCommentsAsync(filter, Ct), 400, 800);
        var (sql, parameters) = SqliteContentStore.ListSql(filter, null, 101);
        var plan = string.Join('\n', session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), [.. parameters]));
        Assert.Contains("SEARCH c USING INDEX comments_open_entry (entry_id=?", plan, StringComparison.Ordinal);
    }
}
