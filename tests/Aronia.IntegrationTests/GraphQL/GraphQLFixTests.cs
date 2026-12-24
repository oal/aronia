using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// The M9-B1 verification's fixes (M9-B2): literals and variables out of range are refused, not a 500; a response with a
/// root field's error isn't cached (REST answers its problem with no-store); an Authorization header that isn't an Aronia
/// token is a 401 in development too; the parser's limits are <c>tooComplex</c>; an ID takes an integer literal;
/// <c>DateTime</c> variables are ISO 8601 with an offset; and introspection answers through a fragment spread.
/// </summary>
public sealed class GraphQLFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> PostAsync(AroniaTestHost host, string query, JsonObject? variables = null,
        Action<HttpRequestMessage>? configure = null)
    {
        var body = new JsonObject { ["query"] = query };
        if (variables is not null)
        {
            body["variables"] = variables;
        }
        return await PostRawAsync(host, body.ToJsonString(), configure);
    }

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> PostRawAsync(AroniaTestHost host, string json, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        return (response, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static async Task<(HttpResponseMessage Response, JsonObject Body)> GetAsync(AroniaTestHost host, string query, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "graphql?query=" + Uri.EscapeDataString(query));
        configure?.Invoke(request);
        var response = await host.Query.SendAsync(request, Ct);
        return (response, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
    }

    private static string? Reason(JsonObject body) => (string?)body["errors"]?[0]?["extensions"]?["reason"];

    [Fact]
    public async Task Numbers_out_of_range_are_refused_not_a_500()
    {
        await using var host = await SampleContent.StartAsync();
        string[] documents =
        [
            "{ articles(first: 99999999999999999999999999) { nodes { heading } } }",
            "{ articles(first: -99999999999999999999999999) { nodes { heading } } }",
            "{ articles(first: 99999999999) { nodes { heading } } }",
            "query Q($n: Int = 99999999999999999999999) { articles(first: $n) { nodes { heading } } }",
            "{ entries(where: { publishedAt: { gte: 1e999 } }) { nodes { id } } }",
            "{ entry(id: 99999999999999999999999999) { id } }",
            "{ tree(depth: 1e3) { nodes { entry { id } } } }",
            "{ tree(first: 1e3) { nodes { entry { id } } } }",
            "{ __type(name: \"Article\") { fields(includeDeprecated: 99999999999999999999) { name } } }",
        ];
        foreach (var document in documents)
        {
            var (response, body) = await PostAsync(host, document);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"{document}: {(int)response.StatusCode} {body.ToJsonString()}");
            Assert.NotNull(body["errors"]);
            Assert.True(Reason(body) is "badDocument" or "badInput" or "badVariables" or "tooComplex", $"{document}: {body.ToJsonString()}");
        }

        // Variables: huge integers, exponents, non-finite floats, deep nesting and the wrong types, all typed refusals.
        string[] values = ["99999999999999999999999999", "1e999", "-1e999", "1.5", "\"12\"", "true", "[1,2]", "{\"a\":1}", "1e2", "-0", "123456789012345678901234567890.5"];
        foreach (var value in values)
        {
            var (response, body) = await PostRawAsync(host, "{\"query\":\"query Q($n: Int) { articles(first: $n) { nodes { heading } } }\",\"variables\":{\"n\":" + value + "}}");
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"{value}: {(int)response.StatusCode} {body.ToJsonString()}");
            if (body["errors"] is not null)
            {
                Assert.True(Reason(body) is "badVariables" or "badInput", $"{value}: {body.ToJsonString()}");
            }
        }
        var (deep, deepBody) = await PostRawAsync(host, "{\"query\":\"{ __typename }\",\"variables\":{\"x\":" + new string('[', 200) + new string(']', 200) + "}}");
        Assert.Equal(HttpStatusCode.BadRequest, deep.StatusCode);
        Assert.NotNull(deepBody["errors"]);
        var (instant, instantBody) = await PostAsync(host, "query Q($t: DateTime) { entries(where: { publishedAt: { gte: $t } }) { nodes { id } } }", new JsonObject { ["t"] = "2027-01-01" });
        Assert.Equal(HttpStatusCode.BadRequest, instant.StatusCode);
        Assert.Equal("badVariables", Reason(instantBody));
        Assert.Contains("offset", (string?)instantBody["errors"]![0]!["message"], StringComparison.Ordinal);
        foreach (var good in new[] { "2027-01-01T00:00:00Z", "2027-01-01T00:00:00.123+02:00", "2027-01-01T12:30Z" })
        {
            var (ok, okBody) = await PostAsync(host, "query Q($t: DateTime) { entries(where: { publishedAt: { gte: $t } }) { nodes { id } } }", new JsonObject { ["t"] = good });
            Assert.True(ok.StatusCode == HttpStatusCode.OK && okBody["errors"] is null, $"{good}: {okBody.ToJsonString()}");
        }
        foreach (var bad in new[] { "2027-01-01T00:00:00", "Tuesday", "2027-13-01T00:00:00Z", "2027-01-01 00:00:00Z" })
        {
            var (refused, refusedBody) = await PostAsync(host, "query Q($t: DateTime) { entries(where: { publishedAt: { gte: $t } }) { nodes { id } } }", new JsonObject { ["t"] = bad });
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest && Reason(refusedBody) == "badVariables", $"{bad}: {refusedBody.ToJsonString()}");
        }
    }

    [Fact]
    public async Task A_response_with_a_root_field_error_is_not_cached()
    {
        await using var host = await SampleContent.StartAsync();
        // A missing entry: REST answers 404 with no-store, so the field error isn't cached either (it is served once it appears).
        var (missing, missingBody) = await GetAsync(host, $"{{ entry(id: \"{Guid.NewGuid()}\") {{ id }} articles(first: 1) {{ nodes {{ heading }} }} }}");
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        Assert.Equal("not_found", (string?)missingBody["errors"]![0]!["extensions"]!["code"]);
        Assert.True(missing.Headers.CacheControl!.NoStore, missing.Headers.CacheControl.ToString());
        Assert.False(missing.Headers.CacheControl.Public);
        // A page size REST refuses: the same.
        var (zero, zeroBody) = await GetAsync(host, "{ articles(first: 0) { nodes { heading } } }");
        Assert.NotNull(zeroBody["errors"]);
        Assert.True(zero.Headers.CacheControl!.NoStore, zero.Headers.CacheControl.ToString());
        // Without errors, still public.
        var (fine, _) = await GetAsync(host, "{ articles(first: 1) { nodes { heading } } }");
        Assert.True(fine.Headers.CacheControl!.Public);
    }

    [Fact]
    public async Task An_authorization_header_that_isnt_an_Aronia_token_is_a_401_in_development_too()
    {
        await using var host = await SampleContent.StartAsync();
        foreach (var header in new[] { new AuthenticationHeaderValue("Basic", "dXNlcjpwYXNz"), new AuthenticationHeaderValue("Bearer", "eyJhbGciOiJIUzI1NiJ9.e30.x"), new AuthenticationHeaderValue("Token", "abc") })
        {
            var (response, body) = await GetAsync(host, "{ articles(first: 1) { nodes { heading } } }", r => r.Headers.Authorization = header);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("invalidToken", Reason(body));
            Assert.Null(body["data"]);
        }
        // REST says the same.
        using var rest = new HttpRequestMessage(HttpMethod.Get, "entries?site=main&type=article");
        rest.Headers.Authorization = new AuthenticationHeaderValue("Basic", "dXNlcjpwYXNz");
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Query.SendAsync(rest, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_parsers_limits_are_tooComplex_and_syntax_errors_badDocument()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var tokens = await gql.RunAsync("{ articles { nodes { " + string.Concat(Enumerable.Repeat("heading ", 1_900)) + "} } }");
        Assert.Equal("tooComplex", Reason(tokens));
        var directives = await gql.RunAsync("{ articles { nodes { heading " + string.Concat(Enumerable.Repeat("@include(if: true) ", 8)) + "} } }");
        Assert.Equal("tooComplex", Reason(directives));
        var recursion = await gql.RunAsync(string.Concat(Enumerable.Repeat("{ a ", 300)) + string.Concat(Enumerable.Repeat("} ", 300)));
        Assert.Equal("tooComplex", Reason(recursion));
        // A syntax error that mentions a maximum in its text isn't a limit.
        var syntax = await gql.RunAsync("{ articles(first: ) { nodes { heading } } } # maximum exceeded");
        Assert.Equal("badDocument", Reason(syntax));
    }

    [Fact]
    public async Task An_ID_takes_an_integer_literal_and_introspection_answers_through_a_fragment()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var id = await gql.RunAsync("{ entry(id: 123) { id } }");
        Assert.Equal("badInput", Reason(id));
        Assert.Contains("isn't an entry id", (string?)id["errors"]![0]!["message"], StringComparison.Ordinal);

        var introspection = await gql.RunAsync("{ ...Schema } fragment Schema on Query { __schema { queryType { name } } }");
        Assert.True(introspection["errors"] is null, introspection.ToJsonString());
        Assert.Equal("Query", (string?)introspection["data"]!["__schema"]!["queryType"]!["name"]);
        var mixed = await gql.RunAsync("{ ...Schema articles { nodes { heading } } } fragment Schema on Query { __type(name: \"Article\") { name } }");
        Assert.Equal("badDocument", Reason(mixed));
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task Where_terms_and_request_bodies_are_capped_for_REST_batch_and_GraphQL_alike()
    {
        await using var host = await SampleContent.StartAsync();
        // GraphQL: 1 200 and-terms in the variables (well inside the body cap) are refused before anything is planned.
        var terms = new JsonArray([.. Enumerable.Range(0, 1_200).Select(_ => (JsonNode)new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2020-01-01" } })]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (graphql, graphqlBody) = await PostAsync(host, "query Q($w: ArticleWhere) { articles(where: $w) { nodes { heading } } }", new JsonObject { ["w"] = new JsonObject { ["and"] = terms } });
        watch.Stop();
        Assert.Equal(HttpStatusCode.OK, graphql.StatusCode);
        Assert.Equal("tooComplex", Reason(graphqlBody));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"{watch.Elapsed.TotalMilliseconds:0} ms");
        // A smaller where runs.
        var (small, smallBody) = await PostAsync(host, "query Q($w: ArticleWhere) { articles(where: $w) { nodes { heading } } }",
            new JsonObject { ["w"] = new JsonObject { ["and"] = new JsonArray([.. terms.Take(50).Select(t => t!.DeepClone())]) } });
        Assert.True(smallBody["errors"] is null, smallBody.ToJsonString());

        // REST: a list of 1 500 values in one condition.
        var ids = string.Join(",", Enumerable.Range(0, 1_500).Select(_ => Guid.NewGuid().ToString("N")[..8]));
        using var rest = new HttpRequestMessage(HttpMethod.Post, "batch")
        {
            Content = new StringContent(new JsonObject { ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article",
                ["where"] = new JsonObject { ["slug"] = new JsonObject { ["in"] = ids } } } } }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var batch = await host.Query.SendAsync(rest, Ct);
        var batchBody = JsonNode.Parse(await batch.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("tooComplex", (string?)batchBody["list"]!["reason"]);

        // A body over the cap (64 KiB) is refused before it is parsed, for a batch and for GraphQL.
        var huge = "{\"query\":\"{ __typename }\",\"variables\":{\"x\":\"" + new string('a', 70_000) + "\"}}";
        var (big, bigBody) = await PostRawAsync(host, huge);
        Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);
        Assert.Equal("tooComplex", Reason(bigBody));
        using var bigBatch = new HttpRequestMessage(HttpMethod.Post, "batch") { Content = new StringContent("{\"a\":\"" + new string('a', 70_000) + "\"}", Encoding.UTF8, "application/json") };
        var bigBatchResponse = await host.Query.SendAsync(bigBatch, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bigBatchResponse.StatusCode);
        Assert.Equal("tooComplex", (string?)JsonNode.Parse(await bigBatchResponse.Content.ReadAsStringAsync(Ct))!["reason"]);
    }
}
