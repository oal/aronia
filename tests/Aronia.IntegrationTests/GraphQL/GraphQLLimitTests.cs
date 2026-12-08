using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.GraphQL;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// GraphQL's limits (M9-B1) against an adversarial set, timed like Markdown's: documents built to make a parser, a
/// validator or the compile walk burn CPU (very long, many tokens, deeply nested, alias and fragment bombs, quadratic
/// field merging, many directives, many root fields) are refused within a few milliseconds, before anything runs; the
/// cost budget holds after variables are bound; and variables are coerced against their declared types.
/// </summary>
public sealed class GraphQLLimitTests(ITestOutputHelper output)
{
    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    /// <summary>
    /// The adversarial documents: a name and the document. Most are refused; two merge to a small operation (many
    /// copies of one field, fragments that select the same thing) and run, and are here for their timing.
    /// </summary>
    public static TheoryData<string, string> Adversarial()
    {
        var bomb = new StringBuilder("{ articles { nodes { ...F0 } } }\n");
        for (var i = 0; i < 24; i++)
        {
            bomb.Append($"fragment F{i} on Article {{ ...F{i + 1} ...F{i + 1} }}\n");
        }
        bomb.Append("fragment F24 on Article { heading }\n");
        // Spreads that lead to no field: a cycle's back edge (skipped, not followed) and an undefined fragment. Each level
        // doubles the walk; with every selection counted against the cap, n = 40 is refused as quickly as n = 4.
        static string Cyclic(int n, string last)
        {
            var text = new StringBuilder("{ ...F0 }\n");
            for (var i = 0; i < n; i++)
            {
                text.Append($"fragment F{i} on Query {{ ...F{i + 1} ...F{i + 1} }}\n");
            }
            return text.Append($"fragment F{n} on Query {{ {last} }}\n").ToString();
        }
        var wide = new StringBuilder("{ ");
        for (var i = 0; i < 40; i++)
        {
            wide.Append($"...W{i} ");
        }
        wide.Append("}\n");
        for (var i = 0; i < 40; i++)
        {
            wide.Append($"fragment W{i} on Query {{ articles {{ nodes {{ heading summary slug }} }} }}\n");
        }
        return new TheoryData<string, string>
        {
            { "long", "{ articles { nodes { heading } } }" + new string(' ', 20_000) },
            { "tokens", "{ articles { nodes { " + Repeat("heading ", 1_900) + "} } }" },
            { "nesting", Repeat("{ a ", 300) + Repeat("} ", 300) },
            { "depth", "{ tree { " + Repeat("nodes { entry { ", 9) + "id" + Repeat(" } }", 9) + " } }" },
            { "argumentTokens", "{ articles(where: { and: [" + Repeat("{} ", 2_500) + "] }) { nodes { heading } } }" },
            { "aliases", "{ articles { nodes { " + string.Concat(Enumerable.Range(0, 70).Select(i => $"h{i}: heading ")) + "} } }" },
            { "fragmentBomb", bomb.ToString() },
            { "overlap", "{ articles { nodes { " + Repeat("heading ", 480) + "} } }" },
            { "wideFragments", wide.ToString() },
            { "directives", "{ articles { nodes { heading " + Repeat("@include(if: true) ", 8) + "} } }" },
            { "rootFields", "{ " + string.Concat(Enumerable.Range(0, 11).Select(i => $"r{i}: articles(first: 1) {{ nodes {{ heading }} }} ")) + "}" },
            { "spreads", "{ " + Repeat("...X ", 1_000) + "}\nfragment X on Query { articles { nodes { heading } } }" },
            { "cyclicBomb", Cyclic(40, "...F0") },
            { "undefinedBomb", Cyclic(40, "...Nope") },
            { "cyclicBombInline", Cyclic(40, "... on Query { ...F0 }") },
            { "skippedSpreads", "{ " + Repeat("...Nope ", 1_200) + "}" },
            { "hugeInt", "{ articles(first: 99999999999999999999999999999) { nodes { heading } } }" },
            { "hugeDefault", "query Q($n: Int = 99999999999999999999999999999) { articles(first: $n) { nodes { heading } } }" },
        };
    }

