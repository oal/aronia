using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// That a page of <c>entries.find</c> by last edit is read from an index in its order, whatever the types, and not sorted out of
/// every entry. Postgres' counterpart is <c>EntryListPlanTests</c>.
/// </summary>
public sealed class EntryListTests
{
    private const int Limit = 11;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The admin's list: a site's entries of every type, the last edited first.</summary>
    internal static EntryFindQuery Query(string? site = "main", params string[] types) => new(null, Limit)
    {
        Types = types.Length == 0 ? null : types,
        SiteId = site,
        VariantTypes = ["type0", "type1", "type2"],
        Sort = EntrySorts.UpdatedAt,
        DefaultLocales = new Dictionary<string, string> { ["main"] = "en" },
        SharedDefaultLocale = "en",
    };

    /// <summary>
    /// Published entries of ten types and one of few (<c>rare</c>), a third without a site, in the order of their numbers but edited in
    /// another, every tenth with a shared draft: the rows a list reads, as publishing would leave them.
    /// </summary>
    internal static async Task SeedAsync(SqliteHost host, int entries)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        var db = session.Db;
        db.Execute($$"""
            CREATE TEMP TABLE seed AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < {{entries}})
            SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id, printf('01990000-0000-7000-9000-%012x', n) AS version,
                   CASE WHEN n % 1000 = 1 THEN 'rare' ELSE 'type' || (n % 10) END AS type, CASE WHEN n % 3 < 2 THEN 'main' END AS site, n % 10 = 7 AS drafted,
                   strftime('%Y-%m-%dT%H:%M:%S.000000Z', 1767225600 + n, 'unixepoch') AS created, strftime('%Y-%m-%dT%H:%M:%S.000000Z', 1798761600 + (n * 7919) % 30000000, 'unixepoch') AS edited,
                   '{"kind":"user","id":"user-' || (n % 50) || '","client":null}' AS actor FROM s
            """);
        db.Execute("INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision) SELECT id, type, site, 'active', created, actor, 1 FROM seed");
        db.Execute("INSERT INTO parts (entry_id, locale, published_version_id, published_at, first_published_at, created_at, updated_at) SELECT id, '', version, edited, edited, created, edited FROM seed");
        db.Execute("INSERT INTO versions (id, entry_id, locale, number, kind, data, schema_hash, actor, created_at) SELECT version, id, '', 1, 'published', '{}', 'seed', actor, iif(drafted, created, edited) FROM seed");
        db.Execute("""
            INSERT INTO drafts (entry_id, locale, revision, data, changed_fields, bases, updated_by, updated_at)
            SELECT id, '', 1, '{}', '["heading"]', '{}', '{"kind":"user","id":"drafter","client":null}', edited FROM seed WHERE drafted
            """);
        db.Execute("""
            INSERT INTO entry_find_keys (entry_id, shared, locale, type, site_id, lifecycle, status, title_key, default_title_key, edited_at, editor)
            SELECT seed.id, v.value, '', seed.type, site, 'active', iif(drafted AND v.value, 'changed', 'published'), 'title ' || n, 'title ' || n, iif(drafted AND NOT v.value, created, edited),
                   iif(drafted AND v.value, 'drafter', 'user-' || (n % 50)) FROM seed, json_each('[1,0]') v
            """);
        db.Execute("DROP TABLE seed");
        await session.CommitAsync(Ct);
    }

    /// <summary>What a page takes, in steps, and the plan of its statement.</summary>
    internal static async Task<(int Steps, IReadOnlyList<EntryFindRow> Rows, List<string> Plan)> ReadAsync(SqliteHost host, EntryFindQuery query)
    {
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        ManyPagesTests.Steps(session.Db);
        var rows = await session.Content.FindEntriesAsync(query, Ct);
        var (sql, steps) = ManyPagesTests.Steps(session.Db).Where(s => s.Value > 0).MaxBy(s => s.Value);
        var plan = session.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), [.. Enumerable.Range(0, 64).Select(_ => Sql.Text("[]"))]);
        return (steps, rows, plan);
    }

    [Fact]
    public async Task A_page_by_last_edit_costs_what_it_holds()
    {
        await using var small = await SqliteHost.StartAsync();
        await SeedAsync(small, 1000);
        await using var large = await SqliteHost.StartAsync();
        await SeedAsync(large, 8000);
        var middle = new EntryFindPosition(DateTimeOffset.FromUnixTimeSeconds(1798761600 + 3_000_000), "", Guid.Parse("01990000-0000-7000-8000-000000000001"));
        // A changeset's view has none of the shared drafts: the published rows, beside its own entries.
        var view = Query() with { Changeset = Guid.NewGuid() };
        foreach (var (name, query) in new[]
        {
            ("the site's", Query()), ("the site's, oldest first", Query() with { Descending = false }), ("the site's, further on", Query() with { After = middle }),
            ("every site's", Query(site: null)), ("a limited grant's", Query(site: null) with { ReadableSites = ["main"] }), ("a changeset's", view),
            ("one type's", Query("main", "type1")), ("a rare type's", Query(site: null, "rare")), ("some types'", Query("main", "type1", "type2", "type4")),
            ("rare types'", Query(site: null, "rare", "none")),
        })
        {
            var (few, _, _) = await ReadAsync(small, query);
            var (many, rows, plan) = await ReadAsync(large, query);
            Assert.True(rows.Count == (name.Contains("rare", StringComparison.Ordinal) ? 8 : Limit), $"{name}: {rows.Count} rows");
            Assert.True(many < Math.Max(few, 1000) * 3 / 2, $"{name}: {few} steps over 1 000 entries, {many} over 8 000\n{string.Join('\n', plan)}");
        }
    }

    [Fact]
    public async Task A_list_of_every_type_reads_the_index_of_the_view_by_last_edit()
    {
        await using var host = await SqliteHost.StartAsync();
        var (_, _, plan) = await ReadAsync(host, Query());
        Assert.Contains(plan, step => step.Contains("COVERING INDEX entry_find_keys_view_edited (lifecycle=? AND shared=?)", StringComparison.Ordinal));
        // For some types that index would pass over the others' rows, all of them when the types have few entries.
        (_, _, plan) = await ReadAsync(host, Query("main", "type1", "type2"));
        Assert.Contains(plan, step => step.Contains("entry_find_keys_edited (type=? AND lifecycle=? AND shared=? AND locale=?", StringComparison.Ordinal));
    }

    /// <summary>The page is the one every entry sorted gives, with each entry's last edit: its shared draft's, else its published version's.</summary>
    [Fact]
    public async Task A_page_has_each_entrys_last_edit()
    {
        await using var host = await SqliteHost.StartAsync();
        await SeedAsync(host, 1000);
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var expected = session.Db.List(
            """
            SELECT e.id, coalesce(d.updated_at, v.created_at), coalesce(d.updated_by, v.actor) FROM entries e JOIN versions v ON v.entry_id = e.id LEFT JOIN drafts d ON d.entry_id = e.id
            WHERE e.site_id = 'main' AND v.schema_hash = 'seed' ORDER BY 2 DESC, 1 DESC
            """, r => (Id: r.GetGuid(0), At: r.GetTime(1), By: r.GetActor(2)));
        foreach (var sort in new[] { EntrySorts.UpdatedAt, EntrySorts.CreatedAt, EntrySorts.Title })
        {
            var rows = await session.Content.FindEntriesAsync(Query() with { Sort = sort, Limit = 1000 }, Ct);
            var seeded = rows.Where(r => r.Id.ToString().StartsWith("01990000", StringComparison.Ordinal)).Select(r => (r.Id, At: r.LastEditAt, By: r.LastEditBy)).ToList();
            Assert.Equal(expected.OrderBy(e => e.Id), seeded.OrderBy(e => e.Id));
            if (sort == EntrySorts.UpdatedAt)
            {
                Assert.Equal(expected, seeded);
                Assert.Contains(seeded, r => r.By.Id == "drafter");
            }
        }
    }
}
