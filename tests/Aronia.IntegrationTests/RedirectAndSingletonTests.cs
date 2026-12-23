using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Reading;

namespace Aronia.IntegrationTests;

/// <summary>Route history, manual redirects (the built-in redirect type) and their loops.</summary>
public sealed class RedirectTests
{
    private static JsonObject Redirect(string from, JsonObject to, int? status = null, string site = "main") => new()
    {
        ["type"] = "redirect",
        ["site"] = site,
        ["fields"] = new JsonObject { ["from"] = from, ["to"] = to, ["status"] = status },
    };

    private static JsonObject To(string entry) => new() { ["kind"] = "internal", ["ref"] = entry };

    private static JsonObject Href(string href) => new() { ["kind"] = "external", ["href"] = href };

    private static JsonObject Gone(string from, string site = "main") => new()
    {
        ["type"] = "redirect",
        ["site"] = site,
        ["fields"] = new JsonObject { ["from"] = from, ["status"] = 410 },
    };

    [Fact]
    public async Task A_slug_change_keeps_the_old_url_as_a_redirect_and_an_unpublished_page_is_gone()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "old", root);
        (await Routes.SlugAsync(host, page, "new")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, page);
        Assert.Equal(("/new", 301), await Routes.RedirectAsync(host, "/old"));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.routes WHERE kind = 'redirect' AND path = '/old' AND expires_at > now() + interval '1000 days'"));

        // Unpublished: both URLs report that the page is gone (a 404 with reason gone).
        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        (await Routes.ResolveAsync(host, "/new")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        (await Routes.ResolveAsync(host, "/old")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        (await Routes.ResolveAsync(host, "/never")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Published again elsewhere: the old URLs redirect to it again.
        (await Routes.SlugAsync(host, page, "newer")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, page);
        Assert.Equal(("/newer", 301), await Routes.RedirectAsync(host, "/new"));
        Assert.Equal(("/newer", 301), await Routes.RedirectAsync(host, "/old"));

        // An expired redirect doesn't resolve.
        host.Clock.Advance(TimeSpan.FromDays(3 * 365 + 1));
        (await Routes.ResolveAsync(host, "/old")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    /// <summary>Every front end's form of the same visitor's path (tests/fixtures/redirects), so a location that is right for one is for all.</summary>
    [Fact]
    public async Task A_prefix_redirect_keeps_the_rest_of_the_path_as_the_visitor_wrote_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:main:Origin"] = "https://www.example.com", ["Aronia:Sites:main:Aliases:0"] = "example.com",
        });
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Entries.CreateAndPublishAsync(host, Redirect("/old/*", To(news)));
        await Entries.CreateAndPublishAsync(host, Redirect("/ext/*", Href("https://example.org/x/")));
        await Entries.CreateAndPublishAsync(host, Redirect("/top/*", Href("/")));
        await Entries.CreateAndPublishAsync(host, Redirect("/campaign", Href("https://example.org/å b?q=a%20b&r=%3F#c%23d")));

        foreach (var rest in JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(CompleteModelTests.RepositoryRoot(), "tests", "fixtures", "redirects", "paths.json"), TestContext.Current.CancellationToken))!["rests"]!.AsArray())
        {
            var (sent, start, kept) = ((string)rest!["sent"]!, (string)rest["start"]!, (string)rest["kept"]!);
            foreach (var (from, to) in new[] { ("/old/", "/news/"), ("/ext/", "https://example.org/x/"), ("/top/", "/") })
            {
                foreach (var query in new[]
                {
                    "sites/main/resolve?path=" + Uri.EscapeDataString(from + sent), "sites/main/resolve?path=" + Uri.EscapeDataString(from + start),
                    "resolve?url=" + Uri.EscapeDataString("https://www.example.com" + from + sent + "?page=2"),
                })
                {
                    Assert.Equal((query, to + kept), (query, (string?)(await host.Query.GetJson(query)).Expect(HttpStatusCode.OK).Json["location"]));
                }
            }
            var alias = (await host.Query.GetJson("resolve?url=" + Uri.EscapeDataString($"https://example.com/old/{sent}?q={sent}"))).Expect(HttpStatusCode.OK).Json;
            Assert.Equal($"https://www.example.com/old/{sent}?q={sent}", (string?)alias["location"]);
        }

        // A backslash can't stand in a URL's path, so it is encoded.
        Assert.Equal(("/%5Cexample.org", 301), await Routes.RedirectAsync(host, "/top/\\example.org"));
        (await Routes.ResolveAsync(host, "/top//example.org")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        // A query string ends a path that is given with one, and an encoded question mark in a URL doesn't.
        Assert.Equal(("/news/a", 301), await Routes.RedirectAsync(host, "/old/a?b=1"));
        Assert.Equal(news, await Routes.EntryAtAsync(host, "/news?b=1"));
        (await host.Query.GetJson("resolve?url=" + Uri.EscapeDataString("https://www.example.com/news%3Fb"))).Problem(HttpStatusCode.NotFound, "not_found", "route");
        // An address someone wrote is theirs, byte for byte.
        Assert.Equal(("https://example.org/å b?q=a%20b&r=%3F#c%23d", 301), await Routes.RedirectAsync(host, "/campaign"));
    }

    /// <summary>The same table, of paths a redirect is from: every surface and every front end's form of the path finds it.</summary>
    [Fact]
    public async Task A_redirect_is_found_at_the_path_as_the_visitor_s_url_has_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sites:main:Origin"] = "https://www.example.com" });
        await Routes.PageAsync(host, "home");
        var table = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(CompleteModelTests.RepositoryRoot(), "tests", "fixtures", "redirects", "paths.json"), TestContext.Current.CancellationToken))!;
        var rows = table["froms"]!.AsArray().Select(row => (Row: row!, Found: true)).Concat(table["misses"]!.AsArray().Select(row => (Row: row!, Found: false))).ToList();
        foreach (var from in rows.Select(r => (string)r.Row["from"]!).Distinct())
        {
            await Entries.CreateAndPublishAsync(host, Redirect("/" + from, Href("https://example.org/to?" + Uri.EscapeDataString(from))));
            await Entries.CreateAndPublishAsync(host, Redirect("/below/" + from + "/*", Href("https://example.org/below/" + Uri.EscapeDataString(from))));
        }
        var site = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main" }, null, TestContext.Current.CancellationToken);
        foreach (var (row, found) in rows)
        {
            var (from, sent, start) = ((string)row["from"]!, (string)row["sent"]!, (string)row["start"]!);
            await LeadsAsync("/" + sent, "/" + start, found ? "https://example.org/to?" + Uri.EscapeDataString(from) : null);
            await LeadsAsync($"/below/{sent}/a%3Fb%20c", $"/below/{start}/a%3Fb c", found ? $"https://example.org/below/{Uri.EscapeDataString(from)}/a%3Fb%20c" : null);
        }
        // U+0000 is in no path.
        await LeadsAsync("/a%00b", "/a%00b", null);

        async Task LeadsAsync(string sent, string start, string? location)
        {
            var byUrl = await host.Query.GetJson("resolve?url=" + Uri.EscapeDataString("https://www.example.com" + sent));
            Is(sent, "url", byUrl);
            foreach (var path in new[] { sent, start })
            {
                Is(path, "path", await Routes.ResolveAsync(host, path));
                var batch = (await host.Query.PostJson("batch", new JsonObject { ["r"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = path } } })).Expect(HttpStatusCode.OK).Json;
                Assert.Equal((path, "batch", location), (path, "batch", (string?)batch["r"]?["location"]));
                var graph = (await host.Query.PostJson("graphql", new JsonObject
                {
                    ["query"] = "query($path: String!) { resolve(site: \"main\", path: $path) { ... on Redirect { location } } }", ["variables"] = new JsonObject { ["path"] = path },
                })).Expect(HttpStatusCode.OK).Json;
                Assert.Equal((path, "graphql", location), (path, "graphql", (string?)graph["data"]!["resolve"]?["location"]));
                Assert.Equal((path, "typed", location), (path, "typed", (await site.ResolveAsync(path, TestContext.Current.CancellationToken) as ResolvedRedirect)?.Location));
            }

            void Is(string path, string surface, Reply reply)
            {
                if (location is null)
                {
                    reply.Problem(HttpStatusCode.NotFound, "not_found", "route");
                    return;
                }
                Assert.Equal((path, surface, location), (path, surface, (string?)reply.Expect(HttpStatusCode.OK).Json["location"]));
            }
        }
    }

    [Fact]
    public async Task An_encoded_path_is_matched_decoded_once()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var archive = await Routes.PageAsync(host, "archive", news);

        // A miss, which names the path it was matched on.
        var miss = await Routes.ResolveAsync(host, "/gr%C3%B8nn");
        miss.Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.Contains("/grønn", (string?)miss.Json["detail"], StringComparison.Ordinal);
        Assert.Contains("r:main:en", miss.Header("Cache-Tag")!.Split(','));

        // A page.
        var page = (await Routes.ResolveAsync(host, "/n%65ws")).Expect(HttpStatusCode.OK);
        Assert.Equal((news, "/news"), ((string?)page.Json["entry"]!["id"], (string?)page.Json["route"]!["path"]));
        Assert.DoesNotContain("r:main:en", page.Header("Cache-Tag")!.Split(','));
        Assert.DoesNotContain("r:main:en", (await Routes.ResolveAsync(host, "/news")).Header("Cache-Tag")!.Split(','));
        // An encoded slash is none, a dot segment leads nowhere, and U+0000 is in no route.
        foreach (var path in new[] { "/news%2Farchive", "/n%65ws%2Farchive", "/news/%2E%2E/news", "/news/%2e", "/news%00", "/news%2F", "/news%3F", "/news%23a", "/news%5Carchive", "/news%2561rchive" })
        {
            (await Routes.ResolveAsync(host, path)).Problem(HttpStatusCode.NotFound, "not_found", "route");
        }

        // A link encoded twice has a redirect to the page it meant, which stays where it is.
        await Entries.CreateAndPublishAsync(host, Redirect("/n%2565ws", To(news)));
        Assert.Equal(("/news", 301), await Routes.RedirectAsync(host, "/n%2565ws"));
        Assert.Equal(news, await Routes.EntryAtAsync(host, "/n%65ws"));

        // Below a prefix redirect, what is at the decoded path itself, or a longer prefix of it, comes first, as for resolve?url=.
        await Entries.CreateAndPublishAsync(host, Redirect("/old/*", Href("/new")));
        await Entries.CreateAndPublishAsync(host, Redirect("/old/blå", Href("/one")));
        await Entries.CreateAndPublishAsync(host, Redirect("/old/rød/*", Href("/red")));
        Assert.Equal(("/one", 301), await Routes.RedirectAsync(host, "/old/bl%C3%A5"));
        Assert.Equal(("/red/a%3Fb", 301), await Routes.RedirectAsync(host, "/old/r%C3%B8d/a%3Fb"));
        Assert.Equal(("/new/gr%C3%B8nn", 301), await Routes.RedirectAsync(host, "/old/gr%C3%B8nn"));
        Assert.Equal(("/new/bl%C3%A5%2Fa", 301), await Routes.RedirectAsync(host, "/old/bl%C3%A5%2Fa"));
        Assert.Equal(archive, await Routes.EntryAtAsync(host, "/news/%61rchive"));

        // A preview stack: the page's path there, and the one it has published.
        (await Routes.SlugAsync(host, archive, "older")).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var drafted = (await host.Query.GetJson("sites/main/resolve?path=" + Uri.EscapeDataString("/news/%6Flder"), PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(archive, (string?)drafted["entry"]!["id"]);
        var moved = (await host.Query.GetJson("sites/main/resolve?path=" + Uri.EscapeDataString("/news/%61rchive"), PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("/news/older", (string?)moved["location"]);

        // The locale is the decoded path's.
        await Entries.CreateAndPublishAsync(host, Redirect("/nb/blå", Href("/nb/ny"), site: "docs"));
        var norwegian = (await Routes.ResolveAsync(host, "/%6Eb/bl%C3%A5", "docs")).Expect(HttpStatusCode.OK);
        Assert.Equal(("/nb/ny", "nb"), ((string?)norwegian.Json["location"], (string?)norwegian.Json["locale"]));
        Assert.Contains("r:docs:nb", (await Routes.ResolveAsync(host, "/%6Eb/r%C3%B8d", "docs")).Header("Cache-Tag")!.Split(','));
    }

    [Fact]
    public async Task A_manual_redirect_points_at_a_page_or_a_url_and_a_prefix_redirect_keeps_the_rest()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);

        var toPage = await Entries.CreateAndPublishAsync(host, Redirect("/campaign", To(news), 302));
        Assert.Equal(("/news", 302), await Routes.RedirectAsync(host, "/campaign"));
        await Entries.CreateAndPublishAsync(host, Redirect("/elsewhere", Href("https://example.com/landing")));
        Assert.Equal(("https://example.com/landing", 301), await Routes.RedirectAsync(host, "/elsewhere"));
        await Entries.CreateAndPublishAsync(host, Redirect("/old-blog/*", To(news)));
        Assert.Equal(("/news/2026/a-post", 301), await Routes.RedirectAsync(host, "/old-blog/2026/a-post"));

        // A location goes into a header, so it never holds a line break: one in the requested path is encoded again, and one in a
        // stored address is left out, as a browser reads it.
        Assert.Equal(("/news/a%0D%0Ab", 301), await Routes.RedirectAsync(host, "/old-blog/a\r\nb"));
        await Entries.CreateAndPublishAsync(host, Redirect("/broken", Href("https://example.com/land\r\ning\n")));
        Assert.Equal(("https://example.com/landing", 301), await Routes.RedirectAsync(host, "/broken"));

        // It follows the page's current URL.
        (await Routes.SlugAsync(host, news, "updates")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, news);
        Assert.Equal(("/updates", 302), await Routes.RedirectAsync(host, "/campaign"));

        // Unpublishing the redirect entry removes the route.
        (await host.Authoring.PostJson($"entries/{toPage}/unpublish")).Expect(HttpStatusCode.OK);
        (await Routes.ResolveAsync(host, "/campaign")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task A_redirect_that_loops_or_shadows_a_page_is_refused()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);

        // From the target's own URL.
        var self = await Entries.CreateAsync(host, Redirect("/news", To(news)));
        (await host.Authoring.PostJson($"entries/{self}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        var below = await Entries.CreateAsync(host, Redirect("/news/*", To(news)));
        (await host.Authoring.PostJson($"entries/{below}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");

        // Through another redirect.
        await Entries.CreateAndPublishAsync(host, Redirect("/a", Href("/b")));
        var back = await Entries.CreateAsync(host, Redirect("/b", Href("/a")));
        (await host.Authoring.PostJson($"entries/{back}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");

        // A line break in an address isn't part of where it leads, here or in one stored before it was left out.
        foreach (var href in new[] { "/x\n", "/\r\nx" })
        {
            var broken = await Entries.CreateAsync(host, Redirect("/x", Href(href)));
            (await host.Authoring.PostJson($"entries/{broken}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
        }
        await Entries.CreateAndPublishAsync(host, Redirect("/d", Href("/e\n")));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE path = '/d' AND location = '/e'"));
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET location = ' /e\n ' WHERE path = '/d'");
        var stored = await Entries.CreateAsync(host, Redirect("/e", Href("/d")));
        (await host.Authoring.PostJson($"entries/{stored}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");

        // A from-path that isn't a path or that no request can have, and a status that isn't a redirect.
        foreach (var from in new[] { "old", "/*", "/old/../a", "/old/%2E%2E/a", "/old/%2e/*", "/old%00" })
        {
            var bad = await Entries.CreateAsync(host, Redirect(from, To(news)));
            (await host.Authoring.PostJson($"entries/{bad}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        }
        var status = await Entries.CreateAsync(host, Redirect("/c", To(news), 304));
        (await host.Authoring.PostJson($"entries/{status}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        // Redirects belong to a site.
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "redirect", ["fields"] = new JsonObject() })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_redirect_written_encoded_is_from_the_path_it_reads_as()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);

        // The route is converted; the entry keeps what was written, in its draft and published, and so publishing it again is the same.
        var berry = await Entries.CreateAndPublishAsync(host, Redirect("/bl%C3%A5b%c3%a6r/", Href("/gr%C3%B8t?q=%C3%A5#%C3%A6")));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE path = '/blåbær' AND location = '/gr%C3%B8t?q=%C3%A5#%C3%A6'"));
        Assert.Equal("/bl%C3%A5b%c3%a6r/", (string?)(await host.Query.GetJson($"entries/{berry}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["from"]);
        Assert.Equal(("/gr%C3%B8t?q=%C3%A5#%C3%A6", 301), await Routes.RedirectAsync(host, "/blåbær"));
        await Entries.CreateAndPublishAsync(host, Redirect("/%C3%B8l%3F/*", To(news)));
        Assert.Equal(("/news/a", 301), await Routes.RedirectAsync(host, "/%C3%B8l%3F/a"));

        // The same path written another way is the same path: another redirect's, a page's, and another in the same changeset.
        var refused = await RefusedAsync("/blåbær", Href("/x"), HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal((berry, "/blåbær"), ((string?)refused["conflictingEntry"], (string?)refused["path"]));
        await RefusedAsync("/%C3%B8l%3f/*", Href("/x"), HttpStatusCode.Conflict, "conflict", "routeTaken");
        await RefusedAsync("/n%65ws", Href("/x"), HttpStatusCode.Conflict, "conflict", "routeTaken");
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/r%C3%B8d", Href("/x")).With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/rød", Href("/y")).With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        // An encoded slash, and a question mark, are other paths than what they'd be written as themselves.
        await RefusedAsync("/news?x", Href("/x"), HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        await Entries.CreateAndPublishAsync(host, Redirect("/news%3Fx", Href("/x")));
        await Entries.CreateAndPublishAsync(host, Redirect("/news%2Fx", Href("/slash")));
        Assert.Equal(("/slash", 301), await Routes.RedirectAsync(host, "/news%2Fx"));
        (await Routes.ResolveAsync(host, "/news/x")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Its locale is the one of the path it reads as.
        await Entries.CreateAndPublishAsync(host, Redirect("/%6Eb/bl%C3%A5", Href("/nb/ny"), site: "docs"));
        Assert.Equal("nb", (string?)(await Routes.ResolveAsync(host, "/nb/blå", "docs")).Expect(HttpStatusCode.OK).Json["locale"]);

        async Task<JsonNode> RefusedAsync(string from, JsonObject to, HttpStatusCode status, string code, string reason)
        {
            var entry = await Entries.CreateAsync(host, Redirect(from, to));
            return (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(status, code, reason);
        }
    }

    [Theory]
    [InlineData("/rød", "/r%C3%B8d")]
    [InlineData("/r%C3%B8d", "/rød")]
    [InlineData("/r%C3%B8d", "/r%c3%b8d/?page=2#top")]
    [InlineData("/r%C3%B8d/*", "/rød/a")]
    [InlineData("/rød/*", "/r%C3%B8d/a?page=2")]
    [InlineData("/a%2541", "/a%2541")]
    [InlineData("/a%252Fb", "/a%252Fb")]
    [InlineData("/v%2Fw", "/v%252Fw")]
    [InlineData("/v%252Fw", "/v%2Fw")]
    [InlineData("/v%25FF", "/v%FF")]
    [InlineData("/rød", "/other%20page", "/other page", "/r%C3%B8d")]
    [InlineData("/r%C3%B8d", "/other page#x", "/other%20page", "/rød?x")]
    [InlineData("/n", "/x/../n")]
    [InlineData("/n", "/x/%2e%2E/n?q=1")]
    [InlineData("/n", "/%2e/n")]
    [InlineData("/n", "/n/x/.\t.#top")]
    [InlineData("/n", "\\n")]
    [InlineData("/n", "/x\\..\\n")]
    [InlineData("/n", "?a=1")]
    [InlineData("/n", "?a=..")]
    [InlineData("/n", "#top")]
    [InlineData("/n", "n")]
    [InlineData("/n", "./n")]
    [InlineData("/n", " /n")]
    [InlineData("/n", "/n ")]
    [InlineData("/n", "https:/n")]
    [InlineData("/n/*", "/n\\a")]
    [InlineData("/n/*", "https:/n")]
    [InlineData("/n/m", "m")]
    [InlineData("/n/m", "../n/m")]
    [InlineData("/r%C3%B8d", "rød")]
    [InlineData("/a%3Fb", "?q")]
    [InlineData("/v%25FF", "#top")]
    [InlineData("/100%25", "100%")]
    [InlineData("/p/a", "b", "/p/b", "a")]
    public async Task A_redirect_that_leads_to_its_own_path_written_another_way_is_a_loop(string from, string to, string? through = null, string? back = null)
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        if (through is not null)
        {
            await Entries.CreateAndPublishAsync(host, Redirect(through, Href(back!)));
        }
        var entry = await Entries.CreateAsync(host, Redirect(from, Href(to)));
        var refused = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
        Assert.Equal("/fields/to", (string?)refused["errors"]![0]!["pointer"]);
    }

    /// <summary>Redirects are followed as they are served: an exact one before one from a prefix, the longest prefix first, with the rest of the path kept.</summary>
    [Theory]
    [InlineData("/p1/*", "/p2", "/p2/*", "/p1")]
    [InlineData("/p1/*", "/p2/", "/p2/*", "/p1/")]
    [InlineData("/r%C3%B8d/*", "/bl%C3%A5", "/blå/*", "/rød")]
    [InlineData("/p1/*", "/p2", "/p2/*", "/p3/a", "/p3/*", "/p1")]
    [InlineData("/p1/*", "/p2", "/p2/x", "/other", "/p2/*", "/p1")]
    [InlineData("/p1/*", "/p2", "/p1/a/*", "/other", "/p2/*", "/p1")]
    [InlineData("/p/*", "/q", "/q/a", "/p/a")]
    [InlineData("/p/*", "/q", "/q/a/*", "/p/a")]
    [InlineData("/p/*", "/top?q=1", "/top", "/p/a")]
    [InlineData("/p/*", "/", "/a", "/p/a")]
    public async Task Redirects_from_prefixes_that_lead_to_each_other_are_a_loop(params string[] redirects)
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        for (var i = 0; i < redirects.Length - 2; i += 2)
        {
            await Entries.CreateAndPublishAsync(host, Redirect(redirects[i], Href(redirects[i + 1])));
        }
        var last = await Entries.CreateAsync(host, Redirect(redirects[^2], Href(redirects[^1])));
        (await host.Authoring.PostJson($"entries/{last}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
    }

    [Theory]
    [InlineData("/p/x", "/q/x", "/p/*", "/q", "/q/x", "/other", "/q/*", "/r")]
    [InlineData("/p/x", "/q/x/y", "/q/x/*", "/other", "/q/*", "/p", "/p/x", "/q/x/y")]
    [InlineData("/p/x", "/q/x", "/q/x", "/other", "/q/*", "/p", "/p/x", "/q/x")]
    [InlineData("/p/a", "/q/a", "/q/*", "/p/b", "/p/a", "/q/a")]
    [InlineData("/p", "/q", "/q/*", "/p", "/p", "/q")]
    [InlineData("/p/a", "/q/a", "/q/*", "https://example.com/p", "/p/*", "/q")]
    public async Task Redirects_from_prefixes_that_end_are_no_loop(string asked, string location, params string[] redirects)
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        for (var i = 0; i < redirects.Length; i += 2)
        {
            await Entries.CreateAndPublishAsync(host, Redirect(redirects[i], Href(redirects[i + 1])));
        }
        Assert.Equal((location, 301), await Routes.RedirectAsync(host, asked));
        for (var hops = 0; location.StartsWith('/') && await Routes.ResolveAsync(host, location) is { Status: HttpStatusCode.OK } next; hops++)
        {
            Assert.True(hops < 10, "The redirects never end.");
            location = (string)next.Json["location"]!;
        }
    }

    /// <summary>A page below a prefix is served there, so a redirect to it doesn't come back.</summary>
    [Fact]
    public async Task A_redirect_to_a_page_below_a_redirected_prefix_is_no_loop()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "section", root);
        var page = await Routes.PageAsync(host, "x", section);
        await Entries.CreateAndPublishAsync(host, Redirect("/section/*", Href("/")));
        await Entries.CreateAndPublishAsync(host, Redirect("/x", To(page)));
        Assert.Equal(("/section/x", 301), await Routes.RedirectAsync(host, "/x"));
        var gone = await Entries.CreateAsync(host, Redirect("/y", Href("/section/y")));
        (await host.Authoring.PostJson($"entries/{gone}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
    }

    /// <summary>Redirects stored before they were refused, which make each path longer: following them ends.</summary>
    [Fact]
    public async Task Following_redirects_that_never_come_back_to_a_path_ends()
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, Redirect("/x/*", Href("/y/a")));
        await Entries.CreateAndPublishAsync(host, Redirect("/y/*", Href("/z")));
        await Database.ExecuteAsync(host, "UPDATE aronia.routes SET location = '/x/b' WHERE path = '/y'");
        await Entries.CreateAndPublishAsync(host, Redirect("/start", Href("/x/1")));
        Assert.Equal(("/x/1", 301), await Routes.RedirectAsync(host, "/start"));
    }

    [Theory]
    [InlineData("../y")]
    [InlineData("y")]
    [InlineData("?a=1")]
    [InlineData("#top")]
    public async Task A_redirect_from_a_prefix_to_a_relative_address_is_refused(string to)
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        var entry = await Entries.CreateAsync(host, Redirect("/n/*", Href(to)));
        var refused = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/to", (string?)refused["errors"]![0]!["pointer"]);
    }

    [Theory]
    [InlineData("/a%2Fb", "/a/b")]
    [InlineData("/n%2565ws", "/n%65ws")]
    [InlineData("/a%2541", "/aA")]
    [InlineData("/a%3Fb", "/a?b")]
    public async Task A_redirect_to_another_path_that_looks_like_its_own_is_no_loop(string from, string to)
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        await Entries.CreateAndPublishAsync(host, Redirect(from, Href(to)));
        Assert.Equal((to, 301), await Routes.RedirectAsync(host, from));
        (await Routes.ResolveAsync(host, to)).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Redirects_from_one_path_in_two_sites_publish_in_one_changeset()
    {
        await using var host = await Routes.StartAsync();
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/old-page", Href("https://example.com/main"), site: "main").With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/old-page", Href("https://example.com/docs"), site: "docs").With("changeset", cs));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(("https://example.com/main", 301), await Routes.RedirectAsync(host, "/old-page", "main"));
        Assert.Equal(("https://example.com/docs", 301), await Routes.RedirectAsync(host, "/old-page", "docs"));
    }

    [Fact]
    public async Task Prefix_redirects_from_one_path_in_two_sites_publish_in_one_changeset()
    {
        await using var host = await Routes.StartAsync();
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/old/*", Href("https://example.com/main"), site: "main").With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/old/*", Href("https://example.com/docs"), site: "docs").With("changeset", cs));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(("https://example.com/main/2026/a-post", 301), await Routes.RedirectAsync(host, "/old/2026/a-post", "main"));
        Assert.Equal(("https://example.com/docs/2026/a-post", 301), await Routes.RedirectAsync(host, "/old/2026/a-post", "docs"));
    }

    [Fact]
    public async Task Two_redirects_from_one_path_in_one_site_in_one_changeset_are_refused()
    {
        await using var host = await Routes.StartAsync();
        var cs = await Cs.CreateAsync(host);
        var first = await Entries.CreateAsync(host, Redirect("/same", Href("https://example.com/one")).With("changeset", cs));
        var second = await Entries.CreateAsync(host, Redirect("/same", Href("https://example.com/two")).With("changeset", cs));

        var refused = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        var conflicting = (string?)refused["conflictingEntry"];
        Assert.True(conflicting == first || conflicting == second, $"Expected '{conflicting}' to name one of the two redirects.");
        Assert.Equal("/fields/from", (string?)refused["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Redirects_that_would_loop_across_two_sites_are_not_a_loop()
    {
        await using var host = await Routes.StartAsync();
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/a", Href("/b"), site: "main").With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/b", Href("/a"), site: "docs").With("changeset", cs));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(("/b", 301), await Routes.RedirectAsync(host, "/a", "main"));
        Assert.Equal(("/a", 301), await Routes.RedirectAsync(host, "/b", "docs"));
    }

    [Fact]
    public async Task Redirects_that_loop_through_each_other_in_one_site_are_refused()
    {
        await using var host = await Routes.StartAsync();
        var cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/a", Href("/b")).With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/b", Href("/a")).With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");

        cs = await Cs.CreateAsync(host);
        await Entries.CreateAsync(host, Redirect("/c/*", Href("/d")).With("changeset", cs));
        await Entries.CreateAsync(host, Redirect("/d/*", Href("/c")).With("changeset", cs));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "redirectLoop");
    }

    [Theory]
    [InlineData("/archive?page=1")]
    [InlineData("/archive#top")]
    [InlineData("/old/*?x=1")]
    public async Task A_redirect_from_a_query_or_fragment_warns_on_a_draft_and_is_refused_when_published(string from)
    {
        await using var host = await Routes.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Redirect(from, Href("https://example.com")))).Expect(HttpStatusCode.Created);
        var redirect = (string)created.Json["entry"]!["id"]!;
        var warning = Assert.Single(created.Json["warnings"]!.AsArray())!;
        Assert.Equal("fieldInvalid", (string?)warning["code"]);
        Assert.Equal("/fields/from", (string?)warning["path"]);
        Assert.Contains($"Leave out '{from[from.IndexOfAny('?', '#')..]}'", (string?)warning["message"], StringComparison.Ordinal);
        Assert.EndsWith("(enforced when publishing)", (string?)warning["message"], StringComparison.Ordinal);

        var updated = (await host.Authoring.PatchJson($"entries/{redirect}", new JsonObject { ["set"] = new JsonObject { ["from"] = from } })).Expect(HttpStatusCode.OK);
        Assert.Contains(updated.Json["warnings"]!.AsArray(), w => (string?)w!["path"] == "/fields/from");

        var plan = (JsonObject)JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "9b0c6a6c-8f16-4d2f-8c43-7e58b0e1c3a1", "changeset": { "title": "Redirect" },
              "steps": [ { "create": "redirect", "key": "old", "site": "main", "fields": { "from": "{{from}}", "to": { "kind": "external", "href": "https://example.com" } } } ],
              "publish": false
            }
            """)!;
        foreach (var dryRun in new[] { true, false })
        {
            var applied = (await host.Authoring.PostJson($"plans/apply{(dryRun ? "?dryRun=true" : "")}", new JsonObject { ["plan"] = plan.DeepClone() })).Expect(HttpStatusCode.OK).Json;
            var planned = Assert.Single(applied["warnings"]!.AsArray())!;
            Assert.Equal("fieldInvalid", (string?)planned["code"]);
            Assert.Equal("/steps/0/fields/from", (string?)planned["path"]);
            Assert.Contains($"Leave out '{from[from.IndexOfAny('?', '#')..]}'", (string?)planned["message"], StringComparison.Ordinal);
        }

        var refused = (await host.Authoring.PostJson($"entries/{redirect}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var error = Assert.Single(refused["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/from")!;
        Assert.Equal("fieldInvalid", (string?)error["code"]);
        Assert.Contains($"Leave out '{from[from.IndexOfAny('?', '#')..]}'", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_published_redirect_stored_with_a_query_can_be_edited_and_published_without_it()
    {
        await using var host = await Routes.StartAsync();
        await Routes.PageAsync(host, "home");
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect("/archive", Href("https://example.com/archive")));
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = jsonb_set(data, '{from}', '\"/archive?page=1\"') WHERE entry_id = $1::uuid", redirect);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,from}', '\"/archive?page=1\"') WHERE entry_id = $1::uuid", redirect);

        var updated = (await host.Authoring.PatchJson($"entries/{redirect}", new JsonObject { ["set"] = new JsonObject { ["from"] = "/archive" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(updated["warnings"]!.AsArray());
        await Routes.PublishAsync(host, redirect);
        Assert.Equal(("https://example.com/archive", 301), await Routes.RedirectAsync(host, "/archive"));
    }

    [Fact]
    public async Task A_redirect_to_another_address_is_served_as_it_was_written()
    {
        await using var host = await Routes.StartAsync();
        string[] targets =
        [
            "/x/../y", "/a..b", "/v1.0", "/...", "/.well-known/x", "/a./b", "/x/%2e%2ea", "/%252e%252e/x", "/a%5Cb", "/a%2F..%2Fb", "/r%C3%B8d", "/a:b",
            "/x/", "/", "/x?to=/a/../b\\c", "/x#/../y", "/a b", "guide/intro", "https://example.com/a/../b", "//example.com/a/./b", "mailto:a@example.com",
            // .NET's Uri throws on this one.
            "https://\u200E\u200E\u200E\u2066/",
        ];
        for (var i = 0; i < targets.Length; i++)
        {
            await Entries.CreateAndPublishAsync(host, Redirect($"/from-{i}", Href(targets[i])));
            Assert.Equal((targets[i], 301), await Routes.RedirectAsync(host, $"/from-{i}"));
        }
        // The same path on another host.
        await Entries.CreateAndPublishAsync(host, Redirect("/moved", Href("//example.com/moved")));
        Assert.Equal(("//example.com/moved", 301), await Routes.RedirectAsync(host, "/moved"));
        // The spaces around an address are no part of it, for a browser or here.
        await Entries.CreateAndPublishAsync(host, Redirect("/spaced", Href(" /land ing ")));
        Assert.Equal(("/land ing", 301), await Routes.RedirectAsync(host, "/spaced"));
    }

    [Fact]
    public async Task A_redirect_to_a_url_with_a_query_works()
    {
        await using var host = await Routes.StartAsync();
        await Entries.CreateAndPublishAsync(host, Redirect("/search", Href("/results?page=2")));
        Assert.Equal(("/results?page=2", 301), await Routes.RedirectAsync(host, "/search"));
    }

    [Fact]
    public async Task A_live_redirect_stored_with_a_query_survives_a_schema_plan_that_reroutes_its_type()
    {
        await using var host = await Routes.StartAsync();
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect("/archive", Href("https://example.com/archive")));
        await Database.ExecuteAsync(host,
            "UPDATE aronia.versions SET data = jsonb_set(data, '{from}', '\"/archive?page=1\"') WHERE entry_id = $1::uuid", redirect);
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,from}', '\"/archive?page=1\"') WHERE entry_id = $1::uuid", redirect);
        // So do one stored with a relative address from a prefix, and one that leads back to itself.
        foreach (var (from, to) in new[] { ("/n/*", "../y"), ("/m/*", "/m") })
        {
            var stored = await Entries.CreateAndPublishAsync(host, Redirect(from, Href("https://example.com/")));
            await Database.ExecuteAsync(host, $"UPDATE aronia.versions SET data = jsonb_set(data, '{{to,href}}', '\"{to}\"') WHERE entry_id = $1::uuid", stored);
            await Database.ExecuteAsync(host, $"UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{{fields,to,href}}', '\"{to}\"') WHERE entry_id = $1::uuid", stored);
        }

        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            SchemaPlanTests.Type(m, "redirect")["route"] = new JsonObject { ["tokens"] = new JsonArray("literal:old") };
        });
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = Assert.Single(plan["steps"]!.AsArray(), s => (string?)s!["kind"] == "route")!;
        Assert.Equal("redirect", (string?)step["type"]);
        await SchemaPlanTests.ApplyAsync(host);

        Assert.Equal(("https://example.com/archive", 301), await Routes.RedirectAsync(host, "/archive"));
    }

    [Fact]
    public async Task A_gone_redirect_answers_410_and_a_page_published_later_is_served_there()
    {
        await using var host = await Routes.StartAsync();
        var home = await Routes.PageAsync(host, "home");
        var exact = await Entries.CreateAndPublishAsync(host, Gone("/legacy"));
        var prefix = await Entries.CreateAndPublishAsync(host, Gone("/old/*"));
        var plain = await Entries.CreateAndPublishAsync(host, Gone("/removed"));

        // Every resolve surface answers a 200 with kind gone and the locale, not a 404 problem and not a redirect.
        foreach (var path in new[] { "/legacy", "/old/a/b" })
        {
            var reply = (await Routes.ResolveAsync(host, path)).Expect(HttpStatusCode.OK);
            Assert.Equal(("gone", "en", false), ((string?)reply.Json["kind"], (string?)reply.Json["locale"], reply.Json.ContainsKey("location")));
            var tags = reply.Header("Cache-Tag")!.Split(',');
            Assert.Contains("r:main:en", tags);
            if (path == "/legacy")
            {
                Assert.Contains($"e:{exact}", tags);
                Assert.DoesNotContain($"e:{prefix}", tags);
            }
            else
            {
                Assert.Contains($"e:{prefix}", tags);
            }
            var batch = (await host.Query.PostJson("batch", new JsonObject { ["gone"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = path } } }))
                .Expect(HttpStatusCode.OK).Json;
            Assert.Equal(("gone", "en"), ((string?)batch["gone"]!["kind"], (string?)batch["gone"]!["locale"]));
        }
        var graph = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "query($path: String!) { resolve(site: \"main\", path: $path) { __typename ... on Gone { locale } ... on Redirect { location } } }",
            ["variables"] = new JsonObject { ["path"] = "/legacy" },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("Gone", "en"), ((string?)graph["data"]!["resolve"]!["__typename"], (string?)graph["data"]!["resolve"]!["locale"]));
        var site = await host.Services.GetRequiredService<Aronia.Reading.SiteReaders>().OpenAsync(new ReadRequest { Site = "main" }, null, TestContext.Current.CancellationToken);
        Assert.Equal(new ResolvedGone("en"), await site.ResolveAsync("/legacy", TestContext.Current.CancellationToken));

        // A page published at the path is served there; when it leaves, the gone route waits and answers again.
        var page = await Routes.PageAsync(host, "legacy", home);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/legacy"));
        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/legacy")).Expect(HttpStatusCode.OK).Json["kind"]);

        // Unpublishing the redirect removes its route; the page's route history is still a 404 with reason gone.
        (await host.Authoring.PostJson($"entries/{exact}/unpublish")).Expect(HttpStatusCode.OK);
        (await Routes.ResolveAsync(host, "/legacy")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        (await host.Authoring.PostJson($"entries/{plain}/unpublish")).Expect(HttpStatusCode.OK);
        (await Routes.ResolveAsync(host, "/removed")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        var history = await Routes.PageAsync(host, "temporary", home);
        (await Routes.SlugAsync(host, history, "moved")).Expect(HttpStatusCode.OK);
        await Routes.PublishAsync(host, history);
        (await host.Authoring.PostJson($"entries/{history}/unpublish")).Expect(HttpStatusCode.OK);
        (await Routes.ResolveAsync(host, "/temporary")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        // Gone routes are not pages in the routes listing (or a sitemap).
        Assert.DoesNotContain("/legacy", (await host.Query.GetJson("sites/main/routes")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(r => (string?)r!["path"]));
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_warns_on_a_draft_and_refuses_publishing_without_a_target_unless_it_is_410(int status)
    {
        await using var host = await Routes.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = $"/old-{status}", ["status"] = status },
        })).Expect(HttpStatusCode.Created);
        var redirect = (string)created.Json["entry"]!["id"]!;
        var warning = Assert.Single(created.Json["warnings"]!.AsArray())!;
        Assert.Equal("requiredMissing", (string?)warning["code"]);
        Assert.Equal("/fields/to", (string?)warning["path"]);
        var refused = (await host.Authoring.PostJson($"entries/{redirect}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Equal("/fields/to", (string?)refused["errors"]![0]!["pointer"]);
        Assert.Equal("requiredMissing", (string?)refused["errors"]![0]!["code"]);
        Assert.Equal((string?)refused["errors"]![0]!["message"], (string?)warning["message"]);

        // 410 needs no target and publishes.
        var cleared = (await host.Authoring.PatchJson($"entries/{redirect}", new JsonObject { ["set"] = new JsonObject { ["status"] = 410 } })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(cleared["warnings"]!.AsArray());
        await Routes.PublishAsync(host, redirect);
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, $"/old-{status}")).Expect(HttpStatusCode.OK).Json["kind"]);
    }

    [Fact]
    public async Task A_410_redirect_with_a_target_warns_on_a_draft_and_is_refused_when_published()
    {
        await using var host = await Routes.StartAsync();
        var page = await Routes.PageAsync(host, "target");
        var created = (await host.Authoring.PostJson("entries", Redirect("/old", To(page), 410))).Expect(HttpStatusCode.Created);
        var redirect = (string)created.Json["entry"]!["id"]!;
        var warning = Assert.Single(created.Json["warnings"]!.AsArray())!;
        Assert.Equal("fieldInvalid", (string?)warning["code"]);
        Assert.Equal("/fields/to", (string?)warning["path"]);
        Assert.EndsWith("(enforced when publishing)", (string?)warning["message"], StringComparison.Ordinal);
        var refused = (await host.Authoring.PostJson($"entries/{redirect}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var error = Assert.Single(refused["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/to")!;
        Assert.Equal("fieldInvalid", (string?)error["code"]);
        Assert.Equal((string?)error["message"]! + " (enforced when publishing)", (string?)warning["message"]);

        // A plan says the same, and a gone redirect in a plan publishes and resolves.
        var plan = (JsonObject)JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "9b0c6a6c-8f16-4d2f-8c43-7e58b0e1c3a2", "changeset": { "title": "Redirect" },
              "steps": [ { "create": "redirect", "key": "old", "site": "main", "fields": { "from": "/plan-old", "status": 410, "to": { "kind": "external", "href": "https://example.com" } } } ],
              "publish": false
            }
            """)!;
        var planned = (await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        var planWarning = Assert.Single(planned["warnings"]!.AsArray())!;
        Assert.Equal("/steps/0/fields/to", (string?)planWarning["path"]);

        var gonePlan = (JsonObject)JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "9b0c6a6c-8f16-4d2f-8c43-7e58b0e1c3a3", "changeset": { "title": "Gone" },
              "steps": [ { "create": "redirect", "key": "gone", "site": "main", "fields": { "from": "/plan-gone", "status": 410 } } ],
              "publish": false
            }
            """)!;
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = gonePlan })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(applied["warnings"]!.AsArray());
        var planChangeset = (string)applied["changeset"]!;
        (await host.Authoring.PostJson($"changesets/{planChangeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal(("gone", "en"), ((string?)(await Routes.ResolveAsync(host, "/plan-gone")).Expect(HttpStatusCode.OK).Json["kind"],
            (string?)(await Routes.ResolveAsync(host, "/plan-gone")).Expect(HttpStatusCode.OK).Json["locale"]));
    }

    [Fact]
    public async Task A_gone_redirect_holds_no_target_and_is_no_step_in_a_redirect_chain()
    {
        await using var host = await Routes.StartAsync();
        var page = await Routes.PageAsync(host, "target");
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect("/old", To(page), 302));
        // Its target is held live while it isn't gone.
        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");

        // A chain through a gone path doesn't loop: another redirect may point at a gone one.
        await Entries.CreateAndPublishAsync(host, Gone("/retired/*"));
        await Entries.CreateAndPublishAsync(host, Redirect("/before", Href("/retired/page"), 301));
        Assert.Equal(("/retired/page", 301), await Routes.RedirectAsync(host, "/before"));
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/retired/page")).Expect(HttpStatusCode.OK).Json["kind"]);

        // Turning the redirect into 410 drops its hold on the page.
        var updated = (await host.Authoring.PatchJson($"entries/{redirect}", new JsonObject { ["set"] = new JsonObject { ["status"] = 410 }, ["unset"] = new JsonArray("to") })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(updated["warnings"]!.AsArray());
        await Routes.PublishAsync(host, redirect);
        Assert.Equal("gone", (string?)(await Routes.ResolveAsync(host, "/old")).Expect(HttpStatusCode.OK).Json["kind"]);
        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
    }
}

/// <summary>Singletons: one per site (per key for menus), found with entries.singleton, never deleted.</summary>
public sealed class SingletonTests
{
    [Fact]
    public async Task A_site_has_one_singleton_of_a_type_found_by_type_and_never_deleted()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var settings = await Routes.SettingsAsync(host, root);

        var second = (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject() }))
            .Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
        Assert.Equal(settings, (string?)second["entry"]);
        // Another site has its own.
        var docs = await Entries.CreateAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "docs", ["fields"] = new JsonObject() });
        Assert.NotEqual(settings, docs);

        var found = (await host.Authoring.GetJson("singletons/settings?site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(settings, (string?)found["id"]);
        Assert.Equal(docs, (string?)(await host.Authoring.GetJson("singletons/settings?site=docs")).Json["id"]);
        (await host.Authoring.GetJson("singletons/settings?site=redirecting")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
        (await host.Authoring.GetJson("singletons/landingPage?site=main")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");

        (await host.Authoring.PostJson($"entries/{settings}/delete")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "singleton");
        var cs = await Cs.CreateAsync(host);
        (await host.Authoring.PostJson($"entries/{settings}/delete", new JsonObject { ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "singleton");
    }

    [Fact]
    public async Task A_keyed_singleton_key_that_breaks_its_field_rules_is_refused_when_created()
    {
        await using var host = await Routes.StartAsync();
        JsonObject Menu(string key) => new()
        {
            ["type"] = "menu",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["key"] = key, ["items"] = new JsonArray() },
        };
        var refused = (await host.Authoring.PostJson("entries", Menu("footerLinks"))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var error = Assert.Single(refused["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/key")!;
        Assert.Equal("fieldInvalid", (string?)error["code"]);
        Assert.Contains("doesn't match the pattern", (string?)error["message"], StringComparison.Ordinal);

        // The same through a plan, with the step named.
        var plan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c", "changeset": { "title": "Menu" },
              "steps": [ { "create": "menu", "key": "footer", "site": "main", "fields": { "key": "footerLinks" } } ], "publish": false
            }
            """)!;
        var planned = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.StartsWith("Step 0 (create 'footer')", (string?)planned["detail"], StringComparison.Ordinal);
        Assert.Contains("doesn't match the pattern", (string?)planned["detail"], StringComparison.Ordinal);
        Assert.Equal("/fields/key", (string?)planned["errors"]![0]!["pointer"]);

        // The key is checked as stored: whitespace that would be trimmed only for the lookup doesn't make an invalid key valid.
        var spaced = (await host.Authoring.PostJson("entries", Menu(" footer "))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var spacedError = Assert.Single(spaced["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/key")!;
        Assert.Equal("fieldInvalid", (string?)spacedError["code"]);
        Assert.Contains("doesn't match the pattern", (string?)spacedError["message"], StringComparison.Ordinal);

        var spacedPlan = JsonNode.Parse($$"""
            {
              "version": 1, "namespace": "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c", "changeset": { "title": "Menu" },
              "steps": [ { "create": "menu", "key": "footer", "site": "main", "fields": { "key": " footer " } } ], "publish": false
            }
            """)!;
        var spacedPlanned = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = spacedPlan })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.StartsWith("Step 0 (create 'footer')", (string?)spacedPlanned["detail"], StringComparison.Ordinal);
        Assert.Contains("doesn't match the pattern", (string?)spacedPlanned["detail"], StringComparison.Ordinal);
        Assert.Equal("/fields/key", (string?)spacedPlanned["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Menus_are_singletons_per_key_and_the_key_is_set_when_created()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        JsonObject Menu(string key) => new()
        {
            ["type"] = "menu",
            ["site"] = "main",
            ["fields"] = new JsonObject
            {
                ["key"] = key,
                ["items"] = new JsonArray(new JsonObject
                {
                    ["type"] = "menuItem",
                    ["fields"] = new JsonObject
                    {
                        ["label"] = "Home",
                        ["link"] = new JsonObject { ["kind"] = "internal", ["ref"] = root },
                        ["items"] = new JsonArray(new JsonObject { ["type"] = "menuItem", ["fields"] = new JsonObject { ["label"] = "Nested" } }),
                    },
                }),
            },
        };
        var main = await Entries.CreateAndPublishAsync(host, Menu("main"));
        var footer = await Entries.CreateAndPublishAsync(host, Menu("footer"));
        (await host.Authoring.PostJson("entries", Menu("main"))).Problem(HttpStatusCode.Conflict, "conflict", "singletonExists");
        (await host.Authoring.PostJson("entries", Menu("").With("site", "main"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        Assert.Equal(footer, (string?)(await host.Authoring.GetJson("singletons/menu?site=main&key=footer")).Json["id"]);
        var read = (await host.Authoring.GetJson("singletons/menu?site=main&key=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(main, (string?)read["id"]);
        Assert.Equal("/", (string?)read["fields"]!["items"]![0]!["fields"]!["link"]!["url"]);
        Assert.Equal("Nested", (string?)read["fields"]!["items"]![0]!["fields"]!["items"]![0]!["fields"]!["label"]);

        (await host.Authoring.PatchJson($"entries/{main}", new JsonObject { ["set"] = new JsonObject { ["key"] = "header" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }
}

/// <summary>A site's fallback-routing mode: none (404), redirect (302 to the fallback's URL), or canonical (served there).</summary>
public sealed class FallbackRoutingTests
{
    private static JsonObject Article(string site, string slug, string author, string? parent = null) =>
        Entries.Article(slug, "Heading " + slug, author, parent).With("site", site);

    [Fact]
    public async Task Without_a_mode_a_locale_where_the_page_isnt_live_is_a_404()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Article("docs", "home", author));
        await Entries.CreateAndPublishAsync(host, Article("docs", "guide", author, root));
        Assert.NotNull(await Routes.EntryAtAsync(host, "/en/guide", "docs"));
        (await Routes.ResolveAsync(host, "/nb/guide", "docs")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task In_redirect_mode_the_locale_redirects_to_the_fallbacks_url()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Article("redirecting", "home", author));
        var guide = await Entries.CreateAndPublishAsync(host, Article("redirecting", "guide", author, root));
        Assert.Equal(("/en/guide", 302), await Routes.RedirectAsync(host, "/nb/guide", "redirecting"));
        Assert.Equal(("/en", 302), await Routes.RedirectAsync(host, "/nb", "redirecting"));

        // Once the page is live in nb, its own route replaces the fallback.
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } }))
            .Expect(HttpStatusCode.Created);
        await Routes.PublishAsync(host, root, new JsonObject { ["locales"] = new JsonArray("nb") });
        Assert.NotNull(await Routes.EntryAtAsync(host, "/nb", "redirecting"));
        Assert.Equal(("/en/guide", 302), await Routes.RedirectAsync(host, "/nb/guide", "redirecting"));
        _ = guide;
    }

    [Fact]
    public async Task In_canonical_mode_the_fallbacks_content_is_served_with_a_canonical_url()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Article("canonical", "home", author));
        var guide = await Entries.CreateAndPublishAsync(host, Article("canonical", "guide", author, root));

        var served = (await Routes.ResolveAsync(host, "/nb/guide", "canonical")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("entry", (string?)served["kind"]);
        Assert.Equal(guide, (string?)served["entry"]!["id"]);
        Assert.Equal("en", (string?)served["entry"]!["locale"]);
        Assert.Equal("nb", (string?)served["route"]!["locale"]);
        Assert.Equal("/nb/guide", (string?)served["route"]!["path"]);
        Assert.Equal("/guide", (string?)served["route"]!["canonical"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE kind = 'fallback' AND entry_id = $1::uuid AND locale = 'nb'", guide));
    }
}

/// <summary>Draft routes per layer for mounted collections: a layer that moves the mount, and draft-only pages below it.</summary>
public sealed class DraftRouteTests
{
    [Fact]
    public async Task A_changeset_that_moves_the_mount_routes_its_pages_in_its_layer()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        await Routes.SettingsAsync(host, news);
        var published = await Entries.CreateAndPublishAsync(host, Routes.Story("published"));
        var cs = await Cs.CreateAsync(host);
        var draftOnly = (await host.Authoring.PostJson("entries", Routes.Story("draft").With("changeset", cs))).Expect(HttpStatusCode.Created).Json;
        var draftId = (string)draftOnly["entry"]!["id"]!;
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/news/2027/draft'", cs, draftId));

        (await Routes.SlugAsync(host, news, "blog", cs)).Expect(HttpStatusCode.OK);
        // The layer has its own mount path; its draft-only story follows it; the published one resolves through it in preview.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND kind = 'mount' AND path = '/blog'", cs));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1::uuid AND entry_id = $2::uuid AND path = '/blog/2027/draft'", cs, draftId));
        Assert.Equal(published, await Routes.EntryAtAsync(host, "/news/2027/published"));

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(draftId, await Routes.EntryAtAsync(host, "/blog/2027/draft"));
        Assert.Equal(published, await Routes.EntryAtAsync(host, "/blog/2027/published"));
    }
}
