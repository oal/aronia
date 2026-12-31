using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Aronia.Content;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>startsWith</c> and <c>containsText</c>: the shared cases in tests/fixtures/text-filter/cases.json on both
/// storages, all the ways in, a preview stack and a webhook's <c>where</c>, and (on Postgres) that the SQL fold is
/// <see cref="TextFold"/> for every code point assigned in Unicode 16.0, its NFD form and random mark sequences.
/// </summary>
public sealed class TextFilterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }

    private static JsonArray FixtureCases() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "text-filter", "cases.json")))!["cases"]!.AsArray();

    private static List<string> Ids(JsonNode? node) =>
        [.. node!["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal)];

    private static List<string> Set(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    private static string Key(string? text) => text is null ? "null" : "text:" + text;

    [Fact]
    public async Task Fixture_cases_match_on_this_storage()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var cases = FixtureCases();
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var text in cases.Select(c => (string?)c!["text"]).Distinct())
        {
            var extra = text is null ? null : new JsonObject { ["summary"] = text };
            entries[Key(text)] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"case-{n}", $"Case {n}", site: "main", parent: root, extra: extra));
            n++;
        }

        var answers = new JsonObject();
        var indexed = cases.Select((c, i) => (Case: c!, Index: i)).ToList();
        foreach (var group in indexed.Chunk(5))
        {
            var batch = new JsonObject();
            foreach (var (c, i) in group)
            {
                var id = entries[Key((string?)c["text"])];
                foreach (var (op, field) in new[] { ("containsText", "contains"), ("startsWith", "starts") })
                {
                    batch[$"q{i}_{field}"] = new JsonObject
                    {
                        ["entries"] = new JsonObject
                        {
                            ["site"] = "main", ["type"] = "landingPage", ["limit"] = 10,
                            ["where"] = new JsonObject
                            {
                                ["and"] = new JsonArray(
                                    new JsonObject { ["summary"] = new JsonObject { [op] = (string)c["asked"]! } },
                                    new JsonObject { ["id"] = id }),
                            },
                        },
                    };
                }
            }
            foreach (var (key, answer) in (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json.AsObject())
            {
                answers[key] = answer!.DeepClone();
            }
        }
        foreach (var (c, i) in indexed)
        {
            foreach (var (field, expected) in new[] { ("contains", (bool)c["contains"]!), ("starts", (bool)c["starts"]!) })
            {
                var answer = answers[$"q{i}_{field}"]!;
                Assert.True(answer["items"] is not null, $"{c.ToJsonString()}: {answer.ToJsonString()}");
                Assert.True(expected == (answer["items"]!.AsArray().Count == 1),
                    $"{c.ToJsonString()} {field}: expected {expected}, answer {answer.ToJsonString()}");
            }
        }

        // A missing or empty stored value never matches, and not finds it.
        async Task<int> CountAsync(string id, string asked, bool negate)
        {
            var condition = new JsonObject { ["summary"] = new JsonObject { ["containsText"] = asked } };
            var where = new JsonObject
            {
                ["and"] = new JsonArray(
                    new JsonObject { ["id"] = id },
                    negate ? new JsonObject { ["not"] = condition } : condition),
            };
            var batch = new JsonObject { ["q"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["where"] = where } } };
            return (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json["q"]!["items"]!.AsArray().Count;
        }
        foreach (var text in new string?[] { null, "" })
        {
            var id = entries[Key(text)];
            Assert.Equal(0, await CountAsync(id, "a", negate: false));
            Assert.Equal(1, await CountAsync(id, "a", negate: true));
        }
    }

    [Fact]
    public async Task REST_GraphQL_count_a_cursor_sort_and_search_filter_text()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "bike route" } }));
        async Task<string> Page(string slug, string heading, string summary) =>
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, heading, site: "main", parent: root, extra: new JsonObject
            {
                ["summary"] = summary,
                ["body"] = new JsonObject { ["$markdown"] = "bike route" },
            }));
        var a = await Page("cafe-a", "Café mornings", "Café and tea");
        var b = await Page("cafe-b", "CAFE nights", "Cafe\u0301 only");
        var c = await Page("apple", "Æble pie", "Æble and pear");
        await Page("other", "Other", "Tea only");
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

        var cafe = Uri.EscapeDataString("CAFÉ");
        var contains = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][containsText]={cafe}&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(a, b), Ids(contains));

        var starts = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][startsWith]={Uri.EscapeDataString("CAF")}&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(a, b), Ids(starts));
        var aeble = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][startsWith]={Uri.EscapeDataString("ÆBLE")}&limit=50")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([c], Ids(aeble));

        // count=exact with the filter.
        var counted = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][containsText]={cafe}&limit=1&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2L, (long)counted["total"]!);
        Assert.Single(counted["items"]!.AsArray());

        // A title sort paged by a cursor.
        var seen = new List<string>();
        string? cursor = null;
        while (true)
        {
            var url = $"entries?site=main&type=landingPage&where[summary][containsText]={cafe}&sort=title&limit=1&count=exact"
                + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = (await host.Query.GetJson(url)).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(2L, (long)page["total"]!);
            seen.AddRange(Ids(page));
            if ((cursor = (string?)page["next"]) is null)
            {
                break;
            }
            Assert.True(seen.Count <= 2, "the pages don't end");
        }
        Assert.Equal(Set(a, b), Set([.. seen]));
        Assert.Equal(2, seen.Distinct().Count());

        // GraphQL's StringFilter has both operators.
        var graph = new GraphQL.GraphQLHarness(host);
        var gqlContains = await graph.RunAsync("""{ landingPages(where: { summary: { containsText: "CAFÉ" } }, first: 10) { nodes { id } totalCount } }""");
        Assert.Null(gqlContains["errors"]);
        Assert.Equal(2L, (long)gqlContains["data"]!["landingPages"]!["totalCount"]!);
        Assert.Equal(Set(a, b), Set([.. gqlContains["data"]!["landingPages"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!)]));
        var gqlStarts = await graph.RunAsync("""{ landingPages(where: { summary: { startsWith: "æble" } }, first: 10) { nodes { id } } }""");
        Assert.Null(gqlStarts["errors"]);
        Assert.Equal([c], Ids(new JsonObject { ["items"] = gqlStarts["data"]!["landingPages"]!["nodes"]!.DeepClone() }));

        // Search's where applies the same filter before ranking.
        var search = (await host.Query.GetJson($"search?site=main&type=landingPage&q=bike&limit=50&where[summary][containsText]={cafe}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(a, b), Ids(search));
    }

    [Fact]
    public async Task A_preview_stack_filters_on_its_text()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var one = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("one", "One", site: "main", parent: root, extra: new JsonObject { ["summary"] = "Café published" }));
        var two = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("two", "Two", site: "main", parent: root, extra: new JsonObject { ["summary"] = "Tea published" }));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, one, changeset, new JsonObject { ["summary"] = "Tea draft" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, two, changeset, new JsonObject { ["summary"] = "Café draft" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: false, changeset);

        async Task<List<string>> FindAsync(string field, string asked, string? preview = null)
        {
            var reply = await host.Query.GetJson(
                $"entries?site=main&type=landingPage&where[summary][{field}]={Uri.EscapeDataString(asked)}&limit=50",
                preview is null ? null : PreviewTests.With(preview));
            return Ids(reply.Expect(HttpStatusCode.OK).Json);
        }
        Assert.Equal([one], await FindAsync("containsText", "CAFÉ"));
        Assert.Equal([two], await FindAsync("startsWith", "tea"));
        Assert.Equal([two], await FindAsync("containsText", "CAFÉ", token));
        Assert.Equal([one], await FindAsync("startsWith", "tea", token));
    }

    [Fact]
    public async Task A_webhooks_where_filters_text()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "cafe pages", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"),
            ["types"] = new JsonArray("landingPage"), ["sites"] = new JsonArray("main"), ["include"] = "document",
            ["where"] = new JsonObject { ["summary"] = new JsonObject { ["containsText"] = "CAFÉ" } },
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;

        var noMatch = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("no", "No", site: "main", parent: root, extra: new JsonObject { ["summary"] = "Tea only" }));
        var match = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("yes", "Yes", site: "main", parent: root, extra: new JsonObject { ["summary"] = "Cafe\u0301 only" }));

        await host.WaitForEventsAsync(Ct);
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            var items = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (string?)d!["payload"]!["data"]!["entryId"]).ToList();
            if (items.Contains(match))
            {
                Assert.Equal([match], items);
                Assert.DoesNotContain(noMatch, items);
                break;
            }
            Assert.True(DateTime.UtcNow < deadline, "the delivery is dispatched");
            await Task.Delay(100, Ct);
        }
    }

    [Fact]
    public async Task Refuses_bad_values_and_fields()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "abc" }));
        var longest = new string('a', 256);
        async Task<string> Outcome(JsonObject where)
        {
            var batch = new JsonObject { ["q"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["where"] = where } } };
            var answer = (await host.Query.PostJson("batch", batch)).Expect(HttpStatusCode.OK).Json["q"]!;
            return answer["items"] is JsonArray ? "ok" : (string?)(answer["error"] ?? answer)["reason"] ?? answer.ToJsonString();
        }

        foreach (var (name, where, expected) in new (string, JsonObject, string)[]
        {
            ("empty", new() { ["summary"] = new JsonObject { ["containsText"] = "" } }, "badInput"),
            ("null", new() { ["summary"] = new JsonObject { ["containsText"] = null } }, "badInput"),
            ("number", new() { ["summary"] = new JsonObject { ["containsText"] = 5 } }, "badInput"),
            ("nul", new() { ["summary"] = new JsonObject { ["containsText"] = "a\0b" } }, "badInput"),
            ("too long", new() { ["summary"] = new JsonObject { ["containsText"] = longest + "x" } }, "badInput"),
            ("several", new() { ["summary"] = new JsonObject { ["containsText"] = new JsonArray("a", "b") } }, "badInput"),
            ("longest", new() { ["summary"] = new JsonObject { ["containsText"] = longest } }, "ok"),
            ("list of text", new() { ["keywords"] = new JsonObject { ["containsText"] = "a" } }, "notFilterable"),
            ("number field", new() { ["readingMinutes"] = new JsonObject { ["containsText"] = "a" } }, "notFilterable"),
            ("system field", new() { ["locale"] = new JsonObject { ["containsText"] = "en" } }, "notFilterable"),
        })
        {
            Assert.Equal((name, expected), (name, await Outcome(where)));
        }
        Assert.Equal("badInput", (string?)(await host.Query.PostJson("batch", new JsonObject
        {
            ["q"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "landingPage", ["where"] = new JsonObject { ["summary"] = new JsonObject { ["containsText"] = "" } } } },
        })).Expect(HttpStatusCode.OK).Json["q"]!["reason"]);

        (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][containsText]={longest}")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries?site=main&type=landingPage&where[summary][containsText]={longest}x")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Postgres_fold_equals_TextFold_for_Unicode_16()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own normalize and casefold; SQLite uses TextFold directly.");
        await using var host = await Hosts.StartAsync();
        var ranges = new List<(int Start, int End)>();
        foreach (var line in File.ReadLines(Path.Combine(Root(), "scripts", "sorting", "fold-16.0.0.txt")))
        {
            if (!line.StartsWith("A ", StringComparison.Ordinal))
            {
                continue;
            }
            var fields = line.Split(' ');
            ranges.Add((int.Parse(fields[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture), int.Parse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }
        Assert.NotEmpty(ranges);

        var kinds = new List<string>();
        var inputs = new List<string>();
        var expected = new List<string>();
        void Add(string kind, string input)
        {
            kinds.Add(kind);
            inputs.Add(input);
            expected.Add(TextFold.Of(input));
        }
        foreach (var (start, end) in ranges)
        {
            for (var cp = start; cp <= end; cp++)
            {
                // U+0000 is assigned, but Postgres text can't hold it (and the where parser refuses it).
                if (cp == 0)
                {
                    continue;
                }
                var text = char.ConvertFromUtf32(cp);
                Add("assigned", text);
                Add("nfd", text.Normalize(NormalizationForm.FormD));
            }
        }
        var random = new Random(42);
        string[] bases = ["a", "A", "e", "E", "c", "C", "x", "X", "Æ", "æ", "Ø", "ø", "Ο", "ο", "Σ", "σ", "ς", "İ", "I", "ı", "ß", "ẞ", "ǅ", "Ǆ", "ǆ"];
        char[] marks = ['\u0300', '\u0301', '\u0302', '\u0303', '\u0304', '\u0306', '\u0307', '\u0308', '\u030A', '\u030B', '\u030C', '\u0323', '\u0327', '\u0328', '\u031B'];
        for (var i = 0; i < 2000; i++)
        {
            var text = new StringBuilder(bases[random.Next(bases.Length)]);
            for (var j = random.Next(1, 6); j > 0; j--)
            {
                text.Append(marks[random.Next(marks.Length)]);
            }
            Add("marks", text.ToString());
        }

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new NpgsqlCommand("CREATE TEMP TABLE fold_equivalence (kind text, input text, expected text)", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        const int Batch = 5000;
        for (var offset = 0; offset < inputs.Count; offset += Batch)
        {
            var count = Math.Min(Batch, inputs.Count - offset);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO fold_equivalence (kind, input, expected) SELECT * FROM unnest($1::text[], $2::text[], $3::text[])", connection);
            insert.Parameters.Add(new NpgsqlParameter { Value = kinds.GetRange(offset, count).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = inputs.GetRange(offset, count).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = expected.GetRange(offset, count).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await insert.ExecuteNonQueryAsync(Ct);
        }

        await using var mismatch = new NpgsqlCommand(
            """
            SELECT kind, input, expected, normalize(casefold(normalize(input, NFC) COLLATE "pg_c_utf8"), NFC) AS got
            FROM fold_equivalence
            WHERE normalize(casefold(normalize(input, NFC) COLLATE "pg_c_utf8"), NFC) IS DISTINCT FROM expected
            LIMIT 10
            """, connection);
        await using var reader = await mismatch.ExecuteReaderAsync(Ct);
        var failures = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            failures.Add($"{reader.GetString(0)} {reader.GetString(1)} [{string.Join(' ', reader.GetString(1).Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)))}]: " +
                $"Postgres '{reader.GetString(3)}' vs TextFold '{reader.GetString(2)}'");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} (shown up to 10) of {inputs.Count} differ:\n{string.Join('\n', failures)}");
    }
}
