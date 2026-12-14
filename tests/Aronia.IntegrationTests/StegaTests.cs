using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Stega marks in the Query API (M17-A, docs/spec/06-api.md#stega-marks, 07-frontend.md#stega): a preview token with
/// <c>Aronia-Stega: 1</c> gets the text a person reads marked with its field's address over REST, <c>batch</c> and
/// GraphQL; published reads, a preview without the header and a host with <c>Aronia:Preview:Stega=false</c> never do;
/// cleaning a marked answer gives the unmarked one back.
/// </summary>
public sealed class StegaTests
{
    private static readonly Guid Article = SampleContent.Id("autumn-layering");
    private static readonly Guid Author = SampleContent.Id("ingrid");

    private static Action<HttpRequestMessage> Marked(string? token) => r =>
    {
        if (token is not null)
        {
            PreviewTests.With(token)(r);
        }
        r.Headers.Add("Aronia-Stega", "1");
    };

    private static string Addr(Guid entry, string path) => $"{entry}:en:{path}";

    /// <summary>Every string in a JSON value without its marks, and whether any had one.</summary>
    private static JsonNode? Clean(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Clean(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Clean)]),
        JsonValue v when v.TryGetValue<string>(out var s) => Stega.Clean(s),
        _ => node?.DeepClone(),
    };

    private static int CountMarks(JsonNode? node) => node switch
    {
        JsonObject o => o.Sum(p => CountMarks(p.Value)),
        JsonArray a => a.Sum(CountMarks),
        JsonValue v when v.TryGetValue<string>(out var s) => Stega.Split(s).Count(x => x.Address is not null),
        _ => 0,
    };

    [Fact]
    public async Task A_preview_read_that_asks_gets_readable_text_marked_and_nothing_else()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var path = "sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes";

        var reply = (await host.Query.GetJson(path, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Stega"));
        Assert.Contains("Aronia-Stega", reply.Header("Vary")!, StringComparison.Ordinal);
        var fields = reply.Json["entry"]!["fields"]!;
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)fields["heading"]!));
        Assert.Equal(Addr(Article, "summary"), Stega.Decode((string)fields["summary"]!));
        Assert.Equal(Addr(Article, "seo.title"), Stega.Decode((string)fields["seo"]!["title"]!));
        Assert.Equal(Addr(Article, "sections[k:start].headline"), Stega.Decode((string)fields["sections"]![0]!["fields"]!["headline"]!));
        Assert.Equal(Addr(Article, "sections[k:tester].attribution"), Stega.Decode((string)fields["sections"]![1]!["fields"]!["attribution"]!));
        // Rich text: the first text node of each top-level block, its mark before the text (a block's mark); a plain
        // value's mark comes after it.
        var firstText = (string)fields["body"]!["content"]![0]!["content"]![0]!["text"]!;
        Assert.Equal(Addr(Article, "body"), Stega.Decode(firstText));
        Assert.StartsWith(Stega.Encode(Addr(Article, "body")), firstText, StringComparison.Ordinal);
        Assert.EndsWith(Stega.Encode(Addr(Article, "heading")), (string)fields["heading"]!, StringComparison.Ordinal);
        // Never: slugs, enums, dates, references, sys, keys.
        Assert.Equal("layering-for-autumn-hikes", (string?)fields["slug"]);
        Assert.Equal("guide", (string?)fields["kind"]);
        Assert.Equal("2027-03-02", (string?)fields["publishedOn"]);
        Assert.Equal("start", (string?)fields["sections"]![0]!["key"]);
        Assert.Equal(0, CountMarks(fields["author"]) + CountMarks(fields["tags"]) + CountMarks(reply.Json["entry"]!["sys"]) + CountMarks(reply.Json["breadcrumbs"]));

        // Cleaning the marked answer gives the unmarked one back (the ETag aside).
        var plain = (await host.Query.GetJson(path, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.Null(plain.Header("Aronia-Stega"));
        Assert.Equal(0, CountMarks(plain.Json));
        Assert.True(JsonNode.DeepEquals(plain.Json, Clean(reply.Json)), $"{plain.Json.ToJsonString()}\n{Clean(reply.Json)!.ToJsonString()}");
    }

    [Fact]
    public async Task An_expanded_reference_carries_its_own_entrys_addresses()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var reply = (await host.Query.GetJson($"entries/{Article}?site=main&select=heading,author{{name,bio,email}}", Marked(token))).Expect(HttpStatusCode.OK);
        var author = reply.Json["fields"]!["author"]!;
        Assert.Equal(Addr(Author, "name"), Stega.Decode((string)author["fields"]!["name"]!));
        Assert.Equal(Addr(Author, "bio"), Stega.Decode((string)author["fields"]!["bio"]!));

        // A keyed list of objects is addressed by key, inside a component too.
        var article = (await host.Query.GetJson($"entries/{Article}?site=main&select=factBox", Marked(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Addr(Article, "factBox.facts[k:base].text"), Stega.Decode((string)article["fields"]!["factBox"]!["fields"]!["facts"]![0]!["fields"]!["text"]!));
        // A keyed singleton's (a menu's) nested label maps to its field.
        var menu = (await host.Query.GetJson("sites/main/singletons/menu?key=main", Marked(token))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal($"{SampleContent.Id("main-menu")}:en:items[k:journal].label", Stega.Decode((string)menu["fields"]!["items"]![0]!["fields"]!["label"]!));
    }

    [Fact]
    public async Task Published_reads_and_previews_that_dont_ask_are_never_marked()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        foreach (var reply in new[]
        {
            await host.Query.GetJson("sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes", Marked(null)),
            await host.Query.GetJson("entries?site=main&type=article&select=heading,summary", Marked(null)),
            await host.Query.GetJson("sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes", PreviewTests.With(token)),
            await host.Query.GetJson("sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes", r => { PreviewTests.With(token)(r); r.Headers.Add("Aronia-Stega", "yes"); }),
        })
        {
            reply.Expect(HttpStatusCode.OK);
            Assert.Equal(0, CountMarks(reply.Json));
            Assert.Null(reply.Header("Aronia-Stega"));
            Assert.DoesNotContain("Aronia-Stega", reply.Header("Vary") ?? "", StringComparison.Ordinal);
        }
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = $"{{ entry(id: \"{Article}\") {{ ... on Article {{ heading author {{ name }} }} }} }}" }, Marked(null)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(0, CountMarks(graphql.Json));
        Assert.Null(graphql.Header("Aronia-Stega"));
    }

    [Fact]
    public async Task Batch_and_graphql_mark_the_same_values_as_rest()
    {
        await using var host = await SampleContent.StartAsync();
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var batch = new JsonObject
        {
            ["page"] = new JsonObject { ["resolve"] = new JsonObject { ["site"] = "main", ["path"] = "/journal/2027/layering-for-autumn-hikes" } },
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "main", ["type"] = "article", ["select"] = "heading" } },
        };
        var reply = (await host.Query.PostJson("batch", batch, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", reply.Header("Aronia-Stega"));
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)reply.Json["page"]!["entry"]!["fields"]!["heading"]!));
        Assert.All(reply.Json["list"]!["items"]!.AsArray(), item => Assert.Equal($"{item!["id"]}:en:heading", Stega.Decode((string)item["fields"]!["heading"]!)));

        var query = $$"""{ entry(id: "{{Article}}", locale: "en") { ... on Article { heading slug kind author { name } tags { label } } } }""";
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = query }, Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal("on", graphql.Header("Aronia-Stega"));
        Assert.Contains("Aronia-Stega", graphql.Header("Vary")!, StringComparison.Ordinal);
        var entry = graphql.Json["data"]!["entry"]!;
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)entry["heading"]!));
        Assert.Equal(Addr(Author, "name"), Stega.Decode((string)entry["author"]!["name"]!));
        Assert.Equal(Addr(SampleContent.Id("hiking"), "label"), Stega.Decode((string)entry["tags"]![0]!["label"]!));
        Assert.Equal("layering-for-autumn-hikes", (string?)entry["slug"]);
        var plain = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = query }, PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.True(JsonNode.DeepEquals(plain.Json["data"], Clean(graphql.Json["data"])));
    }

    [Fact]
    public async Task A_host_with_stega_off_ignores_the_header()
    {
        await using var host = await SampleContent.StartAsync(new Dictionary<string, string?> { ["Aronia:Preview:Stega"] = "false" });
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var reply = (await host.Query.GetJson("sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes", Marked(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, CountMarks(reply.Json));
        Assert.Null(reply.Header("Aronia-Stega"));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The M17-A verifier's findings: what is never marked, on the test model's field kinds and every read surface
    // -----------------------------------------------------------------------------------------------------------------

    private static JsonObject Doc(params JsonNode[] blocks) => new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks) };

    private static JsonObject Block(string type, string text, JsonObject? attrs = null)
    {
        var block = new JsonObject { ["type"] = type, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (attrs is not null)
        {
            block["attrs"] = attrs;
        }
        return block;
    }

    private static async Task<(Guid Author, Guid Page)> SeedTestModelAsync(AroniaTestHost host)
    {
        var author = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["bio"] = "Writes.", ["internalNote"] = "Pays late", ["handle"] = "kari" },
        })).Expect(HttpStatusCode.Created).Json;
        var page = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main",
            ["fields"] = new JsonObject
            {
                ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01", ["keywords"] = new JsonArray("red", "green"),
                ["links"] = new JsonArray(new JsonObject { ["key"] = "docs", ["fields"] = new JsonObject { ["label"] = "Docs" } }),
                ["body"] = Doc(Block("codeBlock", "dotnet run", new JsonObject { ["language"] = "sh" }), Block("paragraph", "After the code.")),
                ["content"] = Doc(Block("paragraph", "Intro."),
                    new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "top", ["fields"] = new JsonObject { ["headline"] = "Big" } } },
                    new JsonObject { ["type"] = "blockquote", ["content"] = new JsonArray(Block("codeBlock", "quoted code")) }),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var ids = (Guid.Parse((string)author["entry"]!["id"]!), Guid.Parse((string)page["entry"]!["id"]!));
        (await host.Authoring.PostJson($"entries/{ids.Item1}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{ids.Item2}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        return ids;
    }

    [Fact]
    public async Task A_shared_components_fields_carry_its_own_entrys_addresses_in_the_locale_read()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // The shared hero is only in English: read in Norwegian, the page falls back to it.
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared hero" } });
        var page = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "hero", ["key"] = "own", ["fields"] = new JsonObject { ["headline"] = "Own hero" } },
                new JsonObject { ["type"] = "hero", ["key"] = "lent", ["sys"] = new JsonObject { ["ref"] = hero } }),
            ["feature"] = new JsonObject { ["type"] = "hero", ["key"] = "one", ["sys"] = new JsonObject { ["ref"] = hero } },
        }));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{page}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Veiledning" } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);

        foreach (var locale in new[] { "en", "nb" })
        {
            var fields = (await host.Query.GetJson($"entries/{page}?site=docs&locale={locale}", Marked(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
            Assert.Equal($"{page}:{locale}:heading", Stega.Decode((string)fields["heading"]!));
            // An embedded one is the page's, by its key; a shared one is its own entry's, from its root, in the locale of the document read.
            Assert.Equal($"{page}:{locale}:sections[k:own].headline", Stega.Decode((string)fields["sections"]![0]!["fields"]!["headline"]!));
            var lent = fields["sections"]![1]!;
            Assert.Equal((hero, "en"), ((string?)lent["sys"]!["ref"], (string?)lent["sys"]!["locale"]));
            Assert.Equal($"{hero}:en:headline", Stega.Decode((string)lent["fields"]!["headline"]!));
            Assert.Equal($"{hero}:en:headline", Stega.Decode((string)fields["feature"]!["fields"]!["headline"]!));
            // Never its link, nor sys.
            Assert.Equal(0, CountMarks(lent["sys"]) + CountMarks(lent["fields"]!["callToAction"]) + CountMarks(fields["feature"]!["sys"]));
        }

        // In rich text the same: the node's fields are the shared entry's.
        var landing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["content"] = Doc(Block("paragraph", "Intro."),
                new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["key"] = "inline", ["ref"] = hero } }),
        }));
        var main = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var content = (await host.Query.GetJson($"entries/{landing}?site=main", Marked(main))).Expect(HttpStatusCode.OK).Json["fields"]!["content"]!["content"]!;
        Assert.Equal($"{landing}:en:content", Stega.Decode((string)content[0]!["content"]![0]!["text"]!));
        var inline = content[1]!["attrs"]!;
        Assert.Equal((hero, "en"), ((string?)inline["sys"]!["ref"], (string?)inline["sys"]!["locale"]));
        Assert.Equal($"{hero}:en:headline", Stega.Decode((string)inline["fields"]!["headline"]!));
        Assert.Equal(0, CountMarks(inline["sys"]));

        // An authoring read carries the locale it read the shared entry in too: English, for the Norwegian variant.
        var authoring = (await host.Authoring.GetJson($"entries/{page}?locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Veiledning", (string?)authoring["heading"]);
        Assert.Equal((hero, "en"), ((string?)authoring["sections"]![1]!["sys"]!["ref"], (string?)authoring["sections"]![1]!["sys"]!["locale"]));
        Assert.Equal((hero, "en"), ((string?)authoring["feature"]!["sys"]!["ref"], (string?)authoring["feature"]!["sys"]!["locale"]));

        // A published read carries the locale too, and no marks.
        var published = (await host.Query.GetJson($"entries/{page}?site=docs&locale=nb", Marked(null))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)published["fields"]!["sections"]![1]!["sys"]!["locale"]);
        Assert.Null(published["fields"]!["sections"]![0]!["sys"]!["locale"]);
        Assert.Equal(0, CountMarks(published));
    }

    [Fact]
    public async Task Hidden_unique_unmarked_and_formatted_text_and_code_blocks_are_never_marked()
    {
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<Aronia.TestModel.MainSite>());
        var (author, page) = await SeedTestModelAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);

        var authorFields = (await host.Query.GetJson($"entries/{author}?site=main", Marked(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal($"{author}:en:bio", Stega.Decode((string)authorFields["bio"]!));
        Assert.Equal("Kari", (string?)authorFields["name"]);          // [Unique]: an identifier
        Assert.Equal("Pays late", (string?)authorFields["internalNote"]); // [Hidden]
        Assert.Equal("kari", (string?)authorFields["handle"]);       // [Stega(false)]

        var fields = (await host.Query.GetJson($"entries/{page}?site=main", Marked(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
        // A list of text: each item with the list's path (its items have no keys).
        Assert.All(fields["keywords"]!.AsArray(), item => Assert.Equal($"{page}:en:keywords", Stega.Decode((string)item!)));
        // A top-level keyed list of objects: each item's fields by its key.
        Assert.Equal($"{page}:en:links[k:docs].label", Stega.Decode((string)fields["links"]![0]!["fields"]!["label"]!));
        Assert.Equal("docs", (string?)fields["links"]![0]!["key"]);
        // Rich text: a code block carries no mark, the next block does; inside a quote, code stays unmarked too.
        Assert.Equal("dotnet run", (string?)fields["body"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal($"{page}:en:body", Stega.Decode((string)fields["body"]!["content"]![1]!["content"]![0]!["text"]!));
        Assert.Equal($"{page}:en:content", Stega.Decode((string)fields["content"]!["content"]![0]!["content"]![0]!["text"]!));
        // A component embedded in rich text: its fields by its key, the path the form gives them.
        Assert.Equal($"{page}:en:content[k:top].headline", Stega.Decode((string)fields["content"]!["content"]![1]!["attrs"]!["fields"]!["headline"]!));
        Assert.Equal("quoted code", (string?)fields["content"]!["content"]![2]!["content"]![0]!["content"]![0]!["text"]);
        // Never numbers, dates, slugs; nor the computed heading.
        Assert.Equal("home", (string?)fields["slug"]);
        Assert.Equal(0, CountMarks(fields["headingUpper"]) + CountMarks(fields["publishedOn"]));
    }

    [Fact]
    public async Task Formatted_text_is_never_marked_and_a_read_token_never_gets_marks()
    {
        await using var host = await SampleContent.StartAsync();
        (await host.Authoring.PatchJson($"entries/{Author}", new JsonObject { ["set"] = new JsonObject { ["email"] = "kari@example.com" } })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);
        var author = (await host.Query.GetJson($"entries/{Author}?site=main&select=name,email", Marked(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(Addr(Author, "name"), Stega.Decode((string)author["name"]!));
        Assert.Equal("kari@example.com", (string?)author["email"]); // [Format(Email)]

        // A read token is a published read: the header means nothing.
        var read = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "main" }))
            .Expect(HttpStatusCode.Created).Json["secret"]!;
        var reply = (await host.Query.GetJson("sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes", Marked(read))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, CountMarks(reply.Json));
        Assert.Null(reply.Header("Aronia-Stega"));
    }

    [Fact]
    public async Task Search_tree_and_routes_carry_marks_only_in_the_fields_they_select()
    {
        await using var host = await SampleContent.StartAsync();
        await host.Services.GetRequiredService<Aronia.Search.SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        var token = await PreviewTests.PreviewTokenAsync(host, "main", shared: true);

        // Routes are addressing: never marked.
        var routes = (await host.Query.GetJson("sites/main/routes", Marked(token))).Expect(HttpStatusCode.OK);
        Assert.NotEmpty(routes.Json["items"]!.AsArray());
        Assert.Equal(0, CountMarks(routes.Json));

        // The tree: an item's sys (title, path, url) never; a field it selects is the entry's own.
        var tree = (await host.Query.GetJson("sites/main/tree?select=heading", Marked(token))).Expect(HttpStatusCode.OK);
        var items = tree.Json["items"]!.AsArray();
        Assert.NotEmpty(items);
        Assert.All(items, item =>
        {
            Assert.Equal(0, CountMarks(item!["sys"]));
            Assert.Equal($"{item["id"]}:en:heading", Stega.Decode((string)item["fields"]!["heading"]!));
        });

        // Search finds by the unmarked text; snippets and sys never carry marks, a selected field does.
        var found = (await host.Query.GetJson("search?site=main&q=layering&select=heading", Marked(token))).Expect(HttpStatusCode.OK);
        var hit = Assert.Single(found.Json["items"]!.AsArray(), i => (string?)i!["id"] == Article.ToString());
        Assert.Equal(Addr(Article, "heading"), Stega.Decode((string)hit!["fields"]!["heading"]!));
        Assert.Equal(0, CountMarks(hit["sys"]) + CountMarks(hit["snippet"]) + CountMarks(hit["snippets"]));
    }

    [Fact]
    public async Task Marks_dragged_or_pasted_into_a_draft_are_never_stored()
    {
        await using var host = await SampleContent.StartAsync();
        var mark = Stega.Encode(Addr(Author, "name"));
        var junk = "\u2064\u200b\u2064"; // not an address: left as written
        var body = new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Dragged{mark} in" }) }),
        };
        (await host.Authoring.PatchJson($"entries/{Article}", new JsonObject
        {
            ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = $"By Kari{mark}", ["summary"] = $"Odd{junk}", ["body"] = body },
        })).Expect(HttpStatusCode.OK);
        var draft = (await host.Authoring.GetJson($"entries/{Article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var fields = draft["fields"] ?? draft["entry"]?["fields"];
        Assert.Equal("By Kari", (string?)fields!["heading"]);
        Assert.Equal($"Odd{junk}", (string?)fields["summary"]);
        Assert.Equal("Dragged in", (string?)fields["body"]!["content"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_text_node_of_only_a_mark_is_dropped_not_refused()
    {
        await using var host = await SampleContent.StartAsync();
        var mark = Stega.Encode(Addr(Author, "name"));
        // Markdown: bold text, then a text node holding only the mark (M17-B finding: refused as an empty text node).
        (await host.Authoring.PatchJson($"entries/{Article}", new JsonObject
        {
            ["locale"] = "en", ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = $"**Kari**{mark}" } },
        })).Expect(HttpStatusCode.OK);
        var body = (await DraftFieldsAsync(host))["body"]!;
        var text = Assert.Single(body["content"]![0]!["content"]!.AsArray())!;
        Assert.Equal("Kari", (string?)text["text"]);
        Assert.Equal("bold", (string?)text["marks"]![0]!["type"]);

        // A document: the neighbours a mark-only node stood between join when their marks are the same.
        var bold = new JsonArray(new JsonObject { ["type"] = "bold" });
        var doc = new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "paragraph",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "Ka", ["marks"] = bold.DeepClone() },
                    new JsonObject { ["type"] = "text", ["text"] = mark },
                    new JsonObject { ["type"] = "text", ["text"] = "ri", ["marks"] = bold.DeepClone() },
                    new JsonObject { ["type"] = "text", ["text"] = mark }),
            }),
        };
        (await host.Authoring.PatchJson($"entries/{Article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["body"] = doc } })).Expect(HttpStatusCode.OK);
        text = Assert.Single((await DraftFieldsAsync(host))["body"]!["content"]![0]!["content"]!.AsArray())!;
        Assert.Equal("Kari", (string?)text["text"]);

        // A text node that was empty to begin with is still refused.
        var empty = new JsonObject
        {
            ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray(new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "" }) }),
        };
        (await host.Authoring.PatchJson($"entries/{Article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["body"] = empty } })).Expect(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Marks_in_markdown_and_list_item_ops_are_never_stored()
    {
        await using var host = await SampleContent.StartAsync();
        var mark = Stega.Encode(Addr(Article, "heading"));
        (await host.Authoring.PatchJson($"entries/{Article}", new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["body"] = new JsonObject { ["$markdown"] = $"Pasted{mark} from the page\n\n## A heading{mark}" } },
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "sections", ["after"] = "start",
                ["value"] = new JsonObject { ["key"] = "pasted", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = $"Start{mark} again" } },
            }),
        })).Expect(HttpStatusCode.OK);
        var fields = await DraftFieldsAsync(host);
        Assert.Equal(0, CountMarks(fields));
        Assert.Equal("Pasted from the page", (string?)fields["body"]!["content"]![0]!["content"]![0]!["text"]);
        Assert.Equal("A heading", (string?)fields["body"]!["content"]![1]!["content"]![0]!["text"]);
        var pasted = fields["sections"]!.AsArray().Single(s => (string?)s!["key"] == "pasted")!;
        Assert.Equal("Start again", (string?)pasted["fields"]!["headline"]);
    }

    private static async Task<JsonNode> DraftFieldsAsync(AroniaTestHost host)
    {
        var draft = (await host.Authoring.GetJson($"entries/{Article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        return (draft["fields"] ?? draft["entry"]?["fields"])!;
    }
}
