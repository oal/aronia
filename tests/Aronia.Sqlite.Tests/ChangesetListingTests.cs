using Aronia.Operations;
using Aronia.Sqlite;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>The changesets list filters by who reads a changeset in SQL, on 10 000 changesets through the listing's index.</summary>
public sealed class ChangesetListingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_filtered_list_on_ten_thousand_changesets_uses_the_listing_index()
    {
        await using var host = await SqliteHost.StartAsync();
        await using (var write = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await write.BecomeWriterAsync(Ct);
            write.Db.Execute("INSERT OR IGNORE INTO sites (id, config_hash, updated_at, default_locale, ordinal) VALUES ('docs', 'x', '2026-03-01T12:00:00.0000000+00:00', 'en', 1)");
            write.Db.Execute("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000)
                INSERT INTO changesets (id, title, kind, owner, state, version, created_at, updated_at)
                SELECT '01900000-0000-7000-8000-' || printf('%012d', i), 'C' || i, 'named',
                       '{"client":null,"id":"someone","kind":"user"}', 'open', 1,
                       '2026-03-01T12:00:00.0000000+00:00', '2026-03-01T12:00:00.0000000+00:00'
                FROM n
                """);
            write.Db.Execute("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000)
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT '01910000-0000-7000-8000-' || printf('%012d', i), 'landingPage',
                       CASE WHEN i % 2 = 0 THEN 'main' ELSE 'docs' END, 'active',
                       '2026-03-01T12:00:00.0000000+00:00', '{"client":null,"id":"seed","kind":"system"}'
                FROM n
                """);
            write.Db.Execute("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000)
                INSERT INTO changes (changeset_id, entry_id, locale, kind, payload, created_at, created_by)
                SELECT '01900000-0000-7000-8000-' || printf('%012d', i),
                       '01910000-0000-7000-8000-' || printf('%012d', i),
                       NULL, 'visibility', '{}', '2026-03-01T12:00:00.0000000+00:00', '{"client":null,"id":"seed","kind":"system"}'
                FROM n
                """);
            await write.CommitAsync(Ct);
        }
        var filter = new ChangesetListFilter { Audience = new ChangesetAudience(["main", ""], ActorKind.User, "main@example.com") };
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var rows = await read.Content.ListChangesetsAsync(null, null, 50, Ct, null, filter);
        Assert.Equal(50, rows.Count);
        var sql = SqliteContentStore.ListChangesetsSql(filter, byPublishAt: false);
        Microsoft.Data.Sqlite.SqliteParameter[] parameters =
        [
            Sql.NullTextArray(), Sql.Text(null), Sql.Int(50), Sql.Time(null), Sql.Uuid(null),
            Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null), Sql.Text(null),
            Sql.TextArray(filter.Audience!.Sites), Sql.Text("user"), Sql.Text("main@example.com"),
        ];
        var plan = read.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), parameters);
        Assert.True(plan.Any(step => step.Contains("changesets_listing", StringComparison.Ordinal)), string.Join("\n", plan));
    }
}
