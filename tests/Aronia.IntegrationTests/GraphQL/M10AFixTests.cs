using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.GraphQL;
using Aronia.Operations.GraphQL;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// The M9-B2 verification's fixes (M10-A): a GraphQL POST whose fields aren't JSON strings is <c>badInput</c>, never a 500;
/// a <c>documentId</c> and a different <c>persistedQuery.sha256Hash</c> together are <c>badInput</c>; a listing's cursor
/// doesn't depend on the order of <c>where</c>'s keys; concurrent registrations of the same documents report them created
/// once, with one event; the trusted-document caches are bounded by size as well as count.
/// </summary>
public sealed class M10AFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Authors = "query Authors { authors { nodes { name } } }";

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostRawAsync(AroniaTestHost host, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var response = await host.Query.SendAsync(request, Ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static string? Reason(JsonObject body) => (string?)body["errors"]?[0]?["extensions"]?["reason"];

    [Fact]
    public async Task A_POST_whose_fields_arent_strings_is_badInput_whatever_their_shape()
    {
        await using var host = await SampleContent.StartAsync();
        var id = GraphQLDocumentIds.Of(Authors);
        (await host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(Authors) })).Expect(HttpStatusCode.OK);

        // Every field that must be a string, with every other JSON kind in it.
        string[] fields = ["query", "operationName", "documentId", "id"];
        string[] wrong = ["1", "1.5", "true", "false", "[]", "[\"x\"]", "{}", "{\"a\":\"b\"}"];
        foreach (var field in fields)
        {
            foreach (var value in wrong)
            {
                var (status, body) = await PostRawAsync(host, $"{{\"{field}\":{value}}}");
                Assert.True(status == HttpStatusCode.BadRequest && Reason(body) == "badInput", $"{field}={value}: {(int)status} {body.ToJsonString()}");
            }
        }
        // extensions.persistedQuery and its sha256Hash, likewise; on GET too.
        string[] persisted = ["1", "\"x\"", "true", "[]", "{\"sha256Hash\":1}", "{\"sha256Hash\":[]}", "{\"sha256Hash\":{}}", "{\"sha256Hash\":true}"];
        foreach (var value in persisted)
        {
            var (status, body) = await PostRawAsync(host, $"{{\"extensions\":{{\"persistedQuery\":{value}}}}}");
            Assert.True(status == HttpStatusCode.BadRequest && Reason(body) == "badInput", $"persistedQuery={value}: {(int)status} {body.ToJsonString()}");
            var get = await host.Query.GetAsync("graphql?extensions=" + Uri.EscapeDataString($"{{\"persistedQuery\":{value}}}"), Ct);
            Assert.True(get.StatusCode == HttpStatusCode.BadRequest, $"GET persistedQuery={value}: {(int)get.StatusCode}");
        }
        // A small fuzz: random bodies of nested JSON never answer 500.
        var random = new Random(4711);
        string[] atoms = ["null", "0", "-1", "1e400", "\"\"", "\"query Authors { authors { nodes { name } } }\"", $"\"{id}\"", "true", "[]", "{}"];
        string[] keys = ["query", "operationName", "documentId", "id", "variables", "extensions", "persistedQuery", "sha256Hash", "x"];
        string Value(int depth) => depth > 2 || random.Next(3) == 0
            ? atoms[random.Next(atoms.Length)]
            : random.Next(2) == 0
                ? "{" + string.Join(",", Enumerable.Range(0, random.Next(4)).Select(_ => $"\"{keys[random.Next(keys.Length)]}\":{Value(depth + 1)}").DistinctBy(p => p[..p.IndexOf(':')])) + "}"
                : "[" + string.Join(",", Enumerable.Range(0, random.Next(3)).Select(_ => Value(depth + 1))) + "]";
        for (var i = 0; i < 300; i++)
        {
            var body = "{" + string.Join(",", Enumerable.Range(0, random.Next(1, 4)).Select(_ => $"\"{keys[random.Next(6)]}\":{Value(1)}").DistinctBy(p => p[..p.IndexOf(':')])) + "}";
            var (status, answer) = await PostRawAsync(host, body);
            Assert.True((int)status < 500, $"{body}: {(int)status} {answer.ToJsonString()}");
        }

        // documentId with a different persistedQuery hash is badInput; with the same one it runs.
        var (conflict, conflictBody) = await PostRawAsync(host, new JsonObject
        {
            ["documentId"] = "sha256:" + id,
            ["extensions"] = new JsonObject { ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = new string('b', 64) } },
        }.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, conflict);
        Assert.Equal("badInput", Reason(conflictBody));
        var (same, sameBody) = await PostRawAsync(host, new JsonObject
        {
            ["documentId"] = "sha256:" + id,
            ["extensions"] = new JsonObject { ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = id.ToUpperInvariant() } },
        }.ToJsonString());
        Assert.True(same == HttpStatusCode.OK, sameBody.ToJsonString());
        Assert.Equal("Ingrid Haugland", (string?)sameBody["data"]!["authors"]!["nodes"]![0]!["name"]);
    }

    [Fact]
    public async Task A_listings_cursor_doesnt_depend_on_the_order_of_wheres_keys()
    {
        await using var host = await SampleContent.StartAsync();
        const string where = """{"publishedOn":{"gte":"2026-01-01","lte":"2028-01-01"},"or":[{"publishedOn":{"gte":"2026-01-01","lt":"2030-01-01"}}]}""";
        const string reordered = """{"or":[{"publishedOn":{"lt":"2030-01-01","gte":"2026-01-01"}}],"publishedOn":{"lte":"2028-01-01","gte":"2026-01-01"}}""";
        async Task<JsonObject> PageAsync(string w, string? cursor)
        {
            var query = new JsonObject { ["site"] = "main", ["type"] = "article", ["sort"] = new JsonArray("-publishedOn"), ["limit"] = 1, ["where"] = JsonNode.Parse(w) };
            if (cursor is not null)
            {
                query["cursor"] = cursor;
            }
            return (await host.Query.PostJson("batch", new JsonObject { ["q"] = new JsonObject { ["entries"] = query } })).Expect(HttpStatusCode.OK).Json["q"]!.AsObject();
        }
        var first = await PageAsync(where, null);
        var next = (string)first["next"]!;
        // The same filter with its keys in another order (as another client, or GraphQL's variables, would write it).
        var second = await PageAsync(reordered, next);
        Assert.True(second["code"] is null, second.ToJsonString());
        var again = await PageAsync(where, next);
        Assert.True(JsonNode.DeepEquals(second["items"], again["items"]));
        Assert.NotEqual((string?)first["items"]![0]!["id"], (string?)second["items"]![0]!["id"]);

        // GraphQL's variables, in either order, page on from REST's cursor too.
        var document = "query P($w: ArticleWhere, $after: String) { articles(site: \"main\", first: 1, sort: [publishedOn_DESC], where: $w, after: $after) { nodes { id } } }";
        foreach (var w in new[] { where, reordered })
        {
            var (status, body) = await PostRawAsync(host, new JsonObject
            {
                ["query"] = document, ["variables"] = new JsonObject { ["w"] = JsonNode.Parse(w), ["after"] = next },
            }.ToJsonString());
            Assert.True(status == HttpStatusCode.OK && body["errors"] is null, body.ToJsonString());
            Assert.Equal((string?)again["items"]![0]!["id"], (string?)body["data"]!["articles"]!["nodes"]![0]!["id"]);
        }
        // A different filter still can't use it.
        Assert.Equal("badCursor", (string?)(await PageAsync("""{"publishedOn":{"gte":"2026-01-02"}}""", next))["reason"]);
    }

    [Fact]
    public async Task Concurrent_registrations_report_a_document_created_once_with_one_event()
    {
        await using var host = await SampleContent.StartAsync();
        for (var round = 0; round < 5; round++)
        {
            var text = $"query Round{round} {{ authors {{ nodes {{ name }} }} }}";
            var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => host.Authoring.PostJson("graphql/documents", new JsonObject { ["documents"] = new JsonArray(text) })));
            var bodies = replies.Select(r => r.Expect(HttpStatusCode.OK).Json).ToList();
            Assert.Equal(1, bodies.Sum(b => (int)b["created"]!));
            Assert.Equal(1, bodies.Count(b => (bool)b["items"]![0]!["created"]!));
            Assert.Equal(5, bodies.Sum(b => (int)b["unchanged"]!));
        }
        Assert.Equal(5, await Database.CountEventsAsync(host, "graphql.documentsRegistered"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'aronia' AND table_name = 'graphql_documents' AND column_name = 'problem'"));
    }

    [Fact]
    public void The_trusted_document_caches_start_over_by_size_as_well_as_count()
    {
        var cache = new BoundedCache<string, string>(maxCount: 100, maxWeight: 1_000);
        for (var i = 0; i < 9; i++)
        {
            cache.Add($"k{i}", "v", 100);
        }
        Assert.Equal(9, cache.Count);
        Assert.Equal(900, cache.Weight);
        // One more that would go past the weight: the cache starts over with it alone.
        cache.Add("big", "v", 200);
        Assert.Equal(1, cache.Count);
        Assert.Equal(200, cache.Weight);
        Assert.True(cache.TryGetValue("big", out _));
        // An entry heavier than the whole cache is never kept; one already there isn't counted twice.
        cache.Add("huge", "v", 5_000);
        Assert.False(cache.TryGetValue("huge", out _));
        cache.Add("big", "v", 200);
        Assert.Equal(200, cache.Weight);
        // And by count.
        var counted = new BoundedCache<int, int>(maxCount: 3, maxWeight: long.MaxValue);
        for (var i = 0; i < 4; i++)
        {
            counted.Add(i, i, 1);
        }
        Assert.Equal(1, counted.Count);
    }
}
