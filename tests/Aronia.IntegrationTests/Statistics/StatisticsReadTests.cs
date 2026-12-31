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

/// <summary>What the numbers say (docs/spec/10-platform.md#statistics, docs/spec/09-security.md#statistics): days, changes, lists and their cursors, and who may read them.</summary>
public sealed class StatisticsReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<string>> TermsAsync(AroniaTestHost host, string query) =>
        [.. (await ReadAsync(host, "searches", query))["items"]!.AsArray().Select(s => $"{s!["term"]}:{s["searches"]}")];

    private static async Task<List<string>> PathsAsync(AroniaTestHost host, string query) =>
        [.. (await ReadAsync(host, "missing", query))["items"]!.AsArray().Select(s => $"{(string?)s!["locale"]}{s["path"]}:{s["requests"]}")];

    [Fact]
    public async Task Days_are_utc_and_every_one_of_the_period_is_there()
    {
        await using var host = await StartAsync(start: new DateTimeOffset(2027, 3, 1, 23, 59, 50, TimeSpan.Zero));
        var home = await PageAsync(host, "home");
        var empty = await ReadAsync(host, "site");
        Assert.Null(empty["collecting"]!["off"]);
        Assert.Equal((true, true, null, null), ((bool)empty["collecting"]!["on"]!, (bool)empty["collecting"]!["people"]!["on"]!, (string?)empty["collecting"]!["people"]!["since"], (string?)empty["change"]));

        await CountAsync(host, [.. View(home).Times(2), Fetch(home, GoogleBot)]);
        host.Clock.Advance(TimeSpan.FromSeconds(20));
        await CountAsync(host, [.. View(home, entrance: false).Times(3), .. Fetch(home).Times(2)]);

        var site = await ReadAsync(host, "site", "site=main&days=7");
        Assert.Equal(("2027-02-24", "2027-03-02"), ((string?)site["from"], (string?)site["to"]));
        Assert.Equal([0, 0, 0, 0, 0, 2, 3], site["viewSeries"]!.AsArray().Select(v => (int)v!));
        Assert.Equal((5, 2), ((int)site["views"]!, (int)site["entrances"]!));
        // Search engines' crawlers aren't AI.
        Assert.Equal([0, 0, 0, 0, 0, 0, 2], site["fetchSeries"]!.AsArray().Select(v => (int)v!));
        Assert.Equal(("2027-03-01", "2027-03-02"), ((string?)site["collecting"]!["people"]!["since"], (string?)site["collecting"]!["people"]!["last"]));
        Assert.Null(site["collecting"]!["search"]!["since"]);
        Assert.Equal(28, (await ReadAsync(host, "site"))["viewSeries"]!.AsArray().Count);
        host.Clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(3, (int)(await ReadAsync(host, "site", "site=main&days=7"))["views"]!);
    }

    [Fact]
    public async Task A_change_compares_whole_days_with_a_period_counted_all_through()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        for (var day = 0; day < 14; day++)
        {
            var views = day < 7 ? 10 : day < 13 ? 15 : 1;
            await CountAsync(host, [.. View(home).Times(views), .. Fetch(home).Times(day < 7 ? 4 : 2), .. day == 8 ? Fetch(home, ClaudeUser).Times(3) : []]);
            var change = (await ReadAsync(host, "site", "site=main&days=7"))["change"];
            if (day < 13)
            {
                Assert.Null(change);
                host.Clock.Advance(TimeSpan.FromDays(1));
            }
        }
        var site = await ReadAsync(host, "site", "site=main&days=7");
        // Today has only begun, and isn't a fall.
        Assert.Equal(0.5, (double)site["change"]!);
        Assert.Equal(Math.Round((15 / 6d / 4) - 1, 4), (double)site["fetchesChange"]!);
        Assert.Null((await ReadAsync(host, "site"))["change"]);
        var bots = (await ReadAsync(host, "bots", "site=main&days=7"))["kinds"]!.AsArray();
        Assert.Equal(["person", "aiSearch", "training", "search", "other"], bots.Select(k => (string?)k!["kind"]));
        var gpt = Assert.Single(bots[2]!["bots"]!.AsArray())!;
        Assert.Equal(("GPTBot", 14, -0.5), ((string?)gpt["bot"], (int)gpt["fetches"]!, (double)gpt["change"]!));
        Assert.Equal((string?)site["to"], (string?)gpt["lastDay"]);
        var claude = Assert.Single(bots[0]!["bots"]!.AsArray())!;
        Assert.Null(claude["change"]);
        Assert.NotEqual((string?)site["to"], (string?)claude["lastDay"]);
    }

    [Fact]
    public async Task A_bot_moved_to_another_kind_takes_its_old_numbers_along()
    {
        var host = await StartAsync();
        try
        {
            var home = await PageAsync(host, "home");
            await CountAsync(host, [.. Fetch(home).Times(2), Fetch(home, "examplebot/1.0 (+https://example.com)")]);
            host = await host.RestartAsync(new Dictionary<string, string?>
            {
                ["Aronia:Statistics:KnownBots:GPTBot:Kind"] = "search", ["Aronia:Statistics:KnownBots:examplebot:Kind"] = "aiSearch",
            });
            await CountAsync(host, [Fetch(home, "examplebot/1.0 (+https://example.com)")]);
            var bots = (await ReadAsync(host, "bots"))["kinds"]!.AsArray();
            Assert.Equal([0, 1, 0, 2, 1], bots.Select(k => (int)k!["fetches"]!));
            Assert.Equal("examplebot", (string?)bots[1]!["bots"]![0]!["bot"]);
            Assert.Equal(1, (int)(await ReadAsync(host, "site"))["fetches"]!);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Searches_are_listed_most_first_a_page_at_a_time()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        var about = await PageAsync(host, "about", home);
        var contact = await PageAsync(host, "contact", home);
        var gone = await PageAsync(host, "gone", home);
        await CountAsync(host, [.. Searched("a", 0).Times(9), .. Searched("d").Times(8), .. Searched("b: c").Times(8), .. Searched("e", 0).Times(4), .. Searched("f", 0).Times(3),
            .. Searched("rare").Times(2), Searched("rarer"),
            .. Click("d", home).Times(3), Click("d", about), .. Click("d", contact).Times(2), .. Click("d", gone).Times(5)]);
        (await host.Authoring.PostConfirmed($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);

        var all = await ReadAsync(host, "searches");
        Assert.Equal(["a:9", "b: c:8", "d:8", "e:4", "f:3"], await TermsAsync(host, "site=main"));
        Assert.Equal((3, 0), ((int)all["hidden"]!["searches"]!, (int)all["other"]!["searches"]!));
        Assert.Null(all["cursor"]);
        var d = all["items"]![2]!;
        Assert.Equal((5, 0, 11, 1.0), ((int)d["results"]!, (int)d["withoutResults"]!, (int)d["clicks"]!, (double)d["clickRate"]!));
        Assert.Equal([$"{home}:3", $"{contact}:2", $"{about}:1"], d["entries"]!.AsArray().Select(e => $"{e!["entry"]!["id"]}:{e["clicks"]}"));
        var entry = d["entries"]![2]!["entry"]!;
        Assert.Equal(("landingPage", "en", "Heading about", "/about"), ((string?)entry["type"], (string?)entry["locale"], (string?)entry["title"], (string?)entry["url"]));

        var terms = new List<string>();
        string? cursor = null;
        for (var page = 0; page == 0 || cursor is not null; page++)
        {
            var list = await ReadAsync(host, "searches", "site=main&limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            terms.AddRange(list["items"]!.AsArray().Select(s => (string)s!["term"]!));
            cursor = (string?)list["cursor"];
            Assert.True(page < 3);
        }
        Assert.Equal(["a", "b: c", "d", "e", "f"], terms);
        Assert.Equal(["a:9", "e:4", "f:3"], await TermsAsync(host, "site=main&filter=withoutResults"));
        // What the latest search gave decides.
        host.Clock.Advance(TimeSpan.FromDays(1));
        await CountAsync(host, [Searched("a", 2), Searched("d", 0)]);
        Assert.Equal(["d:9", "e:4", "f:3"], await TermsAsync(host, "site=main&filter=withoutResults"));
    }

    [Fact]
    public async Task Few_clicks_are_a_tenth_of_ten_searches_or_more()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. Searched("one in ten").Times(10), Click("one in ten", home), .. Searched("two in ten").Times(10), .. Click("two in ten", home).Times(2),
            .. Searched("nine").Times(9), .. Searched("nothing", 0).Times(30), .. Searched("none").Times(40)]);
        Assert.Equal(["none:40", "one in ten:10"], await TermsAsync(host, "site=main&filter=fewClicks"));
    }

    [Fact]
    public async Task A_cursor_is_for_the_list_and_the_day_it_was_given()
    {
        await using var host = await StartAsync();
        await CountAsync(host, [.. Enumerable.Range(0, 4).SelectMany(i => Searched($"term {i}").Times(3)), .. Enumerable.Range(0, 4).Select(i => Missing($"/gone-{i}"))]);
        foreach (var (list, input, other) in new[] { ("searches", "site=main&limit=2", "site=main&limit=2&filter=withoutResults"), ("missing", "site=main&limit=2", "site=main&limit=2&by=bots") })
        {
            var cursor = (string)(await ReadAsync(host, list, input))["cursor"]!;
            async Task RefusedAsync(string query) =>
                (await host.Authoring.GetJson($"statistics/{list}?{query}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
            await ReadAsync(host, list, $"{input}&cursor={cursor}");
            // Another size is the same list.
            await ReadAsync(host, list, $"site=main&limit=3&cursor={cursor}");
            await RefusedAsync($"{other}&cursor={cursor}");
            await RefusedAsync($"{input}&days=7&cursor={cursor}");
            await RefusedAsync($"{input}&cursor={(cursor[0] == 'A' ? 'B' : 'A')}{cursor[1..]}");
            await RefusedAsync($"{input}&cursor={cursor[..^2]}");
            await RefusedAsync($"{input}&cursor=no-cursor");
            await RefusedAsync($"{input}&cursor=%C3%B8");
            host.Clock.Advance(TimeSpan.FromDays(1));
            await RefusedAsync($"{input}&cursor={cursor}");
        }
    }

    [Fact]
    public async Task A_missing_address_is_off_the_list_once_it_leads_somewhere()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. Missing("/old").Times(4), .. Missing("/older").Times(3), .. Missing("/about").Times(2), Missing("/private"), FetchMissing("/old"), .. FetchMissing("/old", SearchBot).Times(2), FetchMissing("/feed")]);
        Assert.Equal(["/old:4", "/older:3", "/about:2", "/private:1"], await PathsAsync(host, "site=main"));
        Assert.Equal(["/old:3", "/feed:1"], await PathsAsync(host, "site=main&by=bots"));
        var asked = (await ReadAsync(host, "missing", "site=main&by=bots"))["items"]![0]!["bots"]!.AsArray();
        Assert.Equal(["OAI-SearchBot/aiSearch:2", "GPTBot/training:1"], asked.Select(b => $"{b!["bot"]}/{b["kind"]}:{b["requests"]}"));

        await PageAsync(host, "about", home);
        var secret = await PageAsync(host, "private", home);
        (await host.Authoring.PostConfirmed($"entries/{secret}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"entries/{secret}/publish")).Expect(HttpStatusCode.OK);
        await RedirectAsync(host, "/old", home);
        Assert.Equal(["/older:3"], await PathsAsync(host, "site=main"));
        Assert.Equal(["/feed:1"], await PathsAsync(host, "site=main&by=bots"));
        var all = (await ReadAsync(host, "missing", "site=main&includeResolved=true"))["items"]!.AsArray();
        Assert.Equal(["/old:True", "/older:False", "/about:True", "/private:True"], all.Select(m => $"{m!["path"]}:{(bool)m["resolves"]!}"));
        // Stepped over, not counted against the page.
        Assert.Equal(["/older:3"], await PathsAsync(host, "site=main&limit=1"));
    }

    [Fact]
    public async Task A_missing_address_with_an_underscore_is_not_its_twin_with_an_x()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. Missing("/a_b/child").Times(3), .. Missing("/axb/child").Times(3)]);
        Assert.Equal(["/a_b/child:3", "/axb/child:3"], await PathsAsync(host, "site=main"));
        var under = await PageAsync(host, "a_b", home);
        await PageAsync(host, "child", under);
        Assert.Equal(["/axb/child:3"], await PathsAsync(host, "site=main"));
        Assert.Equal(["/a_b/child:True", "/axb/child:False"],
            (await ReadAsync(host, "missing", "site=main&includeResolved=true"))["items"]!.AsArray().Select(m => $"{m!["path"]}:{(bool)m["resolves"]!}"));
        await RedirectAsync(host, "/axb/child", home);
        await FlushAsync(host);
        Assert.Empty(await PathsAsync(host, "site=main"));
    }

    [Fact]
    public async Task A_missing_address_is_looked_up_as_the_visitor_s_url_had_it()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await PageAsync(host, "za", home);
        await CountAsync(host, [.. Missing("/z%2561").Times(5), .. Missing("/a%3Fb").Times(4), .. Missing("/bl%C3%A5").Times(3), .. Missing("/r%E5d").Times(2), Missing("/za%3Fb")]);
        // The page at /za isn't what /z%2561 asked for, nor what /za%3Fb did.
        Assert.Equal(["/z%61:5", "/a?b:4", "/blå:3", "/r%E5d:2", "/za?b:1"], await PathsAsync(host, "site=main"));
        foreach (var from in new[] { "/z%2561", "/a%3Fb", "/bl%C3%A5", "/r%E5d" })
        {
            await RedirectAsync(host, from, home);
        }
        Assert.Equal(["/za?b:1"], await PathsAsync(host, "site=main"));
    }

    [Fact]
    public async Task A_redirect_from_a_counted_address_is_from_that_address_alone()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await PageAsync(host, "copied", home);
        await CountAsync(host, [.. Missing("/copied%20").Times(3), .. Missing("/shop/*").Times(2), Missing("/shop/tea")]);
        Assert.Equal(["/copied :3", "/shop/*:2", "/shop/tea:1"], await PathsAsync(host, "site=main"));
        await RedirectAsync(host, StatisticsText.Written("/copied "), home);
        await RedirectAsync(host, StatisticsText.Written("/shop/*"), home);
        Assert.Equal(["/shop/tea:1"], await PathsAsync(host, "site=main"));
    }

    [Fact]
    public async Task A_locale_narrows_a_list()
    {
        await using var host = await StartAsync();
        await CountAsync(host, [.. Searched("leave").Times(3), .. Searched("permisjon", locale: "nb").Times(4).Select(s => s.On("docs", "docs.example.com")), .. Searched("leave").Times(3).Select(s => s.On("docs", "docs.example.com")),
            Missing("/en/a").On("docs", "docs.example.com"), Missing("/nb/a").On("docs", "docs.example.com"), Missing("/a").On("hosts", "hosts.example.no"), Missing("/a").On("hosts", "hosts.example.com")]);
        Assert.Equal(["permisjon:4", "leave:3"], await TermsAsync(host, "site=docs"));
        Assert.Equal(["leave:3"], await TermsAsync(host, "site=docs&locale=en"));
        Assert.Equal(["/nb/a:1"], await PathsAsync(host, "site=docs&locale=nb"));
        Assert.Equal(["en/a:1", "nb/a:1"], await PathsAsync(host, "site=hosts"));
        Assert.Equal(["nb/a:1"], await PathsAsync(host, "site=hosts&locale=nb"));
    }

    [Fact]
    public async Task Referrers_are_in_groups_and_by_host()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [.. View(home, "www.google.no").Times(3), .. View(home, "chatgpt.com").Times(2), View(home, source: "perplexity"), View(home, "l.facebook.com"), View(home, "blog.example.net"), .. View(home).Times(2), View(home, entrance: false)]);
        var from = await ReadAsync(host, "referrers");
        Assert.Equal((10, 0), ((int)from["entrances"]!, (int)from["other"]!["entrances"]!));
        Assert.Equal(["ai:3", "direct:2", "other:1", "search:3", "social:1"], from["groups"]!.AsArray().Select(g => $"{g!["group"]}:{g["entrances"]}").Order(StringComparer.Ordinal));
        Assert.Equal(["google.no:search::3", "chatgpt.com:ai:ChatGPT:2", "blog.example.net:other::1", "l.facebook.com:social::1", "perplexity.ai:ai:Perplexity:1"],
            from["hosts"]!.AsArray().Select(h => $"{h!["host"]}:{h["group"]}:{(string?)h["name"]}:{h["entrances"]}"));
    }

    [Fact]
    public async Task What_is_asked_for_is_checked()
    {
        await using var host = await StartAsync();
        foreach (var operation in new[] { "site", "searches", "missing", "referrers", "bots", "findings", "pages" })
        {
            (await host.Authoring.GetJson($"statistics/{operation}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            (await host.Authoring.GetJson($"statistics/{operation}?site=nowhere")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        }
        foreach (var query in new[] { "site?days=8", "searches?filter=some", "searches?limit=101", "searches?limit=0", "searches?locale=nb", "missing?by=cats", "findings?limit=21", "bots?day=7" })
        {
            var reply = await host.Authoring.GetJson($"statistics/{query}&site=main");
            Assert.True(reply.Status == HttpStatusCode.BadRequest && (string?)reply.Json["code"] == "usage", query + ": " + reply.Body);
        }
    }

    [Fact]
    public async Task The_numbers_of_a_site_are_for_who_may_read_them_for_all_of_it()
    {
        await using var host = await StartAsync();
        var home = await PageAsync(host, "home");
        await CountAsync(host, [View(home), .. Missing("/a").Times(3)]);
        object[] site = [new GetSiteStatistics { Site = "main" }, new GetSiteSearches { Site = "main" }, new GetMissingPages { Site = "main" }, new GetSiteReferrers { Site = "main" }, new GetSiteBots { Site = "main" },
            new DismissFinding { Site = "main", Finding = "missingPage::/a" }];
        foreach (var (limits, may) in new (GrantLimits, bool)[]
        {
            (new GrantLimits(), true), (new GrantLimits { Site = "main" }, true), (new GrantLimits { Site = "docs" }, false), (new GrantLimits { Subtree = Guid.Parse(home) }, false),
            (new GrantLimits { Types = ["landingPage"] }, false), (new GrantLimits { Locales = ["en"] }, false), (new GrantLimits { OwnOnly = true }, false),
            (new GrantLimits { Site = "main", Types = ["landingPage"] }, false),
        })
        {
            var actor = Limited(host, limits);
            foreach (var operation in site)
            {
                var refused = await RefusalAsync(host, actor, operation);
                Assert.True(may ? refused is null : refused is not null, $"{operation.GetType().Name} {limits}: {refused}");
            }
            if (limits.Site != "docs")
            {
                Assert.Equal(!may, (await host.Executor.ExecuteAsync(new GetFindings { Site = "main" }, new ExecutionOptions(actor), Ct)).Limited);
            }
        }
        // Reading content isn't enough.
        var reader = new Actor(ActorKind.User, "reader", "reader", null, ["*"]) { Permissions = ["content.read"] };
        foreach (var operation in site.Append((object)new GetFindings { Site = "main" }))
        {
            Assert.Equal("missingPermission", await RefusalAsync(host, reader, operation));
        }
    }

    private static async Task<string?> RefusalAsync(AroniaTestHost host, Actor actor, object operation)
    {
        var descriptor = host.Services.GetRequiredService<OperationCatalog>().Get(operation.GetType());
        try
        {
            await host.Executor.RunAsync(descriptor, operation, new ExecutionOptions(actor), Ct);
            return null;
        }
        catch (ProblemException ex)
        {
            return ex.Problem.Reason;
        }
    }
}
