using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The text snippets are excerpted from, kept with the search document (docs/spec/10-platform.md#search): a snippet is the same
/// with it and without, and it is used only with the document and the fields it was made from.
/// </summary>
public sealed class SearchSnippetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Searches =
    [
        "q=giraffe", "q=giraffe&select=sys", "q=giraffe&select=heading", "q=giraffe&select=heading,body", "q=gir&prefix=true&select=sys", "q=savanna&select=sys", "q=tail&select=sys",
        "q=plains&select=sys", "q=giraffe&limit=2&select=sys", "q=nested&select=sys", "q=router&select=sys", "q=untitled&select=sys",
    ];

    /// <summary>Everything as it is now: a pass over the events could trail them, held back by other tests' transactions.</summary>
    private static Task IndexAsync(AroniaTestHost host) => host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

    private static async Task<JsonObject> SearchAsync(AroniaTestHost host, string query, string? preview = null) =>
        (await host.Query.GetJson("search?site=docs&snippet=true&" + query, preview is null ? null : PreviewTests.With(preview))).Expect(HttpStatusCode.OK).Json;

    private static async Task<List<string>> SearchAllAsync(AroniaTestHost host, string? preview = null)
    {
        var answers = new List<string>();
        foreach (var search in Searches)
        {
            var found = await SearchAsync(host, search, preview);
            Assert.NotEmpty(found["items"]!.AsArray());
            answers.Add(search + "\n" + found["items"]!.ToJsonString());
        }
        return answers;
    }

    private static JsonObject Snippet(JsonObject found, string id) => found["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!["meta"]!["snippet"]!.AsObject();

    /// <summary>The search documents whose text isn't read: it was made from another document than the published one.</summary>
    private static Task<long> UnusedAsync(AroniaTestHost host) => Database.ScalarAsync(host, """
        SELECT count(*) FROM aronia.published_documents d JOIN aronia.search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND coalesce(s.site_id, '') = coalesce(d.site_id, '')
        WHERE s.snippet_etag <> d.etag
        """);

    /// <summary>Whether every kept text is the one C# makes from the document it was made from.</summary>
    private static async Task<bool> KeptMatchesDocumentsAsync(AroniaTestHost host)
    {
        var fields = QueryEngine.SearchFields(host.Services.GetRequiredService<QueryEngine>().Schema);
        await using var db = await TestDb.OpenAsync(host);
        await using var command = db.Command("SELECT d.doc::text, d.type, s.snippet_text FROM aronia.published_documents d JOIN aronia.search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND coalesce(s.site_id, '') = coalesce(d.site_id, '')");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            if (SearchSections.SourceOf(reader.GetString(0), fields, reader.GetString(1)).Text != reader.GetString(2))
            {
                return false;
            }
        }
        return true;
    }

    private static Task ForgetTextsAsync(AroniaTestHost host) => Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_etag = ''");

    /// <summary>Pages with texts of every kind: marks, tags, lists, components in rich text, empty fields, text past what is excerpted from.</summary>
    private static async Task<(string Root, string Guide)> SeedAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home of the giraffe", author));
        var guide = await Entries.CreateAndPublishAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "About the giraffe, \U0001F992 and \uE000marks\uE001.",
            ["body"] = JsonNode.Parse("""
                {"type":"doc","attrs":{"schemaVersion":1},"content":[
                  {"type":"paragraph","content":[{"type":"text","text":"The gi"},{"type":"text","text":"raffe","marks":[{"type":"bold"}]},{"type":"text","text":" is tall."}]},
                  {"type":"paragraph"},
                  {"type":"heading","attrs":{"level":2,"id":"where"},"content":[{"type":"text","text":"Where"}]},
                  {"type":"bulletList","content":[
                    {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"On the savanna, <b>mostly</b>."}]}]},
                    {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Wrap <App> in the router."}]},
                      {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Nested deep."}]}]}]}]}]},
                  {"type":"heading","attrs":{"level":3},"content":[{"type":"text","text":"Tail"}]},
                  {"type":"paragraph","content":[{"type":"text","text":"A line"},{"type":"hardBreak"},{"type":"text","text":"and a tail."}]}]}
                """),
        }));
        await Entries.CreateAndPublishAsync(host, Entries.Article("empty", "Untitled giraffe", author, parent: root, extra: new JsonObject { ["summary"] = "" }));
        await Entries.CreateAndPublishAsync(host, Entries.Article("long", "Long", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "The giraffe of the plains.",
            ["body"] = new JsonObject { ["$markdown"] = string.Join("\n\n", Enumerable.Range(0, 900).Select(i => $"## Part {i}\n\nSome words \U0001F992 about it.")) + "\n\nThe plains end." },
        }));
        await IndexAsync(host);
        return (root, guide);
    }

    [Fact]
    public async Task A_snippet_is_the_same_from_the_kept_text_and_from_the_document()
    {
        await using var host = await Hosts.StartAsync();
        var (_, guide) = await SeedAsync(host);
        Assert.Equal(0, await UnusedAsync(host));
        var kept = await SearchAllAsync(host);
        await ForgetTextsAsync(host);
        Assert.NotEqual(0, await UnusedAsync(host));
        Assert.Equal(await SearchAllAsync(host), kept);

        var section = Snippet(await SearchAsync(host, "q=savanna&select=sys"), guide)["section"]!;
        Assert.Equal("""{"field":"body","index":0,"heading":"Where","level":2,"id":"where"}""", section.ToJsonString());
        // Indexing again brings the texts back.
        await IndexAsync(host);
        Assert.Equal(0, await UnusedAsync(host));
    }

    /// <summary>An offset page's snippets are excerpted like the first page's: from the kept text, from the document, and from drafts.</summary>
    [Fact]
    public async Task Snippets_on_an_offset_page_come_from_the_kept_text_and_from_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var (root, guide) = await SeedAsync(host);
        var kept = await SearchAsync(host, "q=giraffe&limit=2&offset=1&select=sys");
        Assert.Equal(2, kept["items"]!.AsArray().Count);
        Assert.All(kept["items"]!.AsArray(), item =>
        {
            var snippet = item!["meta"]!["snippet"]!;
            Assert.NotEmpty((string)snippet["text"]!);
            Assert.NotEmpty(snippet["matches"]!.AsArray());
        });
        await ForgetTextsAsync(host);
        Assert.Equal(kept.ToJsonString(), (await SearchAsync(host, "q=giraffe&limit=2&offset=1&select=sys")).ToJsonString());

        // Two drafted documents match; a page that skips the first still excerpts the second from its draft.
        (await Cs.PatchAsync(host, root, null, new JsonObject { ["summary"] = "A drafted giraffe." })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, guide, null, new JsonObject { ["summary"] = "A drafted giraffe." })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        var drafted = await SearchAsync(host, "q=drafted&limit=1&offset=1&select=sys", token);
        var hit = Assert.Single(drafted["items"]!.AsArray());
        var draftedSnippet = hit!["meta"]!["snippet"]!;
        Assert.Contains("drafted giraffe", (string)draftedSnippet["text"]!, StringComparison.Ordinal);
        Assert.NotEmpty(draftedSnippet["matches"]!.AsArray());
    }

    /// <summary>The kept text is the one the C# definition makes of the document, on both storages.</summary>
    [Fact]
    public async Task The_kept_text_is_the_one_the_document_makes()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        Assert.True(await KeptMatchesDocumentsAsync(host));
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.search_documents WHERE length(snippet_text) = {SearchSections.SourceLength}"));
    }

    /// <summary>
    /// The words an unfinished one begins are the kept text's own, not the search document's: that has a word split by formatting in
    /// pieces, and words of the title and past what is excerpted from.
    /// </summary>
    [Fact]
    public async Task An_unfinished_word_marks_the_words_of_the_text()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var animals = await Entries.CreateAndPublishAsync(host, Entries.Article("animals", "Oka", author, parent: root, extra: new JsonObject
        {
            ["body"] = JsonNode.Parse("""
                {"type":"doc","attrs":{"schemaVersion":1},"content":[
                  {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Animals"}]},
                  {"type":"paragraph","content":[{"type":"text","text":"The "},{"type":"text","text":"o","marks":[{"type":"bold"}]},{"type":"text","text":"kapi is tall."}]}]}
                """),
        }));
        var many = string.Join(' ', Enumerable.Range(0, 40).Select(i => $"xe{(char)('a' + (i / 26))}{(char)('a' + (i % 26))}"));
        var settings = await Entries.CreateAndPublishAsync(host, Entries.Article("settings", "Manual", author, parent: root, extra: new JsonObject
        {
            ["body"] = new JsonObject { ["$markdown"] = $"## Xenonsettings\n\nChange the xenonsettings here.\n\n{string.Join("\n\n", Enumerable.Repeat("Some words about it.", 1200))}\n\n{many}" },
        }));
        await IndexAsync(host);
        for (var kept = true; ; kept = false)
        {
            // Found by its title: the index has the text's word as "o" and "kapi".
            var split = Snippet(await SearchAsync(host, "q=oka&prefix=true&select=sys"), animals);
            Assert.Single(split["matches"]!.AsArray());
            Assert.Equal("Animals", (string?)split["section"]?["heading"]);
            var cut = Snippet(await SearchAsync(host, "q=xe&prefix=true&select=sys"), settings);
            Assert.Equal(2, cut["matches"]!.AsArray().Count);
            Assert.Equal("Xenonsettings", (string?)cut["section"]?["heading"]);
            if (!kept)
            {
                break;
            }
            Assert.Equal(0, await UnusedAsync(host));
            await ForgetTextsAsync(host);
        }
    }

    /// <summary>Texts put together at random (words split by formatting, code, tags, marks, long ones, empty ones) and words typed at random: each snippet is the same with the kept text and without it.</summary>
    [Fact]
    public async Task Any_snippet_is_the_same_from_the_kept_text_and_from_the_document()
    {
        await using var host = await Hosts.StartAsync();
        var seed = Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED") is { Length: > 0 } given && int.TryParse(given, out var replayed) ? replayed : 354;
        var random = new Random(seed);
        string[] words =
        [
            "giraffe", "giraffes", "Settings", "set", "setting", "the", "then", "Install", "installed", "installing", "running", "run", "don't", "well-known", "e-mail", "kari@example.com",
            "https://example.com/en/settings", "Func<T, bool>", "<App>", "<b>set</b>", "aronia.json", "v1.2.3", "2027", "blåbær", "Ærlig", "\U0001F992", "\uE000set\uE001", "a_b", "C#", "'quoted'", "back\\slash",
        ];
        string Word() => random.Next(12) == 0 ? "se" + (char)('a' + random.Next(26)) + (char)('a' + random.Next(26)) : words[random.Next(words.Length)];
        string Words(int most) => string.Join(' ', Enumerable.Range(0, random.Next(1, most)).Select(_ => Word()));
        JsonArray Inline(int most)
        {
            // Cut anywhere, a word too, and every other piece bold.
            var text = Words(most);
            var pieces = new JsonArray();
            for (var bold = false; text.Length > 0; bold = !bold)
            {
                var length = random.Next(1, Math.Min(text.Length, 60) + 1);
                if (length < text.Length && char.IsLowSurrogate(text[length]))
                {
                    length++;
                }
                var piece = new JsonObject { ["type"] = "text", ["text"] = text[..length] };
                if (bold)
                {
                    piece["marks"] = new JsonArray(new JsonObject { ["type"] = "bold" });
                }
                pieces.Add((JsonNode)piece);
                text = text[length..];
            }
            return pieces;
        }
        JsonObject Block(string type, JsonArray content, int? level = null)
        {
            var block = new JsonObject { ["type"] = type, ["content"] = content };
            if (level is not null)
            {
                block["attrs"] = new JsonObject { ["level"] = level };
            }
            return block;
        }
        JsonObject Paragraph() => Block("paragraph", Inline(25));
        JsonNode Body()
        {
            var content = new JsonArray();
            // One in eight is longer than what is excerpted from.
            for (var blocks = random.Next(8) == 0 ? 400 : random.Next(10); blocks > 0; blocks--)
            {
                content.Add((JsonNode)(random.Next(4) switch
                {
                    0 => Block("heading", Inline(4), random.Next(1, 5)),
                    1 => Block("bulletList", new JsonArray(Block("listItem", new JsonArray(Paragraph())), Block("listItem", new JsonArray(Paragraph())))),
                    _ => Paragraph(),
                }));
            }
            return new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = content };
        }

        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        for (var i = 0; i < 40; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", Words(5), author, parent: root, extra: new JsonObject
            {
                ["summary"] = random.Next(4) switch { 0 => null, 1 => "\uE000\uE001", _ => Words(12) },
                ["body"] = Body(),
            }));
        }
        await IndexAsync(host);
        Assert.Equal(0, await UnusedAsync(host));
        Assert.True(await KeptMatchesDocumentsAsync(host));

        var queries = new HashSet<string>(StringComparer.Ordinal);
        while (queries.Count < 60)
        {
            var word = Word();
            var typed = word[..random.Next(Math.Min(2, word.Length), word.Length + 1)];
            queries.Add($"q={Uri.EscapeDataString(random.Next(3) == 0 ? Word() + " " + typed : typed)}&prefix={(random.Next(4) == 0 ? "false" : "true")}&limit=50&select=sys");
        }
        async Task<List<(string Query, string Id, string Snippet)>> AllAsync()
        {
            var all = new List<(string, string, string)>();
            foreach (var query in queries)
            {
                foreach (var item in (await SearchAsync(host, query))["items"]!.AsArray())
                {
                    all.Add((query, (string)item!["id"]!, item["meta"]!["snippet"]?.ToJsonString() ?? "null"));
                }
            }
            return all;
        }
        var kept = await AllAsync();
        await ForgetTextsAsync(host);
        var made = await AllAsync();
        Assert.Equal(made.Count, kept.Count);
        var differ = made.Zip(kept).Where(p => p.First != p.Second).ToList();
        Assert.True(differ.Count == 0, $"Seed {seed}: {differ.Count} of {made.Count} snippets differ, first {differ.FirstOrDefault()}");
        Assert.True(made.Count > 300, $"Only {made.Count} snippets were compared.");
        Assert.True(made.Count(m => m.Snippet.Contains("\"section\"", StringComparison.Ordinal)) > 50, "Hardly any snippet was in a section.");
    }

    /// <summary>A document nested deeper than JSON readers go by default doesn't keep the rest of the site out of the index.</summary>
    [Fact]
    public async Task A_document_however_deep_is_indexed()
    {
        await using var host = await Hosts.StartAsync();
        var (root, guide) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        JsonNode deep = JsonNode.Parse("""{"type":"paragraph","content":[{"type":"text","text":"An okapi below."}]}""")!;
        for (var i = 0; i < 150; i++)
        {
            deep = new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(deep) };
        }
        var body = new JsonObject { ["type"] = "doc", ["content"] = new JsonArray(deep) }.ToJsonString();
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,body}', $1::jsonb) WHERE entry_id = $2",
            "UPDATE published_documents SET doc = json_set(doc, '$.fields.body', json($1)) WHERE entry_id = $2"), body, Guid.Parse(guide));
        var later = await Entries.CreateAndPublishAsync(host, Entries.Article("later", "Later", author, parent: root, extra: new JsonObject { ["summary"] = "A zebra." }));
        await IndexAsync(host);
        Assert.Contains("zebra", (string?)Snippet(await SearchAsync(host, "q=zebra&select=sys"), later)["text"], StringComparison.Ordinal);
        Assert.Contains("okapi below", await Database.ScalarTextAsync(host, "SELECT snippet_text FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(guide)), StringComparison.Ordinal);
    }

    /// <summary>One deeper than Aronia writes, put there by other means, is left without a text; every other entry is indexed.</summary>
    [Fact]
    public async Task A_document_too_deep_to_read_keeps_no_other_out_of_the_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite refuses to store JSON this deep.");
        await using var host = await Hosts.StartAsync();
        var (root, guide) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        const int Depth = 1100;
        var body = """{"type":"doc","content":[""" + string.Concat(Enumerable.Repeat("""{"type":"blockquote","content":[""", Depth)) + string.Concat(Enumerable.Repeat("]}", Depth)) + "]}";
        await Database.ExecuteAsync(host,
            "UPDATE aronia.published_documents SET doc = jsonb_set(jsonb_set(doc, '{fields,body}', $1::jsonb), '{sys,title}', '\"Zebradeeptitle\"') WHERE entry_id = $2",
            body, Guid.Parse(guide));
        var later = await Entries.CreateAndPublishAsync(host, Entries.Article("later", "Later", author, parent: root, extra: new JsonObject { ["summary"] = "A zebra." }));
        await IndexAsync(host);
        Assert.Contains("zebra", (string?)Snippet(await SearchAsync(host, "q=zebra&select=sys"), later)["text"], StringComparison.Ordinal);
        Assert.Equal(1, await UnusedAsync(host));
        // The document couldn't be parsed, but its title from head is still indexed.
        var found = (await SearchAsync(host, "q=Zebradeeptitle&select=sys"))["items"]!.AsArray();
        Assert.Equal([guide], [.. found.Select(i => (string)i!["id"]!)]);
    }

    [Fact]
    public async Task A_document_changing_during_indexing_is_reread_before_its_text_is_written()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite reads and writes an index batch in one single-writer transaction, so a document cannot change between them.");
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("reread", "Reread page", author, extra: new JsonObject { ["summary"] = "Zebrabeforechange" }));
        await IndexAsync(host);
        Assert.Equal([article], [.. (await SearchAsync(host, "q=Zebrabeforechange&select=sys"))["items"]!.AsArray().Select(i => (string)i!["id"]!)]);
        var store = (PostgresQueryStore)host.Services.GetRequiredService<IStorage>().Query;
        var changes = 0;
        store.AfterPublishedRead = async () =>
        {
            if (Interlocked.Exchange(ref changes, 1) == 0)
            {
                await Database.ExecuteAsync(host,
                    "UPDATE aronia.published_documents SET etag = etag || '-changed', doc = jsonb_set(doc, '{fields,summary}', to_jsonb($1::text)) WHERE entry_id = $2",
                    "Zebranewafterchange", Guid.Parse(article));
            }
        };
        try
        {
            await IndexAsync(host);
        }
        finally
        {
            store.AfterPublishedRead = null;
        }
        Assert.Equal([article], [.. (await SearchAsync(host, "q=Zebranewafterchange&select=sys"))["items"]!.AsArray().Select(i => (string)i!["id"]!)]);
        Assert.Contains("Zebranewafterchange", (string?)Snippet(await SearchAsync(host, "q=Zebranewafterchange&select=sys"), article)["text"], StringComparison.Ordinal);
        Assert.Empty((await SearchAsync(host, "q=Zebrabeforechange"))["items"]!.AsArray());
    }

    [Fact]
    public async Task A_new_document_changing_during_indexing_still_gets_a_row_and_is_reread()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite reads and writes an index batch in one single-writer transaction.");
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("newchanging", "New changing", author, extra: new JsonObject { ["summary"] = "Zebraoldnew" }));
        await Database.ExecuteAsync(host, "DELETE FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(article));
        var store = (PostgresQueryStore)host.Services.GetRequiredService<IStorage>().Query;
        var changes = 0;
        store.AfterPublishedRead = async () =>
        {
            if (Interlocked.Exchange(ref changes, 1) == 0)
            {
                await Database.ExecuteAsync(host,
                    "UPDATE aronia.published_documents SET etag = etag || '-changed', doc = jsonb_set(doc, '{fields,summary}', to_jsonb($1::text)) WHERE entry_id = $2",
                    "Zebraafternew", Guid.Parse(article));
            }
        };
        try
        {
            await IndexAsync(host);
        }
        finally
        {
            store.AfterPublishedRead = null;
        }
        Assert.Equal([article], [.. (await SearchAsync(host, "q=Zebraafternew&select=sys"))["items"]!.AsArray().Select(i => (string)i!["id"]!)]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1 AND snippet_etag = ''", Guid.Parse(article)));
    }

    [Fact]
    public async Task A_document_that_keeps_changing_keeps_its_existing_tsv_and_clears_only_snippets_or_gets_a_title_row()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite reads and writes an index batch in one single-writer transaction.");
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("churn", "Churn title", author, parent: root, extra: new JsonObject { ["summary"] = "Zebraoriginal" }));
        var bare = await Entries.CreateAndPublishAsync(host, Entries.Article("barechurn", "Bare churn title", author, parent: root, extra: new JsonObject { ["summary"] = "Zebrabare" }));
        await IndexAsync(host);
        await Database.ExecuteAsync(host, "DELETE FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(bare));
        var store = (PostgresQueryStore)host.Services.GetRequiredService<IStorage>().Query;
        var changes = 0;
        store.AfterPublishedRead = async () =>
        {
            var n = Interlocked.Increment(ref changes);
            await Database.ExecuteAsync(host,
                "UPDATE aronia.published_documents SET etag = etag || '-' || $1::text, doc = jsonb_set(doc, '{fields,summary}', to_jsonb($2::text)) WHERE entry_id = ANY($3)",
                n.ToString(System.Globalization.CultureInfo.InvariantCulture), "Zebrachurn" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), new[] { Guid.Parse(article), Guid.Parse(bare) });
        };
        try
        {
            await IndexAsync(host);
        }
        finally
        {
            store.AfterPublishedRead = null;
        }
        // The existing row kept its tsv and words; only snippets were cleared.
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1 AND tsv @@ websearch_to_tsquery('english', 'Zebraoriginal') AND words @@ to_tsquery('simple', 'Zebraoriginal') AND snippet_etag = '' AND snippet_text = ''",
            Guid.Parse(article)));
        // The entry that had no row got a title row from head, so it is still found.
        Assert.Equal([bare], [.. (await SearchAsync(host, "q=Bare&select=sys"))["items"]!.AsArray().Select(i => (string)i!["id"]!)]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.search_documents WHERE entry_id = $1 AND tsv @@ websearch_to_tsquery('english', 'Bare') AND snippet_etag = ''",
            Guid.Parse(bare)));
    }

    [Fact]
    public async Task A_draft_changing_during_indexing_is_reread_for_the_draft_search_documents()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite reads and writes an index batch in one single-writer transaction.");
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("draftchanging", "Draft changing", author, extra: new JsonObject { ["summary"] = "Zebradraftbefore" }));
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "Zebradraftmid" })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        var store = (PostgresQueryStore)host.Services.GetRequiredService<IStorage>().Query;
        var changes = 0;
        store.AfterDraftRead = async () =>
        {
            if (Interlocked.Exchange(ref changes, 1) == 0)
            {
                await Database.ExecuteAsync(host,
                    "UPDATE aronia.draft_documents SET etag = etag || '-changed', doc = jsonb_set(doc, '{fields,summary}', to_jsonb($1::text)) WHERE entry_id = $2 AND NOT tombstone",
                    "Zebradraftafter", Guid.Parse(article));
            }
        };
        try
        {
            await IndexAsync(host);
        }
        finally
        {
            store.AfterDraftRead = null;
        }
        var found = (await host.Authoring.GetJson("entries/search?q=Zebradraftafter")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([article], [.. found["items"]!.AsArray().Select(i => (string)i!["entry"]!["id"]!)]);
    }

    [Fact]
    public async Task A_page_without_a_search_document_is_outdated()
    {
        await using var host = await Hosts.StartAsync();
        var (_, guide) = await SeedAsync(host);
        var store = host.Services.GetRequiredService<IStorage>().Query;
        Assert.Empty(await store.FindOutdatedSnippetTextsAsync([Guid.Parse(guide)], Ct));
        await Database.ExecuteAsync(host, "DELETE FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(guide));
        Assert.Equal([Guid.Parse(guide)], await store.FindOutdatedSnippetTextsAsync([Guid.Parse(guide)], Ct));
    }

    [Fact]
    public async Task A_snippet_never_shows_what_the_published_document_no_longer_says()
    {
        await using var host = await Hosts.StartAsync();
        var (_, guide) = await SeedAsync(host);
        (await Cs.PatchAsync(host, guide, null, new JsonObject { ["summary"] = "Withdrawn.", ["body"] = new JsonObject { ["$markdown"] = "Nothing here." } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{guide}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        // The index trails publishing, so the old words still find the page, but its snippet is what it says now.
        Assert.Equal(1, await UnusedAsync(host));
        Assert.StartsWith("Withdrawn. Nothing here", (string?)Snippet(await SearchAsync(host, "q=savanna&select=sys"), guide)["text"], StringComparison.Ordinal);
        await IndexAsync(host);
        Assert.Empty((await SearchAsync(host, "q=savanna"))["items"]!.AsArray());
        Assert.StartsWith("Withdrawn. Nothing here", (string?)Snippet(await SearchAsync(host, "q=withdrawn&select=sys"), guide)["text"], StringComparison.Ordinal);
        Assert.Equal(0, await UnusedAsync(host));
    }

    [Fact]
    public async Task A_plain_only_type_makes_a_fallback_snippet_from_the_searchable_fields_the_selection_omitted()
    {
        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "body").Remove("searchable"));
        await using var host = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("plain", "Plain page", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = "Zebraplainold" } }),
        }));
        await IndexAsync(host);
        (await Cs.PatchAsync(host, page, null, new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = "Zebraplainnew" } }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        // The old index still matches the old label, but the snippet is made from the document as published now; the selection
        // omits the link list, so the fallback document is cut to its searchable top-level fields (links) instead.
        var found = (await host.Query.GetJson("search?site=main&type=landingPage&q=Zebraplainold&snippet=true&select=sys")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("Zebraplainnew", (string?)Assert.Single(found["items"]!.AsArray())!["meta"]!["snippet"]!["text"], StringComparison.Ordinal);
        EditedModel.Use(_ => { });
    }

    /// <summary>A field given a visibility isn't searched, so a text kept from before (it was indexed by an older model) isn't excerpted from.</summary>
    [Fact]
    public async Task A_text_made_from_other_fields_isnt_used()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var fields = QueryEngine.SearchFields(engine.Schema);
        var fewer = fields.WithoutField("article", "body");
        var store = host.Services.GetRequiredService<IStorage>().Query;
        async Task<string> SnippetAsync(SearchRules by, DocumentFieldCut? cut) =>
            Assert.Single((await store.SearchAsync(new SearchQuery(ReadSource.Published, "docs", "en", ["article"], "savanna", [Reader.PublicVisibility], 10, by) { Snippet = true, Cut = cut }, Ct)).Items).Snippet!;
        var titles = SelectParser.Parse("sys").CutFields(engine.Schema, [engine.Schema.FindType("article")!], Reader.Anonymous);
        foreach (var cut in new[] { null, titles })
        {
            Assert.Contains("savanna", await SnippetAsync(fields, cut), StringComparison.Ordinal);
            var without = await SnippetAsync(fewer, cut);
            Assert.StartsWith("About the giraffe", without, StringComparison.Ordinal);
            Assert.DoesNotContain("savanna", without, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_page_that_moves_with_the_one_above_it_keeps_its_text()
    {
        await using var host = await Hosts.StartAsync();
        var (root, guide) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var below = await Entries.CreateAndPublishAsync(host, Entries.Article("below", "Below", author, parent: section, extra: new JsonObject { ["summary"] = "A zebra." }));
        await IndexAsync(host);
        (await Cs.PatchAsync(host, section, null, new JsonObject { ["slug"] = "part" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

        // Only the page that was published waits for the indexer.
        Assert.Equal(1, await UnusedAsync(host));
        var found = await SearchAsync(host, "q=zebra&select=sys");
        Assert.Equal("/en/part/below", (string?)found["items"]![0]!["sys"]!["url"]);
        Assert.Contains("zebra", (string?)Snippet(found, below)["text"], StringComparison.Ordinal);
        Assert.NotEqual(guide, below);
    }

    /// <summary>A page whose text the move had to leave (the indexer was writing it) is indexed again after the move; the others that moved with it aren't.</summary>
    [Fact]
    public async Task A_moved_page_that_lost_its_text_gets_it_back()
    {
        await using var host = await Hosts.StartAsync();
        var (root, _) = await SeedAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola"));
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var lost = await Entries.CreateAndPublishAsync(host, Entries.Article("lost", "Lost", author, parent: section, extra: new JsonObject { ["summary"] = "A zebra." }));
        var other = await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other", author, parent: section));
        var indexer = host.Services.GetRequiredService<SearchIndexer>();
        await host.WaitForEventsAsync(Ct);
        await indexer.RunAsync(Ct);
        Assert.Equal(0, await UnusedAsync(host));

        (await Cs.PatchAsync(host, section, null, new JsonObject { ["slug"] = "part" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{section}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_etag = 'before' WHERE entry_id = $1", Guid.Parse(lost));
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_fields = 'untouched' WHERE entry_id = $1", Guid.Parse(other));
        await host.WaitForEventsAsync(Ct);
        await indexer.RunAsync(Ct);

        Assert.Equal(0, await UnusedAsync(host));
        Assert.Equal("untouched", await Database.ScalarTextAsync(host, "SELECT snippet_fields FROM aronia.search_documents WHERE entry_id = $1", Guid.Parse(other)));
    }

    [Fact]
    public async Task A_preview_and_the_authoring_search_excerpt_drafts_as_they_are()
    {
        await using var host = await Hosts.StartAsync();
        var (_, guide) = await SeedAsync(host);
        (await Cs.PatchAsync(host, guide, null, new JsonObject { ["summary"] = "A drafted giraffe." })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);

        // The drafted page from its draft; the others as published, from their kept texts and without them.
        var kept = await SearchAllAsync(host, token);
        Assert.Contains("drafted giraffe.", (string?)Snippet(await SearchAsync(host, "q=giraffe&select=sys", token), guide)["text"], StringComparison.Ordinal);
        Assert.Contains("About the giraffe", (string?)Snippet(await SearchAsync(host, "q=giraffe&select=sys"), guide)["text"], StringComparison.Ordinal);
        async Task<string> AuthoringAsync() => (await host.Authoring.GetJson("entries/search?q=giraffe")).Expect(HttpStatusCode.OK).Json["items"]!.ToJsonString();
        var authoring = await AuthoringAsync();
        Assert.Contains("drafted ", authoring, StringComparison.Ordinal);
        await ForgetTextsAsync(host);
        Assert.Equal(await SearchAllAsync(host, token), kept);
        Assert.Equal(await AuthoringAsync(), authoring);
    }

    /// <summary>The upgrade: search documents from before the texts were kept are searched as before, and the indexer's next pass builds them again.</summary>
    [Fact]
    public async Task Search_documents_from_before_have_their_texts_after_the_next_pass()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var kept = await SearchAllAsync(host);
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_text = NULL, snippet_outline = NULL, snippet_etag = NULL, snippet_fields = NULL" + TestDb.Either(", snippet_tags = NULL, snippet_words = NULL", ""));
        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_keys WHERE name = 'search.fts'");
        Assert.Equal(await SearchAllAsync(host), kept);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE snippet_text IS NULL OR snippet_outline IS NULL OR snippet_fields IS NULL"));
        Assert.Equal(0, await UnusedAsync(host));
        Assert.Equal(await SearchAllAsync(host), kept);
    }
}
