using System.Text.Json.Nodes;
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
        // One read, in its transaction.
        Assert.Equal(3, many);

        // With the read locale's URL asked for, still a fixed cost.
        var oneUrls = await StatementsAsync([ids[0]], new ReadLocaleUrls("nb", ["nb", "en"], null));
        var manyUrls = await StatementsAsync(ids, new ReadLocaleUrls("nb", ["nb", "en"], null));
        Assert.Equal((3, 3), (oneUrls, manyUrls));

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

    [Fact]
    public async Task Only_a_seen_document_gives_its_fallback_url()
    {
        await using var host = await SqliteHost.StartAsync(fallback: true);
        Guid[] ids = [await host.PageAsync("open"), await host.PageAsync("members")];
        await using (var session = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await session.BecomeWriterAsync(Ct);
            session.Db.Execute("UPDATE published_documents SET visibility = 'members' WHERE entry_id = $1", Sql.Uuid(ids[1]));
            await session.CommitAsync(Ct);
        }
        var urls = new ReadLocaleUrls("nb", ["nb", "en"], ["public"]);
        var rows = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["nb", "en"], ids, null, urls, Ct);
        Assert.Equal([(true, "nb"), (false, "en")], rows.Select(r => (r.UrlInReadLocale, r.UrlLocale)));
        Assert.All(rows, r => Assert.NotNull(r.Url));

        // The locale's own URLs, in the order asked for and as often; none for what the reader doesn't see or isn't there.
        var found = await host.Storage.Query.GetUrlsInLocaleAsync(ReadSource.Published, "main", [ids[1], ids[0], Guid.NewGuid(), ids[0]], urls, Ct);
        Assert.Equal([ids[0], ids[0]], found.Select(u => u.EntryId));
        Assert.Equal(rows[0].Url, found[0].Path);
        found = await host.Storage.Query.GetUrlsInLocaleAsync(ReadSource.Published, "main", ids, new ReadLocaleUrls("en", ["en"], null), Ct);
        Assert.Equal(["/open", "/members"], found.Select(u => u.Path));
    }

    [Fact]
    public async Task A_trail_and_urls_in_a_locale_take_as_many_statements_however_many_there_are()
    {
        await using var host = await SqliteHost.StartAsync(fallback: true);
        var sqlite = (SqliteStorage)host.Storage;
        var pages = new List<Guid> { host.Home };
        for (var i = 1; i <= 5; i++)
        {
            pages.Add(await host.PageAsync($"level-{i}", pages[^1]));
        }
        async Task<(long Statements, IReadOnlyList<BreadcrumbRow> Trail)> TrailAsync(Guid page, bool self, bool hostUrls)
        {
            var before = sqlite.StatementCount;
            var trail = await host.Storage.Query.GetBreadcrumbsAsync(ReadSource.Published, "main", ["nb", "en"], page, self, hostUrls, Ct);
            return (sqlite.StatementCount - before, trail);
        }
        foreach (var hostUrls in new[] { false, true })
        {
            for (var depth = 0; depth < pages.Count; depth++)
            {
                var (statements, trail) = await TrailAsync(pages[depth], false, hostUrls);
                Assert.Equal(3, statements);
                Assert.Equal(pages.Take(depth), trail.Select(b => b.EntryId));
                (statements, trail) = await TrailAsync(pages[depth], true, hostUrls);
                Assert.Equal(3, statements);
                Assert.Equal(pages.Take(depth + 1), trail.Select(b => b.EntryId));
                Assert.All(trail, b => Assert.Equal((hostUrls ? "nb" : "en", true), (b.UrlLocale, b.Url is not null)));
            }
        }

        // What a stack that changes nothing says, read a page at a time.
        var stack = new StackSource([StackSource.SharedLayer]);
        foreach (var hostUrls in new[] { false, true })
        {
            Assert.Equal((await TrailAsync(pages[^1], true, hostUrls)).Trail, await host.Storage.Query.GetBreadcrumbsAsync(stack, "main", ["nb", "en"], pages[^1], true, hostUrls, Ct));
        }

        var urls = new ReadLocaleUrls("nb", ["nb", "en"], null);
        var started = sqlite.StatementCount;
        var found = await host.Storage.Query.GetUrlsInLocaleAsync(ReadSource.Published, "main", pages, urls, Ct);
        Assert.Equal((3, pages.Count), (sqlite.StatementCount - started, found.Count));
        Assert.Equal(await host.Storage.Query.GetUrlsInLocaleAsync(stack, "main", pages, urls, Ct), found);
    }

    /// <summary>The published read's one statement and the stack's several find the same.</summary>
    [Fact]
    public async Task A_stack_that_changes_nothing_reads_the_published_entries()
    {
        await using var host = await SqliteHost.StartAsync(fallback: true);
        Guid[] ids = [host.Home, await host.PageAsync("one"), Guid.NewGuid(), await host.PageAsync("two")];
        var stack = new StackSource([StackSource.SharedLayer]);
        foreach (var urls in new[] { null, new ReadLocaleUrls("nb", ["nb", "en"], ["public"]) })
        {
            foreach (var whole in new IReadOnlyCollection<Guid>?[] { null, [], [ids[1]] })
            {
                var published = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["nb", "en"], ids, whole, urls, Ct);
                var stacked = await host.Storage.Query.GetReferencedAsync(stack, "main", ["nb", "en"], ids, whole, urls, Ct);
                Assert.Equal(3, published.Count);
                Assert.Equal(stacked.Select(r => r with { PublishUntilTimes = [] }), published.Select(r => r with { PublishUntilTimes = [] }));
            }
        }
    }

    /// <summary>A connection keeps the stack of the read before, for the request's next one, and shows it to no other.</summary>
    [Fact]
    public async Task A_stack_is_put_in_the_temporary_tables_once_for_the_reads_of_a_request()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("page");
        var sqlite = (SqliteStorage)host.Storage;
        async Task<(long Statements, string? Heading)> ReadAsync(ReadSource source)
        {
            var before = sqlite.StatementCount;
            var rows = await host.Storage.Query.GetReferencedAsync(source, "main", ["en"], [page], [page], null, Ct);
            return (sqlite.StatementCount - before, (string?)JsonNode.Parse(rows.Single().DocumentJson!)!["fields"]!["heading"]);
        }
        StackSource Overlaid(string heading, int length = 0) => new([StackSource.SharedLayer])
        {
            Overlay = new StackOverlay([new OverlayDocument("main", page, "en", "landingPage", "public", false, $$$"""{"sys":{},"fields":{"heading":"{{{heading}}}","text":"{{{new string('a', length)}}}"}}""", null, 1)], []),
        };

        var plain = new StackSource([StackSource.SharedLayer]);
        await ReadAsync(plain);
        var (again, published) = await ReadAsync(plain);
        Assert.Equal("page", published);

        // Equal as a value, but other objects: each is read as itself. Emptying the tables takes three statements, the layer and the document one each.
        var (first, second) = (Overlaid("first"), Overlaid("second"));
        Assert.Equal(plain, first);
        Assert.Equal((again + 5, "first"), await ReadAsync(first));
        Assert.Equal((again, "first"), await ReadAsync(first));
        Assert.Equal((again + 5, "second"), await ReadAsync(second));
        Assert.Equal("page", (await ReadAsync(ReadSource.Published)).Heading);
        Assert.Equal((again, "second"), await ReadAsync(second));
        Assert.Equal((again + 4, published), await ReadAsync(plain));

        // A large one is taken out after each read.
        var large = Overlaid("large", 300_000);
        Assert.Equal("large", (await ReadAsync(large)).Heading);
        var db = await sqlite.Connections.RentAsync(Ct);
        Assert.True(db.HasStackTables);
        Assert.Null(db.Stack);
        Assert.Equal(0, db.Number("SELECT count(*) FROM temp.stack_overlay_documents"));
        sqlite.Connections.Return(db);
        Assert.Equal("large", (await ReadAsync(large)).Heading);
    }

    /// <summary>A read that fails closes its connection, so the next one opens the stack again.</summary>
    [Fact]
    public async Task A_stack_is_opened_again_after_a_read_that_failed()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("page");
        var stack = new StackSource([StackSource.SharedLayer]);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await host.Storage.Query.GetReferencedAsync(stack, "main", ["en"], [page], null, null, cancelled.Token));
            Assert.Single(await host.Storage.Query.GetReferencedAsync(stack, "main", ["en"], [page], null, null, Ct));
        }
    }
}
