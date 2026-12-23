using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.IntegrationTests.GraphQL;

namespace Aronia.IntegrationTests;

/// <summary>
/// Search in the text of a page's components (issue #504): fields of embedded components and plain objects, at any depth
/// and in rich text, are indexed into the entry that holds them; shared components stay out; visibility, permissions and
/// personal data keep nested text out; drafts, changesets, previews, snippets, sections and vector search read the same.
/// </summary>
public sealed class SearchComponentTextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task IndexAsync(AroniaTestHost host) => host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

    private static async Task<List<string>> IdsAsync(AroniaTestHost host, string url, Action<HttpRequestMessage>? configure = null)
    {
        var reply = await host.Query.GetJson(url, configure);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{url}: {reply.Status} {reply.Body?.ToJsonString()}");
        return [.. reply.Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
    }

    private static JsonObject Doc(params JsonNode[] blocks) => new()
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks),
    };

    private static JsonObject Para(string text) => new()
    {
        ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    private static JsonObject Heading(string text, int level = 2) => new()
    {
        ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = level }, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    private static JsonObject Faq(string key, string question, string answer, string? richHeading = null)
    {
        JsonNode[] blocks = richHeading is null
            ? [Para(answer)]
            : [Heading(richHeading, 3), Para(answer)];
        return new JsonObject
        {
            ["key"] = key,
            ["type"] = "faq",
            ["fields"] = new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject
                {
                    ["key"] = key + "i",
                    ["type"] = "faqItem",
                    ["fields"] = new JsonObject { ["question"] = question, ["answer"] = Doc([.. blocks]) },
                }),
            },
        };
    }

    private static JsonObject RichFaq(string key, string question, string answer, string? richHeading = null)
    {
        var faq = Faq(key, question, answer, richHeading);
        return new JsonObject
        {
            ["type"] = "component",
            ["attrs"] = new JsonObject
            {
                ["key"] = faq["key"]!.DeepClone(),
                ["componentType"] = "faq",
                ["fields"] = faq["fields"]!.DeepClone(),
            },
        };
    }

    private static JsonObject Hero(string key, string headline) => new()
    {
        ["key"] = key,
        ["type"] = "hero",
        ["fields"] = new JsonObject { ["headline"] = headline },
    };

    private static JsonObject Promo(string key, string text) => new()
    {
        ["key"] = key,
        ["type"] = "promo",
        ["fields"] = new JsonObject { ["text"] = text },
    };

    private static JsonObject LinkItem(string key, string label) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["label"] = label },
    };

    /// <summary>An article whose searchable text is almost all inside components and plain objects.</summary>
    private static async Task<(string Author, string Root, string Article, string Page)> SeedAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("components", "Components", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                Hero("h1", "Zebrahero"),
                Faq("f1", "Zebrafaq", "Zebrafaqanswer", "Zebraotherheading"),
                new JsonObject
                {
                    ["key"] = "f2", ["type"] = "faq",
                    ["fields"] = new JsonObject
                    {
                        ["items"] = new JsonArray(new JsonObject
                        {
                            ["key"] = "f2i", ["type"] = "faqItem",
                            ["fields"] = new JsonObject
                            {
                                ["question"] = "Zebranestedquestion",
                                ["answer"] = Doc(Heading("Zebrainner", 3), Para("Zebrainneranswer")),
                            },
                        }),
                    },
                }),
            ["social"] = new JsonObject { ["title"] = "Zebrasocial" },
            ["seo"] = new JsonObject { ["title"] = "Zebraseo" },
            ["feature"] = Hero("single", "Zebrasingle"),
        }));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("rich", "Rich page", site: "main", extra: new JsonObject
        {
            ["content"] = Doc(Heading("Outer heading", 2), RichFaq("rf", "Zebrarichfaq", "Zebrarichanswer", "Inner heading")),
            ["promos"] = new JsonArray(Promo("rp", "Zebrapromo")),
            ["links"] = new JsonArray(LinkItem("l1", "Zebralink")),
        }));
        await IndexAsync(host);
        return (author, root, article, page);
    }

    [Fact]
    public async Task A_pages_component_and_object_fields_are_found_and_weighted()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root, article, page) = await SeedAsync(host);
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrahero&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrafaq&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrafaqanswer&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebranestedquestion&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrainneranswer&type=article"));
        Assert.Equal([page], await IdsAsync(host, "search?site=main&q=Zebrapromo&type=landingPage"));
        Assert.Equal([page], await IdsAsync(host, "search?site=main&q=Zebralink&type=landingPage"));
        // A plain object's field is searched under a field without a permission, and not under one that asks for it.
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrasocial&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Zebrasingle&type=article"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Zebraseo&type=article"));
        // Components embedded in rich text.
        Assert.Equal([page], await IdsAsync(host, "search?site=main&q=Zebrarichfaq&type=landingPage"));
        Assert.Equal([page], await IdsAsync(host, "search?site=main&q=Zebrarichanswer&type=landingPage"));

        // A nested field's own weight ranks it as declared (FaqItem.Question is B, Answer is C): a page with only the
        // answer ranks below one with only the question for a word both have.
        var withAnswer = await Entries.CreateAndPublishAsync(host, Entries.Article("answer", "Answer only", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("a", "nothing", "Weightedna", null)),
        }));
        var withQuestion = await Entries.CreateAndPublishAsync(host, Entries.Article("question", "Question only", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("q", "Weightedna", "nothing", null)),
        }));
        await IndexAsync(host);
        var ranked = await IdsAsync(host, "search?site=docs&q=Weightedna&type=article");
        Assert.Equal(withQuestion, ranked[0]);
        Assert.Contains(withAnswer, ranked);
    }

    [Fact]
    public async Task A_shared_components_text_is_not_indexed_through_the_page_that_holds_it()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Zebrasharedonly" },
        });
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("held", "Held", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(
                new JsonObject { ["key"] = "s", ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = shared } },
                Hero("e", "Zebraembeddedonly")),
        }));
        await IndexAsync(host);
        Assert.Equal([page], await IdsAsync(host, "search?site=docs&q=Zebraembeddedonly&type=article"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Zebrasharedonly&type=article"));
        // The shared component remains an entry of its own: its own text is found on it.
        Assert.Contains(shared, await IdsAsync(host, "search?site=docs&q=Zebrasharedonly"));
    }

    [Fact]
    public async Task A_nested_snippet_names_the_nearest_heading_above_its_match()
    {
        await using var host = await Hosts.StartAsync();
        var (_, _, article, page) = await SeedAsync(host);
        static JsonObject Snippet(Reply found, string id) =>
            found.Json["items"]!.AsArray().Single(i => (string?)i!["id"] == id)!["meta"]!["snippet"]!.AsObject();

        var plain = (await host.Query.GetJson("search?site=docs&q=Zebrafaqanswer&type=article&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        var plainSnippet = Snippet(plain, article);
        Assert.Contains("Zebrafaqanswer", (string)plainSnippet["text"]!, StringComparison.Ordinal);
        // The nested rich-text field's own heading is the nearest section.
        Assert.Equal("""{"field":"answer","index":0,"heading":"Zebraotherheading","level":3}""", plainSnippet["section"]!.ToJsonString());

        var heading = (await host.Query.GetJson("search?site=docs&q=Zebrainneranswer&type=article&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        Assert.Equal("""{"field":"answer","index":0,"heading":"Zebrainner","level":3}""", Snippet(heading, article)["section"]!.ToJsonString());

        // A plain field of a component in rich text is under the heading above that component node in the parent rich text.
        var rich = (await host.Query.GetJson("search?site=main&q=Zebrarichfaq&type=landingPage&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        Assert.Contains("Zebrarichfaq", (string)Snippet(rich, page)["text"]!, StringComparison.Ordinal);
        Assert.Equal("""{"field":"content","index":0,"heading":"Outer heading","level":2}""", Snippet(rich, page)["section"]!.ToJsonString());
        // A nested rich-text field below that component falls back to the parent heading above the component when its own
        // document has no heading before the match, and uses its own when it has one.
        var richAnswer = (await host.Query.GetJson("search?site=main&q=Zebrarichanswer&type=landingPage&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        Assert.Equal("""{"field":"answer","index":0,"heading":"Inner heading","level":3}""", Snippet(richAnswer, page)["section"]!.ToJsonString());
    }

    [Fact]
    public async Task A_nested_field_in_a_draft_or_changeset_is_found()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("drafted", "Drafted", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("f", "Originalnested", "Answerone")),
        }));
        await IndexAsync(host);
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Originalnested&type=article"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Shareddraftword&type=article"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Changesetword&type=article"));

        // Edit the nested component text in the shared draft: preview and authoring search see it, publishing doesn't yet.
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["sections"] = new JsonArray(Faq("f", "Shareddraftword", "Answerone")) })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Originalnested&type=article"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Shareddraftword&type=article"));
        var sharedToken = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Shareddraftword&type=article", PreviewTests.With(sharedToken)));
        // Authoring search reads the draft index too.
        var authoring = (await host.Authoring.GetJson("entries/search?q=Shareddraftword")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([article], [.. authoring["items"]!.AsArray().Select(i => (string)i!["entry"]!["id"]!)]);

        // And in a changeset: preview search sees it, the shared draft and published content don't.
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["sections"] = new JsonArray(Faq("f", "Changesetword", "Answerone")) })).Expect(HttpStatusCode.OK);
        await IndexAsync(host);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);
        Assert.Empty(await IdsAsync(host, "search?site=docs&q=Changesetword&type=article"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Changesetword&type=article", PreviewTests.With(token)));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&q=Shareddraftword&type=article", PreviewTests.With(sharedToken)));
    }

    [Fact]
    public async Task A_nested_field_with_a_visibility_is_never_indexed_for_any_reader()
    {
        // The field has a visibility on its own, and the plain object only through the field that holds it.
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "faqItem", "question")["visibility"] = new JsonArray("members");
            EditedModel.Field(m, "article", "social")["visibility"] = new JsonArray("members");
        });
        await using var host = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("hidden", "Hidden", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("f", "Zebrahiddenquestion", "Visibleanswer")),
            ["social"] = new JsonObject { ["title"] = "Zebrahiddensocial" },
        }));
        await IndexAsync(host);
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Member", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Action<HttpRequestMessage> member = r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        };
        foreach (var configure in new Action<HttpRequestMessage>?[] { null, member })
        {
            foreach (var secret in new[] { "Zebrahiddenquestion", "Zebrahiddensocial" })
            {
                var found = await host.Query.GetJson($"search?site=docs&q={secret}&type=article&snippet=true", configure);
                Assert.Equal(HttpStatusCode.OK, found.Status);
                Assert.Empty(found.Json["items"]!.AsArray());
            }
            // The page is still found by its visible nested text, and the snippet never carries either hidden value.
            var visible = await host.Query.GetJson("search?site=docs&q=Visibleanswer&type=article&snippet=true&select=sys", configure);
            var item = Assert.Single(visible.Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
            Assert.Equal(article, (string?)item!["id"]);
            var text = item["meta"]!["snippet"]!["text"]!.GetValue<string>();
            Assert.DoesNotContain("Zebrahiddenquestion", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Zebrahiddensocial", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Prefix_search_where_graphql_and_batch_find_a_nested_component_text()
    {
        await using var host = await Hosts.StartAsync();
        var (_, _, article, _) = await SeedAsync(host);
        // Search as you type.
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Zebraotherhea&prefix=true"));
        // where before matching.
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Zebraotherheading&where[publishedOn][gte]=2027-01-01"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Zebraotherheading&where[publishedOn][lt]=2026-01-01"));
        // GraphQL.
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync("""
            { search(site: "docs", q: "Zebraotherheading", first: 5) { nodes { id } hits { node { id } snippet { text } } } }
            """);
        Assert.True(body["errors"] is null, body.ToJsonString());
        Assert.Equal([article], [.. body["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!)]);
        Assert.Contains("Zebraotherheading", (string?)body["data"]!["search"]!["hits"]![0]!["snippet"]!["text"]);
        // Batch.
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["hit"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["q"] = "Zebraotherheading", ["type"] = "article" } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([article], [.. batch["hit"]!["items"]!.AsArray().Select(i => (string)i!["id"]!)]);
    }


    [Fact]
    public async Task The_nested_kept_text_is_the_one_postgres_makes()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres makes the text in SQL too; SQLite has one way to make it.");
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var fields = QueryEngine.SearchFields(engine.Schema);
        var different = await Database.ScalarAsync(host, $"""
            SELECT count(*) FROM aronia.published_documents d
            JOIN aronia.search_documents s ON s.entry_id = d.entry_id AND s.locale = d.locale AND s.site_id IS NOT DISTINCT FROM d.site_id
            WHERE s.snippet_text IS DISTINCT FROM {Postgres.SearchSql.SnippetText(fields)}
            """);
        Assert.Equal(0, different);
        var kept = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE snippet_text LIKE '%Zebrainneranswer%' AND snippet_text LIKE '%Zebrasocial%'");
        Assert.True(kept > 0, "the kept text holds the nested text");
    }

    [Fact]
    public async Task Adding_reweighting_and_removing_a_nested_searchable_rebuilds_the_index()
    {
        static void Question(JsonObject m, string? weight)
        {
            var field = EditedModel.Field(m, "faqItem", "question");
            if (weight is null)
            {
                field.Remove("searchable");
                // A manifest already applied before (an older replica) isn't applied again: change another rule too.
                EditedModel.Field(m, "faqItem", "answer")["searchable"] = "C";
            }
            else
            {
                field["searchable"] = weight;
            }
        }
        EditedModel.Use(m => Question(m, null));
        await using var first = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(first, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(first, Entries.Article("home", "Home", author));
        var asked = await Entries.CreateAndPublishAsync(first, Entries.Article("asked", "Asked", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("q", "Zebrarebuilt", "nothing")),
        }));
        var answered = await Entries.CreateAndPublishAsync(first, Entries.Article("answered", "Answered", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("a", "other", "Zebrarebuilt")),
        }));

        async Task IndexRunAsync(AroniaTestHost host)
        {
            await host.WaitForEventsAsync(Ct);
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        }
        async Task<List<string>> FoundAsync(AroniaTestHost host) => await IdsAsync(host, "search?site=docs&type=article&q=Zebrarebuilt");

        await IndexRunAsync(first);
        Assert.Equal([answered], await FoundAsync(first));

        // Add [Searchable] to the nested field: the indexer's schema.applied pass finds existing content.
        EditedModel.Use(m => Question(m, "B"));
        await using var second = await first.RestartAsync();
        await IndexRunAsync(second);
        Assert.Equal([asked, answered], await FoundAsync(second));

        // Its weight moves below the rich-text answer's: ranking changes without a republish.
        EditedModel.Use(m => Question(m, "D"));
        await using var third = await second.RestartAsync();
        await IndexRunAsync(third);
        Assert.Equal([answered, asked], await FoundAsync(third));

        // Removing it takes the text out again (retiring it too, so this manifest isn't the first one again).
        EditedModel.Use(m =>
        {
            Question(m, null);
            EditedModel.Field(m, "faqItem", "question")["retired"] = true;
        });
        await using var fourth = await third.RestartAsync();
        await IndexRunAsync(fourth);
        Assert.Equal([answered], await FoundAsync(fourth));
    }

    [Fact]
    public async Task A_renamed_and_reused_key_inside_a_component_keeps_its_nested_text_searchable()
    {
        await using var first = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(first);
        var article = await Entries.CreateAndPublishAsync(first, Entries.Article("renamed", "Renamed", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("q", "Zebrareused", "nothing")),
        }));
        await first.WaitForEventsAsync(Ct);
        await first.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Assert.Equal([article], await IdsAsync(first, "search?site=docs&type=article&q=Zebrareused"));

        // Rename the nested searchable field: the published document is projected under the new key, and its text is found.
        EditedModel.Use(m => EditedModel.RenameField(m, "faqItem", "question", "prompt"));
        await using var second = await first.RestartAsync();
        await second.WaitForEventsAsync(Ct);
        await second.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Assert.Equal([article], await IdsAsync(second, "search?site=docs&type=article&q=Zebrareused"));

        // The old key is given to a new field that isn't searchable: the stored value stays prompt's and is still indexed.
        EditedModel.Use(m =>
        {
            EditedModel.RenameField(m, "faqItem", "question", "prompt");
            var prompt = EditedModel.Field(m, "faqItem", "prompt");
            var fresh = prompt.DeepClone().AsObject();
            fresh["key"] = "question";
            fresh.Remove("renamedFrom");
            fresh.Remove("searchable");
            SchemaPlanTests.Type(m, "faqItem")["fields"]!.AsArray().Add((JsonNode)fresh);
        });
        await using var third = await second.RestartAsync();
        await third.WaitForEventsAsync(Ct);
        await third.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        Assert.Equal([article], await IdsAsync(third, "search?site=docs&type=article&q=Zebrareused"));
    }

    [Fact]
    public async Task A_page_of_many_components_is_bounded_by_the_snippet_source_limit()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var filler = new string('x', 400);
        var sections = new JsonArray();
        for (var i = 0; i < 100; i++)
        {
            // Around 400 characters each: the first occurrences fit in 20 000 characters, the last ones don't.
            sections.Add(Faq($"f{i}", $"Zebra{i:D3} {filler}", "nothing"));
        }
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("many", "Many components", author, parent: root, extra: new JsonObject
        {
            ["sections"] = sections,
        }));
        await IndexAsync(host);
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Zebra000"));
        Assert.Equal([article], await IdsAsync(host, "search?site=docs&type=article&q=Zebra040"));
        Assert.Empty(await IdsAsync(host, "search?site=docs&type=article&q=Zebra099"));
        var found = (await host.Query.GetJson("search?site=docs&type=article&q=Zebra000&snippet=true&select=sys")).Expect(HttpStatusCode.OK);
        Assert.Contains("Zebra000", (string?)Assert.Single(found.Json["items"]!.AsArray())!["meta"]!["snippet"]!["text"]);
    }

    [Fact]
    public async Task Nested_personal_data_is_found_but_its_text_is_withheld_from_a_snippet()
    {
        EditedModel.Use(m => EditedModel.Field(m, "faqItem", "question")["personalData"] = true);
        await using var host = await EditedModel.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("personal", "Personal", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Faq("f", "Zebrapersonalquestion", "Visibleanswer")),
        }));
        await IndexAsync(host);
        var actor = Actor.LocalDeveloper("test");
        async Task<string> FoundAsync(Actor who) => string.Join(" ", (await host.Executor.ExecuteAsync(
            new Operations.Entries.SearchEntries { Q = "Zebrapersonalquestion", Type = ["article"], Site = "docs" }, new ExecutionOptions(who), Ct)).Items.Select(i => i.Snippet.Text));
        Assert.Contains("Zebrapersonalquestion", await FoundAsync(actor), StringComparison.Ordinal);
        Assert.DoesNotContain("Zebrapersonalquestion", await FoundAsync(actor with { WithholdsPersonalData = true }), StringComparison.Ordinal);
    }
}
