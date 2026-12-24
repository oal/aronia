using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// redirects.list and redirects.check (docs/spec/06-api.md#redirects): every redirect of a site, those people made and those moved pages
/// left, and where one address leads. The check is held to what <c>resolve</c> answers, never to a rule written here.
/// </summary>
public sealed class RedirectReadTests
{
    private const string Limited = "limited@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Redirect(string from, JsonObject? to, int? status = null, string site = "main")
    {
        var fields = new JsonObject { ["from"] = from, ["status"] = status };
        if (to is not null)
        {
            fields["to"] = to;
        }
        return new JsonObject { ["type"] = "redirect", ["site"] = site, ["fields"] = fields };
    }

    private static JsonObject To(string entry) => new() { ["kind"] = "internal", ["ref"] = entry };

    private static JsonObject Href(string href) => new() { ["kind"] = "external", ["href"] = href };

    private static async Task<JsonObject> ListAsync(AroniaTestHost host, string query) =>
        (await host.Authoring.GetJson("redirects?" + query)).Expect(HttpStatusCode.OK).Json;

    private static Task<Reply> AskAsync(AroniaTestHost host, string address, string? more = "site=main") =>
        host.Authoring.GetJson($"redirects/check?address={Uri.EscapeDataString(address)}&{more}");

    private static async Task<JsonObject> CheckAsync(AroniaTestHost host, string address, string? more = "site=main") =>
        (await AskAsync(host, address, more)).Expect(HttpStatusCode.OK).Json;

    /// <summary>A list's items in short: origin, from → to.</summary>
    private static IReadOnlyList<string> Items(JsonObject list) =>
        [.. list["items"]!.AsArray().Select(i => $"{i!["origin"]} {i["from"]} > {(i["to"] is { } to ? to["url"] : "(gone)")}")];

    /// <summary>A check in short: each step's address with what sends the visitor on, then the outcome.</summary>
    private static string Trail(JsonObject check) =>
        string.Join(" > ", check["steps"]!.AsArray().Select(s => s!["redirect"] is { } r ? $"{s["address"]} ({r["origin"]} {r["status"]})" : (string)s["address"]!)) + ": " + check["outcome"];

