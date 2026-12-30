using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>Reading several referenced entries costs the same number of statements however many there are.</summary>
public sealed class ReferencedBatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reading_many_referenced_entries_runs_a_fixed_number_of_statements()
    {
        await using var host = await SqliteHost.StartAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            ids.Add(await host.PageAsync($"page-{i}"));
        }
        var sqlite = (SqliteStorage)host.Storage;

        async Task<long> StatementsAsync(IReadOnlyCollection<Guid> read, ReadLocaleUrls? urls = null)
        {
            var before = sqlite.StatementCount;
            var rows = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["en"], read, whole: null, urls: urls, Ct);
            var ran = sqlite.StatementCount - before;
            Assert.Equal(read.Count, rows.Count);
            return ran;
        }

        var one = await StatementsAsync([ids[0]]);
        var many = await StatementsAsync(ids);
        Assert.Equal(one, many);
        Assert.True(many <= 8, $"Reading referenced entries ran {many} statements for {ids.Count} entries");

        // With the read locale's URL asked for, still a fixed cost.
        var oneUrls = await StatementsAsync([ids[0]], new ReadLocaleUrls("nb", ["nb", "en"], null));
        var manyUrls = await StatementsAsync(ids, new ReadLocaleUrls("nb", ["nb", "en"], null));
        Assert.Equal(oneUrls, manyUrls);

        // A mix of whole and stub rows in one read.
        var mixed = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["en"], ids.Take(2).ToList(), [ids[0]], null, Ct);
        Assert.True(mixed[0].Whole);
        Assert.Equal(ids[0], mixed[0].Id);
        Assert.False(mixed[1].Whole);
        Assert.Equal(ids[1], mixed[1].Id);
        Assert.NotNull(mixed[1].DocumentJson);
    }

    [Fact]
    public async Task Shared_documents_and_repeated_ids_keep_their_order()
    {
        await using var host = await SqliteHost.StartAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await host.PageAsync($"shared-{i}"));
        }
        // Make one page's document a shared one (site_id NULL): it is found with the site's documents, with no route.
        await using (var session = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await session.BecomeWriterAsync(Ct);
            session.Db.Execute("UPDATE published_documents SET site_id = NULL WHERE entry_id = $1 AND locale = 'en'", Sql.Uuid(ids[1]));
            await session.CommitAsync(Ct);
        }
        var rows = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["en"], [ids[2], ids[1], ids[0], ids[2]], null, null, Ct);
        Assert.Equal([ids[2], ids[1], ids[0], ids[2]], rows.Select(r => r.Id));
        var shared = rows[1];
        Assert.Null(shared.SiteId);
        Assert.NotNull(shared.DocumentJson);
        Assert.Null(shared.Url);
    }

    [Fact]
    public async Task A_fallback_url_in_the_read_locale_is_found_for_many_entries()
    {
        await using var host = await SqliteHost.StartAsync(fallback: true);
        var ids = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            ids.Add(await host.PageAsync($"fallback-{i}"));
        }
        var urls = new ReadLocaleUrls("nb", ["nb", "en"], null);
        var rows = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["nb", "en"], ids, null, urls, Ct);
        Assert.Equal(ids, rows.Select(r => r.Id));
        Assert.All(rows, row =>
        {
            Assert.Equal("en", row.Locale);
            Assert.True(row.UrlInReadLocale);
            Assert.Equal("nb", row.UrlLocale);
            Assert.NotNull(row.Url);
        });
    }
}
