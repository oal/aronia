using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The verifier's findings against the fixes before v1 (docs/perf/v1-readiness.md#open-findings).</summary>
public sealed class PreV1VerifierFixTests
{
    /// <summary>A document of <paramref name="count"/> paragraphs of one text node each: 1 + 2 × count nodes.</summary>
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

    private static JsonObject Faq(params int[] answers) => new()
    {
        ["type"] = "faq",
        ["fields"] = new JsonObject
        {
            ["items"] = new JsonArray([.. answers.Select((paragraphs, i) => (JsonNode)new JsonObject
            {
                ["type"] = "faqItem",
                ["fields"] = new JsonObject { ["question"] = $"Q{i}?", ["answer"] = Paragraphs(paragraphs) },
            })]),
        },
    };

    private static Dictionary<string, string?> Limit(int nodes) => new() { ["Aronia:RichText:MaxNodes"] = nodes.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    private static string Pointer(JsonObject problem) => (string)Assert.Single(problem["errors"]!.AsArray())!["pointer"]!;

    [Fact]
    public async Task The_rich_text_node_limit_is_the_parts_so_nested_components_dont_multiply_it()
    {
        // The limit was per rich-text value, so 100 faqs of 10 items with an answer at the limit each passed: 200 000+
        // nodes in one write. It now bounds the part: an article's variant holds its body and every answer in its sections.
        await using var host = await Hosts.StartAsync(Limit(201));
        var (author, root) = await Entries.DocsRootAsync(host);

        // Body 101 nodes, answers 25 + 25 + 25 + 27: 203, refused at the answer that runs out of nodes.
        var over = (await host.Authoring.PostJson("entries", Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["body"] = Paragraphs(50),
            ["sections"] = new JsonArray(Faq(12, 12), Faq(12, 13)),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/sections/1/fields/items/1/fields/answer", Pointer(over));
        Assert.Contains("past 201 nodes", (string?)over["detail"], StringComparison.Ordinal);

        // The verifier's shape: many components, each answer well within the limit on its own (21 nodes). The empty body
        // and nine answers fit (190); the tenth doesn't.
        var many = (await host.Authoring.PostJson("entries", Entries.Article("many", "Many", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray([.. Enumerable.Range(0, 100).Select(_ => (JsonNode)Faq([.. Enumerable.Repeat(10, 10)]))]),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/sections/0/fields/items/9/fields/answer", Pointer(many));

        // 201 exactly is the limit.
        (await host.Authoring.PostJson("entries", Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["body"] = Paragraphs(50),
            ["sections"] = new JsonArray(Faq(12, 12), Faq(12, 12)),
        }))).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Successive_patches_cant_grow_a_part_past_the_rich_text_node_limit()
    {
        await using var host = await Hosts.StartAsync(Limit(201));
        var (author, root) = await Entries.DocsRootAsync(host);
        var created = (await host.Authoring.PostJson("entries", Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["body"] = Paragraphs(50),
            ["sections"] = new JsonArray(Faq(12, 12), Faq(12, 12)),
        }))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        var sections = created["entry"]!["fields"]!["sections"]!.AsArray();
        var faq = (string)sections[0]!["key"]!;
        var item = (string)sections[0]!["fields"]!["items"]![0]!["key"]!;
        var answer = $"sections[k:{faq}].items[k:{item}].answer";
        Task<Reply> Set(string path, JsonNode value) => host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { [path] = value } });

        // At the limit, a write without rich text goes through, and one answer growing by a paragraph doesn't.
        (await Set("heading", "Guide, again")).Expect(HttpStatusCode.OK);
        var grown = (await Set(answer, Paragraphs(13))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/sections/0/fields/items/0/fields/answer", Pointer(grown));

        // What a write replaces is freed: a shorter body makes room for the longer answer.
        (await Set("body", Paragraphs(49))).Expect(HttpStatusCode.OK);
        (await Set(answer, Paragraphs(13))).Expect(HttpStatusCode.OK);

        // A new component brings its own rich text: an empty answer is one node more than the part has room for.
        var list = (JsonArray)(await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["fields"]!["sections"]!.DeepClone();
        list.Add(Faq(0));
        var added = (await Set("sections", list)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/sections/2/fields/items/0/fields/answer", Pointer(added));

        // Markdown gets what is left once the rest of the part is counted (201 − 102 for the sections): 98 headings and
        // the document fit, 99 don't, and the conversion stops there.
        (await Set("body", new JsonObject { ["$markdown"] = string.Concat(Enumerable.Repeat("#\n", 98)) })).Expect(HttpStatusCode.OK);
        var markdown = (await Set("body", new JsonObject { ["$markdown"] = string.Concat(Enumerable.Repeat("#\n", 99)) }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/$markdown", Pointer(markdown));
    }

    [Fact]
    public async Task Publishing_a_merge_checks_the_parts_rich_text_node_limit()
    {
        // A field-level merge puts together fields two drafts each kept within the limit: publishing checks the result.
        await using var host = await Hosts.StartAsync(Limit(201));
        var (author, root) = await Entries.DocsRootAsync(host);
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject { ["body"] = Paragraphs(10) }));
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, id, cs, new JsonObject { ["body"] = Paragraphs(90) })).Expect(HttpStatusCode.OK);

        // The shared draft adds sections (50 nodes) and publishes: 21 + 50.
        (await Cs.PatchAsync(host, id, null, new JsonObject { ["sections"] = new JsonArray(Faq(12, 12)) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // The changeset's body (181) over the published sections (50): 231.
        var problem = (await host.Authoring.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/sections/0/fields/items/0/fields/answer", Pointer(problem));
        Assert.Contains("past 201 rich-text nodes", (string?)problem["detail"], StringComparison.Ordinal);
    }

    /// <summary>
    /// Seeds <paramref name="parents"/> live pages under <paramref name="root"/>, each with <paramref name="children"/> live
    /// pages, straight into the tables (as the large-content harness does): sort keys follow their numbers.
    /// </summary>
    internal static async Task SeedTreeAsync(AroniaTestHost host, string root, int parents, int children)
    {
        static string Document(string id, string n, string parent) => $"""
            jsonb_build_object('id', {id}, 'type', 'landingPage', 'locale', 'en',
                'sys', jsonb_build_object('site', 'main', 'version', {id}, 'status', 'published', 'title', 'Page ' || {n}, 'url', '/p' || {id},
                    'createdAt', '2027-01-01T00:00:00Z', 'updatedAt', '2027-01-01T00:00:00Z', 'publishedAt', '2027-01-01T00:00:00Z',
                    'firstPublishedAt', '2027-01-01T00:00:00Z', 'parent', {parent}, 'requestedLocale', 'en'),
                'fields', jsonb_build_object('slug', 'p' || {id}, 'heading', 'Page ' || {n}))
            """;
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new Npgsql.NpgsqlCommand($"""
            SET search_path = aronia;
            CREATE TEMP TABLE seed_p AS SELECT n, uuidv7() AS id FROM generate_series(1, {parents}) AS n;
            CREATE TEMP TABLE seed_c AS SELECT c.n, uuidv7() AS id, p.id AS parent, p.n AS pn FROM seed_p p, generate_series(1, {children}) AS c(n);
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by, revision)
                SELECT id, 'landingPage', 'main', 'active', now(), (SELECT created_by FROM entries WHERE id = '{root}'), 1 FROM (SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c) s;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT id, '{root}', 'b' || lpad(n::text, 8, '0') || '1', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{root}') || '/' || id FROM seed_p;
            INSERT INTO placements (entry_id, parent_id, sort_key, site_id, tree_path)
                SELECT id, parent, 'b' || lpad(n::text, 8, '0') || '1', 'main', (SELECT tree_path FROM placements WHERE entry_id = '{root}') || '/' || parent || '/' || id FROM seed_c;
            INSERT INTO published_documents (site_id, entry_id, locale, type, visibility, doc, schema_hash, published_at, etag, parent_id, sort_key)
                SELECT 'main', s.id, 'en', 'landingPage', 'public', s.doc, (SELECT schema_hash FROM published_documents WHERE entry_id = '{root}' LIMIT 1), now(), md5(s.id::text),
                       s.parent, 'b' || lpad(s.n::text, 8, '0') || '1'
                FROM (SELECT id, n, '{root}'::uuid AS parent, {Document("id", "n", $"'{root}'")} AS doc FROM seed_p
                      UNION ALL SELECT id, n, parent, {Document("id", "pn || '.' || n", "parent")} AS doc FROM seed_c) s;
            {BulkSeeds.PublishedParts("SELECT id FROM seed_p UNION ALL SELECT id FROM seed_c", root.ToString())}
            ANALYZE placements;
            ANALYZE published_documents;
            """, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