    private static async Task RenameAsync(AroniaTestHost host, string page, string slug)
    {
        (await Routes.SlugAsync(host, page, slug)).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, page);
    }

    /// <summary>Every step but the last leads to the next as <c>resolve</c> says, and the last is what it says there.</summary>
    private static async Task AsResolvedAsync(AroniaTestHost host, JsonObject check, string site = "main")
    {
        var steps = check["steps"]!.AsArray();
        foreach (var step in steps.Where(s => ((string)s!["address"]!).StartsWith('/')))
        {
            var reply = await Routes.ResolveAsync(host, Uri.EscapeDataString((string)step!["address"]!).Replace("%2F", "/", StringComparison.Ordinal), site);
            if (step["redirect"]?["location"] is { } location)
            {
                Assert.Equal(((string?)location, (int?)step["redirect"]!["status"]), ((string?)reply.Expect(HttpStatusCode.OK).Json["location"], (int?)reply.Json["status"]));
            }
            else if (step["page"] is { } page && page["visibility"]!.AsArray().Count == 0)
            {
                Assert.Equal((string?)page["id"], (string?)reply.Expect(HttpStatusCode.OK).Json["entry"]!["id"]);
            }
        }
    }

    [Fact]
    public async Task A_site_s_redirects_are_those_people_made_and_those_moved_pages_left()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var story = await Routes.PageAsync(host, "story", news);
        await Routes.SettingsAsync(host, news);
        await Entries.CreateAndPublishAsync(host, Routes.Story("told"));
        await Entries.CreateAndPublishAsync(host, Redirect("/campaign", To(story), 302));
        await Entries.CreateAndPublishAsync(host, Redirect("/shop/*", Href("https://shop.example.org/")));
        var waiting = await Entries.CreateAsync(host, Redirect("/apply", To(news)));
        await RenameAsync(host, news, "updates");

        var all = await ListAsync(host, "site=main");
        Assert.Equal("main", (string?)all["site"]);
        Assert.Null(all["next"]);
        // Those people made first, by address; then what the move left: the pages' own paths and the mount's prefix.
        Assert.Equal(["manual /apply > /updates", "manual /campaign > /updates/story", "manual /shop/* > https://shop.example.org/"], Items(all).Take(3));
        var left = Items(all).Skip(3).ToList();
        Assert.Contains("moved /news > /updates", left);
        Assert.Contains("moved /news/story > /updates/story", left);
        Assert.Contains("moved /news/* > /updates", left);
        Assert.All(left, i => Assert.StartsWith("moved ", i, StringComparison.Ordinal));

        var campaign = all["items"]![1]!;
        Assert.Equal((302, "published", story, "Heading story", true, "en"), ((int)campaign["status"]!, (string?)campaign["entry"]!["status"],
            (string?)campaign["to"]!["entry"], (string?)campaign["to"]!["title"], (bool?)campaign["to"]!["live"], (string?)campaign["locale"]));
        Assert.NotNull(campaign["entry"]!["lastEdit"]!["by"]);
        Assert.Null(campaign["expiresAt"]);
        Assert.Equal((waiting, "unpublished"), ((string?)all["items"]![0]!["entry"]!["id"], (string?)all["items"]![0]!["entry"]!["status"]));
        var moved = all["items"]!.AsArray().First(i => (string?)i!["from"] == "/news")!;
        Assert.Null(moved["entry"]);
        Assert.Equal((news, "Heading news", 301), ((string?)moved["to"]!["entry"], (string?)moved["to"]!["title"], (int)moved["status"]!));
        Assert.True((DateTimeOffset)moved["expiresAt"]! > (DateTimeOffset)moved["movedAt"]!);

        Assert.Equal(Items(all).Take(3), Items(await ListAsync(host, "site=main&origin=manual")));
        Assert.Equal(left, Items(await ListAsync(host, "site=main&origin=moved")));
        Assert.Equal(["manual /apply > /updates"], Items(await ListAsync(host, "site=main&status=draft")));
        Assert.Equal(Items(all).Take(3), Items(await ListAsync(host, "site=main&editedBy=me")));

        // A page that isn't published: the URL is the one its draft has.
        var soon = await Entries.CreateAsync(host, Entries.LandingPage("soon", "Soon", site: "main", parent: root));
        var early = await Entries.CreateAsync(host, Redirect("/early", To(soon)));
        var ahead = (await ListAsync(host, "site=main&q=/early"))["items"]!.AsArray().Single()!;
        Assert.Equal((false, "/soon", "Soon"), ((bool)ahead["to"]!["live"]!, (string?)ahead["to"]!["url"], (string?)ahead["to"]!["title"]));
        (await host.Authoring.PostConfirmed($"entries/{early}/delete")).Expect(HttpStatusCode.OK);

        // Deleted entries are asked for, and a moved page's redirects end with their time.
        (await host.Authoring.PostConfirmed($"entries/{waiting}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(["/apply", "/early"], (await ListAsync(host, "site=main&status=deleted"))["items"]!.AsArray().Select(i => (string?)i!["from"]).Order(StringComparer.Ordinal));
        host.Clock.Advance(TimeSpan.FromDays((3 * 365) + 1));
        Assert.Equal(["manual /campaign > /updates/story", "manual /shop/* > https://shop.example.org/"], Items(await ListAsync(host, "site=main")));
    }

    [Fact]
    public async Task A_manual_gone_redirect_is_listed_and_checked_as_gone()
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, Redirect("/closed", null, 410));

        var closed = (await ListAsync(host, "site=main"))["items"]!.AsArray().Single(i => (string?)i!["from"] == "/closed")!;
        Assert.Equal((410, (JsonNode?)null), ((int)closed["status"]!, closed["to"]));
        Assert.Equal(["manual /closed > (gone)"], Items(await ListAsync(host, "site=main")));

        var check = await CheckAsync(host, "/closed");
        Assert.Equal("/closed (manual 410): gone", Trail(check));
        Assert.Equal((null, 410), ((string?)check["steps"]![0]!["redirect"]!["location"], (int)check["steps"]![0]!["redirect"]!["status"]!));
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/closed")).Expect(HttpStatusCode.OK).Json["kind"]);
    }

    [Fact]
    public async Task A_search_looks_in_the_address_and_in_what_it_leads_to()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var rates = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("rates", "Interest rates 100%", site: "main", parent: root));
        await Entries.CreateAndPublishAsync(host, Redirect("/loan", To(rates)));
        await Entries.CreateAndPublishAsync(host, Redirect("/bl%C3%A5", Href("https://partner.example.org/LOAN")));
        await Entries.CreateAndPublishAsync(host, Redirect("/other", Href("/")));
        await RenameAsync(host, rates, "prices");

        async Task<IReadOnlyList<string>> FindAsync(string q) => Items(await ListAsync(host, "site=main&q=" + Uri.EscapeDataString(q)));
        Assert.Equal(["manual /bl%C3%A5 > https://partner.example.org/LOAN", "manual /loan > /prices"], await FindAsync("loan"));
        Assert.Equal(["manual /loan > /prices", "moved /rates > /prices"], await FindAsync("interest"));
        Assert.Equal(["manual /loan > /prices", "moved /rates > /prices"], await FindAsync("100%"));
        Assert.Equal(["manual /loan > /prices", "moved /rates > /prices"], await FindAsync("/PRICES"));
        Assert.Equal(["manual /bl%C3%A5 > https://partner.example.org/LOAN"], await FindAsync("partner"));
        Assert.Equal(["moved /rates > /prices"], await FindAsync("https://www.example.com/rates?utm=1#top"));
        foreach (var spelling in new[] { "blå", "/blå", "/BLÅ", "/bl%C3%A5", "/bl%c3%a5", "https://www.example.com/bl%c3%a5" })
        {
            Assert.Equal((spelling, "manual /bl%C3%A5 > https://partner.example.org/LOAN"), (spelling, Assert.Single(await FindAsync(spelling))));
        }
        await Entries.CreateAsync(host, Redirect("/gr%C3%B8nn/*", Href("/x")));
        Assert.Equal(["manual /gr%C3%B8nn/* > /x"], await FindAsync("/grønn/*"));
        Assert.Empty(await FindAsync("_"));
        Assert.Equal(5, (await FindAsync("  ")).Count);
    }

    [Fact]
    public async Task Pages_go_across_both_kinds_without_leaving_one_out_or_giving_one_twice()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        for (var i = 0; i < 4; i++)
        {
            await Routes.PageAsync(host, $"page-{i}", section);
            await Entries.CreateAndPublishAsync(host, Redirect($"/made-{i}", To(section)));
            var dropped = await Entries.CreateAsync(host, Redirect($"/dropped-{i}", To(section)));
            (await host.Authoring.PostConfirmed($"entries/{dropped}/delete")).Expect(HttpStatusCode.OK);
        }
        await RenameAsync(host, section, "moved");
        var all = Items(await ListAsync(host, "site=main&limit=100"));
        Assert.Equal(9, all.Count);
        foreach (var query in new[] { "", "&q=m", "&q=page", "&origin=moved", "&origin=manual", "&status=deleted" })
        {
            var whole = Items(await ListAsync(host, "site=main&limit=100" + query));
            foreach (var limit in new[] { 1, 2, 3, 4, 5, 9 })
            {
                var paged = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await ListAsync(host, $"site=main&limit={limit}{query}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
                    Assert.InRange(page["items"]!.AsArray().Count, 1, limit);
                    paged.AddRange(Items(page));
                    cursor = (string?)page["next"];
                }
                while (cursor is not null);
                Assert.Equal((query, limit, string.Join('\n', whole)), (query, limit, string.Join('\n', paged)));
            }
        }

        // A cursor is of the list that gave it out.
        var first = (string)(await ListAsync(host, "site=main&origin=moved&limit=1"))["next"]!;
        foreach (var (cursor, query) in new[] { (first, "&origin=manual"), ("nonsense", ""), ("WyJtb3ZlZCJd", "") })
        {
            (await host.Authoring.GetJson($"redirects?site=main&cursor={cursor}{query}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
        (await host.Authoring.GetJson("redirects?site=main&origin=moved&status=draft")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("redirects?site=nowhere")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await host.Authoring.GetJson("redirects")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_search_that_finds_little_among_many_answers_with_a_short_page_and_goes_on()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, Redirect("/zebra", To(root)));
        var page = await Routes.PageAsync(host, "page", root);
        await RenameAsync(host, page, "renamed");
        // Many addresses the page has left, as years of moves make them.
        var insert = "INSERT INTO aronia.routes (id, site_id, locale, path, entry_id, kind, status, expires_at, created_at) "
            + "SELECT $1::uuid, site_id, locale, $2, entry_id, kind, status, expires_at, created_at FROM aronia.routes WHERE path = '/page' AND kind = 'redirect'";
        for (var i = 0; i < ListRedirectsHandler.Budget + 50; i++)
        {
            await Database.ExecuteAsync(host, insert, Guid.CreateVersion7().ToString(), $"/a/{i:0000}");
        }
        var first = await ListAsync(host, "site=main&q=zzz");
        Assert.Empty(first["items"]!.AsArray());
        Assert.NotNull(first["next"]);
        var last = await ListAsync(host, "site=main&q=/page&limit=5");
        var found = Items(last).ToList();
        while ((string?)last["next"] is { } next)
        {
            last = await ListAsync(host, "site=main&q=/page&limit=5&cursor=" + Uri.EscapeDataString(next));
            found.AddRange(Items(last));
        }
        Assert.Equal(["moved /page > /renamed"], found);
    }

    [Fact]
    public async Task A_check_follows_every_redirect_to_the_page_at_the_end()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var story = await Routes.PageAsync(host, "story", news);
        var second = await Entries.CreateAndPublishAsync(host, Redirect("/second", To(story)));
        await Entries.CreateAndPublishAsync(host, Redirect("/first", Href("/second"), 302));
        await Entries.CreateAndPublishAsync(host, Redirect("/old/*", Href("/news")));
        await RenameAsync(host, news, "updates");

        var chain = await CheckAsync(host, "/first");
        Assert.Equal("/first (manual 302) > /second (manual 301) > /updates/story: page", Trail(chain));
        Assert.Equal((second, "/second", "published"), ((string?)chain["steps"]![1]!["redirect"]!["entry"]!["id"],
            (string?)chain["steps"]![1]!["redirect"]!["from"], (string?)chain["steps"]![1]!["redirect"]!["entry"]!["status"]));
        Assert.NotNull(chain["steps"]![1]!["redirect"]!["entry"]!["lastEdit"]!["by"]!["name"] ?? chain["steps"]![1]!["redirect"]!["entry"]!["lastEdit"]!["by"]!["id"]);
        var page = chain["steps"]![2]!["page"]!;
        Assert.Equal((story, "Heading story", "/updates/story", "en", "landingPage"),
            ((string?)page["id"], (string?)page["title"], (string?)page["url"], (string?)page["locale"], (string?)page["type"]));
        await AsResolvedAsync(host, chain);

        // A prefix redirect, then what the move left.
        var below = await CheckAsync(host, "/old/story?utm=1#top");
        Assert.Equal("/old/story (manual 301) > /news/story (moved 301) > /updates/story: page", Trail(below));
        Assert.Equal("/old/*", (string?)below["steps"]![0]!["redirect"]!["from"]);
        Assert.NotNull(below["steps"]![1]!["redirect"]!["expiresAt"]);
        Assert.NotNull(below["steps"]![1]!["redirect"]!["movedAt"]);
        await AsResolvedAsync(host, below);

        Assert.Equal("/updates: page", Trail(await CheckAsync(host, "/updates/")));
        Assert.Equal("/: page", Trail(await CheckAsync(host, "/")));
        Assert.Equal("/nothing-here: nothing", Trail(await CheckAsync(host, "/nothing-here")));
        await AsResolvedAsync(host, await CheckAsync(host, "/nothing-here"));

        // Another site is where it ends: its answer isn't asked for.
        await Entries.CreateAndPublishAsync(host, Redirect("/partner", Href("https://partner.example.org/start?a=1")));
        Assert.Equal("/partner (manual 301) > https://partner.example.org/start?a=1: elsewhere", Trail(await CheckAsync(host, "/partner")));

        foreach (var bad in new[] { "old", "", "ftp://example.com/a", "https://", "//", "mailto:a@example.com", "/" + new string('a', 2048) })
        {
            var reply = await AskAsync(host, bad);
            Assert.True(bad == "//" ? reply.Status == HttpStatusCode.OK : reply.Status == HttpStatusCode.BadRequest, $"{bad}: {reply.Status} {reply.Body?.ToJsonString()}");
        }
    }

    [Fact]
    public async Task What_is_gone_a_loop_and_a_page_for_members_are_told_apart()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com" });
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "page", root);
        var secret = await Routes.PageAsync(host, "secret", root);
        await Entries.CreateAndPublishAsync(host, Redirect("/to-secret", Href("/secret")));
        await RenameAsync(host, page, "renamed");
        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        foreach (var (address, trail) in new[]
        {
            ("/renamed", "/renamed (moved 301): gone"), ("/page", "/page (moved 301): gone"),
        })
        {
            var gone = await CheckAsync(host, address);
            Assert.Equal(trail, Trail(gone));
            Assert.Null(gone["steps"]!.AsArray()[^1]!["redirect"]?["location"]);
            (await Routes.ResolveAsync(host, address)).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        }

        Assert.Equal(["/page  False", "/renamed  False"], (await ListAsync(host, "site=main&origin=moved"))["items"]!.AsArray().Select(i => $"{i!["from"]} {i["to"]!["url"]} {(bool)i["to"]!["live"]!}"));

        // A loop publishing refuses is one stored all the same: by a change of the routes from before the rule, say.
        await Entries.CreateAndPublishAsync(host, Redirect("/a", Href("/b")));
        await Entries.CreateAndPublishAsync(host, Redirect("/b", Href("/c")));
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET location = 'https://www.example.com/a?again=1' WHERE path = '/b'");
        Assert.Equal("/a (manual 301) > /b (manual 301) > /a: loop", Trail(await CheckAsync(host, "/a")));
        // An own-origin target at or below its prefix and the asked path as written is a miss, not a growing chain.
        await Entries.CreateAndPublishAsync(host, Redirect("/deep/*", Href("/other")));
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET location = 'https://www.example.com/deep/x' WHERE path = '/deep'");
        Assert.Equal("/deep/x: nothing", Trail(await CheckAsync(host, "/deep/x")));
        (await Routes.ResolveAsync(host, "/deep/x")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        // One that never comes back to where it was, but never ends either: a chain past the hop limit.
        for (var i = 0; i < CheckAddress.MaxRedirects + 2; i++)
        {
            await Entries.CreateAndPublishAsync(host, Redirect($"/chain-{i}", Href($"/chain-{i + 1}")));
        }
        var endless = await CheckAsync(host, "/chain-0");
        Assert.EndsWith(": loop", Trail(endless), StringComparison.Ordinal);
        Assert.InRange(endless["steps"]!.AsArray().Count, CheckAddress.MaxRedirects, CheckAddress.MaxRedirects + 2);

        // Members only: it is there, and says for whom.
        (await host.Authoring.PostConfirmed($"entries/{secret}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, secret);
        var restricted = await CheckAsync(host, "/to-secret");
        Assert.Equal("/to-secret (manual 301) > /secret: page", Trail(restricted));
        Assert.Equal("""[["members"]]""", restricted["steps"]![1]!["page"]!["visibility"]!.ToJsonString());
        Assert.Equal((secret, "Heading secret"), ((string?)restricted["steps"]![1]!["page"]!["id"], (string?)restricted["steps"]![1]!["page"]!["title"]));
    }

    [Fact]
    public async Task Two_sites_with_the_same_address_have_a_redirect_each()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com", ["Aronia:Sites:docs:Origin"] = "https://docs.example.com",
        });
        var root = await Routes.PageAsync(host, "home");
        var (_, docs) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Redirect("/en/old", To(root)));
        await Entries.CreateAndPublishAsync(host, Redirect("/en/old", To(docs), 302, "docs"));
        await Entries.CreateAndPublishAsync(host, Redirect("/across", Href("https://docs.example.com/en/old")));

        Assert.Equal(["manual /across > https://docs.example.com/en/old", "manual /en/old > /"], Items(await ListAsync(host, "site=main")));
        Assert.Equal(["manual /en/old > /en"], Items(await ListAsync(host, "site=docs")));
        Assert.Equal("/en/old (manual 301) > /: page", Trail(await CheckAsync(host, "/en/old")));
        Assert.Equal("/en/old (manual 302) > /en: page", Trail(await CheckAsync(host, "/en/old", "site=docs")));

        // A full URL names its site, and an alias of it is where the visitor starts.
        var byUrl = await CheckAsync(host, "https://docs.example.com/en/old?a=1", null);
        Assert.Equal(("docs", "/en/old (manual 302) > /en: page"), ((string?)byUrl["site"], Trail(byUrl)));
        Assert.Equal("https://example.com/en/old (alias 308) > /en/old (manual 301) > /: page", Trail(await CheckAsync(host, "https://example.com/en/old?a=1", null)));
        // The other site is another site.
        Assert.Equal("/across (manual 301) > https://docs.example.com/en/old: elsewhere", Trail(await CheckAsync(host, "/across")));
        (await AskAsync(host, "https://docs.example.com/en/old")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await AskAsync(host, "https://unknown.example.com/en/old", null)).Problem(HttpStatusCode.NotFound, "not_found", "host");
        (await AskAsync(host, "/en/old", null)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await AskAsync(host, "/en/old", "site=docs&locale=nb")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await AskAsync(host, "/en/old", "site=docs&locale=xx")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task With_a_host_per_locale_the_locale_is_named_or_the_url_s()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        async Task<string> Both(string slug, string nb, string? parent = null)
        {
            var id = await Entries.CreateAsync(host, Entries.Article(slug, "Heading " + slug, author, parent).With("site", "hosts"));
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = nb, ["heading"] = nb } })).Expect(HttpStatusCode.Created);
            await Routes.PublishAsync(host, id);
            return id;
        }
        var guide = await Both("guide", "veiledning", await Both("home", "hjem"));
        foreach (var locale in new[] { "en", "nb" })
        {
            var redirect = Redirect("/old", To(guide), site: "hosts");
            redirect["fields"]!["fromLocale"] = locale;
            await Entries.CreateAndPublishAsync(host, redirect);
        }

        Assert.Equal(["en manual /old > /guide", "nb manual /old > /veiledning"],
            (await ListAsync(host, "site=hosts"))["items"]!.AsArray().Select(i => $"{i!["locale"]} {i["origin"]} {i["from"]} > {i["to"]!["url"]}").Order(StringComparer.Ordinal));
        Assert.Equal("/old (manual 301) > /guide: page", Trail(await CheckAsync(host, "/old", "site=hosts&locale=en")));
        var nb = await CheckAsync(host, "https://example.no/old", null);
        Assert.Equal("https://example.no/old (alias 308) > /old (manual 301) > /veiledning: page", Trail(nb));
        Assert.Equal("nb", (string?)nb["steps"]![2]!["locale"]);
        (await AskAsync(host, "/old", "site=hosts")).Problem(HttpStatusCode.BadRequest, "usage", "missingLocale");
        (await AskAsync(host, "https://www.example.no/old", "locale=en")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Theory]
    [InlineData("/bl%C3%A5")]
    [InlineData("/blå")]
    public async Task An_address_is_read_as_a_visitor_s_request_for_it(string from)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var draft = await Entries.CreateAsync(host, Redirect(from, To(root)));
        foreach (var asked in new[] { "/blå", "/bl%C3%A5", "/bl%c3%a5/?a=1#b", "https://www.example.com/bl%C3%A5" })
        {
            var check = await CheckAsync(host, asked);
            Assert.Equal((asked, "/blå: nothing", draft), (asked, Trail(check), (string?)check["steps"]![0]!["waiting"]?["entry"]!["id"]));
        }
        await Routes.PublishAsync(host, draft);
        foreach (var asked in new[] { "/blå", "/bl%C3%A5" })
        {
            var check = await CheckAsync(host, asked);
            Assert.Equal("/blå (manual 301) > /: page", Trail(check));
            Assert.Null(check["steps"]![0]!["waiting"]);
            await AsResolvedAsync(host, check);
        }
    }

    [Fact]
    public async Task A_redirect_that_is_not_published_is_shown_where_it_would_answer()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var live = await Entries.CreateAndPublishAsync(host, Redirect("/live", To(root)));
        var changeset = await Cs.CreateAsync(host);
        var below = await Entries.CreateAsync(host, Redirect("/old/*", To(news)));
        var inChangeset = await Entries.CreateAsync(host, Redirect("/old/deep", Href("/news"), 302).With("changeset", changeset));
        (await host.Authoring.PatchJson($"entries/{live}", new JsonObject { ["set"] = new JsonObject { ["to"] = To(news) }, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        string? Waiting(JsonObject check) => (string?)check["steps"]![0]!["waiting"]?["entry"]!["id"];
        var soonGone = await Entries.CreateAsync(host, Redirect("/soon-gone", null, 410));
        var draftedGone = await CheckAsync(host, "/soon-gone");
        Assert.Equal(("nothing", soonGone, (JsonNode?)null), ((string?)draftedGone["outcome"], (string?)draftedGone["steps"]![0]!["waiting"]?["entry"]?["id"], draftedGone["steps"]![0]!["waiting"]?["to"]));
        Assert.Equal(below, Waiting(await CheckAsync(host, "/old/deep")));
        Assert.Equal(inChangeset, Waiting(await CheckAsync(host, "/old/deep", $"site=main&changeset={changeset}")));
        Assert.Equal(below, Waiting(await CheckAsync(host, "/old/other", $"site=main&changeset={changeset}")));
        Assert.Null(Waiting(await CheckAsync(host, "/old")) is { } own && own != below ? own : null);
        // A prefix redirect answers nothing at a page.
        await Entries.CreateAsync(host, Redirect("/news/*", Href("/x")));
        Assert.Null(Waiting(await CheckAsync(host, "/news")));
        // Nor does one from the page's own address: it can't be published while the page is there.
        await Entries.CreateAsync(host, Redirect("/news", Href("/x")));
        var page = await CheckAsync(host, "/news");
        Assert.Equal("/news: page", Trail(page));
        Assert.Null(Waiting(page));
        // The published redirect stays the answer; its change is what waits.
        var changed = await CheckAsync(host, "/live", $"site=main&changeset={changeset}");
        Assert.Equal("/live (manual 301) > /: page", Trail(changed));
        Assert.Equal((live, "/news"), (Waiting(changed), (string?)changed["steps"]![0]!["waiting"]!["to"]!["url"]));
        Assert.Null(Waiting(await CheckAsync(host, "/live")));

        // The list is the layer's too.
        Assert.DoesNotContain("/old/deep", (await ListAsync(host, "site=main"))["items"]!.AsArray().Select(i => (string?)i!["from"]));
        var layered = await ListAsync(host, $"site=main&changeset={changeset}");
        Assert.Equal(changeset, (string?)layered["changeset"]);
        Assert.Contains("manual /old/deep > /news", Items(layered));
        Assert.Contains("manual /live > /news", Items(layered));
        Assert.Contains("manual /live > /", Items(await ListAsync(host, "site=main")));
        (await AskAsync(host, "/live", $"site=main&changeset={Guid.NewGuid()}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        (await host.Authoring.GetJson($"redirects?site=main&changeset={Guid.NewGuid()}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }

    [Theory]
    [InlineData("rename", false)]
    [InlineData("rename", true)]
    [InlineData("unpublish", false)]
    [InlineData("unpublish", true)]
    [InlineData("edit", true)]
    public async Task A_redirect_waits_at_a_page_its_changeset_takes_away(string change, bool prefix)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var two = await Routes.PageAsync(host, "two", root);
        var changeset = await Cs.CreateAsync(host);
        if (change == "unpublish")
        {
            (await host.Authoring.PostJson($"entries/{two}/unpublish", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await host.Authoring.PatchJson($"entries/{two}", new JsonObject { ["set"] = new JsonObject { [change == "rename" ? "slug" : "title"] = "twob" }, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        }
        var redirect = await Entries.CreateAsync(host, Redirect(prefix ? "/two/*" : "/two", Href("https://partner.example.org/")).With("changeset", changeset));

        Assert.Null((await CheckAsync(host, "/two"))["steps"]![0]!["waiting"]);
        var check = await CheckAsync(host, "/two", $"site=main&changeset={changeset}");
        Assert.Equal("/two: page", Trail(check));
        var waits = (string?)check["steps"]![0]!["waiting"]?["entry"]!["id"] == redirect;

        // It waits there exactly when it answers there once the changeset is published.
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var after = await CheckAsync(host, "/two");
        Assert.Equal((change, prefix, waits), (change, prefix, (string?)after["steps"]![0]!["redirect"]?["entry"]?["id"] == redirect));
        Assert.True(prefix || waits);
    }

    [Fact]
    public async Task A_published_gone_prefix_is_not_replaced_by_a_shorter_draft_but_by_a_longer_one_or_an_exact()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, Redirect("/a/old/*", null, 410));
        await Entries.CreateAsync(host, Redirect("/a/*", To(root)));
        var longer = await Entries.CreateAsync(host, Redirect("/a/old/x/*", To(root)));
        var exact = await Entries.CreateAsync(host, Redirect("/a/old/x/page", To(root)));

        var covered = await CheckAsync(host, "/a/old/y");
        Assert.Equal("/a/old/y (manual 410): gone", Trail(covered));
        Assert.Null(covered["steps"]![0]!["waiting"]);
        Assert.Null(covered["steps"]![0]!["redirect"]!["location"]);

        var deeper = await CheckAsync(host, "/a/old/x/other");
        Assert.Equal(longer, (string?)deeper["steps"]![0]!["waiting"]?["entry"]?["id"]);

        var atExact = await CheckAsync(host, "/a/old/x/page");
        Assert.Equal(exact, (string?)atExact["steps"]![0]!["waiting"]?["entry"]?["id"]);
        Assert.Equal("gone", (string?)atExact["outcome"]);
    }

    [Fact]
    public async Task A_path_of_many_segments_is_looked_up_too()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var above = await Entries.CreateAsync(host, Redirect("/å/å/*", To(root)));
        var check = await CheckAsync(host, string.Concat(Enumerable.Repeat("/å", 1000)));
        Assert.Equal(("nothing", above), ((string?)check["outcome"], (string?)check["steps"]![0]!["waiting"]!["entry"]!["id"]));
    }

    [Fact]
    public async Task A_cursor_of_another_list_is_refused()
    {
        await using var host = await Routes.StartAsync();
        static string Cursor(string json) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.NewGuid().ToString("N");
        foreach (var query in new[]
        {
            "origin=moved&cursor=" + Cursor($"""["manual","/a","{id}"]"""),
            "origin=manual&cursor=" + Cursor($"""["moved","en","/a","{id}"]"""),
            "cursor=" + Cursor($"""["manual","/\u0000","{id}"]"""),
            "cursor=" + Cursor($"""["moved","en","/\u0000","{id}"]"""),
        })
        {
            (await host.Authoring.GetJson("redirects?site=main&" + query)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
    }

    [Fact]
    public async Task A_grant_for_one_site_reads_that_site_s_redirects_only()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:docs:Origin"] = "https://docs.example.com",
        });
        var root = await Routes.PageAsync(host, "home");
        var (_, docs) = await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Redirect("/old", To(root)));
        await Entries.CreateAndPublishAsync(host, Redirect("/en/old", To(docs), site: "docs"));
        var access = host.Services.GetRequiredService<AccessOptions>();
        var limited = Actor.ForUser(Limited, access, ["*"]).WithGrants([new GrantedRole("editor", new GrantLimits { Site = "docs" })], access);
        Task<RedirectList> ListedAsync(string? site, Actor actor) => host.Executor.ExecuteAsync(new ListRedirects { Site = site }, new ExecutionOptions(actor), Ct);
        Task<AddressCheck> CheckedAsync(string? site, string address) => host.Executor.ExecuteAsync(new CheckAddress { Site = site, Address = address }, new ExecutionOptions(limited), Ct);

        // The only site it reads, so it needn't be named.
        var own = Assert.Single((await ListedAsync(null, limited)).Items);
        Assert.Equal(("/en/old", "/en"), (own.From, own.To?.Url));
        // What it may do with the entry is said, as entries.get says it.
        Assert.NotNull(own.Rights);
        Assert.Null((await ListedAsync("docs", Actor.LocalDeveloper("test"))).Items[0].Rights);
        Assert.Equal("page", (await CheckedAsync("docs", "/en/old")).Outcome);
        Assert.Equal("site", (await Assert.ThrowsAsync<ProblemException>(() => ListedAsync("main", limited))).Problem.Reason);
        Assert.Equal("site", (await Assert.ThrowsAsync<ProblemException>(() => CheckedAsync("main", "/old"))).Problem.Reason);
        Assert.Equal("host", (await Assert.ThrowsAsync<ProblemException>(() => CheckedAsync(null, "https://www.example.com/old"))).Problem.Reason);
    }

    [Fact]
    public async Task What_is_read_does_not_grow_with_the_redirects()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read together is decided in the core, for both storages.");
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var trips = new List<long>();
        foreach (var size in new[] { 3, 20 })
        {
            for (var i = 0; i < size; i++)
            {
                var page = await Routes.PageAsync(host, $"page-{size}-{i}", section);
                await Entries.CreateAndPublishAsync(host, Redirect($"/made-{size}-{i}", To(page)));
            }
            await RenameAsync(host, section, $"section-{size}");
            trips.Add(await DerivedDraftRouteTests.RoundTripsAsync(host, () => ListAsync(host, "site=main&limit=100")));
            trips.Add(await DerivedDraftRouteTests.RoundTripsAsync(host, () => ListAsync(host, "site=main&limit=100&q=page")));
        }
        Assert.Equal((trips[0], trips[1]), (trips[2], trips[3]));
        Assert.InRange(trips[0], 1, 30);
    }
}
