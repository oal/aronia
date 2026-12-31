using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Query;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>The Query API's endpoints over the query engine (docs/spec/06-api.md#query-api).</summary>
public sealed class QueryApiTests
{
    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) => Hosts.StartAsync(configuration);

    private static JsonObject Tag(string label) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } };

    /// <summary>A root article and children published on given dates, with tags on some.</summary>
    private static async Task<(string Author, string Root, string[] Children, string News)> ListingAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var news = await Entries.CreateAndPublishAsync(host, Tag("News"));
        var dates = new[] { "2027-01-10", "2027-02-01", "2027-02-01", "2027-02-01", "2027-03-05" };
        var children = new string[dates.Length];
        for (var i = 0; i < dates.Length; i++)
        {
            var extra = new JsonObject { ["publishedOn"] = dates[i], ["summary"] = $"Summary {i}" };
            if (i % 2 == 0)
            {
                extra["tags"] = new JsonArray(news);
            }
            children[i] = await Entries.CreateAndPublishAsync(host, Entries.Article($"child-{i}", $"Child {i}", author, parent: root, extra: extra));
        }
        return (author, root, children, news);
    }

    private static List<string> Ids(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];

    /// <summary>Reads the feed from the start until <paramref name="marker"/> is in it and the feed has ended; returns its cursor.</summary>
    private static async Task<string> FeedCursorAfterAsync(AroniaTestHost host, string site, string marker)
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        string? next = null;
        var found = false;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&limit=500{(next is null ? "" : "&since=" + Uri.EscapeDataString(next))}")).Expect(HttpStatusCode.OK).Json;
            found |= feed["items"]!.AsArray().Any(i => (string?)i!["id"] == marker);
            next = (string)feed["next"]!;
            if (!(bool)feed["more"]!)
            {
                return found ? next : throw new InvalidOperationException($"The feed didn't name the marker {marker} from the start.");
            }
        }
    }

    /// <summary>Reads the feed from a cursor until <paramref name="until"/> is in it and the feed has ended; all its items.</summary>
    private static async Task<List<JsonNode>> FeedItemsUntilAsync(AroniaTestHost host, string site, string since, string until)
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var items = new List<JsonNode>();
        var next = since;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&limit=500&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
            items.AddRange(feed["items"]!.AsArray().Select(i => i!.DeepClone()));
            next = (string)feed["next"]!;
            if ((bool)feed["more"]!)
            {
                continue;
            }
            if (items.Any(i => (string?)i["id"] == until))
            {
                return items;
            }
            throw new InvalidOperationException($"The feed didn't name {until} after {since}; it named {items.Count} items.");
        }
    }

    [Fact]
    public async Task Listings_filter_sort_and_page_with_keyset_cursors_across_ties()
    {
        await using var host = await StartAsync();
        var (author, root, children, news) = await ListingAsync(host);

        var sorted = (await host.Query.GetJson("entries?site=docs&type=article&sort=-publishedOn&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(6, (long)sorted["total"]!);
        var ids = Ids(sorted);
        Assert.True(children[4] == ids[0], sorted.ToJsonString());
        Assert.Equal(root, ids[1]);
        // Ties on publishedOn break by id, ascending.
        Assert.Equal(new[] { children[1], children[2], children[3] }.Order(StringComparer.Ordinal), ids.Skip(2).Take(3));
        Assert.Null(sorted["next"]);

        // Pages of two, across the three-way tie: every entry once, in the same order.
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"entries?site=docs&type=article&sort=-publishedOn&limit=2{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}"))
                .Expect(HttpStatusCode.OK).Json;
            Assert.True(page["items"]!.AsArray().Count <= 2);
            paged.AddRange(Ids(page));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.True(ids.SequenceEqual(paged), string.Join(" ", ids) + " | " + string.Join(" ", paged) + " | " + string.Join(" ", children) + " root " + root);

        var range = (await host.Query.GetJson("entries?site=docs&type=article&where[publishedOn][gte]=2027-02-01&where[publishedOn][lt]=2027-03-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(new[] { children[1], children[2], children[3] }.Order(StringComparer.Ordinal), Ids(range).Order(StringComparer.Ordinal));
        var tagged = (await host.Query.GetJson($"entries?site=docs&type=article&where[tags][contains]={news}&sort=publishedOn")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([children[0], children[2], children[4]], Ids(tagged));
        var either = (await host.Query.GetJson($"entries?site=docs&type=article&where[or][0][publishedOn]=2027-01-10&where[or][1][publishedOn]=2027-03-05&sort=publishedOn"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal([children[0], children[4]], Ids(either));
        var children0 = (await host.Query.GetJson($"entries?site=docs&type=article&where[parent]={root}&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(5, (long)children0["total"]!);
        var below = (await host.Query.GetJson($"entries?site=docs&where[ancestor]={root}&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(5, (long)below["total"]!);
        var authors = (await host.Query.GetJson($"entries?site=docs&type=author")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([author], Ids(authors));
        // A sort on a system field.
        var byTitle = (await host.Query.GetJson("entries?site=docs&type=article&sort=-title&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Home", (string?)byTitle["items"]![0]!["sys"]!["title"]);
    }

    [Fact]
    public async Task A_listing_pages_by_offset_with_the_same_order_next_and_total()
    {
        await using var host = await StartAsync();
        await ListingAsync(host);
        const string plain = "entries?site=docs&type=article&sort=-publishedOn&limit=2";
        var full = (await host.Query.GetJson("entries?site=docs&type=article&sort=-publishedOn&limit=50&count=exact")).Expect(HttpStatusCode.OK).Json;
        var all = Ids(full);
        Assert.Equal(6, all.Count);
        var tags = (await host.Query.GetJson(plain)).Expect(HttpStatusCode.OK).Header("Cache-Tag")!.Split(',');
        var listingTags = tags.Where(t => t.StartsWith("l:", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(listingTags);

        foreach (var offset in new[] { 0, 1, 2, 3, 5, 6, 100 })
        {
            var reply = (await host.Query.GetJson($"{plain}&offset={offset}&count=exact")).Expect(HttpStatusCode.OK);
            var page = reply.Json;
            Assert.Equal(6L, (long?)page["total"]);
            Assert.Equal(all.Skip(offset).Take(2), Ids(page));
            var pageTags = reply.Header("Cache-Tag")!.Split(',');
            Assert.Equal(listingTags, pageTags.Where(t => t.StartsWith("l:", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
            Assert.All(Ids(page), id => Assert.Contains($"e:{id}", pageTags));
            if (offset == 0)
            {
                Assert.Equal(tags.Order(StringComparer.Ordinal), pageTags.Order(StringComparer.Ordinal));
            }
            var next = (string?)page["next"];
            if (offset < all.Count)
            {
                // The same next as a cursor walk that reaches that row gives.
                var walked = (await host.Query.GetJson($"entries?site=docs&type=article&sort=-publishedOn&limit={offset + 2}")).Expect(HttpStatusCode.OK).Json;
                Assert.Equal((string?)walked["next"], next);
                if (next is null)
                {
                    Assert.Equal(all.Count, offset + Ids(page).Count);
                }
                else
                {
                    var following = (await host.Query.GetJson($"{plain}&cursor={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
                    Assert.Equal(all.Skip(offset + 2).Take(2), Ids(following));
                }
            }
            else
            {
                Assert.Null(next);
            }
        }

        // Past the end is an empty page, not a problem, with the real total when asked and none without count.
        var past = (await host.Query.GetJson($"{plain}&offset=100")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Ids(past));
        Assert.Null(past["next"]);
        Assert.Null(past["total"]);
        Assert.Equal(6L, (long?)((await host.Query.GetJson($"{plain}&offset=100&count=exact")).Expect(HttpStatusCode.OK).Json["total"]));
    }

    [Fact]
    public async Task Offsets_are_checked_and_come_without_cursors()
    {
        await using var host = await StartAsync();
        await ListingAsync(host);
        var first = (await host.Query.GetJson("entries?site=docs&type=article&limit=2")).Expect(HttpStatusCode.OK).Json;
        var cursor = Uri.EscapeDataString((string)first["next"]!);

        var negative = (await host.Query.GetJson("entries?site=docs&type=article&offset=-1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/offset", (string?)negative["errors"]![0]!["pointer"]);
        var notWhole = (await host.Query.GetJson("entries?site=docs&type=article&offset=many")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/offset", (string?)notWhole["errors"]![0]!["pointer"]);
        var over = (await host.Query.GetJson("entries?site=docs&type=article&offset=10001")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/offset", (string?)over["errors"]![0]!["pointer"]);
        Assert.Contains("cursor", (string?)over["hint"], StringComparison.OrdinalIgnoreCase);
        foreach (var offset in new[] { "0", "2" })
        {
            var together = (await host.Query.GetJson($"entries?site=docs&type=article&offset={offset}&cursor={cursor}")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/offset", (string?)together["errors"]![0]!["pointer"]);
            Assert.Contains("cursor", (string?)together["detail"], StringComparison.OrdinalIgnoreCase);
        }
        // An empty cursor is absent, so it can go with an offset.
        var emptyCursor = (await host.Query.GetJson("entries?site=docs&type=article&offset=2&limit=2&cursor=")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, Ids(emptyCursor).Count);

        // Trees, routes and counts keep cursors only; search takes an offset (BatchAndSearchTests).
        foreach (var path in new[] { "sites/docs/tree?offset=0", "sites/docs/routes?offset=0", "entries/counts?site=docs&type=article&by=title&offset=0" })
        {
            var refused = (await host.Query.GetJson(path)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/offset", (string?)refused["errors"]![0]!["pointer"]);
        }
    }

    [Fact]
    public async Task MaxOffset_bounds_the_page_and_zero_allows_only_the_first()
    {
        await using (var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxOffset"] = "2" }))
        {
            await ListingAsync(host);
            (await host.Query.GetJson("entries?site=docs&type=article&offset=2&limit=1")).Expect(HttpStatusCode.OK);
            var refused = (await host.Query.GetJson("entries?site=docs&type=article&offset=3&limit=1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/offset", (string?)refused["errors"]![0]!["pointer"]);
            Assert.Contains("cursor", (string?)refused["hint"], StringComparison.OrdinalIgnoreCase);
        }
        await using (var zero = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxOffset"] = "0" }))
        {
            await ListingAsync(zero);
            (await zero.Query.GetJson("entries?site=docs&type=article&offset=0&limit=1")).Expect(HttpStatusCode.OK);
            (await zero.Query.GetJson("entries?site=docs&type=article&offset=1&limit=1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        }
    }

    [Fact]
    public async Task Sorting_by_title_uses_the_entry_title_when_a_type_has_its_own_unsortable_title_field()
    {
        await using var host = await StartAsync();
        await ListingAsync(host);
        async Task<string> CategoryAsync(string name, string slug, string? title = null, string? parent = null)
        {
            var fields = new JsonObject { ["name"] = name, ["slug"] = slug };
            if (title is not null)
            {
                fields["title"] = title;
            }
            if (parent is not null)
            {
                fields["parent"] = parent;
            }
            return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = fields });
        }
        await CategoryAsync("Beta", "beta", "Aardvark");
        await CategoryAsync("Alpha", "alpha", "Zebra");
        await CategoryAsync("Gamma", "gamma");

        List<string?> Titles(JsonObject list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["sys"]!["title"])];
        Assert.Equal(["Alpha", "Beta", "Gamma"], Titles((await host.Query.GetJson("entries?site=docs&type=category&sort=title")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(["Gamma", "Beta", "Alpha"], Titles((await host.Query.GetJson("entries?site=docs&type=category&sort=-title")).Expect(HttpStatusCode.OK).Json));

        var paged = new List<string?>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"entries?site=docs&type=category&sort=title&limit=1{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}"))
                .Expect(HttpStatusCode.OK).Json;
            paged.AddRange(Titles(page));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(["Alpha", "Beta", "Gamma"], paged);

        // A type without the field in the same listing still sorts by the entry title.
        Assert.Equal(["Alpha", "Beta", "Gamma", "Kari"], Titles((await host.Query.GetJson("entries?site=docs&type=category,author&sort=title")).Expect(HttpStatusCode.OK).Json));
        // The article's old title name still means its heading.
        Assert.Equal(["Child 0", "Child 1", "Child 2", "Child 3", "Child 4", "Home"],
            Titles((await host.Query.GetJson("entries?site=docs&type=article&sort=title")).Expect(HttpStatusCode.OK).Json));

        var notSortable = (await host.Query.GetJson("entries?site=docs&type=category&sort=name")).Problem(HttpStatusCode.BadRequest, "usage", "notSortable");
        Assert.Equal("Sortable here: createdAt, firstPublishedAt, publishedAt, title, updatedAt.", (string?)notSortable["hint"]);

        // A field filtering can't use keeps its name: the system field it shadows isn't offered in the hint.
        var notFilterable = (await host.Query.GetJson("entries?site=docs&type=category&where[parent]=x")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        Assert.Equal("Filterable here: ancestor, createdAt, firstPublishedAt, id, locale, publishedAt, type, updatedAt.", (string?)notFilterable["hint"]);
    }

    [Fact]
    public async Task A_title_cursor_made_before_the_field_became_sortable_is_refused_or_still_reads()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        async Task<string> CategoryAsync(string name, string slug, string? title = null)
        {
            var fields = new JsonObject { ["name"] = name, ["slug"] = slug };
            if (title is not null)
            {
                fields["title"] = title;
            }
            return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "category", ["fields"] = fields });
        }
        await CategoryAsync("Beta", "beta", "Alpha");
        await CategoryAsync("Gamma", "gamma", "Mike");
        await CategoryAsync("Alpha", "alpha", "Zulu");

        var first = (await host.Query.GetJson("entries?site=docs&type=category&sort=title&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Alpha", (string?)first["items"]![0]!["sys"]!["title"]);
        var cursor = Uri.EscapeDataString((string)first["next"]!);

        EditedModel.Use(m => EditedModel.Field(m, "category", "title")["sortable"] = true);
        await using var newer = await host.RestartAsync();
        // Now sort=title sorts by the content field, whose values are the categories' titles.
        var byField = (await newer.Query.GetJson("entries?site=docs&type=category&sort=title")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["Beta", "Gamma", "Alpha"], byField["items"]!.AsArray().Select(i => (string?)i!["sys"]!["title"]));

        var reply = await newer.Query.GetJson($"entries?site=docs&type=category&sort=title&limit=1&cursor={cursor}");
        if (reply.Status != HttpStatusCode.OK)
        {
            reply.Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        }
    }

    [Fact]
    public async Task Invalid_where_sort_select_and_cursors_are_typed_usage_errors()
    {
        await using var host = await StartAsync();
        await ListingAsync(host);
        var notFilterable = (await host.Query.GetJson("entries?site=docs&type=article&where[heading]=x")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        Assert.Contains("publishedOn", (string?)notFilterable["hint"], StringComparison.Ordinal);
        (await host.Query.GetJson("entries?site=docs&type=article&where[publishedOn][contains]=x")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        (await host.Query.GetJson("entries?site=docs&where[publishedOn]=2027-01-01")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        (await host.Query.GetJson("entries?site=docs&type=article&where[publishedOn]=yesterday")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("entries?site=docs&type=article&sort=heading")).Problem(HttpStatusCode.BadRequest, "usage", "notSortable");
        (await host.Query.GetJson("entries?site=docs&type=article&select=heading{x}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson("entries?site=docs&type=article&select=nope")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson("entries?site=docs&type=article&select=heading,")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson("entries?site=docs&type=article&select=hero:nope")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson("entries?site=docs&type=nope")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        (await host.Query.GetJson("entries?site=docs&type=article&limit=501")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("entries?site=docs&type=article&bogus=1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("entries?site=docs&type=article&cursor=abc")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        var first = (await host.Query.GetJson("entries?site=docs&type=article&limit=1")).Expect(HttpStatusCode.OK).Json;
        var cursor = Uri.EscapeDataString((string)first["next"]!);
        (await host.Query.GetJson($"entries?site=docs&type=article&limit=1&sort=publishedOn&cursor={cursor}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        // One character of the signature changed (not the last, whose low bits a lenient decoder may ignore).
        var next = (string)first["next"]!;
        var at = next.Length - 5;
        var tampered = Uri.EscapeDataString(next[..at] + (next[at] == 'A' ? 'B' : 'A') + next[(at + 1)..]);
        (await host.Query.GetJson($"entries?site=docs&type=article&limit=1&cursor={tampered}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");
        (await host.Query.GetJson("entries?site=nope&type=article")).Problem(HttpStatusCode.NotFound, "not_found", "site");
    }

    [Fact]
    public async Task Every_query_read_refuses_unknown_parameters_and_resolve_url_hints_at_encoding()
    {
        await using var host = await StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var resolved = (await host.Query.GetJson("sites/docs/resolve?path=/en&bogus=1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("'bogus' isn't a parameter of this endpoint.", (string?)resolved["detail"]);
        Assert.Equal("Its parameters: path, locale, select.", (string?)resolved["hint"]);
        Assert.Equal("/bogus", (string?)resolved["errors"]![0]!["pointer"]);

        var url = (await host.Query.GetJson("resolve?url=https%3A%2F%2Fwww.example.com%2F&bogus=1")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("encode", (string?)url["hint"], StringComparison.OrdinalIgnoreCase);
        // A URL that isn't encoded spills its own query parameters into the request; the hint says to encode it.
        var spilled = (await host.Query.GetJson("resolve?url=https://www.example.com/page?x=1&lang=en")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("'lang' isn't a parameter of this endpoint.", (string?)spilled["detail"]);
        Assert.Contains("encode", (string?)spilled["hint"], StringComparison.OrdinalIgnoreCase);

        string[] paths =
        [
            "sites?bogus=1",
            "sites/docs?bogus=1",
            "entries?site=docs&bogus=1",
            "entries/counts?site=docs&bogus=1",
            $"entries/{root}?site=docs&bogus=1",
            "sites/docs/tree?bogus=1",
            "sites/main/singletons/settings?bogus=1",
            "sites/docs/routes?bogus=1",
            "feed?site=docs&bogus=1",
            "search?site=docs&bogus=1",
            "batch?bogus=1",
            "media/policy?bogus=1",
            "preview?bogus=1",
            "preview/stream?bogus=1",
            "graphql/schema?bogus=1",
            "schema?bogus=1",
            "openapi.json?bogus=1",
        ];
        foreach (var path in paths)
        {
            var problem = (await host.Query.GetJson(path)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/bogus", (string?)problem["errors"]![0]!["pointer"]);
            if (path == "sites?bogus=1")
            {
                Assert.Equal("It takes no parameters.", (string?)problem["hint"]);
            }
        }

        // Health always answers 200, whatever query a probe adds.
        (await host.Query.GetJson("health?bogus=1")).Expect(HttpStatusCode.OK);

        var graphql = await host.Query.GetJson("graphql?bogus=1");
        Assert.Equal(HttpStatusCode.BadRequest, graphql.Status);
        Assert.Contains("isn't a parameter of graphql", (string?)graphql.Json["errors"]![0]!["message"], StringComparison.Ordinal);

        // A read with its own parameters still works.
        (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("health")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Select_projects_fields_expands_references_by_level_and_keeps_stubs_otherwise()
    {
        await using var host = await StartAsync();
        var (author, root, children, news) = await ListingAsync(host);
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared hero" },
        });
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("selected", "Selected", author, parent: root, extra: new JsonObject
        {
            ["related"] = children[0],
            ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Welcome" } },
                new JsonObject { ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = new JsonArray() } },
                new JsonObject { ["type"] = "hero", ["ref"] = hero }),
        }));

        // Default: every field, references as stubs; stubs add no tags.
        var plain = (await host.Query.GetJson($"entries/{id}?site=docs")).Expect(HttpStatusCode.OK);
        var fields = plain.Json["fields"]!;
        Assert.Equal(["id", "type", "sys"], fields["author"]!.AsObject().Select(p => p.Key));
        Assert.Equal("Kari", (string?)fields["author"]!["sys"]!["title"]);
        Assert.DoesNotContain($"e:{author}", plain.Header("Cache-Tag")!.Split(','));
        Assert.Contains($"e:{hero}", plain.Header("Cache-Tag")!.Split(','));
        Assert.Equal(JsonAssert.Strings(plain.Json["meta"]!["cacheTags"]), plain.Header("Cache-Tag")!.Split(','));

        var selected = (await host.Query.GetJson($"entries/{id}?site=docs&select=heading,author{{name}},related{{heading,author{{name}}}},sections{{...hero{{headline}}}},hero:card:wide"))
            .Expect(HttpStatusCode.OK);
        fields = selected.Json["fields"]!;
        Assert.Equal(["heading", "author", "related", "hero", "sections"], fields.AsObject().Select(p => p.Key));
        Assert.Equal("Kari", (string?)fields["author"]!["fields"]!["name"]);
        Assert.Equal(["name"], fields["author"]!["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal("author", (string?)fields["author"]!["type"]);
        Assert.NotNull(fields["author"]!["sys"]);
        Assert.Equal("Child 0", (string?)fields["related"]!["fields"]!["heading"]);
        Assert.Equal("/en/child-0", (string?)fields["related"]!["sys"]!["url"]);
        Assert.Equal("Kari", (string?)fields["related"]!["fields"]!["author"]!["fields"]!["name"]);
        var sections = fields["sections"]!.AsArray();
        Assert.Equal(["headline"], sections[0]!["fields"]!.AsObject().Select(p => p.Key));
        JsonAssert.Empty(sections[1]!["fields"]);
        Assert.Equal("Shared hero", (string?)sections[2]!["fields"]!["headline"]);
        Assert.Null(fields["hero"]);
        var tags = selected.Header("Cache-Tag")!.Split(',');
        Assert.Contains($"e:{author}", tags);
        Assert.Contains($"e:{children[0]}", tags);

        // Only sys: no fields.
        JsonAssert.Empty((await host.Query.GetJson($"entries/{id}?site=docs&select=sys")).Expect(HttpStatusCode.OK).Json["fields"]);
        // Expansion deeper than three levels is refused.
        (await host.Query.GetJson($"entries/{id}?site=docs&select=related{{related{{related{{related{{heading}}}}}}}}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson($"entries/{id}?site=docs&select=related{{related{{related{{heading}}}}}}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Asset_presets_from_the_manifest_are_added_to_selected_asset_stubs()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "A view" } });
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("pictured", "Pictured", author, parent: root, extra: new JsonObject { ["hero"] = image }));
        var hero = (await host.Query.GetJson($"entries/{id}?site=docs&select=hero:card:wide")).Expect(HttpStatusCode.OK).Json["fields"]!["hero"]!;
        Assert.Equal("A view", (string?)hero["alt"]);
        Assert.Equal(["card", "wide"], hero["presets"]!.AsObject().Select(p => p.Key));
        Assert.Null(hero["presets"]!["card"]);
        Assert.Null((await host.Query.GetJson($"entries/{id}?site=docs")).Json["fields"]!["hero"]!["presets"]);
        var manifest = (await host.Query.GetJson("schema")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["card", "wide"], manifest["presets"]!.AsArray().Select(p => (string?)p!["name"]));
    }

    [Fact]
    public async Task Entries_fall_back_through_the_chain_and_field_fallback_fills_empty_localized_fields_where_the_site_enables_it()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var (author, docsRoot) = await Entries.DocsRootAsync(host);
        var english = await Entries.CreateAndPublishAsync(host, Entries.Article("english", "English", author, parent: docsRoot, extra: new JsonObject { ["summary"] = "In English" }));
        // In nb the docs root's child doesn't exist: entry fallback serves the en document.
        var fallback = (await host.Query.GetJson($"entries/{english}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)fallback["locale"]);
        Assert.Equal("nb", (string?)fallback["sys"]!["requestedLocale"]);

        // The canonical site has field fallback: an nb variant with no summary shows the en one.
        var page = Entries.Article("home", "Home", author, extra: new JsonObject { ["summary"] = "Summary in en" });
        page["site"] = "canonical";
        var id = await Entries.CreateAndPublishAsync(host, page);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var nb = (await host.Query.GetJson($"entries/{id}?site=canonical&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)nb["locale"]);
        Assert.Equal("Hjem", (string?)nb["fields"]!["heading"]);
        Assert.Equal("Summary in en", (string?)nb["fields"]!["summary"]);
        var listed = (await host.Query.GetJson("entries?site=canonical&type=article&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Summary in en", (string?)listed["items"]![0]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task Shared_entries_are_served_in_every_site_and_site_entries_only_in_theirs()
    {
        await using var host = await StartAsync();
        var shared = await Entries.CreateAndPublishAsync(host, Entries.Author("Shared"));
        var docsOnly = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "author", ["site"] = "docs", ["fields"] = new JsonObject { ["name"] = "Docs only" } });
        var main = Ids((await host.Query.GetJson("entries?site=main&type=author")).Expect(HttpStatusCode.OK).Json);
        var docs = Ids((await host.Query.GetJson("entries?site=docs&type=author")).Expect(HttpStatusCode.OK).Json);
        Assert.Equal([shared], main);
        Assert.Equal(new[] { shared, docsOnly }.Order(StringComparer.Ordinal), docs.Order(StringComparer.Ordinal));
        (await host.Query.GetJson($"entries/{docsOnly}?site=main")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Query.GetJson($"entries/{shared}?site=main")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Responses_carry_listing_tags_an_etag_answered_with_304_and_fall_back_to_the_site_tag_over_budget()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Cache:TagHeader"] = "Surrogate-Key" });
        var (_, _, children, _) = await ListingAsync(host);
        var reply = (await host.Query.GetJson("entries?site=docs&type=article")).Expect(HttpStatusCode.OK);
        var tags = reply.Header("Surrogate-Key")!.Split(',');
        Assert.Contains("l:docs:article:en", tags);
        Assert.Contains($"e:{children[3]}", tags);
        Assert.Null(reply.Header("Cache-Tag"));
        Assert.StartsWith("public, max-age=0, s-maxage=60", reply.Header("Cache-Control"), StringComparison.Ordinal);
        Assert.Equal("Authorization", reply.Header("Vary"));
        var etag = reply.Response.Headers.ETag!.Tag;
        var again = await host.Query.GetJson("entries?site=docs&type=article", r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        Assert.Equal(HttpStatusCode.NotModified, again.Status);
        Assert.Null(again.Body);
        Assert.Equal(etag, again.Response.Headers.ETag!.Tag);
        var resolve = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotModified, (await host.Query.GetJson("sites/docs/resolve?path=/en", r => r.Headers.TryAddWithoutValidation("If-None-Match", resolve.Response.Headers.ETag!.Tag))).Status);
        // A publish changes the body, so the old ETag no longer matches.
        (await host.Authoring.PatchJson($"entries/{children[3]}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{children[3]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, (await host.Query.GetJson("entries?site=docs&type=article", r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);

        await using var tight = await StartAsync(new Dictionary<string, string?> { ["Aronia:Cache:MaxTags"] = "3" });
        var (_, _, tightChildren, _) = await ListingAsync(tight);
        var budget = (await tight.Query.GetJson("entries?site=docs&type=article")).Expect(HttpStatusCode.OK);
        Assert.Equal("s:docs,x:docs", budget.Header("Cache-Tag"));
        Assert.Equal(["s:docs", "x:docs"], JsonAssert.Strings(budget.Json["meta"]!["cacheTags"]));

        // A publish emits x:docs, a tag of the collapsed response, so the collapsed response is purged.
        (await tight.Authoring.PatchJson($"entries/{tightChildren[3]}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await tight.Authoring.PostJson($"entries/{tightChildren[3]}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(tight,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags) " +
            "AND position = (SELECT max(position) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid)", tightChildren[3], "x:docs"));

        // A shared entry can change every site's published content, so its publish emits each site's x: tag.
        var shared = await Entries.CreateAndPublishAsync(tight, Tag("Shared"));
        foreach (var site in new[] { "canonical", "docs", "hosts", "main", "redirecting" })
        {
            Assert.Equal(1, await Database.ScalarAsync(tight,
                "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", shared, $"x:{site}"));
        }
    }

    [Fact]
    public async Task A_singleton_read_before_its_first_publish_carries_the_tag_that_publish_emits()
    {
        await using var host = await StartAsync();
        var miss = (await host.Query.GetJson("sites/main/singletons/settings")).Expect(HttpStatusCode.NotFound);
        var missTags = miss.Header("Cache-Tag")!.Split(',');
        Assert.Contains("s:main", missTags);
        Assert.Contains("l:main:settings:en", missTags);

        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject() });
        foreach (var tag in missTags)
        {
            if (tag.StartsWith("l:", StringComparison.Ordinal))
            {
                Assert.Equal(1, await Database.ScalarAsync(host,
                    "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1::uuid AND $2 = ANY(cache_tags)", settings, tag));
            }
        }
    }

    [Fact]
    public async Task Read_tokens_unlock_private_sites_and_visibility_groups_and_other_tokens_are_refused()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:PrivateSites:0"] = "main" });
        var (author, root, children, _) = await ListingAsync(host);
        (await host.Query.GetJson("entries?site=main&type=author")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");

        var docsToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Docs server", ["site"] = "docs", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var mainToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Main server", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var pat = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Mine" })).Expect(HttpStatusCode.Created).Json["secret"]!;
        void Bearer(HttpRequestMessage r, string token) => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        (await host.Query.GetJson("entries?site=main&type=author", r => Bearer(r, mainToken))).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("entries?site=docs&type=author", r => Bearer(r, mainToken))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Query.GetJson("entries?site=docs&type=author", r => Bearer(r, pat))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        (await host.Query.GetJson("entries?site=docs&type=author", r => Bearer(r, "arr_nope"))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");

        // A members-only article: hidden without the group, null where referenced, and private when shown.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", children[1]);
        var related = await Entries.CreateAndPublishAsync(host, Entries.Article("pointer", "Pointer", author, parent: root, extra: new JsonObject { ["related"] = children[1] }));
        var anonymous = Ids((await host.Query.GetJson("entries?site=docs&type=article&count=exact")).Expect(HttpStatusCode.OK).Json);
        Assert.DoesNotContain(children[1], anonymous);
        // A direct read of it says restricted (M20-A), so a front end can ask the visitor to sign in.
        (await host.Query.GetJson($"entries/{children[1]}?site=docs")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        (await host.Query.GetJson("sites/docs/resolve?path=/en/child-1")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        Assert.Null((await host.Query.GetJson($"entries/{related}?site=docs")).Expect(HttpStatusCode.OK).Json["fields"]!["related"]);

        var member = (await host.Query.GetJson("entries?site=docs&type=article", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
        Assert.Contains(children[1], Ids(member.Json));
        Assert.True(member.Response.Headers.CacheControl!.Private);
        var memberRelated = (await host.Query.GetJson($"entries/{related}?site=docs", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
        Assert.Equal("Child 1", (string?)memberRelated.Json["fields"]!["related"]!["sys"]!["title"]);
        Assert.True(memberRelated.Response.Headers.CacheControl!.Private);
        (await host.Query.GetJson("sites/docs/resolve?path=/en/child-1", r => Bearer(r, docsToken))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Trees_singletons_and_routes_read_the_published_tree_settings_and_routes()
    {
        await using var host = await StartAsync();
        var (author, root, children, _) = await ListingAsync(host);
        var grandchild = await Entries.CreateAndPublishAsync(host, Entries.Article("deep", "Deep", author, parent: children[0]));

        var tree = (await host.Query.GetJson("sites/docs/tree?select=heading")).Expect(HttpStatusCode.OK);
        var items = tree.Json["items"]!.AsArray();
        Assert.Equal(root, (string?)items[0]!["id"]);
        Assert.Equal(5, items.Count(i => (int)i!["depth"]! == 1));
        var first = items.Select((i, n) => (Item: i!, N: n)).Single(x => (string?)x.Item["id"] == children[0]);
        Assert.Equal(grandchild, (string?)items[first.N + 1]!["id"]);
        Assert.Equal(2, (int)items[first.N + 1]!["depth"]!);
        Assert.Contains("r:docs:en", tree.Header("Cache-Tag")!.Split(','));
        var shallow = (await host.Query.GetJson($"sites/docs/tree?root={children[0]}&depth=0")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(children[0], (string?)Assert.Single(shallow)!["id"]);
        Assert.True((bool)shallow[0]!["hasChildren"]!);
        (await host.Query.GetJson("sites/docs/tree?locale=nb")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Settings: a singleton of the main site.
        var settings = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject() });
        var singleton = (await host.Query.GetJson("sites/main/singletons/settings")).Expect(HttpStatusCode.OK);
        Assert.Equal(settings, (string?)singleton.Json["id"]);
        Assert.Contains("s:main", singleton.Header("Cache-Tag")!.Split(','));
        Assert.Contains("l:main:settings:en", singleton.Header("Cache-Tag")!.Split(','));
        (await host.Query.GetJson("sites/docs/singletons/settings")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
        (await host.Query.GetJson("sites/main/singletons/article")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");

        var routes = (await host.Query.GetJson("sites/docs/routes")).Expect(HttpStatusCode.OK).Json;
        var paths = routes["items"]!.AsArray().Select(i => (string?)i!["path"]).ToList();
        // By locale, then entry id (as Postgres orders uuids: their text's ordinal order).
        Assert.Equal(["/en", "/en/child-0", "/en/child-0/deep", "/en/child-1", "/en/child-2", "/en/child-3", "/en/child-4"], paths.Order(StringComparer.Ordinal));
        var ids = routes["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        Assert.NotNull(routes["items"]![0]!["lastModified"]);
        var paged = new List<string?>();
        string? cursor = null;
        do
        {
            var page = (await host.Query.GetJson($"sites/docs/routes?limit=3{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}")).Expect(HttpStatusCode.OK).Json;
            paged.AddRange(page["items"]!.AsArray().Select(i => (string?)i!["path"]));
            cursor = (string?)page["next"];
        }
        while (cursor is not null);
        Assert.Equal(paths, paged);
    }

    [Fact]
    public async Task The_feed_reports_upserts_and_removals_since_its_cursor()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root));

        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var seen = new List<JsonNode>();
        string? next = null;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site=docs{(next is null ? "" : "&since=" + Uri.EscapeDataString(next))}")).Expect(HttpStatusCode.OK);
            Assert.Equal("no-store", feed.Header("Cache-Control"));
            seen.AddRange(feed.Json["items"]!.AsArray().Select(i => i!.DeepClone()));
            next = (string)feed.Json["next"]!;
            if (!(bool)feed.Json["more"]!)
            {
                break;
            }
        }
        Assert.Contains(seen, i => (string?)i["id"] == child && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(seen, i => (string?)i["id"] == child && (string?)i["locale"] == "nb");

        (await host.Authoring.PostJson($"entries/{child}/unpublish")).Expect(HttpStatusCode.OK);
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var removed = false;
        for (var page = 0; page < 100 && !removed; page++)
        {
            var feed = (await host.Query.GetJson($"feed?site=docs&since={Uri.EscapeDataString(next!)}")).Expect(HttpStatusCode.OK).Json;
            removed = feed["items"]!.AsArray().Any(i => (string?)i!["id"] == child && (string?)i!["kind"] == "remove" && (string?)i!["locale"] == "en");
            next = (string)feed["next"]!;
            if (!(bool)feed["more"]!)
            {
                break;
            }
        }
        Assert.True(removed, $"The feed didn't report the removal of {child}.");
    }

    /// <summary>Reads the feed from a cursor until <paramref name="done"/> and the feed has ended; returns its items and cursor.</summary>
    private static async Task<(List<JsonNode> Items, string Next)> FeedFromAsync(AroniaTestHost host, string site, string since, Func<List<JsonNode>, bool> done,
        [CallerArgumentExpression(nameof(done))] string waitedFor = "the expected items")
    {
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var items = new List<JsonNode>();
        var next = since;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&limit=500&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
            items.AddRange(feed["items"]!.AsArray().Select(i => i!.DeepClone()));
            next = (string)feed["next"]!;
            var more = (bool)feed["more"]!;
            if (done(items) && !more)
            {
                return (items, next);
            }
            if (!more)
            {
                throw new InvalidOperationException($"The feed didn't reach {waitedFor}: it named {items.Count} items from {since}.");
            }
        }
    }

    [Fact]
    public async Task The_feed_can_start_at_latest_and_waits_for_an_open_transaction()
    {
        await using var host = await StartAsync();
        // An empty log: latest starts at its beginning and is still a cursor one can follow.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.events");
        var empty = (await host.Query.GetJson("feed?site=docs&since=latest")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(empty["items"]!.AsArray());
        Assert.False((bool)empty["more"]!);
        var since = (string)empty["next"]!;

        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var (first, _) = await FeedFromAsync(host, "docs", since, seen => seen.Any(i => (string?)i["id"] == author && (string?)i["kind"] == "upsert"));
        Assert.Contains(first, i => (string?)i["id"] == author && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(first, i => (string?)i["id"] == author && (string?)i["locale"] == "nb");

        // After a publish, latest names nothing of it: the next publish is the first read from its cursor.
        var afterPublish = (await host.Query.GetJson("feed?site=docs&since=latest")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(afterPublish["items"]!.AsArray());
        Assert.False((bool)afterPublish["more"]!);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("after-latest", "After latest", author));
        var (second, _) = await FeedFromAsync(host, "docs", (string)afterPublish["next"]!, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "upsert"));
        Assert.Contains(second, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert");
        Assert.DoesNotContain(second, i => (string?)i["id"] == author);

        // A transaction still open is after the end latest returns; its event comes in the next read once it commits.
        await using (var database = await TestDb.OpenAsync(host))
        {
            var transaction = await database.BeginAsync();
            await database.ExecuteAsync(
                "INSERT INTO aronia.events (id, type, retention, entry_id, actor, payload, at) VALUES ($1, 'entry.visibilityChanged', 'audit', $2, $3::jsonb, $4::jsonb, now())",
                Guid.CreateVersion7(), Guid.Parse(article), """{"kind":"system","id":"system","client":null}""", "{}");
            var open = (await host.Query.GetJson("feed?site=docs&since=latest")).Expect(HttpStatusCode.OK).Json;
            Assert.Empty(open["items"]!.AsArray());
            Assert.False((bool)open["more"]!);
            var during = (string)open["next"]!;
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
            var (afterCommit, _) = await FeedFromAsync(host, "docs", during, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "upsert"));
            Assert.Contains(afterCommit, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert");
        }
    }

    [Fact]
    public async Task The_feed_can_start_at_latest_after_a_reset_and_goes_on()
    {
        await using var host = await StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);

        var latest = (await host.Query.GetJson("feed?site=docs&since=latest")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(latest["items"]!.AsArray());
        Assert.False((bool)latest["more"]!);
        var next = (string)latest["next"]!;
        (await host.Query.GetJson($"feed?site=docs&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK);

        var freshAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("after-reset", "After reset", freshAuthor));
        var (items, _) = await FeedFromAsync(host, "docs", next, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "upsert"));
        Assert.Contains(items, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert");
    }

    [Fact]
    public async Task The_feed_reports_removals_only_for_locales_ever_published()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var since = await FeedCursorAfterAsync(host, "docs", root);

        // A variant never published has no remove when another locale publishes.
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("only-en", "Only English", author, parent: root, locale: "en"));
        var (items, next) = await FeedFromAsync(host, "docs", since, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "upsert"));
        Assert.Contains(items, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(items, i => (string?)i["id"] == article && (string?)i["locale"] == "nb");

        // Unpublished: the locale it was live in gets a remove, the one it never was in doesn't.
        (await host.Authoring.PostJson($"entries/{article}/unpublish")).Expect(HttpStatusCode.OK);
        (items, next) = await FeedFromAsync(host, "docs", next, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "remove"));
        Assert.Contains(items, i => (string?)i["id"] == article && (string?)i["kind"] == "remove" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(items, i => (string?)i["id"] == article && (string?)i["locale"] == "nb");

        // Published again, then deleted: upsert and then remove for en only.
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        (items, next) = await FeedFromAsync(host, "docs", next, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "upsert"));
        Assert.Contains(items, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(items, i => (string?)i["id"] == article && (string?)i["locale"] == "nb");
        (await host.Authoring.PostJson($"entries/{article}/delete")).Expect(HttpStatusCode.OK);
        (items, next) = await FeedFromAsync(host, "docs", next, seen => seen.Any(i => (string?)i["id"] == article && (string?)i["kind"] == "remove"));
        Assert.Contains(items, i => (string?)i["id"] == article && (string?)i["kind"] == "remove" && (string?)i["locale"] == "en");
        Assert.DoesNotContain(items, i => (string?)i["id"] == article && (string?)i["locale"] == "nb");

        // An entry the reader never could read isn't named at all, then or when it goes. The one published after it is, so the feed
        // has read past it.
        var hidden = Entries.Article("members", "Members", author, parent: root, locale: "en");
        hidden["visibility"] = new JsonArray("members");
        var hiddenId = await Entries.CreateAndPublishAsync(host, hidden);
        (await host.Authoring.PostJson($"entries/{hiddenId}/unpublish")).Expect(HttpStatusCode.OK);

        // A type without variants: its invariant part's publish covers every locale, and its unpublish removes every locale.
        var plain = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "settings", ["site"] = "docs", ["fields"] = new JsonObject() });
        (items, next) = await FeedFromAsync(host, "docs", next, seen => seen.Count(i => (string?)i["id"] == plain && (string?)i["kind"] == "upsert") == 2);
        Assert.DoesNotContain(items, i => (string?)i["id"] == hiddenId);
        Assert.Contains(items, i => (string?)i["id"] == plain && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
        Assert.Contains(items, i => (string?)i["id"] == plain && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "nb");
        (await host.Authoring.PostJson($"entries/{plain}/unpublish")).Expect(HttpStatusCode.OK);
        (items, _) = await FeedFromAsync(host, "docs", next, seen => seen.Count(i => (string?)i["id"] == plain && (string?)i["kind"] == "remove") == 2);
        Assert.Contains(items, i => (string?)i["id"] == plain && (string?)i["kind"] == "remove" && (string?)i["locale"] == "en");
        Assert.Contains(items, i => (string?)i["id"] == plain && (string?)i["kind"] == "remove" && (string?)i["locale"] == "nb");
    }

    /// <summary>A reader hears that an entry went when they could read it, however the going is spread over the events read; never of one they couldn't.</summary>
    [Fact]
    public async Task The_feed_reports_a_remove_only_to_readers_who_could_read_the_entry()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        async Task<string> ArticleAsync(string slug, params string[] visibility)
        {
            var body = Entries.Article(slug, slug, author, parent: root, locale: "en");
            if (visibility.Length > 0)
            {
                body["visibility"] = new JsonArray([.. visibility.Select(v => (JsonNode)v)]);
            }
            return await Entries.CreateAndPublishAsync(host, body);
        }
        async Task SetAsync(string id, string visibility) =>
            (await host.Authoring.PostConfirmed($"entries/{id}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);
        async Task UnpublishAsync(string id) => (await host.Authoring.PostJson($"entries/{id}/unpublish")).Expect(HttpStatusCode.OK);

        var narrowed = await ArticleAsync("narrowed");
        var taken = await ArticleAsync("taken");
        var both = await ArticleAsync("both");
        var whileDown = await ArticleAsync("while-down");
        var members = await ArticleAsync("members", "members");
        var membersTaken = await ArticleAsync("members-taken", "members");
        var membersNarrowed = await ArticleAsync("members-narrowed", "members");
        var since = await FeedCursorAfterAsync(host, "docs", await Entries.CreateAndPublishAsync(host, Entries.Author("Before")));

        await SetAsync(narrowed, "members");
        await UnpublishAsync(taken);
        await SetAsync(both, "members");
        await UnpublishAsync(both);
        await UnpublishAsync(whileDown);
        await SetAsync(whileDown, "members");
        (await host.Authoring.PostJson($"entries/{whileDown}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{members}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "New" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{members}/publish")).Expect(HttpStatusCode.OK);
        await UnpublishAsync(membersTaken);
        await SetAsync(membersNarrowed, "staff");
        var created = await ArticleAsync("created", "members");
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Author("Marker"));

        var seen = await FeedItemsUntilAsync(host, "docs", since, marker);
        string[] Removed(IEnumerable<JsonNode> items) => [.. items.Where(i => (string?)i["kind"] == "remove").Select(i => (string)i["id"]!).Distinct().Order(StringComparer.Ordinal)];
        Assert.Equal(new[] { narrowed, taken, both, whileDown }.Order(StringComparer.Ordinal), Removed(seen));
        Assert.DoesNotContain(seen, i => new[] { members, membersTaken, membersNarrowed, created }.Contains((string?)i["id"]));

        // A member hears of what members could read, and gets what they can.
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var feed = (await host.Query.GetJson($"feed?site=docs&limit=500&since={Uri.EscapeDataString(since)}",
            r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token))).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => i!).ToList();
        Assert.Equal(new[] { taken, both, membersTaken, membersNarrowed }.Order(StringComparer.Ordinal), Removed(feed));
        Assert.All(new[] { narrowed, whileDown, members, created }, id => Assert.Contains(feed, i => (string?)i["id"] == id && (string?)i["kind"] == "upsert"));

        // One event a response: what went is told whichever response its events come in.
        var one = new List<JsonNode>();
        for (var (cursor, more) = (since, true); more;)
        {
            var page = (await host.Query.GetJson($"feed?site=docs&limit=1&since={Uri.EscapeDataString(cursor)}")).Expect(HttpStatusCode.OK).Json;
            one.AddRange(page["items"]!.AsArray().Select(i => i!));
            (cursor, more) = ((string)page["next"]!, (bool)page["more"]!);
        }
        Assert.Equal(Removed(seen), Removed(one));
        Assert.DoesNotContain(one, i => new[] { members, membersTaken, membersNarrowed, created }.Contains((string?)i["id"]));
    }

    [Fact]
    public async Task The_feed_names_entries_whose_reference_goes_live_or_whose_stub_changes()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // A published article with an optional reference to a page that isn't live yet: its stored answer has no stub
        // for it, so when the target goes live the feed must name the article too (or a static build keeps it without
        // its reference).
        var target = await Entries.CreateAsync(host, Entries.Article("target", "Target", author, parent: root));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("early", "Early", author, parent: root, extra: new JsonObject { ["related"] = target }));
        var since = await FeedCursorAfterAsync(host, "docs", article);

        // The target goes live: the article's reference goes from null to a stub, so the article is named too.
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        var seen = await M10C2FixTests.FeedUntilAsync(host, "docs", since, [article]);
        Assert.Contains(seen, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");

        // A new title changes the stub the article shows: the article is named again.
        since = await FeedCursorAfterAsync(host, "docs", target);
        (await host.Authoring.PatchJson($"entries/{target}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Target renamed" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        seen = await M10C2FixTests.FeedUntilAsync(host, "docs", since, [article]);
        Assert.Contains(seen, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");

        // A field the stub doesn't show (the target's summary) changes no stub: the article is not named. A marker
        // published after it shows the feed has read past both events.
        since = await FeedCursorAfterAsync(host, "docs", article);
        (await host.Authoring.PatchJson($"entries/{target}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Changed summary" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Author("Marker"));
        seen = await FeedItemsUntilAsync(host, "docs", since, marker);
        Assert.DoesNotContain(seen, i => (string?)i["id"] == article && (string?)i["kind"] == "upsert");
    }

    [Fact]
    public async Task The_feed_never_upserts_a_referrer_the_reader_cant_see()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAsync(host, Entries.Article("target", "Target", author, parent: root));
        var body = Entries.Article("members", "Members", author, parent: root, extra: new JsonObject { ["related"] = target });
        body["visibility"] = new JsonArray("members");
        var article = await Entries.CreateAndPublishAsync(host, body);
        var since = await FeedCursorAfterAsync(host, "docs", await Entries.CreateAndPublishAsync(host, Entries.Author("Marker")));

        // The target going live changes the hidden article's stub, but an anonymous reader never could see the article: it isn't named.
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        var seen = await FeedItemsUntilAsync(host, "docs", since, target);
        Assert.Contains(seen, i => (string?)i["id"] == target && (string?)i["kind"] == "upsert");
        Assert.DoesNotContain(seen, i => (string?)i["id"] == article);
    }

    [Fact]
    public async Task The_feed_pages_a_heavily_referenced_entry_a_response_at_a_time()
    {
        await using var host = await StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Popular"));
        var articles = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            articles.Add(await Entries.CreateAndPublishAsync(host, Entries.Article($"post-{i}", $"Post {i}", author, parent: root)));
        }
        var since = await FeedCursorAfterAsync(host, "docs", articles[^1]);

        // Renaming the author names it and its twelve referrers: thirteen entries over responses of four.
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Popular Name" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        const int limit = 4;
        var expected = articles.Append(author).ToHashSet(StringComparer.Ordinal);
        var pages = new List<List<JsonNode>>();
        var next = since;
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site=docs&limit={limit}&since={Uri.EscapeDataString(next)}")).Expect(HttpStatusCode.OK).Json;
            var page = feed["items"]!.AsArray().Select(i => i!.DeepClone()).ToList();
            if (page.Count > 0)
            {
                pages.Add(page);
            }
            next = (string)feed["next"]!;
            var named = pages.SelectMany(p => p).Select(i => (string)i!["id"]!).ToHashSet(StringComparer.Ordinal);
            if (expected.IsSubsetOf(named) && !(bool)feed["more"]!)
            {
                break;
            }
            if (!(bool)feed["more"]!)
            {
                throw new InvalidOperationException($"The feed didn't name every referrer; missing {string.Join(", ", expected.Except(named))}.");
            }
        }
        Assert.All(pages, p => Assert.True(p.Select(i => (string)i!["id"]!).Distinct().Count() <= limit));
        Assert.True(pages.Count >= (expected.Count + limit - 1) / limit, $"Expected several responses, got {pages.Count}.");
        var all = pages.SelectMany(p => p).ToList();
        Assert.Equal(all.Count, all.Select(i => ((string)i!["id"]!, (string)i!["locale"]!)).Distinct().Count());
        Assert.All(articles, a => Assert.Contains(all, i => (string?)i["id"] == a && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en"));
        Assert.Contains(all, i => (string?)i["id"] == author && (string?)i["kind"] == "upsert" && (string?)i["locale"] == "en");
    }

    [Fact]
    public async Task The_feed_refuses_a_cursor_read_before_a_reset_so_its_reader_starts_over()
    {
        // A reader resuming from its cursor would never learn of the entries a reset deleted (the feed names none of them).
        await using var host = await StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var next = await FeedCursorAfterAsync(host, "docs", root);

        (await host.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        await host.WaitForEventsAsync(TestContext.Current.CancellationToken);
        (await host.Query.GetJson($"feed?site=docs&since={Uri.EscapeDataString(next)}")).Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // From the start the feed reads past the reset, and its cursor goes on.
        var fresh = (await host.Query.GetJson("feed?site=docs")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(fresh["items"]!.AsArray());
        (await host.Query.GetJson($"feed?site=docs&since={Uri.EscapeDataString((string)fresh["next"]!)}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task List_queries_on_filterable_and_sortable_fields_can_use_their_expression_indexes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's query plans (SQLite's: ListingTests.A_listing_reads_its_index_in_order).");
        await using var host = await StartAsync();
        await ListingAsync(host);
        // Enough documents for the planner to prefer an index over scanning the table.
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}' FROM generate_series(1, 5000) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article',
                   jsonb_build_object('fields', jsonb_build_object('tags', jsonb_build_array(jsonb_build_object('id', gen_random_uuid())),
                       'publishedOn', '2026-' || lpad((1 + random() * 11)::int::text, 2, '0') || '-01')),
                   'seed', now() - random() * interval '300 days', 'seed'
            FROM e
            """);
        // Bulk seeds write the find keys of what they made, as the store does at commit (they have no parts, so none here).
        await Database.ExecuteAsync(host, "SELECT aronia.refresh_entry_find_keys(ARRAY(SELECT id FROM aronia.entries WHERE created_by ->> 'id' = 'seed'), '{}')");
        await Database.ExecuteAsync(host, "ANALYZE aronia.published_documents");
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var article = engine.Schema.FindType("article")!;
        var sort = QueryParser.ParseSort("-publishedOn", [article]);
        var where = QueryParser.ParseWhere(new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-02-01" } }, [article]);
        var tags = QueryParser.ParseWhere(new JsonObject { ["tags"] = new JsonObject { ["contains"] = Guid.NewGuid().ToString() } }, [article]);

        async Task<string> PlanAsync(DocumentQuery query, bool count = false)
        {
            var (page, countSql, all) = Aronia.Postgres.QuerySql.Compile(query);
            var sql = count ? countSql! : page;
            var parameters = count ? all.Take(System.Text.RegularExpressions.Regex.Matches(sql, @"\$(\d+)").Max(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))) : all;
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var setup = new NpgsqlCommand("SET search_path = aronia", connection))
            {
                await setup.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            await using var command = new NpgsqlCommand("EXPLAIN " + sql, connection);
            command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                lines.Add(reader.GetString(0));
            }
            return string.Join("\n", lines);
        }

        var sorted = await PlanAsync(new DocumentQuery(ReadSource.Published, "docs", ["en"], ["article"], where, sort, ["public"], 50) { SiteScopedOnly = true });
        Assert.Contains("aronia_f_article_publishedOn", sorted, StringComparison.Ordinal);
        var contained = await PlanAsync(new DocumentQuery(ReadSource.Published, "docs", ["en"], ["article"], tags, QueryParser.ParseSort(null, [article]), ["public"], 50) { SiteScopedOnly = true, Count = true }, count: true);
        Assert.True(contained.Contains("aronia_f_article_tags", StringComparison.Ordinal), contained);
        var listing = await PlanAsync(new DocumentQuery(ReadSource.Published, "docs", ["en"], ["article"], null, QueryParser.ParseSort(null, [article]), ["public"], 50) { SiteScopedOnly = true });
        Assert.Contains("published_documents_listing", listing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_a_plan_is_pending_the_query_api_reads_with_the_applied_manifest()
    {
        var host = await StartAsync();
        try
        {
            var (author, root) = await Entries.DocsRootAsync(host);
            // The database believes it applied a manifest where authors had a nickname2 field with a stored value; the code
            // removes it, which is a destructive prune, so the restarted host starts with the schema pending.
            var manifest = JsonNode.Parse(Aronia.TestModel.TestModel.ManifestJson)!.AsObject();
            var authorType = (JsonObject)manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "author")!;
            authorType["fields"]!.AsArray().Add(JsonNode.Parse(
                """{ "key": "nickname2", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }"""));
            manifest["hash"] = "sha256:older";
            await Database.ExecuteAsync(host, "UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = $1::jsonb", manifest.ToJsonString());
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = data || '{\"nickname2\": \"KK\"}'::jsonb WHERE entry_id = $1::uuid", author);
            await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,nickname2}', '\"KK\"') WHERE entry_id = $1::uuid", author);

            host = await host.RestartAsync();
            Assert.True((bool)(await host.Authoring.GetJson("meta")).Expect(HttpStatusCode.OK).Json["schemaPending"]!);
            Assert.Equal("schemaPending", (string?)(await host.Query.GetJson("health")).Expect(HttpStatusCode.OK).Json["status"]);
            var pending = (await host.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
            Assert.Equal("sha256:older", pending.Header("Aronia-Schema"));
            Assert.Equal("KK", (string?)pending.Json["fields"]!["nickname2"]);
            (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);

            (await host.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
            Assert.False((bool)(await host.Authoring.GetJson("meta")).Json["schemaPending"]!);
            var applied = (await host.Query.GetJson($"entries/{author}?site=docs")).Expect(HttpStatusCode.OK);
            Assert.Equal(host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema.Hash, applied.Header("Aronia-Schema"));
            Assert.False(applied.Json["fields"]!.AsObject().ContainsKey("nickname2"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}
