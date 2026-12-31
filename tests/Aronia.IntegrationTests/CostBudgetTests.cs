using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Query;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The cost budget (docs/spec/06-api.md#the-cost-budget): one estimate and one limit for REST, a batch and GraphQL.</summary>
public sealed class CostBudgetTests
{
    private const string Expanding = "heading,author{name},tags{label}";

    private static void Refused(Reply answer, string cost)
    {
        var problem = answer.Expect(HttpStatusCode.BadRequest).Json;
        Assert.Equal(("usage", "tooComplex"), ((string?)problem["code"], (string?)problem["reason"]));
        Assert.Contains($"would cost {cost},", (string?)problem["detail"], StringComparison.Ordinal);
    }

    /// <summary>A sub-query of the largest page costs 500 for its entries, 500 for each one's author and 5 000 for the lists of tags.</summary>
    private static JsonObject Listing(int limit = 500, bool count = false) => new()
    {
        ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["limit"] = limit, ["select"] = Expanding, ["count"] = count },
    };

    [Fact]
    public async Task A_batchs_sub_queries_share_one_budget_and_none_runs_over_it()
    {
        await using var host = await SampleContent.StartAsync();
        var fits = (await host.Query.PostJson("batch", new JsonObject { ["a"] = Listing(), ["b"] = Listing(), ["c"] = Listing() })).Expect(HttpStatusCode.OK).Json;
        Assert.All(new[] { "a", "b", "c" }, key => Assert.NotEmpty(fits[key]!["items"]!.AsArray()));

        var over = await host.Query.PostJson("batch", new JsonObject { ["a"] = Listing(), ["b"] = Listing(), ["c"] = Listing(), ["d"] = Listing() });
        Refused(over, "24000");
        Assert.Contains("a: 6000, b: 6000", (string?)over.Json["detail"], StringComparison.Ordinal);

        // Counts and searches cost what they read beside their page.
        static JsonObject Repeat(JsonObject query) => new(Enumerable.Range(0, 10).Select(i => KeyValuePair.Create($"q{i}", (JsonNode?)query.DeepClone())));
        Refused(await host.Query.PostJson("batch", Repeat(Listing(limit: 100, count: true))), "32000");
        Refused(await host.Query.PostJson("batch", Repeat(new() { ["search"] = new JsonObject { ["site"] = "main", ["q"] = "layers", ["type"] = "article", ["limit"] = 100, ["select"] = Expanding } })), "22000");
        // A counted search costs 1 000 more: 50 entries, 1 000 for the search and 1 000 for the count; nine fit, ten don't.
        var countedSearch = new JsonObject { ["search"] = new JsonObject { ["site"] = "main", ["q"] = "layers", ["type"] = "article", ["count"] = "exact" } };
        Refused(await host.Query.PostJson("batch", Repeat(countedSearch)), "20500");
        var nineSearches = Repeat(countedSearch);
        nineSearches.Remove("q9");
        (await host.Query.PostJson("batch", nineSearches)).Expect(HttpStatusCode.OK);
        // A listing with its total and a few facets beside it is an ordinary page; ten counts aren't.
        var counts = Repeat(new() { ["counts"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["by"] = "tags" } });
        Refused(await host.Query.PostJson("batch", (JsonObject)counts.DeepClone()), "20500");
        counts.Remove("q9");
        counts["q8"] = Listing(limit: 50, count: true);
        (await host.Query.PostJson("batch", counts)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_sub_query_that_is_refused_for_itself_still_fails_alone()
    {
        await using var host = await SampleContent.StartAsync();
        var answer = (await host.Query.PostJson("batch", new JsonObject
        {
            ["good"] = Listing(10),
            ["type"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "nothing" } },
            ["limit"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["limit"] = "many" } },
            ["kind"] = new JsonObject { ["everything"] = new JsonObject() },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(answer["good"]!["items"]!.AsArray());
        Assert.All(new[] { "type", "limit", "kind" }, key => Assert.Contains("usage", answer[key]!.ToJsonString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_read_is_refused_from_every_syntax()
    {
        await using var host = await SampleContent.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:CostBudget"] = "5000" });
        Refused(await host.Query.GetJson($"entries?site=main&type=article&limit=500&select={Uri.EscapeDataString(Expanding)}"), "6000");
        Refused(await host.Query.PostJson("batch", new JsonObject { ["a"] = Listing() }), "6000");
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = "{ articles(site: \"main\", first: 500) { nodes { heading author { name } tags { label } } } }" })).Json;
        Assert.Equal("tooComplex", (string?)graphql["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("would cost 6000,", (string?)graphql["errors"]![0]!["message"], StringComparison.Ordinal);
        (await host.Query.GetJson($"entries?site=main&type=article&limit=400&select={Uri.EscapeDataString(Expanding)}")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_offset_costs_a_tenth_of_what_it_skips_from_every_syntax()
    {
        await using var host = await SampleContent.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:CostBudget"] = "1000" });
        // A page of 500 costs 500; skipping 6 000 costs 600 more, and skipping 5 000 fits exactly.
        (await host.Query.GetJson("entries?site=main&type=article&limit=500&offset=5000&select=heading")).Expect(HttpStatusCode.OK);
        Refused(await host.Query.GetJson("entries?site=main&type=article&limit=500&offset=6000&select=heading"), "1100");
        Refused(await host.Query.PostJson("batch", new JsonObject
        {
            ["a"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["limit"] = 500, ["offset"] = 6000, ["select"] = "heading" } },
        }), "1100");
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "{ articles(site: \"main\", first: 500, offset: 6000) { nodes { heading } } }",
        })).Json;
        Assert.Equal("tooComplex", (string?)graphql["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("would cost 1100,", (string?)graphql["errors"]![0]!["message"], StringComparison.Ordinal);
        (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = "{ articles(site: \"main\", first: 500, offset: 5000) { nodes { heading } } }",
        })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_search_offset_costs_nothing_because_every_match_is_ranked_anyway()
    {
        await using var host = await SampleContent.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:CostBudget"] = "1050" });
        (await host.Query.GetJson("search?site=main&type=article&q=layers&limit=50&offset=10000")).Expect(HttpStatusCode.OK);
        // Counting costs 1 000 more, so the same search with count=exact is over the budget.
        Refused(await host.Query.GetJson("search?site=main&type=article&q=layers&limit=50&offset=10000&count=exact"), "2050");
    }

    [Fact]
    public async Task Lists_in_one_document_count_as_one_and_what_the_engine_refuses_costs_nothing_more()
    {
        await using var host = await Hosts.StartAsync();
        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        // A component that nests its own type, however deep the selection follows it, belongs to the document it is stored in.
        long Cost(string type, string select, int items = 1) => QueryCost.Of(schema, SelectParser.Parse(select), [schema.FindType(type)!], items);
        // A menu item nests menu items: however deep the selection follows them, they are in the menu's own document.
        Assert.Equal(1 + 10, Cost("menu", "items{...menuItem{link{*}}}"));
        Assert.Equal(1 + (10 * 3), Cost("menu", "items{...menuItem{link{*},items{...menuItem{link{*},items{...menuItem{link{*}}}}}}}"));
        // A list of references counts in each entry it expands.
        Assert.Equal(1 + 1 + (10 * 2), Cost("article", "author{name},tags{parent{label}}"));
        Assert.Equal(50 * 22, Cost("article", "author{name},tags{parent{label}}", 50));
        // Stubs cost nothing; neither does what is deeper than the engine expands, which it refuses.
        Assert.Equal(50, Cost("article", "*", 50));
        Assert.Equal(Cost("tag", "parent{parent{parent{parent{label}}}}"), Cost("tag", "parent{parent{parent{parent{parent{label}}}}}"));
    }
}
