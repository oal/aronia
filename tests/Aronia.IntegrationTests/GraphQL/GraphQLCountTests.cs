using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.GraphQL;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// Counts by the values of a field in GraphQL (docs/spec/06-api.md#counts): <c>articleCounts(by: tags)</c> is REST's
/// <c>GET /entries/counts</c> in the other syntax, with the same values, order, cache tags and refusals.
/// </summary>
public sealed class GraphQLCountTests
{
    private const string Select = "items { count value { __typename ... on CountedEntry { id type title url } ... on CountedString { string } ... on CountedNumber { number } ... on CountedBoolean { boolean } } } more";

    private static async Task<JsonObject> QueryAsync(AroniaTestHost host, string document, JsonObject? variables = null, Action<HttpRequestMessage>? configure = null) =>
        (await host.Query.PostJson("graphql", new JsonObject { ["query"] = document, ["variables"] = variables ?? [] }, configure)).Expect(HttpStatusCode.OK).Json;

    private static List<string> Tags(JsonNode? tags) => [.. tags!.AsArray().Select(t => (string)t!).Order(StringComparer.Ordinal)];

    /// <summary>REST's items as GraphQL writes them.</summary>
    private static JsonArray AsGraphQL(JsonNode rest) => [.. rest["items"]!.AsArray().Select(i => (JsonNode)new JsonObject
    {
        ["count"] = i!["count"]!.DeepClone(),
        ["value"] = i["value"] switch
        {
            JsonObject stub => new JsonObject
            {
                ["__typename"] = "CountedEntry", ["id"] = stub["id"]!.DeepClone(), ["type"] = stub["type"]!.DeepClone(), ["title"] = stub["sys"]!["title"]?.DeepClone(), ["url"] = stub["sys"]!["url"]?.DeepClone(),
            },
            JsonValue v when v.TryGetValue<string>(out var text) => new JsonObject { ["__typename"] = "CountedString", ["string"] = text },
            JsonValue v when v.TryGetValue<bool>(out var flag) => new JsonObject { ["__typename"] = "CountedBoolean", ["boolean"] = flag },
            { } number => new JsonObject { ["__typename"] = "CountedNumber", ["number"] = number.DeepClone() },
            null => null,
        },
    })];

    private static async Task<JsonObject> SameAsync(AroniaTestHost host, string field, string arguments, string rest, Action<HttpRequestMessage>? configure = null)
    {
        var expected = (await host.Query.GetJson("entries/counts?" + rest, configure)).Expect(HttpStatusCode.OK).Json;
        var body = await QueryAsync(host, $"{{ r: {field}({arguments}) {{ {Select} }} }}", configure: configure);
        Assert.True(body["errors"] is null, body.ToJsonString());
        var root = body["data"]!["r"]!.AsObject();
        Assert.True(JsonNode.DeepEquals(AsGraphQL(expected), root["items"]), $"REST    {expected.ToJsonString()}\nGraphQL {root.ToJsonString()}");
        Assert.Equal((bool)expected["more"]!, (bool)root["more"]!);
        Assert.Equal(Tags(expected["meta"]!["cacheTags"]), Tags(body["extensions"]!["cacheTags"]));
        return root;
    }

