using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The paged tree (docs/spec/06-api.md#trees): pages in depth-first pre-order with their depth and whether they have
/// children, paged by an opaque cursor that only <c>next: null</c> ends.
/// </summary>
public sealed class NavigationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every page of the tree at <paramref name="query"/> (a query string without limit or cursor), page by page.</summary>
    internal static async Task<(List<JsonObject> Items, List<JsonObject> Pages)> WalkAsync(AroniaTestHost host, string site, string query, int limit,
        Action<HttpRequestMessage>? configure = null)
    {
        var items = new List<JsonObject>();
        var pages = new List<JsonObject>();
        string? cursor = null;
        for (var guard = 0; guard < 10_000; guard++)
        {
            var url = $"sites/{site}/tree?{query}&limit={limit}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = (await host.Query.GetJson(url, configure)).Expect(HttpStatusCode.OK).Json;
            pages.Add(page);
            items.AddRange(page["items"]!.AsArray().Select(i => i!.AsObject()));
            cursor = (string?)page["next"];
            if (cursor is null)
            {
                return (items, pages);
            }
        }
        throw new InvalidOperationException("The walk didn't end.");
    }

    private static List<string> Ids(IEnumerable<JsonObject> items) => [.. items.Select(i => (string)i["id"]!)];

    private static List<int> Depths(IEnumerable<JsonObject> items) => [.. items.Select(i => (int)i["depth"]!)];

    private static List<bool> HasChildren(IEnumerable<JsonObject> items) => [.. items.Select(i => (bool)i["hasChildren"]!)];

    /// <summary>
    /// home
    ///   a: a1, a2 (a2 has a21)
    ///   b
    ///   c: c1
    /// </summary>
    private static async Task<Dictionary<string, string>> SmallTreeAsync(AroniaTestHost host, string site = "main")
    {
        var ids = new Dictionary<string, string>();
        async Task Page(string name, string? parent) =>
            ids[name] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(name, "Heading " + name, site: site, parent: parent is null ? null : ids[parent]));
        await Page("home", null);
        await Page("a", "home");
        await Page("a1", "a");
        await Page("a2", "a");
        await Page("a21", "a2");
        await Page("b", "home");
        await Page("c", "home");
        await Page("c1", "c");
        return ids;
    }

    [Fact]
    public async Task A_tree_item_has_the_fields_its_entry_has_for_any_selection()
    {
        // The tree's read sends only the selected fields' values (the others as stand-ins): what it returns is the same.
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main", extra: new JsonObject { ["summary"] = "The home page." }));
        var a = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "Heading a", site: "main", parent: home,
            extra: new JsonObject { ["summary"] = null, ["readingMinutes"] = 4, ["body"] = new JsonObject { ["$markdown"] = "Some *text* to read." } }));
        var b = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "Heading b", site: "main", parent: home, extra: new JsonObject { ["summary"] = "B's summary." }));
        foreach (var select in new[] { "sys", "heading", "summary", "heading,summary", "body", "readingMinutes,tagline", "slug,sys", "*", "...landingPage{summary}" })
        {
            var tree = (await host.Query.GetJson($"sites/main/tree?select={Uri.EscapeDataString(select)}")).Expect(HttpStatusCode.OK).Json;
            var items = tree["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
            Assert.Equal([home, a, b], Ids(items));
            foreach (var item in items)
            {
                var entry = (await host.Query.GetJson($"entries/{item["id"]}?site=main&select={Uri.EscapeDataString(select)}")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal(entry["fields"]!.ToJsonString(), item["fields"]!.ToJsonString());
                Assert.Equal((string?)entry["sys"]!["title"], (string?)item["sys"]!["title"]);
                Assert.Equal((string?)entry["sys"]!["url"], (string?)item["sys"]!["url"]);
            }
        }
    }

    [Fact]
    public async Task A_tree_comes_in_depth_first_pre_order_with_depth_parent_and_exact_children_flags()
    {
        await using var host = await Hosts.StartAsync();
        var t = await SmallTreeAsync(host);
        string[] order = ["home", "a", "a1", "a2", "a21", "b", "c", "c1"];

        var whole = (await host.Query.GetJson("sites/main/tree?select=heading")).Expect(HttpStatusCode.OK);
        var json = whole.Json;
        var items = json["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Equal([.. order.Select(n => t[n])], Ids(items));
        Assert.Equal([0, 1, 2, 2, 3, 1, 1, 2], Depths(items));
        Assert.Equal([true, true, false, true, false, false, true, false], HasChildren(items));
        Assert.Equal([null, t["home"], t["a"], t["a"], t["a2"], t["home"], t["home"], t["c"]], items.Select(i => (string?)i["sys"]!["parent"]));
        Assert.Equal("Heading a21", (string?)items[4]["fields"]!["heading"]);
        Assert.Null((string?)json["next"]);
        var version = (string?)json["meta"]!["treeVersion"];
        Assert.False(string.IsNullOrEmpty(version));
        // r:{site}:{locale} and each item's e: tag.
        var tags = json["meta"]!["cacheTags"]!.AsArray().Select(x => (string)x!).ToList();
        Assert.Contains("r:main:en", tags);
        Assert.All(order, n => Assert.Contains($"e:{t[n]}", tags));

        // Paged, one at a time and three at a time, it's the same walk.
        foreach (var limit in new[] { 1, 2, 3, 7, 8, 500 })
        {
            var (paged, pages) = await WalkAsync(host, "main", "select=heading", limit);
            Assert.Equal(Ids(items), Ids(paged));
            Assert.Equal(Depths(items), Depths(paged));
            Assert.Equal(HasChildren(items), HasChildren(paged));
            Assert.All(pages, p => Assert.True(p["items"]!.AsArray().Count <= limit));
            Assert.All(pages, p => Assert.Equal(version, (string?)p["meta"]!["treeVersion"]));
        }

        // A depth limit: the pages below it are left out, and hasChildren still says whether they're there.
        var shallow = (await host.Query.GetJson("sites/main/tree?depth=1")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Equal([t["home"], t["a"], t["b"], t["c"]], Ids(shallow));
        Assert.Equal([true, true, false, true], HasChildren(shallow));
        var (shallowPaged, _) = await WalkAsync(host, "main", "depth=1", 1);
        Assert.Equal(Ids(shallow), Ids(shallowPaged));
        var rootOnly = (await host.Query.GetJson("sites/main/tree?depth=0")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(t["home"], (string?)Assert.Single(rootOnly)!["id"]);
        Assert.True((bool)rootOnly[0]!["hasChildren"]!);

        // From a root: its subtree, with depths counted from it.
        var sub = (await host.Query.GetJson($"sites/main/tree?root={t["a"]}&depth=1")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Equal([t["a"], t["a1"], t["a2"]], Ids(sub));
        Assert.Equal([0, 1, 1], Depths(sub));
        Assert.Equal([true, false, true], HasChildren(sub));
        var (subPaged, _) = await WalkAsync(host, "main", $"root={t["a"]}", 1);
        Assert.Equal([t["a"], t["a1"], t["a2"], t["a21"]], Ids(subPaged));
        // A leaf as the root is a tree of one, without its siblings.
        var leaf = (await host.Query.GetJson($"sites/main/tree?root={t["b"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(t["b"], (string?)Assert.Single(leaf["items"]!.AsArray())!["id"]);
        Assert.Null((string?)leaf["next"]);
    }

    [Fact]
    public async Task Bad_queries_are_typed_problems()
    {
        await using var host = await Hosts.StartAsync();
        var t = await SmallTreeAsync(host);
        (await host.Query.GetJson("sites/main/tree?depth=65")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("sites/main/tree?depth=-1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("sites/main/tree?limit=501")).Expect(HttpStatusCode.BadRequest);
        (await host.Query.GetJson($"sites/main/tree?root={Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        // The docs site has no pages: no root.
        (await host.Query.GetJson("sites/docs/tree")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.NotNull(t);
    }

    [Fact]
    public async Task A_cursor_that_was_changed_or_belongs_to_another_query_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var t = await SmallTreeAsync(host);
        var next = (string)(await host.Query.GetJson("sites/main/tree?limit=2")).Expect(HttpStatusCode.OK).Json["next"]!;
        // The same query takes it.
        (await host.Query.GetJson("sites/main/tree?limit=3&cursor=" + next)).Expect(HttpStatusCode.OK);
        // Another depth or root doesn't (nor another locale: A_page_going_live_or_not_in_a_locale_changes_that_locales_tree).
        foreach (var other in new[] { "depth=3", $"root={t["home"]}", $"root={t["a"]}" })
        {
            var problem = (await host.Query.GetJson($"sites/main/tree?{other}&limit=2&cursor={next}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
            Assert.Contains("another query", (string?)problem["detail"], StringComparison.Ordinal);
        }
        // A listing's cursor isn't a tree's, and a tree's isn't a listing's.
        var listing = (string)(await host.Query.GetJson("entries?site=main&type=landingPage&limit=2")).Expect(HttpStatusCode.OK).Json["next"]!;
        (await host.Query.GetJson("sites/main/tree?cursor=" + listing)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Query.GetJson("entries?site=main&type=landingPage&limit=2&cursor=" + next)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        // Every changed character, a cut and garbage are refused, never a 500.
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        for (var i = 0; i < next.Length; i++)
        {
            var c = next[i];
            var changed = next[..i] + alphabet[(alphabet.IndexOf(c, StringComparison.Ordinal) + 17) % alphabet.Length] + next[(i + 1)..];
            (await host.Query.GetJson("sites/main/tree?limit=2&cursor=" + changed)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
        foreach (var bad in new[] { next[..^1], next[..10], next + "A", "x", "%00", new string('A', 4000), "____" })
        {
            (await host.Query.GetJson("sites/main/tree?limit=2&cursor=" + Uri.EscapeDataString(bad))).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
    }

    [Fact]
    public async Task A_walk_resumes_from_its_position_when_the_tree_changes_between_pages()
    {
        // The cursor is a position, not a snapshot (docs/spec/06-api.md#trees): a page goes on after the last page
        // returned as the tree is now. Where a page on the position's path was deleted or moved away, the walk goes on
        // after its old place among its old parent's children; pages that came in before the position are skipped,
        // pages moved after it come again, and the tree's version says something changed.
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var names = new Dictionary<string, string> { ["home"] = home };
        for (var s = 1; s <= 3; s++)
        {
            names[$"s{s}"] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"s{s}", $"S{s}", site: "main", parent: home));
            for (var c = 1; c <= 5; c++)
            {
                names[$"s{s}c{c}"] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"s{s}c{c}", $"S{s}C{c}", site: "main", parent: names[$"s{s}"]));
            }
        }
        var byId = names.ToDictionary(p => p.Value, p => p.Key);
        async Task<(List<string> Names, string? Next, string Version)> PageAsync(string? cursor, int limit)
        {
            var json = (await host.Query.GetJson($"sites/main/tree?limit={limit}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)))).Expect(HttpStatusCode.OK).Json;
            return ([.. json["items"]!.AsArray().Select(i => byId[(string)i!["id"]!])], (string?)json["next"], (string)json["meta"]!["treeVersion"]!);
        }

        var first = await PageAsync(null, 4);
        Assert.Equal(["home", "s1", "s1c1", "s1c2"], first.Names);

        // The last page returned is deleted: the walk goes on after its place.
        (await host.Authoring.PostJson($"entries/{names["s1c2"]}/delete")).Expect(HttpStatusCode.OK);
        var second = await PageAsync(first.Next, 2);
        Assert.Equal(["s1c3", "s1c4"], second.Names);
        Assert.NotEqual(first.Version, second.Version);

        // A page on the path moves under another parent: the walk goes on after its old place (s2), and the page and its
        // children come again under their new parent, which the walk hasn't reached.
        (await Routes.MoveAsync(host, names["s1"], new JsonObject { ["parent"] = names["s3"] })).Expect(HttpStatusCode.OK);
        var third = await PageAsync(second.Next, 2);
        Assert.Equal(["s2", "s2c1"], third.Names);

        // A page published before the position is skipped; one after it comes.
        names["early"] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("early", "Early", site: "main", parent: names["s2"]));
        byId[names["early"]] = "early";
        (await Routes.MoveAsync(host, names["early"], new JsonObject { ["before"] = names["s2c1"] })).Expect(HttpStatusCode.OK);
        names["late"] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("late", "Late", site: "main", parent: names["s3"]));
        byId[names["late"]] = "late";

        var rest = new List<string>();
        var cursor = third.Next;
        for (var guard = 0; cursor is not null; guard++)
        {
            Assert.True(guard < 20, "The walk didn't end.");
            var page = await PageAsync(cursor, 3);
            rest.AddRange(page.Names);
            cursor = page.Next;
        }
        Assert.Equal(["s2c2", "s2c3", "s2c4", "s2c5", "s3", "s3c1", "s3c2", "s3c3", "s3c4", "s3c5", "s1", "s1c1", "s1c3", "s1c4", "s1c5", "late"], rest);

        // A position whose root is gone ends the walk: from s3's subtree, after s3 is deleted (with what is under it
        // taken down, its pages are no longer live).
        var sub = (await host.Query.GetJson($"sites/main/tree?root={names["s3"]}&limit=2")).Expect(HttpStatusCode.OK).Json;
        foreach (var page in new[] { "s3c1", "s3c2", "s3c3", "s3c4", "s3c5", "s1c1", "s1c3", "s1c4", "s1c5", "s1", "late", "s3" })
        {
            (await host.Authoring.PostJson($"entries/{names[page]}/delete")).Expect(HttpStatusCode.OK);
        }
        var ended = (await host.Query.GetJson($"sites/main/tree?root={names["s3"]}&limit=2&cursor={Uri.EscapeDataString((string)sub["next"]!)}")).Expect(HttpStatusCode.OK).Json;
        JsonAssert.Empty(ended["items"]);
        Assert.Null((string?)ended["next"]);
    }

    /// <summary>The cache tags of the entry's events of a type, newest first.</summary>
    private static async Task<List<string[]>> EventTagsAsync(AroniaTestHost host, string type, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(connection.Of(
            "SELECT to_json(cache_tags)::text FROM aronia.events WHERE type = $1 AND entry_id = $2 ORDER BY position DESC",
            "SELECT cache_tags FROM events WHERE type = $1 AND entry_id = $2 ORDER BY position DESC"), type, Guid.Parse(entry));
        var result = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add([.. JsonAssert.Strings(JsonNode.Parse(reader.GetString(0))).OfType<string>()]);
        }
        return result;
    }

    [Fact]
    public async Task Moving_a_page_among_its_siblings_purges_the_tree()
    {
        // The tree carries r:{site}:{locale}, and a move under the same parent changes no path, so the move's event must
        // carry r: as well as e:, or a cached tree keeps the old order.
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Docs", site: "docs"));
        var first = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", "First", site: "docs", parent: root));
        var second = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("second", "Second", site: "docs", parent: root));
        var before = (await host.Query.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("r:docs:en", before["meta"]!["cacheTags"]!.AsArray().Select(t => (string?)t));

        (await Routes.MoveAsync(host, second, new JsonObject { ["before"] = first })).Expect(HttpStatusCode.OK);
        var moved = Assert.Single(await EventTagsAsync(host, "entry.moved", second));
        // And the type's lists, which can filter on its parent.
        Assert.Equal([$"e:{second}", "l:docs:landingPage:en", "l:docs:landingPage:nb", "r:docs:en", "r:docs:nb", "x:docs"], moved.Order(StringComparer.Ordinal));
        var after = (await host.Query.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root, second, first], Ids(after["items"]!.AsArray().Select(i => i!.AsObject())));
        Assert.NotEqual((string?)before["meta"]!["treeVersion"], (string?)after["meta"]!["treeVersion"]);

        // The same through a changeset's publish.
        var changeset = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, first, new JsonObject { ["before"] = second, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var again = Assert.Single(await EventTagsAsync(host, "entry.moved", first));
        Assert.Contains("r:docs:en", again);
        Assert.Contains("r:docs:nb", again);

        // An edit that leaves the page where it is purges no route set, and leaves the tree's version alone.
        var version = (string?)(await host.Query.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json["meta"]!["treeVersion"];
        (await host.Authoring.PatchJson($"entries/{first}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "First again" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{first}/publish")).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain((await EventTagsAsync(host, "entry.published", first))[0], t => t.StartsWith("r:", StringComparison.Ordinal));
        Assert.Equal(version, (string?)(await host.Query.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json["meta"]!["treeVersion"]);
    }

    [Fact]
    public async Task A_page_going_live_or_not_in_a_locale_changes_that_locales_tree()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));
        (await host.Query.GetJson("sites/docs/tree?locale=nb")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        async Task PublishNbAsync(string id, string slug)
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = slug, ["slug"] = slug } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        }
        await PublishNbAsync(root, "hjem");
        var alone = (await host.Query.GetJson("sites/docs/tree?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root], Ids(alone["items"]!.AsArray().Select(i => i!.AsObject())));
        // In nb the root has no children yet; in en it has one.
        Assert.False((bool)alone["items"]![0]!["hasChildren"]!);

        await PublishNbAsync(page, "barn");
        Assert.Contains("r:docs:nb", (await EventTagsAsync(host, "entry.published", page))[0]);
        var both = (await host.Query.GetJson("sites/docs/tree?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root, page], Ids(both["items"]!.AsArray().Select(i => i!.AsObject())));
        Assert.NotEqual((string?)alone["meta"]!["treeVersion"], (string?)both["meta"]!["treeVersion"]);

        (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Contains("r:docs:nb", (await EventTagsAsync(host, "entry.unpublished", page))[0]);
        var again = (await host.Query.GetJson("sites/docs/tree?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root], Ids(again["items"]!.AsArray().Select(i => i!.AsObject())));
        // en is as it was, and its cursors aren't nb's.
        var en = (await host.Query.GetJson("sites/docs/tree?limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([root], Ids(en["items"]!.AsArray().Select(i => i!.AsObject())));
        (await host.Query.GetJson($"sites/docs/tree?locale=nb&limit=1&cursor={en["next"]}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        Assert.Equal([page], Ids((await host.Query.GetJson($"sites/docs/tree?locale=en&limit=1&cursor={en["next"]}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => i!.AsObject())));
    }

    /// <summary>The routes listing, page by page.</summary>
    private static async Task<List<JsonObject>> RoutesAsync(AroniaTestHost host, string query = "", int limit = 2, Action<HttpRequestMessage>? configure = null)
    {
        var items = new List<JsonObject>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"sites/main/routes?limit={limit}{query}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), configure))
                .Expect(HttpStatusCode.OK).Json;
            items.AddRange(page["items"]!.AsArray().Select(i => i!.DeepClone().AsObject()));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        return items;
    }

    [Fact]
    public async Task The_routes_listing_is_a_sitemap_feed_by_locale_and_entry_id()
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var news = await Routes.PageAsync(host, "news", root);
        var about = await Routes.PageAsync(host, "about", root);
        var press = await Routes.PageAsync(host, "press", about);
        await Routes.SettingsAsync(host, news);
        var story = await Entries.CreateAndPublishAsync(host, Routes.Story("hello"));

        var routes = await RoutesAsync(host);
        // Every canonical route once, by locale and then entry id (ids compare as Postgres orders uuids: by their bytes).
        Assert.Equal(routes.Count, routes.Select(r => ((string)r["locale"]!, (string)r["id"]!)).Distinct().Count());
        Assert.Equal(
            routes.Select(r => ((string)r["locale"]!, (string)r["id"]!)).OrderBy(r => r.Item1, StringComparer.Ordinal).ThenBy(r => r.Item2, StringComparer.Ordinal),
            routes.Select(r => ((string)r["locale"]!, (string)r["id"]!)));
        Assert.Equivalent(new[] { root, news, about, press, story }, routes.Where(r => (string?)r["locale"] == "en").Select(r => (string)r["id"]!), strict: true);
        // A story mounted at the news page has its anchored path; nothing carries a parent or an order.
        Assert.StartsWith("/news/", (string)routes.Single(r => (string?)r["id"] == story && (string?)r["locale"] == "en")["path"]!);
        Assert.All(routes, r => Assert.Null(r["parent"]));
        Assert.All(routes, r => Assert.Null(r["order"]));
        // One locale: its routes, in the same order.
        var en = await RoutesAsync(host, "&locale=en", 3);
        Assert.Equal(routes.Where(r => (string?)r["locale"] == "en").Select(r => (string?)r["path"]), en.Select(r => (string?)r["path"]));
        // A cursor of one locale's listing isn't the other's.
        var cursor = (string)(await host.Query.GetJson("sites/main/routes?limit=1&locale=en")).Expect(HttpStatusCode.OK).Json["next"]!;
        (await host.Query.GetJson("sites/main/routes?limit=1&cursor=" + cursor)).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // A preview stack lists the routes publishing it would make: a page created in a changeset, a page moved there
        // under its new path, and nothing twice.
        var changeset = await Cs.CreateAsync(host);
        var contact = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["parent"] = root, ["changeset"] = changeset,
            ["fields"] = new JsonObject { ["slug"] = "contact", ["heading"] = "Contact", ["publishedOn"] = "2027-03-01" },
        });
        (await Routes.MoveAsync(host, press, new JsonObject { ["parent"] = news, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true, changeset);
        var preview = await RoutesAsync(host, "", 2, PreviewTests.With(token));
        Assert.Equal(preview.Count, preview.Select(r => ((string)r["locale"]!, (string)r["id"]!)).Distinct().Count());
        Assert.Equal(
            preview.Select(r => ((string)r["locale"]!, (string)r["id"]!)).OrderBy(r => r.Item1, StringComparer.Ordinal).ThenBy(r => r.Item2, StringComparer.Ordinal),
            preview.Select(r => ((string)r["locale"]!, (string)r["id"]!)));
        Assert.Equal("/contact", (string?)preview.Single(r => (string?)r["id"] == contact && (string?)r["locale"] == "en")["path"]);
        Assert.Equal("/news/press", (string?)preview.Single(r => (string?)r["id"] == press && (string?)r["locale"] == "en")["path"]);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var published = await RoutesAsync(host);
        static IEnumerable<string> Describe(List<JsonObject> rows) => rows.Select(r => $"{r["locale"]} {r["id"]} {r["path"]}");
        Assert.Equal(Describe(preview), Describe(published));
    }
}