    [Theory]
    [MemberData(nameof(Adversarial))]
    public async Task Adversarial_documents_are_refused_quickly_before_anything_runs(string name, string document)
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        await gql.RunAsync("{ articles(first: 1) { nodes { heading } } }");
        var watch = Stopwatch.StartNew();
        var body = await gql.RunAsync(document);
        watch.Stop();
        output.WriteLine($"{name}: {document.Length} characters, refused in {watch.Elapsed.TotalMilliseconds:0.0} ms: {body["errors"]?[0]?["message"]}");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250), $"{name} took {watch.Elapsed.TotalMilliseconds:0} ms");
        if (name is "overlap" or "wideFragments")
        {
            // Copies of one field merge (validation compares them within Hot Chocolate's merge-comparison cap): one small read.
            Assert.True(body["errors"] is null, body.ToJsonString());
            return;
        }
        Assert.Null(body["data"]);
        var reason = (string?)body["errors"]![0]!["extensions"]!["reason"];
        Assert.True(reason is "tooComplex" or "badDocument", $"{name}: {body.ToJsonString()}");
    }

    [Fact]
    public async Task The_cost_budget_holds_after_variables_are_bound()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        const string query = """
            query Pages($n: Int) {
              a: articles(first: $n) { nodes { heading author { name } tags { label } } }
              b: articles(first: $n) { nodes { heading author { name } tags { label } } }
            }
            """;
        // Each article costs 1, plus its author (1), plus its tags (a list of references: 10).
        var compiled = gql.Executor.Compile(new GraphQLRequest(query, null, new JsonObject { ["n"] = 50 }));
        Assert.Equal([600, 600], compiled.Select(c => c.Cost));
        var small = await gql.RunAsync(query, new JsonObject { ["n"] = 50 });
        Assert.True(small["errors"] is null, small.ToJsonString());

        // The same document with a larger page size goes over the budget (10 000) once the variable is bound.
        var large = await gql.RunAsync(query, new JsonObject { ["n"] = 500 });
        Assert.Null(large["data"]);
        Assert.Equal("tooComplex", (string?)large["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("12000", (string?)large["errors"]![0]!["message"], StringComparison.Ordinal);
        // Stubs (only what a stub carries) cost nothing extra: no expansion.
        var stubs = gql.Executor.Compile(new GraphQLRequest("{ articles(first: 500) { nodes { heading author { id sys { title } } tags { id } } } }"));
        Assert.Equal(500, Assert.Single(stubs).Cost);
    }

    [Fact]
    public async Task Variables_are_coerced_against_their_declared_types()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        async Task<JsonNode> ErrorAsync(string query, JsonObject variables)
        {
            var body = await gql.RunAsync(query, variables);
            Assert.Null(body["data"]);
            return body["errors"]![0]!;
        }

        var overflow = await ErrorAsync("query Q($n: Int) { articles(first: $n) { nodes { heading } } }", new JsonObject { ["n"] = 5_000_000_000 });
        Assert.Contains("32 bits", (string?)overflow["message"], StringComparison.Ordinal);
        Assert.Equal("badVariables", (string?)overflow["extensions"]!["reason"]);
        var notEnum = await ErrorAsync("query Q($s: [ArticleSort!]) { articles(sort: $s) { nodes { heading } } }", new JsonObject { ["s"] = new JsonArray("heading_ASC") });
        Assert.Contains("$s[0]", (string?)notEnum["message"], StringComparison.Ordinal);
        var badDate = await ErrorAsync("query Q($w: ArticleWhere) { articles(where: $w) { nodes { heading } } }",
            new JsonObject { ["w"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "March" } } });
        Assert.Contains("$w.publishedOn.gte", (string?)badDate["message"], StringComparison.Ordinal);
        Assert.Contains("yyyy-MM-dd", (string?)badDate["message"], StringComparison.Ordinal);
        var nullRequired = await ErrorAsync("query Q($path: String!) { resolve(path: $path) { __typename } }", new JsonObject { ["path"] = null });
        Assert.Contains("$path", (string?)nullRequired["message"], StringComparison.Ordinal);

        // A single value for a list is a list of one; a default applies when the variable is left out.
        var single = await gql.RunAsync("query Q($t: [EntryType!], $n: Int = 1) { entries(types: $t, first: $n) { nodes { __typename } } }", new JsonObject { ["t"] = "author" });
        Assert.True(single["errors"] is null, single.ToJsonString());
        Assert.Equal(["Author"], single["data"]!["entries"]!["nodes"]!.AsArray().Select(n => (string?)n!["__typename"]));
    }
}
