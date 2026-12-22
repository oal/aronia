using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Statistics;
using Aronia.Testing;
using static Aronia.IntegrationTests.Statistics.Stats;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>What the numbers say about pages: one entry's (<c>statistics.entry</c>) and a site's (<c>statistics.pages</c>).</summary>
public sealed class StatisticsPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<JsonNode> EntryAsync(AroniaTestHost host, string entry, string query = "") => ReadAsync(host, $"entries/{entry}", query);

    private static async Task PublishAgainAsync(AroniaTestHost host, string entry, string field, JsonNode value, string? locale = null)
    {
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["locale"] = locale, ["set"] = new JsonObject { [field] = value } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
    }

    private static int[] Series(JsonNode node, string name) => [.. node[name]!.AsArray().Select(v => (int)v!)];

    private static List<string> Slugs(JsonNode list, IReadOnlyDictionary<string, string> names) => [.. list["items"]!.AsArray().Select(i => names[(string)i!["entry"]!["id"]!])];

    [Fact]
    public async Task An_entry_has_its_views_publishes_fetches_and_searches()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var other = await PageAsync(host, "other", home);
        await CountAsync(host, [View(home), .. Fetch(home, SearchBot).Times(2), Fetch(other, "PerplexityBot/1.0"), .. Searched("rare").Times(2), Click("rare", home)]);
        host.Clock.Advance(TimeSpan.FromDays(2));
        await PublishAgainAsync(host, home, "heading", "Changed");
        var changed = host.Clock.GetUtcNow();
        await CountAsync(host, [.. View(home).Times(3), View(home, entrance: false), .. Fetch(home).Times(4), Fetch(home, ClaudeUser), Fetch(home, GoogleBot),
            .. Searched("holiday").Times(5), .. Click("holiday", home).Times(2), .. Searched("leave").Times(4), .. Click("leave", home).Times(3), Click("leave", other)]);

        var entry = await EntryAsync(host, home, "days=7");
        Assert.Equal(("main", home, "Changed", "/", "en"),
            ((string?)entry["site"], (string?)entry["entry"]!["id"], (string?)entry["entry"]!["title"], (string?)entry["entry"]!["url"], (string?)entry["entry"]!["locale"]));
        Assert.Equal((5, 4, 7), ((int)entry["views"]!, (int)entry["entrances"]!, (int)entry["fetches"]!));
        Assert.Equal([0, 0, 0, 0, 1, 0, 4], Series(entry, "viewSeries"));
        Assert.Equal([0, 0, 0, 0, 2, 0, 5], Series(entry, "fetchSeries"));
        Assert.Equal((1, 2, 4), ((int)entry["fetchesByKind"]!["person"]!, (int)entry["fetchesByKind"]!["aiSearch"]!, (int)entry["fetchesByKind"]!["training"]!));
        Assert.Equal(changed, DateTimeOffset.Parse((string)entry["published"]!, null));
        Assert.Equal([changed.AddDays(-2), changed], entry["publishes"]!.AsArray().Select(p => DateTimeOffset.Parse((string)p!["at"]!, null)));
        // AI search bots that came to the site first, also one that never fetched this page; never a search engine's.
        Assert.Equal(["OAI-SearchBot:aiSearch:2:before", "PerplexityBot:aiSearch:0:never", "GPTBot:training:4:after", "Claude-User:person:1:after"],
            entry["bots"]!.AsArray().Select(b => $"{b!["bot"]}:{b["kind"]}:{b["fetches"]}:{b["since"]}"));
        Assert.Null(entry["bots"]![1]!["lastFetched"]);
        Assert.Equal(changed.AddDays(-2), DateTimeOffset.Parse((string)entry["bots"]![0]!["lastFetched"]!, null));
        // A term searched for too few times isn't shown here either.
        Assert.Equal(["leave:3", "holiday:2"], entry["searches"]!.AsArray().Select(s => $"{s!["term"]}:{s["clicks"]}"));
        Assert.Equal(28, Series(await EntryAsync(host, home), "viewSeries").Length);

        // What is past the period stays the last time a bot came.
        host.Clock.Advance(TimeSpan.FromDays(8));
        var later = await EntryAsync(host, home, "days=7");
        Assert.Equal((0, 0), ((int)later["views"]!, (int)later["fetches"]!));
        Assert.Empty(later["publishes"]!.AsArray());
        Assert.Equal("0:before", $"{later["bots"]![0]!["fetches"]}:{later["bots"]![0]!["since"]}");
    }

    [Fact]
    public async Task An_unpublished_or_deleted_entry_keeps_its_numbers()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var page = await PageAsync(host, "gone", home);
        await CountAsync(host, [.. View(page).Times(3), Fetch(page, SearchBot)]);
        (await host.Authoring.PostConfirmed($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        foreach (var deleted in new[] { false, true })
        {
            if (deleted)
            {
                (await host.Authoring.PostConfirmed($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
            }
            var entry = await EntryAsync(host, page);
            Assert.Equal((3, 1), ((int)entry["views"]!, (int)entry["fetches"]!));
            Assert.Null(entry["published"]);
            Assert.Equal((null, null, "landingPage"), ((string?)entry["entry"]!["title"], (string?)entry["entry"]!["url"], (string?)entry["entry"]!["type"]));
            Assert.Null(entry["bots"]![0]!["since"]);
            Assert.NotNull(entry["bots"]![0]!["lastFetched"]);
            Assert.Equal(1, (await ReadAsync(host, "pages"))["counts"]!["all"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task What_there_is_no_entry_for_isnt_found_and_a_type_without_pages_has_zeros()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        (await host.Authoring.GetJson($"statistics/entries/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"statistics/entries/{home}?site=docs")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.GetJson($"statistics/entries/{home}?days=8")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson($"statistics/entries/{home}?locale=nb")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var draft = Guid.Parse((string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "A page to come" })).Expect(HttpStatusCode.Created).Json["id"]!);
        var body = Entries.LandingPage("to-come", site: "main", parent: home);
        body["changeset"] = draft;
        (await host.Authoring.GetJson($"statistics/entries/{await Entries.CreateAsync(host, body)}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");

        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // A shared entry is on every site.
        (await host.Authoring.GetJson($"statistics/entries/{author}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var entry = await EntryAsync(host, author, "site=main");
        Assert.Equal((0, 0, 0), ((int)entry["views"]!, (int)entry["fetches"]!, entry["bots"]!.AsArray().Count));
        Assert.Equal((28, null, null), (Series(entry, "viewSeries").Length, (string?)entry["entry"]!["url"], (string?)entry["change"]));
        // By its address, as any reference.
        Assert.Equal(home, (string?)(await EntryAsync(host, Uri.EscapeDataString("https://www.example.com/")))["entry"]!["id"]);
    }

    [Fact]
    public async Task An_entry_in_several_locales_has_them_together_or_one_by_one()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostConfirmed($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        await CountAsync(host, new[]
        {
            View(root), View(root, locale: "nb"), View(root, locale: "nb"), Fetch(root, SearchBot), Fetch(root, SearchBot, "nb"),
        }.Select(e => e.On("docs", "docs.example.com")));
        host.Clock.Advance(TimeSpan.FromHours(2));
        await PublishAgainAsync(host, root, "heading", "Hjem", "nb");

        async Task<(int Views, string Bot, int Publishes, string? Locale)> SeenAsync(string query, string at = "")
        {
            var entry = await EntryAsync(host, root + at, query);
            return ((int)entry["views"]!, $"{entry["bots"]![0]!["fetches"]}:{entry["bots"]![0]!["since"]}", entry["publishes"]!.AsArray().Count, (string?)entry["entry"]!["locale"]);
        }
        Assert.Equal((3, "2:before", 2, "en"), await SeenAsync(""));
        var english = await SeenAsync("locale=en");
        Assert.Equal((1, "1:after", "en"), (english.Views, english.Bot, english.Locale));
        Assert.Equal((2, "1:before", 2, "nb"), await SeenAsync("locale=nb"));
        Assert.Equal((2, "1:before", 2, "nb"), await SeenAsync("", ":nb"));

        // What the locales share changes the page in each of them.
        host.Clock.Advance(TimeSpan.FromHours(1));
        await CountAsync(host, [Fetch(root, SearchBot, "nb").On("docs", "docs.example.com")]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await PublishAgainAsync(host, root, "publishedOn", "2027-04-01");
        Assert.Equal("1:before", (await SeenAsync("locale=en")).Bot);
        Assert.Equal("2:before", (await SeenAsync("locale=nb")).Bot);
        Assert.Equal(2, (await ReadAsync(host, "pages", "site=docs&filter=changedSinceAiSearch"))["items"]!.AsArray().Count);

        // A grant for one locale has that one's.
        var limited = Limited(host, new GrantLimits { Locales = ["nb"] });
        var seen = await host.Executor.ExecuteAsync(new GetEntryStatistics { Entry = Guid.Parse(root) }, new ExecutionOptions(limited), Ct);
        Assert.Equal((2, "nb"), (seen.Views, seen.Entry.Locale));
        Assert.Equal("missingPermission", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new GetEntryStatistics { Entry = Guid.Parse(root), Locale = "en" }, new ExecutionOptions(limited), Ct))).Problem.Reason);
        var pages = await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "docs" }, new ExecutionOptions(limited), Ct);
        Assert.Equal("nb", Assert.Single(pages.Items).Entry.Locale);
        Assert.Null(pages.Counts);
    }

    [Fact]
    public async Task Pages_are_listed_most_read_first_then_by_title_a_page_at_a_time()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home", heading: "Home");
        var names = new Dictionary<string, string> { [home] = "home" };
        foreach (var (slug, heading) in new[] { ("d", "delta"), ("b", "Beta"), ("a", "alpha"), ("c", "Charlie"), ("e", "Beta") })
        {
            names[await PageAsync(host, slug, home, heading: heading)] = slug;
        }
        var ids = names.ToDictionary(n => n.Value, n => n.Key);
        await Entries.CreateAsync(host, Entries.LandingPage("draft", site: "main", parent: home));
        await CountAsync(host, [.. View(ids["c"]).Times(3), .. View(ids["d"]).Times(2), .. View(ids["a"]).Times(2), .. Fetch(ids["b"]).Times(2), Fetch(ids["d"], SearchBot), .. Fetch(ids["e"], GoogleBot).Times(9)]);

        var all = await ReadAsync(host, "pages");
        // The same title: by id.
        string[] twins = [.. new[] { "b", "e" }.OrderBy(s => ids[s], StringComparer.Ordinal)];
        Assert.Equal(["c", "a", "d", .. twins, "home"], Slugs(all, names));
        Assert.Equal((6, 0), ((int)all["counts"]!["all"]!, (int)all["counts"]!["readLess"]!));
        Assert.Null(all["cursor"]);
        var delta = all["items"]![2]!;
        Assert.Equal((2, 1, 28, "OAI-SearchBot"), ((int)delta["views"]!, (int)delta["fetches"]!, Series(delta, "viewSeries").Length, (string?)delta["lastAiSearchFetch"]!["bot"]));
        Assert.Equal(2, Series(delta, "viewSeries")[^1]);
        Assert.Null(all["items"]![3]!["lastAiSearchFetch"]);
        Assert.Equal(["b", "d", "a", "e", "c", "home"], Slugs(await ReadAsync(host, "pages", "site=main&sort=fetches"), names));

        foreach (var sort in new[] { "views", "fetches" })
        {
            var whole = Slugs(await ReadAsync(host, "pages", $"site=main&sort={sort}"), names);
            foreach (var limit in new[] { 1, 2, 4 })
            {
                var walked = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await ReadAsync(host, "pages", $"site=main&sort={sort}&limit={limit}" + (cursor is null ? "" : "&cursor=" + cursor));
                    walked.AddRange(Slugs(page, names));
                    Assert.Equal(6, (int)page["counts"]!["all"]!);
                    cursor = (string?)page["cursor"];
                }
                while (cursor is not null && walked.Count < 10);
                Assert.Equal(whole, walked);
            }
        }
        var first = (string)(await ReadAsync(host, "pages", "site=main&limit=2"))["cursor"]!;
        foreach (var query in new[] { "site=main&sort=fetches", "site=main&filter=rising", "site=main&days=7", "site=docs" })
        {
            (await host.Authoring.GetJson($"statistics/pages?{query}&cursor={first}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
        foreach (var query in new[] { "sort=titles", "filter=some", "filter=readLess&days=90", "limit=101", "locale=nb" })
        {
            (await host.Authoring.GetJson($"statistics/pages?site=main&{query}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        }
    }

    [Fact]
    public async Task Filters_find_what_changed_and_count_it()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var names = new Dictionary<string, string> { [home] = "home" };
        foreach (var slug in new[] { "up", "down", "little", "same", "less" })
        {
            names[await PageAsync(host, slug, home)] = slug;
        }
        var ids = names.ToDictionary(n => n.Value, n => n.Key);
        async Task<List<string>> FilterAsync(string filter, int days = 7) => [.. Slugs(await ReadAsync(host, "pages", $"site=main&filter={filter}&days={days}"), names).Order(StringComparer.Ordinal)];

        // Every day of two weeks: views before and after, and fetches.
        for (var day = 0; day < 14; day++)
        {
            var now = day >= 7;
            await CountAsync(host, [.. View(ids["up"]).Times(now ? 6 : 4), .. View(ids["down"]).Times(now ? 3 : 5), .. View(ids["little"]).Times(now ? 2 : 1), .. View(ids["same"]).Times(4),
                .. View(ids["less"]).Times(now ? 2 : 4), .. Fetch(ids["less"]).Times(3), .. Fetch(ids["down"]).Times(now ? 1 : 3)]);
            if (day < 13)
            {
                Assert.Empty(await FilterAsync("rising"));
                host.Clock.Advance(TimeSpan.FromDays(1));
            }
        }
        // Seven a week are too few to say anything about.
        Assert.Equal(["up"], await FilterAsync("rising"));
        Assert.Equal(["down", "less"], await FilterAsync("falling"));
        Assert.Equal(["less"], await FilterAsync("readLess"));
        Assert.Empty(await FilterAsync("rising", 28));
        // Published thirteen days ago, and no AI search bot ever came.
        Assert.Equal(6, (await FilterAsync("neverFetchedByAiSearch")).Count);
        var up = (await ReadAsync(host, "pages", "site=main&filter=rising&days=7"))["items"]![0]!;
        Assert.Equal((42, 0.5), ((int)up["views"]!, (double)up["change"]!));

        await CountAsync(host, [Fetch(ids["up"], SearchBot), Fetch(ids["same"], SearchBot)]);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await PublishAgainAsync(host, ids["same"], "heading", "Changed");
        Assert.Equal(["same"], await FilterAsync("changedSinceAiSearch"));
        Assert.Equal(["down", "home", "less", "little"], await FilterAsync("neverFetchedByAiSearch"));
        var counts = (await ReadAsync(host, "pages", "site=main&days=7&filter=rising"))["counts"]!;
        Assert.Equal("""{"all":6,"rising":1,"falling":2,"changedSinceAiSearch":1,"neverFetchedByAiSearch":4,"notUpdated":0,"readLess":1}""", counts.ToJsonString());
        Assert.Null((await ReadAsync(host, "pages", "site=main&days=90"))["counts"]!["readLess"]);

        host.Clock.Advance(TimeSpan.FromDays(364));
        Assert.Equal(["down", "home", "less", "little", "up"], await FilterAsync("notUpdated"));
    }

    [Fact]
    public async Task A_limited_grant_goes_through_the_pages_in_order_and_keeps_its_own()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var blog = await PageAsync(host, "blog", home);
        var mine = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            // Every third page is in the blog.
            var page = await PageAsync(host, $"page-{i}", i % 3 == 2 ? blog : home);
            await CountAsync(host, View(page).Times(20 - i));
            if (i % 3 == 2)
            {
                mine.Add(page);
            }
        }
        mine.Add(blog);
        host.Services.GetRequiredService<StatisticsReads>().MostPagesRead = 4;
        var actor = Limited(host, new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) });
        foreach (var limit in new[] { 1, 2, 50 })
        {
            var walked = new List<string>();
            string? cursor = null;
            var calls = 0;
            do
            {
                var page = await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "main", Limit = limit, Cursor = cursor }, new ExecutionOptions(actor), Ct);
                Assert.Null(page.Counts);
                Assert.True(page.Items.Count <= limit);
                walked.AddRange(page.Items.Select(i => i.Entry.Id.ToString()));
                cursor = page.Cursor;
                calls++;
            }
            while (cursor is not null && calls < 20);
            Assert.Equal(mine, walked);
        }
        var own = await host.Executor.ExecuteAsync(new GetEntryStatistics { Entry = Guid.Parse(mine[0]) }, new ExecutionOptions(actor), Ct);
        Assert.Equal(18, own.Views);
        Assert.Equal("missingPermission", (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new GetEntryStatistics { Entry = Guid.Parse(home) }, new ExecutionOptions(actor), Ct))).Problem.Reason);
        // The whole site by its limit has the counts too.
        Assert.Equal(11, (await host.Executor.ExecuteAsync(new GetPageStatistics { Site = "main" }, new ExecutionOptions(Limited(host, new GrantLimits { Site = "main" })), Ct)).Counts!.All);
    }
}
