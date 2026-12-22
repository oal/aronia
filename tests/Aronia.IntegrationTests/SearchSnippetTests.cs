using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>The text is made in two places, C# for the index and SQL for a document without one there: they are the same.</summary>
    [Fact]
    public async Task The_kept_text_is_the_one_postgres_makes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres makes the text in SQL too; SQLite has one way to make it.");
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var fields = QueryEngine.SearchFields(host.Services.GetRequiredService<QueryEngine>().Schema);
        var differ = await Database.ScalarAsync(host, $"""
            SELECT count(*) FROM aronia.published_documents d JOIN aronia.search_documents s USING (entry_id, locale)
            WHERE s.snippet_text IS DISTINCT FROM translate(left({Postgres.SearchSql.SnippetText(fields)}, {SearchSections.SourceLength}), E'\uE000\uE001', '')
            """);
        Assert.Equal(0, differ);
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.search_documents WHERE length(snippet_text) = {SearchSections.SourceLength}"));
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

    /// <summary>A field given a visibility isn't searched, so a text kept from before (it was indexed by an older model) isn't excerpted from.</summary>
    [Fact]
    public async Task A_text_made_from_other_fields_isnt_used()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var fields = QueryEngine.SearchFields(engine.Schema);
        var fewer = fields.ToDictionary(f => f.Key, f => (IReadOnlyList<SearchField>)[.. f.Value.Where(x => x.Key != "body")], StringComparer.Ordinal);
        var store = host.Services.GetRequiredService<IStorage>().Query;
        async Task<string> SnippetAsync(IReadOnlyDictionary<string, IReadOnlyList<SearchField>> by, DocumentFieldCut? cut) =>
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
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_text = NULL, snippet_outline = NULL, snippet_etag = NULL, snippet_fields = NULL");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_keys WHERE name = 'search.fts'");
        Assert.Equal(await SearchAllAsync(host), kept);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE snippet_text IS NULL OR snippet_outline IS NULL OR snippet_fields IS NULL"));
        Assert.Equal(0, await UnusedAsync(host));
        Assert.Equal(await SearchAllAsync(host), kept);
    }
}