    [Fact]
    public async Task Tags_are_counted_on_the_sample_site_with_the_listings_arguments()
    {
        await using var host = await SampleContent.StartAsync();
        var all = await SameAsync(host, "articleCounts", "site: \"main\", by: tags", "site=main&type=article&by=tags");
        Assert.Equal([2, 2], all["items"]!.AsArray().Select(i => (int)i!["count"]!));
        var first = await SameAsync(host, "articleCounts", "by: tags, first: 1", "type=article&by=tags&limit=1");
        Assert.True((bool)first["more"]!);
        await SameAsync(host, "articleCounts", "by: tags, where: { publishedOn: { gte: \"2027-01-01\" } }", "type=article&by=tags&where[publishedOn][gte]=2027-01-01");

        // by and where as variables, two counts under aliases, and a named fragment on the union beside an inline one.
        var body = await QueryAsync(host, """
            query Cloud($by: ArticleCountBy!, $where: ArticleWhere) {
              cloud: articleCounts(by: $by, where: $where) { items { n: count value { ...Tag } } }
              total: articleCounts(by: tags) { __typename items { __typename value { ... on CountedValue { __typename } } } }
            }
            fragment Tag on CountedValue { ... on CountedEntry { name: title } ... on CountedString { string } }
            """, new JsonObject { ["by"] = "tags", ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["lt"] = "2027-01-01" } } });
        Assert.Equal("""{"cloud":{"items":[{"n":1,"value":{"name":"Camping"}}]},"total":{"__typename":"ValueCounts","items":[{"__typename":"ValueCount","value":{"__typename":"CountedEntry"}},{"__typename":"ValueCount","value":{"__typename":"CountedEntry"}}]}}""",
            body["data"]!.ToJsonString());

        // What the engine can't count by isn't in the schema, and neither are a target's own fields.
        foreach (var document in new[]
        {
            "{ articleCounts(by: publishedOn) { more } }", "{ articleCounts { more } }", "{ authorCounts(by: name) { more } }",
            "{ articleCounts(by: tags) { items { value { ... on CountedEntry { label } } } } }", "{ articleCounts(by: tags) { items { value { ... on Tag { label } } } } }",
        })
        {
            var refused = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = document })).Json;
            Assert.Null(refused["data"]);
            Assert.Equal("badDocument", (string?)refused["errors"]![0]!["extensions"]!["reason"]);
        }
    }

    [Fact]
    public async Task Every_kind_of_value_is_a_member_of_the_union_as_REST_has_it()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", parent: home,
            extra: new() { ["status"] = "inReview", ["featured"] = true, ["keywords"] = new JsonArray("sea", "ridge"), ["scores"] = new JsonArray(3, 7) }));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: home, extra: new() { ["keywords"] = new JsonArray("sea"), ["scores"] = new JsonArray(7) }));

        async Task<string?> FirstAsync(string by) =>
            (await SameAsync(host, "landingPageCounts", $"site: \"main\", by: {by}", $"site=main&type=landingPage&by={by}"))["items"]![0]!.ToJsonString();
        // An enum's member is its key, as a listing's field has it.
        Assert.Equal("""{"count":2,"value":{"__typename":"CountedString","string":"draft"}}""", await FirstAsync("status"));
        Assert.Equal("""{"count":2,"value":{"__typename":"CountedBoolean","boolean":false}}""", await FirstAsync("featured"));
        Assert.Equal("""{"count":2,"value":{"__typename":"CountedString","string":"sea"}}""", await FirstAsync("keywords"));
        Assert.Equal("""{"count":2,"value":{"__typename":"CountedNumber","number":7}}""", await FirstAsync("scores"));
    }

    [Fact]
    public async Task Hidden_fields_are_refused_restricted_targets_left_out_and_a_preview_counts_its_layers()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        static JsonObject Tag(string label) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } };
        var open = await Entries.CreateAndPublishAsync(host, Tag("Open"));
        var closed = await Entries.CreateAndPublishAsync(host, Tag("Closed"));
        var one = await Entries.CreateAndPublishAsync(host, Entries.Article("one", "One", author, parent: root, extra: new() { ["tags"] = new JsonArray(open, closed), ["memberPick"] = true }));
        (await host.Authoring.PostJson($"entries/{closed}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{closed}/publish")).Expect(HttpStatusCode.OK);
        var members = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray("members") }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;

        const string Tags = "site: \"docs\", locale: \"en\", by: tags", RestTags = "site=docs&locale=en&type=article&by=tags";
        var anonymous = await SameAsync(host, "articleCounts", Tags + ", first: 1", RestTags + "&limit=1");
        Assert.Equal("Open", (string?)Assert.Single(anonymous["items"]!.AsArray())!["value"]!["title"]);
        Assert.False((bool)anonymous["more"]!);
        Assert.Equal(2, (await SameAsync(host, "articleCounts", Tags, RestTags, PreviewTests.With(members)))["items"]!.AsArray().Count);

        // A members' field, counted by or filtered on, beside a count that is answered.
        foreach (var arguments in new[] { "by: memberPick", "by: author, where: { memberNote: { exists: true } }", "by: author, where: { memberPick: { eq: true } }" })
        {
            var refused = await QueryAsync(host, $"{{ ok: articleCounts({Tags}) {{ more }} no: articleCounts(site: \"docs\", {arguments}) {{ {Select} }} }}");
            Assert.Null(refused["data"]!["no"]);
            Assert.NotNull(refused["data"]!["ok"]);
            Assert.Equal(("usage", "fieldHidden"), ((string?)refused["errors"]![0]!["extensions"]!["code"], (string?)refused["errors"]![0]!["extensions"]!["reason"]));
        }
        var picked = await SameAsync(host, "articleCounts", "site: \"docs\", locale: \"en\", by: memberPick", "site=docs&locale=en&type=article&by=memberPick", PreviewTests.With(members));
        Assert.Equal("""[{"count":1,"value":{"__typename":"CountedBoolean","boolean":true}}]""", picked["items"]!.ToJsonString());

        // A preview stack counts its layers, and is never cached.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Tags" })).Expect(HttpStatusCode.Created).Json["id"]!;
        var added = Tag("Added");
        added["changeset"] = changeset;
        var created = await Entries.CreateAsync(host, added);
        (await host.Authoring.PatchJson($"entries/{one}", new JsonObject { ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["tags"] = new JsonArray(created) } })).Expect(HttpStatusCode.OK);
        var preview = PreviewTests.With(await PreviewTests.PreviewTokenAsync(host, "docs", shared: true, changeset));
        var stacked = await SameAsync(host, "articleCounts", Tags, RestTags, preview);
        Assert.Equal("Added", (string?)Assert.Single(stacked["items"]!.AsArray())!["value"]!["title"]);
        var response = await host.Query.PostJson("graphql", new JsonObject { ["query"] = $"{{ articleCounts({Tags}) {{ more }} }}" }, preview);
        Assert.True(response.Response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task A_trusted_document_counts_by_id()
    {
        await using var host = await SampleContent.StartAsync();
        const string document = "query Cloud($first: Int) { articleCounts(by: tags, first: $first) { items { count value { ... on CountedEntry { title } } } more } }";
        (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(document) })).Expect(HttpStatusCode.OK);
        var answer = (await host.Query.GetJson($"graphql?id={GraphQLDocumentIds.Of(document)}&variables={Uri.EscapeDataString("{\"first\":1}")}")).Expect(HttpStatusCode.OK);
        Assert.True((bool)answer.Json["data"]!["articleCounts"]!["more"]!);
        Assert.Single(answer.Json["data"]!["articleCounts"]!["items"]!.AsArray());
        Assert.Contains("l:main:tag:en", Tags(answer.Json["extensions"]!["cacheTags"]));
        Assert.True(answer.Response.Headers.CacheControl!.Public);

        // Registering checks it against the schema, so a field that can't be counted by is refused there.
        var refused = await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray("query Q { articleCounts(by: heading) { more } }") });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Response.StatusCode);
    }
}
