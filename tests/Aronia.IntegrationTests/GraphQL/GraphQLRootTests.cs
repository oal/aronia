using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.GraphQL;
using Aronia.Query;
using Aronia.Search;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// Every root field (M9-B1) against the REST endpoint it compiles to: the same items, values and cache tags. Per-type
/// selections over several types (a listing of several types, the tree, search) work in both syntaxes, and REST refuses
/// a per-type selection for a type the query never returns.
/// </summary>
public sealed class GraphQLRootTests
{
    private static List<string?> Tags(JsonNode? tags) => [.. tags!.AsArray().Select(t => (string?)t).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Entries_of_several_types_take_per_type_selections_like_REST()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            {
              entries(types: [article, author], sort: [title_ASC], first: 10) {
                nodes { __typename id ... on Article { heading } ... on Author { name } }
                pageInfo { hasNextPage }
                totalCount
              }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var nodes = body["data"]!["entries"]!["nodes"]!.AsArray();
        var rest = (await host.Query.GetJson("entries?site=main&type=article,author&sort=title&limit=10&count=exact&select=...article{heading},...author{name}")).Expect(HttpStatusCode.OK).Json;
        var items = rest["items"]!.AsArray();
        Assert.Equal(items.Select(i => (string?)i!["id"]), nodes.Select(n => (string?)n!["id"]));
        foreach (var (node, item) in nodes.Zip(items))
        {
            var fields = item!["fields"]!.AsObject();
            if ((string?)item["type"] == "article")
            {
                Assert.Equal("Article", (string?)node!["__typename"]);
                Assert.Equal((string?)fields["heading"], (string?)node["heading"]);
                // REST returns only what the type's selection names.
                Assert.Equal(["heading"], fields.Select(f => f.Key));
            }
            else
            {
                Assert.Equal("Author", (string?)node!["__typename"]);
                Assert.Equal((string?)fields["name"], (string?)node["name"]);
                Assert.Equal(["name"], fields.Select(f => f.Key));
            }
        }
        Assert.Equal((long)rest["total"]!, (long)body["data"]!["entries"]!["totalCount"]!);
        Assert.Equal(Tags(rest["meta"]!["cacheTags"]), Tags(body["extensions"]!["cacheTags"]));
    }

    [Fact]
    public async Task Listings_filter_on_the_entries_ids_like_REST()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var all = (await host.Query.GetJson("entries?site=main&type=article&sort=title&limit=3")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var ids = all.Select(i => (string)i!["id"]!).ToList();
        Assert.True(ids.Count >= 2);
        var wanted = new JsonArray([.. ids.Skip(1).Select(id => (JsonNode)JsonValue.Create(id))]);

        var body = await gql.RunAsync("""
            query Q($ids: [ID!], $not: ID) {
              articles(where: { id: { in: $ids } }, sort: [title_ASC]) { nodes { id heading } totalCount }
              entries(where: { id: { ne: $not } }, types: [article], sort: [title_ASC], first: 3) { nodes { id } }
            }
            """, new JsonObject { ["ids"] = wanted, ["not"] = ids[0] });
        Assert.True(body["errors"] is null, body.ToJsonString());
        var rest = (await host.Query.GetJson($"entries?site=main&type=article&where[id][in]={string.Join(",", ids.Skip(1))}&sort=title&count=exact&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(rest["items"]!.AsArray().Select(i => (string?)i!["id"]), body["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));
        Assert.Equal(ids.Skip(1), body["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));
        Assert.Equal(ids.Count - 1, (long)body["data"]!["articles"]!["totalCount"]!);
        Assert.DoesNotContain(ids[0], body["data"]!["entries"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));

        // An id that isn't one is the engine's refusal.
        var refused = await gql.RunAsync("{ articles(where: { id: { eq: \"x\" } }) { nodes { id } } }");
        Assert.NotNull(refused["errors"]);
        // An entry always has its id: the schema has no exists for it.
        var noExists = await gql.RunAsync("{ articles(where: { id: { exists: true } }) { nodes { id } } }");
        Assert.Contains("exists", noExists["errors"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listings_take_an_offset_count_every_match_and_refuse_bad_ones_as_field_errors()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var rest = (await host.Query.GetJson("entries?site=main&type=article&sort=title&limit=2&offset=2&count=exact")).Expect(HttpStatusCode.OK).Json;
        var body = await gql.RunAsync("""
            {
              articles(site: "main", sort: [title_ASC], first: 2, offset: 2) { nodes { id } totalCount }
              entries(site: "main", types: [article], sort: [title_ASC], first: 2, offset: 2) { nodes { id } totalCount }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var ids = rest["items"]!.AsArray().Select(i => (string?)i!["id"]).ToList();
        Assert.Equal(ids, body["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));
        Assert.Equal(ids, body["data"]!["entries"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));
        Assert.Equal((long)rest["total"]!, (long?)body["data"]!["articles"]!["totalCount"]);
        Assert.Equal((long)rest["total"]!, (long?)body["data"]!["entries"]!["totalCount"]);

        // Past the end: no nodes, no next, and the real total.
        var past = await gql.RunAsync("""{ articles(site: "main", sort: [title_ASC], first: 2, offset: 1000) { nodes { id } pageInfo { hasNextPage endCursor } totalCount } }""");
        Assert.True(past["errors"] is null, past.ToJsonString());
        var connection = past["data"]!["articles"]!;
        Assert.Empty(connection["nodes"]!.AsArray());
        Assert.False((bool)connection["pageInfo"]!["hasNextPage"]!);
        Assert.Null(connection["pageInfo"]!["endCursor"]);
        Assert.Equal((long)rest["total"]!, (long?)connection["totalCount"]);

        foreach (var arguments in new[] { "offset: -1", "offset: 10001", "offset: 300000" })
        {
            var refused = await gql.RunAsync($$"""{ articles(site: "main", {{arguments}}) { nodes { id } } }""");
            Assert.Null(refused["data"]?["articles"]);
            var error = refused["errors"]![0]!;
            Assert.Equal(("usage", "badInput"), ((string?)error["extensions"]!["code"], (string?)error["extensions"]!["reason"]));
            Assert.Contains("offset", (string?)error["message"], StringComparison.OrdinalIgnoreCase);
            if (arguments != "offset: -1")
            {
                Assert.Contains("cursor", (string?)error["extensions"]!["hint"], StringComparison.OrdinalIgnoreCase);
            }
        }
        var cursor = (string)(await gql.RunAsync("""{ articles(site: "main", first: 1) { pageInfo { endCursor } } }"""))["data"]!["articles"]!["pageInfo"]!["endCursor"]!;
        var together = await gql.RunAsync($$"""{ articles(site: "main", offset: 0, after: "{{cursor}}") { nodes { id } } }""");
        Assert.Null(together["data"]?["articles"]);
        Assert.Equal(("usage", "badInput"), ((string?)together["errors"]![0]!["extensions"]!["code"], (string?)together["errors"]![0]!["extensions"]!["reason"]));
        // A wrong type is refused by GraphQL's own validation, and tree has no offset argument.
        Assert.NotNull((await gql.RunAsync("""{ articles(site: "main", offset: "many") { nodes { id } } }"""))["errors"]);
        Assert.NotNull((await gql.RunAsync("""{ tree(site: "main", offset: 1) { nodes { depth } } }"""))["errors"]);
    }

    [Fact]
    public async Task REST_refuses_a_per_type_selection_for_a_type_the_query_never_returns()
    {
        await using var host = await SampleContent.StartAsync();
        var refused = (await host.Query.GetJson("entries?site=main&type=article&select=heading,...author{name}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        Assert.Contains("article", (string?)refused["hint"], StringComparison.Ordinal);
        (await host.Query.GetJson("sites/main/singletons/siteSettings?select=...article{heading}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        // resolve and an entry by id may return any entry type: their per-type selections name any of them.
        (await host.Query.GetJson($"entries/{SampleContent.Id("ingrid")}?site=main&select=...article{{heading}},...author{{name}}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Resolve_and_an_entry_by_id_check_a_select_against_every_type_they_may_return()
    {
        await using var host = await SampleContent.StartAsync();
        const string select = "heading,summary,author{name},intro";
        // A catch-all route's select names any page type's fields: those the page's type lacks are left out.
        var article = (await host.Query.GetJson($"sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes&select={select}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal("Layering for autumn hikes", (string?)article["heading"]);
        Assert.Equal("Ingrid Haugland", (string?)article["author"]!["fields"]!["name"]);
        Assert.False(article.ContainsKey("intro"));
        var home = (await host.Query.GetJson($"sites/main/resolve?path=/&select={select}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal(["heading", "summary"], home.Select(f => f.Key).Order(StringComparer.Ordinal));
        var journal = (await host.Query.GetJson($"resolve?url={Uri.EscapeDataString("https://www.example.com/journal")}&select={select}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal(["heading", "intro"], journal.Select(f => f.Key).Order(StringComparer.Ordinal));
        var author = (await host.Query.GetJson($"entries/{SampleContent.Id("ingrid")}?site=main&select=name,heading")).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();
        Assert.Equal(["name"], author.Select(f => f.Key));

        // A field no type has is refused, whatever the path resolves to, and so is a bad sub-selection of another type's field.
        var refused = (await host.Query.GetJson("sites/main/resolve?path=/&select=heading,bogus")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        Assert.Contains("bogus", (string?)refused["detail"], StringComparison.Ordinal);
        (await host.Query.GetJson("sites/main/resolve?path=/&select=heading,author{bogus}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        (await host.Query.GetJson($"entries/{SampleContent.Id("ingrid")}?site=main&select=name,bogus")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        // A per-type selection is still checked against its own type.
        (await host.Query.GetJson("sites/main/resolve?path=/&select=...landingPage{author}")).Problem(HttpStatusCode.BadRequest, "usage", "badSelect");
        var fragments = (await host.Query.GetJson("sites/main/resolve?path=/&select=heading,...article{author{name}},...landingPage{summary}")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();
        Assert.Equal(["heading", "summary"], fragments.Select(f => f.Key).Order(StringComparer.Ordinal));

        // Batch and GraphQL answer the same.
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["home"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/", ["select"] = select } },
            ["article"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/journal/2027/layering-for-autumn-hikes", ["select"] = select } },
            ["bad"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/", ["select"] = "bogus" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["heading", "summary"], batch["home"]!["entry"]!["fields"]!.AsObject().Select(f => f.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Ingrid Haugland", (string?)batch["article"]!["entry"]!["fields"]!["author"]!["fields"]!["name"]);
        Assert.Equal("badSelect", (string?)batch["bad"]!["reason"]);
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            {
              home: resolve(path: "/") { ... on EntryRoute { entry { __typename ... on LandingPage { heading summary } ... on Article { heading author { name } } } } }
              article: resolve(path: "/journal/2027/layering-for-autumn-hikes") { ... on EntryRoute { entry { __typename ... on LandingPage { heading summary } ... on Article { heading author { name } } } } }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        Assert.Equal("Halvard Outdoor", (string?)body["data"]!["home"]!["entry"]!["heading"]);
        Assert.Equal("Ingrid Haugland", (string?)body["data"]!["article"]!["entry"]!["author"]!["name"]);
    }

    [Fact]
    public async Task The_tree_returns_REST_trees_pages_with_a_selection_per_page_type()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            {
              tree(depth: 2) {
                nodes { depth hasChildren entry { __typename id sys { url parent } ... on LandingPage { heading summary } ... on NewsPage { heading } } }
                pageInfo { hasNextPage endCursor }
                treeVersion
              }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var tree = body["data"]!["tree"]!;
        var rest = (await host.Query.GetJson("sites/main/tree?depth=2&select=...landingPage{heading,summary},...newsPage{heading}")).Expect(HttpStatusCode.OK).Json;
        var items = rest["items"]!.AsArray();
        var nodes = tree["nodes"]!.AsArray();
        Assert.Equal(items.Select(i => (string?)i!["id"]), nodes.Select(n => (string?)n!["entry"]!["id"]));
        Assert.Equal(items.Select(i => (int)i!["depth"]!), nodes.Select(n => (int)n!["depth"]!));
        Assert.Equal(items.Select(i => (bool)i!["hasChildren"]!), nodes.Select(n => (bool)n!["hasChildren"]!));
        Assert.Equal(items.Select(i => (string?)i!["sys"]!["parent"]), nodes.Select(n => (string?)n!["entry"]!["sys"]!["parent"]));
        var root = nodes[0]!["entry"]!;
        Assert.Equal("LandingPage", (string?)root["__typename"]);
        Assert.Equal((string?)items[0]!["fields"]!["heading"], (string?)root["heading"]);
        Assert.Equal((string?)items[0]!["fields"]!["summary"], (string?)root["summary"]);
        Assert.Equal((string?)items[0]!["sys"]!["url"], (string?)root["sys"]!["url"]);
        Assert.Equal("Journal", (string?)nodes.Single(n => (string?)n!["entry"]!["__typename"] == "NewsPage")!["entry"]!["heading"]);
        Assert.Equal((string?)rest["meta"]!["treeVersion"], (string?)tree["treeVersion"]);
        Assert.Equal(rest["next"] is not null, (bool)tree["pageInfo"]!["hasNextPage"]!);
        Assert.Equal(Tags(rest["meta"]!["cacheTags"]), Tags(body["extensions"]!["cacheTags"]));

        // Paged with first and after, it's the same walk.
        var paged = new List<string?>();
        string? after = null;
        do
        {
            var page = await gql.RunAsync("query P($after: String) { tree(depth: 2, first: 2, after: $after) { nodes { entry { id } } pageInfo { hasNextPage endCursor } } }",
                new JsonObject { ["after"] = after });
            Assert.True(page["errors"] is null, page.ToJsonString());
            var connection = page["data"]!["tree"]!;
            Assert.True(connection["nodes"]!.AsArray().Count <= 2);
            paged.AddRange(connection["nodes"]!.AsArray().Select(n => (string?)n!["entry"]!["id"]));
            after = (bool)connection["pageInfo"]!["hasNextPage"]! ? (string?)connection["pageInfo"]!["endCursor"] : null;
        }
        while (after is not null);
        Assert.Equal(items.Select(i => (string?)i!["id"]), paged);
        // A cursor of another query is refused.
        var refused = await gql.RunAsync($"{{ tree(depth: 1, after: \"{(string?)(await gql.RunAsync("{ tree(depth: 2, first: 1) { pageInfo { endCursor } } }"))["data"]!["tree"]!["pageInfo"]!["endCursor"]}\") {{ nodes {{ depth }} }} }}");
        Assert.Equal("badCursor", (string?)refused["errors"]![0]!["extensions"]!["reason"]);
    }

    [Fact]
    public async Task Search_returns_REST_search_results_with_per_type_selections()
    {
        await using var host = await SampleContent.StartAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            query Find($q: String!) {
              search(q: $q, first: 5) { nodes { __typename id ... on Article { heading kind } } pageInfo { hasNextPage endCursor } }
            }
            """, new JsonObject { ["q"] = "layering" });
        Assert.True(body["errors"] is null, body.ToJsonString());
        var rest = (await host.Query.GetJson("search?site=main&q=layering&limit=5&select=...article{heading,kind}")).Expect(HttpStatusCode.OK).Json;
        var nodes = body["data"]!["search"]!["nodes"]!.AsArray();
        Assert.Equal(rest["items"]!.AsArray().Select(i => (string?)i!["id"]), nodes.Select(n => (string?)n!["id"]));
        Assert.NotEmpty(nodes);
        Assert.All(nodes.Where(n => (string?)n!["__typename"] == "Article"), n => Assert.NotNull((string?)n!["heading"]));
        Assert.Equal((string?)rest["next"], (string?)body["data"]!["search"]!["pageInfo"]!["endCursor"]);
        Assert.Equal(Tags(rest["meta"]!["cacheTags"]), Tags(body["extensions"]!["cacheTags"]));
    }

    [Fact]
    public async Task Search_takes_an_offset_and_counts_through_either_field()
    {
        await using var host = await SampleContent.StartAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        var gql = new GraphQLHarness(host);
        var rest = (await host.Query.GetJson("search?site=main&q=day&limit=2&offset=1&count=exact")).Expect(HttpStatusCode.OK).Json;
        var body = await gql.RunAsync("""
            {
              search(site: "main", q: "day", first: 2, offset: 1) { nodes { id } pageInfo { hasNextPage endCursor } totalCount totalKind }
              counted: search(site: "main", q: "day", first: 2, offset: 1) { totalCount }
              kinded: search(site: "main", q: "day", first: 2, offset: 1) { totalKind }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var connection = body["data"]!["search"]!;
        Assert.Equal(rest["items"]!.AsArray().Select(i => (string?)i!["id"]), connection["nodes"]!.AsArray().Select(n => (string?)n!["id"]));
        Assert.Equal((string?)rest["next"], (string?)connection["pageInfo"]!["endCursor"]);
        Assert.Equal((long)rest["total"]!, (long?)connection["totalCount"]);
        Assert.Equal("EXACT", (string?)connection["totalKind"]);
        // Either field alone asks for the count.
        Assert.Equal((long)rest["total"]!, (long?)body["data"]!["counted"]!["totalCount"]);
        Assert.Equal("EXACT", (string?)body["data"]!["kinded"]!["totalKind"]);

        // Past the end: no nodes, no next, and the real total.
        var past = await gql.RunAsync("""{ search(site: "main", q: "day", first: 2, offset: 1000) { nodes { id } pageInfo { hasNextPage endCursor } totalCount totalKind } }""");
        Assert.True(past["errors"] is null, past.ToJsonString());
        var empty = past["data"]!["search"]!;
        Assert.Empty(empty["nodes"]!.AsArray());
        Assert.False((bool)empty["pageInfo"]!["hasNextPage"]!);
        Assert.Null(empty["pageInfo"]!["endCursor"]);
        Assert.Equal((long)rest["total"]!, (long?)empty["totalCount"]);
        Assert.Equal("EXACT", (string?)empty["totalKind"]);

        foreach (var arguments in new[] { "offset: -1", "offset: 10001", "offset: 300000" })
        {
            var refused = await gql.RunAsync($$"""{ search(site: "main", q: "day", {{arguments}}) { nodes { id } } }""");
            Assert.Null(refused["data"]?["search"]);
            var error = refused["errors"]![0]!;
            Assert.Equal(("usage", "badInput"), ((string?)error["extensions"]!["code"], (string?)error["extensions"]!["reason"]));
            Assert.Contains("offset", (string?)error["message"], StringComparison.OrdinalIgnoreCase);
            if (arguments != "offset: -1")
            {
                Assert.Contains("cursor", (string?)error["extensions"]!["hint"], StringComparison.OrdinalIgnoreCase);
            }
        }
        var cursor = (string)(await gql.RunAsync("""{ search(site: "main", q: "day", first: 1) { pageInfo { endCursor } } }"""))["data"]!["search"]!["pageInfo"]!["endCursor"]!;
        var together = await gql.RunAsync($$"""{ search(site: "main", q: "day", offset: 0, after: "{{cursor}}") { nodes { id } } }""");
        Assert.Null(together["data"]?["search"]);
        Assert.Equal(("usage", "badInput"), ((string?)together["errors"]![0]!["extensions"]!["code"], (string?)together["errors"]![0]!["extensions"]!["reason"]));
    }

    [Fact]
    public async Task Search_hits_carry_REST_snippets_when_selected()
    {
        await using var host = await SampleContent.StartAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            query Find($q: String!) {
              search(q: $q, first: 5) { hits { node { id ... on Article { heading } } snippet { text matches { start end } } } }
            }
            """, new JsonObject { ["q"] = "layering" });
        Assert.True(body["errors"] is null, body.ToJsonString());
        var rest = (await host.Query.GetJson("search?site=main&q=layering&limit=5&select=...article{heading}&snippet=true")).Expect(HttpStatusCode.OK).Json;
        var hits = body["data"]!["search"]!["hits"]!.AsArray();
        Assert.NotEmpty(hits);
        var items = rest["items"]!.AsArray();
        Assert.Equal(items.Select(i => (string?)i!["id"]), hits.Select(h => (string?)h!["node"]!["id"]));
        Assert.Equal(items.Select(i => i!["meta"]!["snippet"]!.ToJsonString()), hits.Select(h => h!["snippet"]!.ToJsonString()));
        Assert.All(hits, h => Assert.NotEmpty(h!["snippet"]!["matches"]!.AsArray()));

        // Without a snippet selected, nothing is excerpted (and nodes and hits read the same page).
        var plain = await gql.RunAsync("{ search(q: \"layering\", first: 5) { nodes { id } hits { node { id } } } }");
        Assert.True(plain["errors"] is null, plain.ToJsonString());
        Assert.Equal(plain["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]), plain["data"]!["search"]!["hits"]!.AsArray().Select(h => (string?)h!["node"]!["id"]));
    }

    [Fact]
    public async Task An_entry_and_a_singleton_return_what_REST_returns()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var article = SampleContent.Id("autumn-layering");
        var body = await gql.RunAsync($$"""
            {
              __typename
              entry(id: "{{article}}") { id locale ... on Article { heading tags { sys { title } } author { name } } }
              siteSettings { newsPage { id } }
              menu(key: "main") { items { label link { url } } }
            }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        Assert.Equal("Query", (string?)body["data"]!["__typename"]);
        var rest = (await host.Query.GetJson($"entries/{article}?site=main&select=heading,tags,author{{name}}")).Expect(HttpStatusCode.OK).Json;
        var entry = body["data"]!["entry"]!;
        Assert.Equal((string?)rest["locale"], (string?)entry["locale"]);
        Assert.Equal((string?)rest["fields"]!["heading"], (string?)entry["heading"]);
        Assert.Equal((string?)rest["fields"]!["author"]!["fields"]!["name"], (string?)entry["author"]!["name"]);
        Assert.Equal(rest["fields"]!["tags"]!.AsArray().Select(t => (string?)t!["sys"]!["title"]), entry["tags"]!.AsArray().Select(t => (string?)t!["sys"]!["title"]));
        var settings = (await host.Query.GetJson("sites/main/singletons/siteSettings?select=newsPage")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)settings["fields"]!["newsPage"]!["id"], (string?)body["data"]!["siteSettings"]!["newsPage"]!["id"]);
        var menu = (await host.Query.GetJson("sites/main/singletons/menu?key=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)menu["fields"]!["items"]![0]!["fields"]!["link"]!["url"], (string?)body["data"]!["menu"]!["items"]![0]!["link"]!["url"]);
        Assert.Equal(Tags(new JsonArray([.. rest["meta"]!["cacheTags"]!.AsArray().Concat(settings["meta"]!["cacheTags"]!.AsArray()).Concat(menu["meta"]!["cacheTags"]!.AsArray())
                .Select(t => (JsonNode)(string)t!).DistinctBy(t => (string)t!)])),
            Tags(body["extensions"]!["cacheTags"]));
    }

    [Fact]
    public async Task A_singleton_of_a_type_the_site_doesnt_allow_is_refused_as_its_listing_is()
    {
        await using var host = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().AddSite<Example.Model.DocsSite>());
        // siteSettings is [AllowedIn<MainSite>]: the docs site can never have one, which isn't the same as none published yet.
        var listing = (await host.Query.GetJson("entries?site=docs&type=siteSettings")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        var singleton = (await host.Query.GetJson("sites/docs/singletons/siteSettings")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        Assert.Equal((string?)listing["detail"], (string?)singleton["detail"]);
        Assert.Equal("unknownType", (string?)singleton["errors"]![0]!["code"]);
        var gql = new GraphQLHarness(host);
        var refused = await gql.RunAsync("""{ siteSettings(site: "docs") { newsPage { id } } }""");
        Assert.Equal(("usage", "unknownType"), ((string?)refused["errors"]![0]!["extensions"]!["code"], (string?)refused["errors"]![0]!["extensions"]!["reason"]));
        // In main, where none is published yet, it is missing.
        (await host.Query.GetJson("sites/main/singletons/siteSettings")).Problem(HttpStatusCode.NotFound, "not_found", "singleton");
    }

    [Fact]
    public async Task The_committed_aronia_graphql_is_the_schema_the_host_serves()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var committed = await File.ReadAllTextAsync(Path.Combine(Repository.Root, "samples", "Example.Model", "aronia.graphql"), TestContext.Current.CancellationToken);
        Assert.Equal(committed, gql.Executor.Schema.Sdl);
        // GET /graphql/schema serves it.
        var served = await host.Query.GetStringAsync("graphql/schema", TestContext.Current.CancellationToken);
        Assert.Equal(committed, served);
    }
}

internal static class Repository
{
    public static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Aronia.slnx")))
            {
                directory = directory.Parent;
            }
            return directory?.FullName ?? throw new InvalidOperationException("The repository root wasn't found.");
        }
    }
}
