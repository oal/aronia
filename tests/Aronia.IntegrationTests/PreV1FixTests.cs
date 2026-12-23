using System.Net;
using System.Text.Json.Nodes;
using Aronia.Mcp;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes before v1, from the open findings of the stress tests (docs/perf/v1-readiness.md#open-findings), where no
/// better home exists.
/// </summary>
public sealed class PreV1FixTests
{
    private static JsonObject Paragraphs(int count) => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray([.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
        {
            ["type"] = "paragraph",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"p{i}" }),
        })]),
    };

    private static JsonObject SetBody(JsonNode body) => new() { ["set"] = new JsonObject { ["body"] = body } };

    [Fact]
    public async Task Rich_text_holds_at_most_the_hosts_node_limit_and_markdown_stops_converting_at_it()
    {
        // #1 and #2: 300 000 tiny nodes took 2.9 s and 3 GB to write, and a 4 250-character $markdown table converted to a
        // 6.7 MB document. Aronia:RichText:MaxNodes (50 000 by default) bounds both, the document itself counted. It is a
        // part's limit: the landing page's two other rich-text fields (content and teaser, empty documents) hold a node each.
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:RichText:MaxNodes"] = "203" });
        var (_, pages) = await Cs.PagesAsync(host, "a");

        // The document and 100 paragraphs of a text node each: 201 nodes, and the two empty documents make the limit.
        (await host.Authoring.PatchJson($"entries/{pages[0]}", SetBody(Paragraphs(100)))).Expect(HttpStatusCode.OK);
        var over = (await host.Authoring.PatchJson($"entries/{pages[0]}", SetBody(Paragraphs(101))))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var error = Assert.Single(over["errors"]!.AsArray())!;
        Assert.Equal("/fields/body", (string?)error["pointer"]);
        Assert.Contains("past 203 nodes", (string?)over["detail"], StringComparison.Ordinal);

        // Markdown counts its output against the same limit: 200 headings and the document fit, one more doesn't.
        (await host.Authoring.PatchJson($"entries/{pages[0]}", SetBody(new JsonObject { ["$markdown"] = string.Concat(Enumerable.Repeat("#\n", 200)) })))
            .Expect(HttpStatusCode.OK);
        var markdown = (await host.Authoring.PatchJson($"entries/{pages[0]}", SetBody(new JsonObject { ["$markdown"] = string.Concat(Enumerable.Repeat("#\n", 201)) })))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$markdown", (string?)Assert.Single(markdown["errors"]!.AsArray())!["pointer"]);
        Assert.Contains("past 203 nodes", (string?)markdown["detail"], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task The_default_node_limit_refuses_the_large_content_harness_table_cheaply()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        // 1 000 columns, 124 rows of a single pipe: every row padded to 1 000 cells (two nodes each).
        var table = string.Concat(Enumerable.Repeat("|a", 1000)) + "|\n" + string.Concat(Enumerable.Repeat("|-", 1000)) + "|\n" + string.Concat(Enumerable.Repeat("|\n", 124));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        (await host.Authoring.PatchJson($"entries/{pages[0]}", SetBody(new JsonObject { ["$markdown"] = table })))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task The_descendants_of_a_page_not_live_drop_out_of_the_tree_with_it()
    {
        // #3: the tree walked the whole subtree and joined it with the documents before cutting at a node limit. It walks
        // only live pages: the 2 000 descendants of a page that isn't live in the locale take no part in the walk.
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "a");
        var hidden = Guid.CreateVersion7();
        await using (var connection = await TestDb.OpenAsync(host))
        {
            await connection.ExecuteAsync(connection.Of($"""
                SET search_path = aronia;
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    VALUES ('{hidden}', 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1);
                INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                    VALUES ('{hidden}', '{root}', 'a0', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{root}') || '/{hidden}');
                CREATE TEMP TABLE seed AS SELECT n, uuidv7() AS id FROM generate_series(1, 2000) AS n;
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM seed;
                INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                    SELECT s.id, '{hidden}', 'b' || lpad(s.n::text, 8, '0') || '1', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{hidden}') || '/' || s.id FROM seed s;
                INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                    SELECT 'main', s.id, 'en', 'landingPage', 'public', d.doc, (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1), now(), md5(d.doc::text),
                           '{hidden}', 'b' || lpad(s.n::text, 8, '0') || '1'
                    FROM seed s, LATERAL (SELECT jsonb_build_object('id', s.id, 'type', 'landingPage', 'locale', 'en',
                        'sys', jsonb_build_object('site', 'main', 'version', s.id, 'status', 'published', 'title', 'Page ' || s.n, 'url', '/hidden/p' || s.n,
                            'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                            'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', '{hidden}', 'requestedLocale', 'en'),
                        'fields', jsonb_build_object('slug', 'p' || s.n, 'heading', 'Page ' || s.n)) AS doc) d;
                {BulkSeeds.PublishedParts("SELECT id FROM seed", root.ToString())}
                """, $"""
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    SELECT '{hidden}', 'landingPage', 'main', 'active', created_at, created_by, 1 FROM entries WHERE id = '{root}';
                INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                    SELECT '{hidden}', '{root}', 'a0', 'main', tree_path || '/{hidden}' FROM placements WHERE entry_id = '{root}';
                CREATE TEMP TABLE seed AS WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < 2000)
                    SELECT n, uuidv7() AS id, 'b' || printf('%08d', n) || '1' AS sort_key FROM numbers;
                INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                    SELECT s.id, 'landingPage', 'main', 'active', e.created_at, e.created_by, 1 FROM seed s JOIN entries e ON e.id = '{root}';
                INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                    SELECT s.id, '{hidden}', s.sort_key, 'main', p.tree_path || '/' || s.id FROM seed s JOIN placements p ON p.entry_id = '{hidden}';
                INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                    SELECT 'main', s.id, 'en', 'landingPage', 'public', json_set(d.doc, '$.id', s.id, '$.sys.title', 'Page ' || s.n, '$.sys.url', '/hidden/p' || s.n, '$.sys.parent', '{hidden}'),
                           d.schema_hash, d.published_at, 'seed', '{hidden}', s.sort_key
                    FROM seed s JOIN published_documents d ON d.entry_id = '{root}' AND d.locale = 'en' AND d.site_id = 'main';
                """));
        }

        var tree = (await host.Query.GetJson("sites/main/tree?depth=2&select=heading")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)tree["next"]);
        Assert.Equal([root, pages[0]], tree["items"]!.AsArray().Select(c => (string?)c!["id"]));
        Assert.False((bool)tree["items"]![1]!["hasChildren"]!);
    }

    [Fact]
    public async Task Unknown_api_paths_and_methods_answer_with_problems()
    {
        // #9: 405 and unknown /api/* paths answered with an empty body.
        await using var host = await Hosts.StartAsync();
        var missing = (await host.Authoring.GetJson("no/such/thing")).Problem(HttpStatusCode.NotFound, "not_found", "endpoint");
        Assert.Contains("/api/authoring/v1/no/such/thing", (string?)missing["detail"], StringComparison.Ordinal);
        (await host.Query.GetJson("nope.json")).Problem(HttpStatusCode.NotFound, "not_found", "endpoint");

        var method = await host.Authoring.SendJsonAsync(HttpMethod.Delete, "meta", null);
        var problem = method.Problem(HttpStatusCode.MethodNotAllowed, "usage", "methodNotAllowed");
        Assert.Equal(405, (int?)problem["status"]);
        Assert.Equal("GET", method.Header("Allow"));
        Assert.Equal("nosniff", method.Header("X-Content-Type-Options"));
        (await host.Query.SendJsonAsync(HttpMethod.Put, "entries", new JsonObject())).Problem(HttpStatusCode.MethodNotAllowed, "usage", "methodNotAllowed");

        // An endpoint's own not-found keeps its reason, and paths outside the APIs are left alone.
        (await host.Authoring.GetJson($"entries/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var outside = await host.Authoring.GetAsync("/elsewhere", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.Empty(await outside.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_move_next_to_imported_sort_keys_works_or_is_a_typed_conflict()
    {
        // #12: a stored sort key ending in '0' (a bulk import's; Aronia never writes one) made a move beside it a 500.
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c");
        async Task KeysAsync(string a, string b)
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.placements SET sort_key = CASE entry_id WHEN '{pages[0]}' THEN '{a}' WHEN '{pages[1]}' THEN '{b}' ELSE 'z' END WHERE entry_id IN ('{pages[0]}', '{pages[1]}', '{pages[2]}'); " +
                $"UPDATE aronia.published_documents d SET sort_key = p.sort_key FROM aronia.placements p WHERE p.entry_id = d.entry_id AND d.entry_id IN ('{pages[0]}', '{pages[1]}', '{pages[2]}')");
        }

        await KeysAsync("a0", "b0");
        (await host.Authoring.PostConfirmed($"entries/{pages[2]}/move", new JsonObject { ["after"] = pages[0], ["before"] = pages[1] })).Expect(HttpStatusCode.OK);
        var order = (await host.Query.GetJson("sites/main/tree?depth=1")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Skip(1).Select(c => (string?)c!["id"]);
        Assert.Equal([pages[0], pages[2], pages[1]], order);

        // Adjacent imported keys ("b" and "b0", nothing sorts between them) leave no room: a typed conflict.
        await KeysAsync("b", "b0");
        (await host.Authoring.PostConfirmed($"entries/{pages[2]}/move", new JsonObject { ["after"] = pages[0], ["before"] = pages[1] }))
            .Problem(HttpStatusCode.Conflict, "conflict", "noRoomBetween");
    }

    [Fact]
    public async Task Mcp_answers_carry_the_security_headers_09_lists()
    {
        // #13: MCP routes sent only nosniff (and only once signed in), though 09 lists CSP and Referrer-Policy.
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddMcp(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Mcp:PerNetwork"] = "1",
        });
        host.RemoteAddress = IPAddress.Parse("203.0.113.9");
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            using var response = await host.Query.SendAsync(request, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
            Assert.Equal("nosniff", string.Join("", response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("default-src 'none'; frame-ancestors 'none'", string.Join("", response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("no-referrer", string.Join("", response.Headers.GetValues("Referrer-Policy")));
        }
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
    }
}
