using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What a <c>where</c> finds for a JSON null and for texts at the edges of search: the same on both storages.</summary>
public sealed class WhereValueTests
{
    private static async Task<JsonNode> AskAsync(AroniaTestHost host, string type, string site, IReadOnlyDictionary<string, JsonObject> wheres)
    {
        var answers = new JsonObject();
        foreach (var group in wheres.Chunk(10))
        {
            var batch = new JsonObject();
            foreach (var (key, where) in group)
            {
                batch[key] = new JsonObject { ["entries"] = new JsonObject { ["site"] = site, ["type"] = type, ["where"] = where.DeepClone(), ["limit"] = 100 } };
            }
            foreach (var (key, answer) in (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json.AsObject())
            {
                answers[key] = answer!.DeepClone();
            }
        }
        return answers;
    }

    /// <summary>The names of the entries found, or the reason it was refused for.</summary>
    private static string Found(JsonNode answer, IReadOnlyDictionary<string, string> names) => answer["items"] is JsonArray items
        ? string.Join(' ', items.Select(i => names[(string)i!["id"]!]).Order(StringComparer.Ordinal)) : (string?)(answer["error"] ?? answer)["reason"] ?? answer.ToJsonString();

    [Fact]
    public async Task A_null_is_compared_as_on_Postgres()
    {
        await using var host = await Hosts.StartAsync();
        var full = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject
        {
            ["summary"] = "Some text", ["alias"] = "an-alias", ["readingMinutes"] = 5, ["featured"] = true, ["eventStart"] = "2027-03-01T09:30:00Z", ["keywords"] = new JsonArray("one"),
        }));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "News" } });
        var tagged = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        var names = new Dictionary<string, string>
        {
            [full] = "full",
            [await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: full))] = "bare",
            [await Entries.CreateAndPublishAsync(host, Entries.LandingPage("c", "C", site: "main", parent: full, extra: new JsonObject { ["summary"] = "", ["keywords"] = new JsonArray() }))] = "blank",
            [tagged] = "tagged",
            [await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other", author, parent: tagged))] = "untagged",
        };
        string[] all = ["eq", "ne", "in", "nin", "gt", "gte", "lt", "lte", "startsWith", "containsText", "match", "contains"];
        async Task<string> TableAsync(string type, string site, params string[] fields)
        {
            var wheres = new Dictionary<string, JsonObject>();
            foreach (var field in fields)
            {
                foreach (var op in all)
                {
                    JsonNode? value = op is "in" or "nin" or "contains" ? new JsonArray((JsonNode?)null) : null;
                    wheres[$"{field}-{op}"] = new JsonObject { [field] = new JsonObject { [op] = value } };
                    wheres[$"not-{field}-{op}"] = new JsonObject { ["not"] = new JsonObject { [field] = new JsonObject { [op] = value?.DeepClone() } } };
                }
            }
            var answers = await AskAsync(host, type, site, wheres);
            return string.Join('\n', fields.SelectMany(field => all.Select(op => $"{field} {op}: {Found(answers[$"{field}-{op}"]!, names)} / {Found(answers[$"not-{field}-{op}"]!, names)}")));
        }
        // Found by the filter / found by its negation. Ordering comparisons keep what has a value, whatever it is.
        string Text(string field, string valued, string empty) => $"""
            {field} eq:  / bare blank full
            {field} ne: bare blank full / 
            {field} in:  / bare blank full
            {field} nin: bare blank full / 
            {field} gt: {valued} / {empty}
            {field} gte: {valued} / {empty}
            {field} lt:  / bare blank full
            {field} lte:  / bare blank full
            {field} startsWith:  / bare blank full
            {field} containsText: badInput / badInput
            {field} match:  / bare blank full
            {field} contains: notFilterable / notFilterable
            """;
        Assert.Equal(Text("summary", "blank full", "bare"), await TableAsync("landingPage", "main", "summary"));
        Assert.Equal(Text("alias", "full", "bare blank"), await TableAsync("landingPage", "main", "alias"));

        // Every other kind refuses a null, or the operator itself; only a list of texts can be asked whether it holds one.
        var others = await TableAsync("landingPage", "main", "readingMinutes", "featured", "eventStart", "status", "keywords")
            + "\n" + await TableAsync("article", "docs", "publishedOn", "author", "tags");
        Assert.Equal(["keywords contains:  / bare blank full"],
            others.Split('\n').Where(line => !line.EndsWith(": badInput / badInput", StringComparison.Ordinal) && !line.EndsWith(": notFilterable / notFilterable", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Texts_are_compared_with_strings_only()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject
        {
            ["summary"] = "5", ["alias"] = "5", ["keywords"] = new JsonArray("5"),
        }));
        var wheres = new Dictionary<string, JsonObject>();
        string[] scalar = ["eq", "ne", "in", "nin", "gt", "gte", "lt", "lte", "startsWith", "containsText", "match"];
        foreach (var (field, operators) in new[] { ("summary", scalar), ("alias", scalar), ("keywords", ["contains"]) })
        {
            foreach (var op in operators)
            {
                foreach (var (kind, value) in new (string, JsonNode)[] { ("number", 5), ("boolean", true), ("object", new JsonObject { ["text"] = "5" }) })
                {
                    wheres[$"{field}-{op}-{kind}"] = new JsonObject { [field] = new JsonObject { [op] = value.DeepClone() } };
                    if (op is "in" or "nin" or "contains")
                    {
                        wheres[$"{field}-{op}-{kind}-listed"] = new JsonObject { [field] = new JsonObject { [op] = new JsonArray("5", value.DeepClone()) } };
                    }
                }
            }
        }
        wheres["summary-number"] = new JsonObject { ["summary"] = 5 };
        var answers = await AskAsync(host, "landingPage", "main", wheres);
        Assert.Equal(wheres.Keys.Select(key => $"{key}: badInput"), wheres.Keys.Select(key => $"{key}: {Found(answers[key]!, new Dictionary<string, string> { [id] = "found" })}"));

        // Only the query with the bad value is refused, not its batch.
        var mixed = await AskAsync(host, "landingPage", "main", new Dictionary<string, JsonObject>
        {
            ["bad"] = new() { ["summary"] = new JsonObject { ["startsWith"] = 5 } },
            ["good"] = new() { ["summary"] = new JsonObject { ["startsWith"] = "5" } },
        });
        Assert.Equal("badInput", (string?)mixed["bad"]!["reason"]);
        Assert.Equal("/where/summary/startsWith", (string?)mixed["bad"]!["errors"]![0]!["pointer"]);
        Assert.Equal(id, (string?)mixed["good"]!["items"]![0]!["id"]);

        // A URL's values are strings, whatever they look like; only an object isn't one.
        Assert.Single((await host.Query.GetJson("entries?site=main&type=landingPage&where[summary][startsWith]=5")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        (await host.Query.GetJson("entries?site=main&type=landingPage&where[summary][startsWith][text]=5")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // GraphQL's own types refuse it before the engine does.
        var graph = new GraphQL.GraphQLHarness(host);
        foreach (var value in new[] { "5", "true", "{ text: \"5\" }" })
        {
            foreach (var where in new[] { $"summary: {{ startsWith: {value} }}", $"keywords: {{ contains: [{value}] }}" })
            {
                var answer = await graph.RunAsync($"{{ landingPages(first: 5, where: {{ {where} }}) {{ nodes {{ id }} }} }}");
                Assert.Equal("usage", (string?)answer["errors"]![0]!["extensions"]!["code"]);
            }
        }
        foreach (var value in new JsonNode[] { 5, true, new JsonObject { ["text"] = "5" } })
        {
            var answer = await graph.RunAsync("query ($text: String) { landingPages(first: 5, where: { summary: { startsWith: $text } }) { nodes { id } } }", new JsonObject { ["text"] = value });
            Assert.Equal("badVariables", (string?)answer["errors"]![0]!["extensions"]!["reason"]);
        }
    }

    [Fact]
    public async Task A_reference_is_compared_with_an_id_that_is_a_string()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "A", author));
        var names = new Dictionary<string, string> { [id] = "found" };
        var wheres = new Dictionary<string, JsonObject> { ["good"] = new() { ["author"] = new JsonObject { ["id"] = author } } };
        foreach (var (kind, value) in new (string, JsonNode?)[] { ("number", 5), ("boolean", true), ("object", new JsonObject()), ("list", new JsonArray("x")), ("null", null) })
        {
            JsonObject Reference() => new() { ["id"] = value?.DeepClone() };
            wheres[$"{kind}-bare"] = new JsonObject { ["author"] = Reference() };
            foreach (var op in new[] { "eq", "ne", "in", "nin" })
            {
                wheres[$"{kind}-{op}"] = new JsonObject { ["author"] = new JsonObject { [op] = Reference() } };
            }
            wheres[$"{kind}-listed"] = new JsonObject { ["author"] = new JsonObject { ["in"] = new JsonArray(author, Reference()) } };
            wheres[$"{kind}-contains"] = new JsonObject { ["tags"] = new JsonObject { ["contains"] = new JsonArray(Reference()) } };
        }
        var answers = await AskAsync(host, "article", "docs", wheres);
        Assert.Equal(wheres.Keys.Select(key => $"{key}: {(key == "good" ? "found" : "badInput")}"), wheres.Keys.Select(key => $"{key}: {Found(answers[key]!, names)}"));
        Assert.Equal("/where/author", (string?)answers["number-bare"]!["errors"]![0]!["pointer"]);
        Assert.Equal("/where/tags/contains", (string?)answers["number-contains"]!["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_batch_sorts_by_strings_only()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main"));
        var batch = new JsonObject();
        foreach (var (key, sort) in new (string, JsonArray)[]
        {
            ("number", [5]), ("boolean", [true]), ("object", [new JsonObject()]), ("second", ["title", 5]), ("good", ["title", "-publishedAt"]),
        })
        {
            batch[key] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["sort"] = sort } };
        }
        var answers = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["badInput /sort/0", "badInput /sort/0", "badInput /sort/0", "badInput /sort/1"],
            new[] { "number", "boolean", "object", "second" }.Select(key => $"{answers[key]!["reason"]} {answers[key]!["errors"]![0]!["pointer"]}"));
        Assert.Single(answers["good"]!["items"]!.AsArray());
    }

    [Fact]
    public async Task A_NUL_character_is_refused_in_every_text()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "ab" }));
        var wheres = new Dictionary<string, JsonObject>();
        foreach (var (field, operators) in new (string, string[])[]
        {
            ("summary", ["eq", "ne", "in", "nin", "gt", "gte", "lt", "lte", "startsWith", "containsText", "match"]), ("alias", ["eq", "startsWith", "containsText"]), ("keywords", ["contains"]),
            ("type", ["eq", "ne", "in", "nin"]), ("locale", ["eq", "ne", "in", "nin"]),
        })
        {
            foreach (var op in operators)
            {
                wheres[$"{field}-{op}"] = new JsonObject { [field] = new JsonObject { [op] = "a\0b" } };
                if (op is "in" or "nin" or "contains")
                {
                    wheres[$"{field}-{op}-listed"] = new JsonObject { [field] = new JsonObject { [op] = new JsonArray("a", "a\0b") } };
                }
            }
        }
        var answers = await AskAsync(host, "landingPage", "main", wheres);
        Assert.Equal(wheres.Keys.Select(key => $"{key}: badInput"), wheres.Keys.Select(key => $"{key}: {Found(answers[key]!, new Dictionary<string, string>())}"));
        Assert.Equal("/where/type/eq", (string?)answers["type-eq"]!["errors"]![0]!["pointer"]);

        (await host.Query.GetJson("entries?site=main&type=landingPage&where[summary]=a%00b")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Query.GetJson("entries?site=main&where[type]=a%00b")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var graph = await new GraphQL.GraphQLHarness(host).RunAsync("query ($text: String) { landingPages(first: 5, where: { summary: { startsWith: $text } }) { nodes { id } } }", new JsonObject { ["text"] = "a\0b" });
        Assert.Equal("badInput", (string?)graph["errors"]![0]!["extensions"]!["reason"]);
    }

    [Fact]
    public async Task A_number_is_refused_past_what_Postgres_holds()
    {
        await using var host = await Hosts.StartAsync();
        var names = new Dictionary<string, string>
        {
            [await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["readingMinutes"] = 5, ["price"] = "5" }))] = "found",
        };
        // Postgres's numeric: 131072 digits before the decimal point and 16383 after it, as the number is written.
        var numbers = new Dictionary<string, string>
        {
            ["1e400"] = "found", ["-1e400"] = "", ["1e131071"] = "found", ["1e+131071"] = "found", ["0.001E131074"] = "found", ["1e-16383"] = "", ["1.5e-16382"] = "",
            ["0e200000"] = "", ["5"] = "", ["0." + new string('1', 16383)] = "",
            ["1e131072"] = "badInput", ["-1e131072"] = "badInput", ["10e131071"] = "badInput", ["0.001E131075"] = "badInput", ["1e200000"] = "badInput", ["1e99999999999"] = "badInput",
            ["1e-16384"] = "badInput", ["1.5e-16383"] = "badInput", ["1e-200000"] = "badInput", ["1e-99999999999"] = "badInput", ["0e-16384"] = "badInput", ["0e1073741824"] = "badInput",
            ["0." + new string('1', 16384)] = "badInput",
        };
        async Task<JsonNode> AskNumberAsync(string where) => (await host.Query.PostJson("batch", JsonNode.Parse($$"""
            { "asked": { "entries": { "site": "main", "type": "landingPage", "where": {{where}} } }, "other": { "entries": { "site": "main", "type": "landingPage" } } }
            """)!)).Expect(HttpStatusCode.OK).Json;
        foreach (var (number, found) in numbers)
        {
            var answer = await AskNumberAsync($$"""{ "readingMinutes": { "lt": {{number}} } }""");
            Assert.Equal((number, found), (number, Found(answer["asked"]!, names)));
            Assert.Single(answer["other"]!["items"]!.AsArray());
        }
        foreach (var where in new[] { """{ "readingMinutes": 1e200000 }""", """{ "readingMinutes": { "in": [5, 1e200000] } }""", """{ "price": 1e200000 }""" })
        {
            Assert.Equal((where, "badInput"), (where, Found((await AskNumberAsync(where))["asked"]!, names)));
        }
        Assert.Equal("/where/readingMinutes/in", (string?)(await AskNumberAsync("""{ "readingMinutes": { "in": [5, 1e200000] } }"""))["asked"]!["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_null_beside_a_text_or_on_its_own_is_compared()
    {
        await using var host = await Hosts.StartAsync();
        var names = new Dictionary<string, string>
        {
            [await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "5", ["keywords"] = new JsonArray("5") }))] = "five",
        };
        names[await Entries.CreateAndPublishAsync(host, Entries.LandingPage("b", "B", site: "main", parent: names.Keys.Single()))] = "bare";
        var wheres = new Dictionary<string, JsonObject> { ["summary"] = new() { ["summary"] = null } };
        foreach (var (field, op) in new[] { ("summary", "in"), ("summary", "nin"), ("keywords", "contains") })
        {
            wheres[op] = new JsonObject { [field] = new JsonObject { [op] = null } };
            wheres[op + "-listed"] = new JsonObject { [field] = new JsonObject { [op] = new JsonArray("5", null) } };
        }
        var answers = await AskAsync(host, "landingPage", "main", wheres);
        Assert.Equal("summary: , in: , in-listed: five, nin: bare five, nin-listed: bare, contains: , contains-listed: ", string.Join(", ", wheres.Keys.Select(key => $"{key}: {Found(answers[key]!, names)}")));
    }

    [Fact]
    public async Task Search_text_in_a_filter_reads_numbers_as_words_and_has_a_longest_length()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "Pi is 3.14 since release 1.2.3, and 14 is a word" }));
        async Task<Reply> Match(string text) => await host.Query.PostJson("batch", new JsonObject
        {
            ["found"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["where"] = new JsonObject { ["summary"] = new JsonObject { ["match"] = text } } } },
        });
        foreach (var (text, found) in new[] { ("3.14", true), ("1.2.3", true), ("14", true), ("3", false), ("1.2", false), ("2.3", false) })
        {
            Assert.Equal((text, found ? 1 : 0), (text, (await Match(text)).Expect(HttpStatusCode.OK).Json["found"]!["items"]!.AsArray().Count));
        }

        // As long as q may be, through every way to ask.
        var longest = string.Concat(Enumerable.Repeat("release ", 32));
        Assert.Equal(256, longest.Length);
        Assert.Single((await Match(longest)).Expect(HttpStatusCode.OK).Json["found"]!["items"]!.AsArray());
        Assert.Equal("badInput", Found((await Match(longest + "x")).Json["found"]!, new Dictionary<string, string>()));
        (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][match]={longest}")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][match]={longest}x")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        var graph = new GraphQL.GraphQLHarness(host);
        const string Query = "query ($text: String!) { landingPages(first: 5, where: { summary: { match: $text } }) { nodes { id } } }";
        Assert.Equal(id, (string?)(await graph.RunAsync(Query, new JsonObject { ["text"] = longest }))["data"]!["landingPages"]!["nodes"]![0]!["id"]);
        Assert.Equal("badInput", (string?)(await graph.RunAsync(Query, new JsonObject { ["text"] = longest + "x" }))["errors"]![0]!["extensions"]!["reason"]);
    }
}
