using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Query;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Storage cuts returned documents to the selected field keys (issue #199, docs/spec/05-storage.md): listings, entry
/// reads, trees, search hits (with snippets), preview stacks and field-fallback lenders return only the kept keys, while
/// keeping every other top-level document key whole.
/// </summary>
public sealed class DocumentCutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentFieldCut Cut(QueryEngine engine, string select, params string[] types) =>
        Cut(engine, select, Reader.Anonymous, types);

    private static DocumentFieldCut Cut(QueryEngine engine, string select, Reader reader, params string[] types) =>
        SelectParser.Parse(select).CutFields(engine.Schema, [.. types.Select(t => engine.Schema.FindType(t)!)], reader);

    private static IQueryStore QueryStore(AroniaTestHost host) => host.Services.GetRequiredService<IStorage>().Query;

    private static JsonObject Document(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject WithoutFields(JsonObject document)
    {
        var clone = (JsonObject)document.DeepClone();
        clone.Remove("fields");
        return clone;
    }

    [Fact]
    public async Task A_listing_returns_cut_documents_from_storage()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Root summary", ["body"] = new JsonObject { ["$markdown"] = "Root body that is long enough to matter." } }));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", site: "main", parent: root,
            extra: new JsonObject { ["summary"] = "Child summary", ["body"] = new JsonObject { ["$markdown"] = "Secret child body." } }));
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var cut = Cut(engine, "heading", "landingPage");
        var store = QueryStore(host);

        Assert.Equal(["heading", "headingUpper", "title", "words"], cut.Types["landingPage"]!.Order(StringComparer.Ordinal));
        var query = new DocumentQuery(ReadSource.Published, "main", ["en"], ["landingPage"], null, [], [Reader.PublicVisibility], 50)
        {
            SiteScopedOnly = true,
            Fields = cut,
        };
        var pageHits = await store.QueryDocumentsAsync(query, Ct);
        var hit = pageHits.Items.Single(h => h.EntryId == Guid.Parse(page));
        var document = Document(hit.DocumentJson);
        var fields = document["fields"]!.AsObject();
        Assert.Equal(["heading", "headingUpper", "words"], fields.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Child", (string?)fields["heading"]);
        Assert.Equal("CHILD", (string?)fields["headingUpper"]);
        Assert.DoesNotContain("Child summary", hit.DocumentJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret child body", hit.DocumentJson, StringComparison.Ordinal);
        Assert.Equal("landingPage", (string?)document["type"]);
        Assert.Equal("en", (string?)document["locale"]);
        Assert.Equal(page, (string?)document["id"]);
        Assert.NotNull(document["sys"]);

        var counted = await store.QueryDocumentsAsync(query with { Count = true }, Ct);
        Assert.Equal(pageHits.Items.Count, counted.Total);

        // Every non-field top-level key is unchanged from the stored document.
        var wholeQuery = query with { Fields = null };
        var wholePage = await store.QueryDocumentsAsync(wholeQuery, Ct);
        var wholeHit = wholePage.Items.Single(h => h.EntryId == Guid.Parse(page));
        var whole = Document(wholeHit.DocumentJson);
        Assert.True(JsonNode.DeepEquals(WithoutFields(whole), WithoutFields(document)));
        Assert.Contains("Child summary", wholeHit.DocumentJson, StringComparison.Ordinal);

        // The ids path (webhook deliveries) cuts the same way.
        var byIds = await store.QueryDocumentsAsync(query with { EntryIds = [Guid.Parse(page)] }, Ct);
        Assert.Equal(["heading", "headingUpper", "words"],
            Document(Assert.Single(byIds.Items).DocumentJson)["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));

        // A single entry read (resolve and entries/{id}) cuts its whole document too; stubs remain stubs.
        var referenced = await store.GetReferencedAsync(ReadSource.Published, "main", ["en"], [Guid.Parse(page)], null, null, Ct, cut);
        var row = Assert.Single(referenced);
        Assert.Equal(["heading", "headingUpper", "words"],
            Document(row.DocumentJson!).AsObject()["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));

        var rest = (await host.Query.GetJson($"entries/{page}?site=main&select=headingUpper")).Expect(HttpStatusCode.OK);
        Assert.Equal("CHILD", (string?)rest.Json["fields"]!["headingUpper"]);
        Assert.False(rest.Json["fields"]!.AsObject().ContainsKey("summary"));
    }

    [Fact]
    public async Task A_selected_field_is_kept_under_its_earlier_key_in_storage()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("aliased", "Aliased heading", site: "main",
            extra: new JsonObject { ["summary"] = "Not selected", ["body"] = new JsonObject { ["$markdown"] = "Not selected either." } }));
        // Store the value under the field's earlier key ('title' for [RenamedFrom("title")] 'heading'), as an older host wrote it.
        var stored = await Database.ScalarTextAsync(host, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid", Guid.Parse(page));
        var doc = Document(stored!);
        var fields = doc["fields"]!.AsObject();
        fields["title"] = fields["heading"]!.DeepClone();
        fields.Remove("heading");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = $1::jsonb WHERE entry_id = $2::uuid", doc.ToJsonString(), Guid.Parse(page));

        var engine = host.Services.GetRequiredService<QueryEngine>();
        var cut = Cut(engine, "heading", "landingPage");
        Assert.Contains("title", cut.Types["landingPage"]!);
        Assert.Contains("heading", cut.Types["landingPage"]!);
        var store = QueryStore(host);
        var hits = await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "main", ["en"], ["landingPage"], null, [], null, 50)
        {
            SiteScopedOnly = true, Fields = cut,
        }, Ct);
        var hit = hits.Items.Single(h => h.EntryId == Guid.Parse(page));
        var cutFields = Document(hit.DocumentJson)["fields"]!.AsObject();
        Assert.Equal("Aliased heading", (string?)cutFields["title"]);
        Assert.DoesNotContain("Not selected", hit.DocumentJson, StringComparison.Ordinal);

        var rest = (await host.Query.GetJson($"entries/{page}?site=main&select=heading")).Expect(HttpStatusCode.OK);
        Assert.Equal("Aliased heading", (string?)rest.Json["fields"]!["heading"]);
    }

    [Fact]
    public async Task Hidden_fields_are_left_out_of_the_cut_received_from_storage()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        const string Members = "members-only-cut-secret";
        const string Editors = "editors-only-cut-secret";
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("notes", "Notes", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Open summary",
            ["memberNote"] = Members,
            ["editorNote"] = Editors,
        }));
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var articleType = engine.Schema.FindType("article")!;
        var anonymous = Cut(engine, "heading,memberNote,editorNote", "article");
        // Computed values are read whatever is selected, but for those the reader isn't admitted to.
        Assert.Equal(["heading", "seoLine"], anonymous.Types["article"]!.Order(StringComparer.Ordinal));
        var member = Cut(engine, "heading,memberNote,editorNote", Reader.WithGroups(["members"]), "article");
        Assert.Equal(["heading", "memberNote", "memberNoteLine", "seoLine"], member.Types["article"]!.Order(StringComparer.Ordinal));

        // A reader copy with with gets its own cache key (the key is derived from the instance, never copied):
        // Preview with SeesAuthoringFields sees the authoring-only field, even after Preview's key was cached.
        var sharedSelection = SelectParser.Parse("heading,memberNote,editorNote");
        _ = Reader.Preview.Key;
        var authoring = Reader.Preview with { SeesAuthoringFields = true };
        Assert.NotEqual(Reader.Preview.Key, authoring.Key);
        Assert.NotEqual(
            new Reader(new HashSet<string>(["a", "b"], StringComparer.Ordinal)).Key,
            new Reader(new HashSet<string>(["a\u001fb"], StringComparer.Ordinal)).Key);
        var previewCut = sharedSelection.CutFields(engine.Schema, [articleType], Reader.Preview);
        var authoringCut = sharedSelection.CutFields(engine.Schema, [articleType], authoring);
        Assert.DoesNotContain("editorNote", previewCut.Types["article"]!);
        Assert.Contains("editorNote", authoringCut.Types["article"]!);

        var store = QueryStore(host);
        var plain = await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "docs", ["en"], ["article"], null, [], null, 50)
        {
            Fields = anonymous,
        }, Ct);
        var plainHit = plain.Items.Single(h => h.EntryId == Guid.Parse(article));
        var plainFields = Document(plainHit.DocumentJson)["fields"]!.AsObject();
        Assert.Equal(["heading", "seoLine"], plainFields.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Members, plainHit.DocumentJson, StringComparison.Ordinal);
        Assert.DoesNotContain(Editors, plainHit.DocumentJson, StringComparison.Ordinal);

        var asMember = await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "docs", ["en"], ["article"], null, [], null, 50)
        {
            Fields = member,
        }, Ct);
        var memberHit = asMember.Items.Single(h => h.EntryId == Guid.Parse(article));
        var memberFields = Document(memberHit.DocumentJson)["fields"]!.AsObject();
        Assert.Equal(["heading", "memberNote", "memberNoteLine", "seoLine"], memberFields.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(Members, (string?)memberFields["memberNote"]);
        Assert.DoesNotContain(Editors, memberHit.DocumentJson, StringComparison.Ordinal);

        // An expanded whole reference target is still read whole by storage (DocumentShaper asks for no cut there).
        var authorRefs = await store.GetReferencedAsync(ReadSource.Published, "docs", ["en"], [Guid.Parse(author)], [Guid.Parse(author)], null, Ct);
        var authorRow = Assert.Single(authorRefs);
        Assert.True(authorRow.Whole);
        var authorFields = Document(authorRow.DocumentJson!)["fields"]!.AsObject();
        Assert.Equal("Kari", (string?)authorFields["name"]);
        Assert.Contains("bio", authorFields.Select(p => p.Key));
    }

    [Fact]
    public async Task Field_fallback_lenders_are_cut_for_every_selection_of_a_type_at_one_level()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var id = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "article", ["site"] = "canonical", ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["slug"] = "fallback", ["heading"] = "Lender heading", ["publishedOn"] = "2027-03-01", ["author"] = author,
                ["summary"] = "Lender summary", ["memberNote"] = "Lender note",
                ["body"] = new JsonObject { ["$markdown"] = "Unselected lender body." },
            },
        });
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Norsk heading", ["slug"] = "fallback-nb" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var engine = host.Services.GetRequiredService<QueryEngine>();
        var store = QueryStore(host);
        var hit = (await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "canonical", ["nb"], ["article"], null, [], null, 50)
        {
            SiteScopedOnly = true,
        }, Ct)).Items.Single(h => h.EntryId == Guid.Parse(id));
        var scope = new ReadScope(ReadSource.Published, engine.Schema.FindSite("canonical")!, Reader.WithGroups(["members"])) { View = engine.View };
        var summarySelection = SelectParser.Parse("heading,summary");
        var noteSelection = SelectParser.Parse("heading,memberNote");

        // Two nodes of the same localized type with different selections at one shape level: each selection's fallback
        // field must be in the lender document (the first omits memberNote, the second needs it).
        var shaped = await new DocumentShaper(engine, scope, Ct).ShapeAsync([
            new ShapeRequest(hit, summarySelection, "nb"),
            new ShapeRequest(hit, noteSelection, "nb"),
        ]);
        Assert.Equal("Lender summary", (string?)ShapedFields(shaped[0])["summary"]);
        Assert.False(ShapedFields(shaped[0]).ContainsKey("memberNote"));
        Assert.Equal("Lender note", (string?)ShapedFields(shaped[1])["memberNote"]);
        Assert.False(ShapedFields(shaped[1]).ContainsKey("summary"));

        // One narrowed and one IncludesAll selection of the same type: the type stays whole for the lenders, so the
        // IncludesAll node gets every fallback value.
        var mixed = await new DocumentShaper(engine, scope, Ct).ShapeAsync([
            new ShapeRequest(hit, summarySelection, "nb"),
            new ShapeRequest(hit, Selection.All, "nb"),
        ]);
        Assert.Equal("Lender summary", (string?)ShapedFields(mixed[0])["summary"]);
        Assert.Equal("Lender summary", (string?)ShapedFields(mixed[1])["summary"]);
        Assert.Equal("Lender note", (string?)ShapedFields(mixed[1])["memberNote"]);
        Assert.Equal("Norsk heading", (string?)ShapedFields(mixed[1])["heading"]);

        static JsonObject ShapedFields(JsonObject item) => item["fields"]!.AsObject();
    }

    [Fact]
    public async Task Field_fallback_lender_documents_are_cut_to_the_selected_fields()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var id = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "note", ["site"] = "canonical", ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Home", ["summary"] = "English summary" },
        });
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var engine = host.Services.GetRequiredService<QueryEngine>();
        var store = QueryStore(host);
        var headingCut = Cut(engine, "heading", "note");
        var docs = await store.GetDocumentsInLocalesAsync(ReadSource.Published, "canonical", [Guid.Parse(id)], ["en"], Ct, headingCut);
        var en = Assert.Single(docs);
        Assert.Equal(["heading"], Document(en.DocumentJson)["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("English summary", en.DocumentJson, StringComparison.Ordinal);

        var summaryCut = Cut(engine, "summary", "note");
        var summaries = await store.GetDocumentsInLocalesAsync(ReadSource.Published, "canonical", [Guid.Parse(id)], ["en"], Ct, summaryCut);
        Assert.Equal("English summary", (string?)Document(Assert.Single(summaries).DocumentJson)["fields"]!["summary"]);
    }

    [Fact]
    public async Task Tree_and_preview_stack_documents_are_cut_in_storage()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main",
            extra: new JsonObject { ["summary"] = "Root summary", ["body"] = new JsonObject { ["$markdown"] = "Root body secret." } }));
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", site: "main", parent: root,
            extra: new JsonObject { ["summary"] = "Child summary", ["body"] = new JsonObject { ["$markdown"] = "Child body secret." } }));
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var cut = Cut(engine, "heading", "landingPage");
        var store = QueryStore(host);

        var tree = await store.GetTreePageAsync(new TreeQuery(ReadSource.Published, "main", "en", null, 2, 10, QueryOptions.DefaultTreeBudget,
            [Reader.PublicVisibility], ["landingPage"]) { Fields = cut }, Ct);
        var rootItem = tree.Items.Single(i => i.EntryId == Guid.Parse(root)).Document!;
        var childItem = tree.Items.Single(i => i.EntryId == Guid.Parse(child)).Document!;
        foreach (var item in new[] { rootItem, childItem })
        {
            var fields = Document(item.DocumentJson)["fields"]!.AsObject();
            Assert.Equal(["heading", "headingUpper", "words"], fields.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.NotNull(Document(item.DocumentJson)["sys"]!["title"]);
        }
        Assert.DoesNotContain("Child summary", childItem.DocumentJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Child body secret", childItem.DocumentJson, StringComparison.Ordinal);

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, child, changeset, new JsonObject
        {
            ["heading"] = "Draft child",
            ["summary"] = "Draft summary",
            ["body"] = new JsonObject { ["$markdown"] = "Draft body secret." },
        })).Expect(HttpStatusCode.OK);
        var stack = new StackSource([Guid.Parse(changeset)]);
        var stackPage = await store.QueryDocumentsAsync(new DocumentQuery(stack, "main", ["en"], ["landingPage"], null, [], null, 50)
        {
            SiteScopedOnly = true, Fields = cut,
        }, Ct);
        var drafted = stackPage.Items.Single(h => h.EntryId == Guid.Parse(child));
        var draftedFields = Document(drafted.DocumentJson)["fields"]!.AsObject();
        Assert.Equal("Draft child", (string?)draftedFields["heading"]);
        Assert.Equal(["heading", "headingUpper", "words"], draftedFields.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Draft summary", drafted.DocumentJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Draft body secret", drafted.DocumentJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Null_absent_and_empty_fields_are_handled_by_the_storage_cut()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("nulls", "Nulls", site: "main",
            extra: new JsonObject { ["summary"] = "Initial summary", ["body"] = new JsonObject { ["$markdown"] = "Unselected body." } }));
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var store = QueryStore(host);
        var summaryCut = Cut(engine, "summary", "landingPage");
        var headingCut = Cut(engine, "heading", "landingPage");
        var id = Guid.Parse(page);

        async Task EditAsync(Action<JsonObject> change)
        {
            var text = await Database.ScalarTextAsync(host, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid", id);
            var document = Document(text!);
            change(document["fields"]!.AsObject());
            await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = $1::jsonb WHERE entry_id = $2::uuid", document.ToJsonString(), id);
        }
        async Task<JsonObject> QueryFieldsAsync(DocumentFieldCut cut) =>
            Document((await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "main", ["en"], ["landingPage"], null, [], null, 50)
            {
                SiteScopedOnly = true, Fields = cut,
            }, Ct)).Items.Single(h => h.EntryId == id).DocumentJson)["fields"]!.AsObject();

        // An explicit JSON null is kept as the field's null value.
        await EditAsync(fields => fields["summary"] = null);
        var explicitNull = await QueryFieldsAsync(summaryCut);
        Assert.True(explicitNull.ContainsKey("summary"));
        Assert.Null(explicitNull["summary"]);
        Assert.DoesNotContain("Unselected body", explicitNull.ToJsonString(), StringComparison.Ordinal);

        // An absent field stays absent (the cut does not invent a null).
        await EditAsync(fields => fields.Remove("summary"));
        var absent = await QueryFieldsAsync(summaryCut);
        Assert.False(absent.ContainsKey("summary"));

        // An empty fields object stays empty.
        await EditAsync(fields => fields.Clear());
        var empty = await QueryFieldsAsync(headingCut);
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Double_fields_are_kept_exactly_by_the_storage_cut()
    {
        await using var host = await Hosts.StartAsync();
        var expected = new[] { ("pi", 3.141592653589793), ("sum", 0.30000000000000004) };
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (slug, value) in expected)
        {
            ids[slug] = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, slug, site: "main", parent: root,
                extra: new JsonObject { ["rating"] = JsonValue.Create(value) }));
        }
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var cut = Cut(engine, "rating", "landingPage");
        var store = QueryStore(host);
        var hits = await store.QueryDocumentsAsync(new DocumentQuery(ReadSource.Published, "main", ["en"], ["landingPage"], null, [], null, 50)
        {
            SiteScopedOnly = true, Fields = cut,
        }, Ct);
        foreach (var (slug, value) in expected)
        {
            var hit = hits.Items.Single(h => h.EntryId == Guid.Parse(ids[slug]));
            var rating = Document(hit.DocumentJson)["fields"]!.AsObject()["rating"]!;
            Assert.Equal(JsonValue.Create(value)!.ToJsonString(), rating.ToJsonString());
            Assert.Equal(value, rating.GetValue<double>());

            // The REST selection returns the same exact value as the stored document.
            var rest = (await host.Query.GetJson($"entries/{ids[slug]}?site=main&select=rating")).Expect(HttpStatusCode.OK);
            Assert.Equal(JsonValue.Create(value)!.ToJsonString(), rest.Json["fields"]!["rating"]!.ToJsonString());
        }
    }

    [Fact]
    public async Task Singleton_and_webhook_document_reads_are_cut_and_keep_their_shape()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("delivery", "Delivery article", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Delivery summary",
            ["body"] = new JsonObject { ["$markdown"] = "Delivery body secret." },
        }));
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var store = QueryStore(host);

        // GetSingletonAsync cuts a singleton document when given the selection's cut.
        var news = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("news", "News", site: "main"));
        await Routes.SettingsAsync(host, news);
        var settingsCut = Cut(engine, "sys", "settings");
        var singleton = await store.GetSingletonAsync(ReadSource.Published, "main", "settings", "", ["en"], Ct, settingsCut)!;
        Assert.NotNull(singleton);
        Assert.Empty(Document(singleton.DocumentJson)["fields"]!.AsObject());
        var wholeSingleton = await store.GetSingletonAsync(ReadSource.Published, "main", "settings", "", ["en"], Ct);
        Assert.NotNull(wholeSingleton);
        Assert.Contains("newsPage", Document(wholeSingleton.DocumentJson)["fields"]!.AsObject().Select(p => p.Key));

        // DeliveryDocumentsAsync cuts the delivered document's fields, keeps its version, and still evaluates where on the whole doc.
        var articleType = engine.Schema.FindType("article")!;
        var where = QueryParser.ParseWhere(new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-03-01" } }, [articleType]);
        var selection = SelectParser.Parse("heading");
        var scope = new ReadScope(ReadSource.Published, engine.Schema.FindSite("docs")!, Reader.Anonymous);
        var (existing, matching, withheld) = await engine.DeliveryDocumentsAsync(scope, [Guid.Parse(article)], "en", ["article"], where, selection, shape: true, Ct,
            shapeAs: Reader.Anonymous);
        Assert.Contains(Guid.Parse(article), existing);
        Assert.Empty(withheld);
        var delivery = matching[Guid.Parse(article)];
        Assert.Equal(["heading"], delivery.Body["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Delivery summary", delivery.Body.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Delivery body secret", delivery.Body.ToJsonString(), StringComparison.Ordinal);
        Assert.NotNull(delivery.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_search_reads_no_document_for_the_hit_past_its_page(bool snippet)
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        for (var i = 0; i < 4; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage($"okapi-{i}", $"Okapi {i}", site: "main", parent: root));
        }
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        foreach (var cut in new[] { null, Cut(engine, "heading", "landingPage"), Cut(engine, "sys", "landingPage") })
        {
            var query = new SearchQuery(ReadSource.Published, "main", "en", ["landingPage"], "okapi", [Reader.PublicVisibility], 50, QueryEngine.SearchFields(engine.Schema))
            {
                Snippet = snippet,
                Cut = cut,
            };
            var all = (await QueryStore(host).SearchAsync(query, Ct)).Items;
            Assert.Equal(4, all.Count);
            Assert.All(all, h => Assert.StartsWith("Okapi", (string?)Document(h.DocumentJson)["sys"]!["title"], StringComparison.Ordinal));
            foreach (var offset in new[] { 0, 1 })
            {
                var page = (await QueryStore(host).SearchAsync(query with { Limit = 2, Offset = offset }, Ct)).Items;
                // One more than asked for says there is another page. It has a place in the order, and nothing else is read of it.
                Assert.Equal(all.Skip(offset).Take(3).Select(h => (h.EntryId, h.SortValues[0])), page.Select(h => (h.EntryId, h.SortValues[0])));
                Assert.Equal(all.Skip(offset).Take(2).Select(h => (h.DocumentJson, h.Snippet)), page.Take(2).Select(h => (h.DocumentJson, h.Snippet)));
                Assert.Equal("", page[2].DocumentJson);
                Assert.Null(page[2].Snippet);
            }
        }

        // The pages a reader walks are those of one long page.
        var whole = (await host.Query.GetJson($"search?site=main&q=okapi&snippet={(snippet ? "true" : "false")}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var walked = new List<string>();
        for (string? cursor = ""; cursor is not null;)
        {
            var page = (await host.Query.GetJson($"search?site=main&q=okapi&limit=1&snippet={(snippet ? "true" : "false")}{(cursor.Length == 0 ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}"))
                .Expect(HttpStatusCode.OK).Json;
            walked.AddRange(page["items"]!.AsArray().Select(i => i!.ToJsonString()));
            cursor = (string?)page["next"];
        }
        Assert.Equal(whole.Select(i => i!.ToJsonString()), walked);
    }

    [Fact]
    public async Task Search_returns_cut_documents_and_keeps_snippets_and_sections()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home page", author));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("searching", "Searching", author, parent: root,
            extra: new JsonObject
            {
                ["summary"] = "How searching works.",
                ["body"] = JsonNode.Parse("""
                    {"type":"doc","attrs":{"schemaVersion":1},"content":[
                      {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"The section"}]},
                      {"type":"paragraph","content":[{"type":"text","text":"A zebralookup lives in this paragraph."}]}]}
                    """),
            }));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);

        var engine = host.Services.GetRequiredService<QueryEngine>();
        var cut = Cut(engine, "heading", "article");
        var store = QueryStore(host);
        var query = new SearchQuery(ReadSource.Published, "docs", "en", ["article"], "zebralookup", [Reader.PublicVisibility], 10, QueryEngine.SearchFields(engine.Schema))
        {
            Snippet = true,
            Cut = cut,
        };
        var page = await store.SearchAsync(query, Ct);
        var hit = Assert.Single(page.Items, h => h.EntryId == Guid.Parse(article));
        var fields = Document(hit.DocumentJson)["fields"]!.AsObject();
        Assert.Equal(["heading", "seoLine"], fields.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("zebralookup", hit.DocumentJson, StringComparison.Ordinal);
        Assert.DoesNotContain("How searching works", hit.DocumentJson, StringComparison.Ordinal);
        Assert.NotNull(hit.Snippet);
        Assert.Contains("zebralookup", hit.Snippet.Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal), StringComparison.Ordinal);
        // The text is kept with the search document: no document is read for the snippet.
        Assert.Null(hit.SnippetDocumentJson);
        Assert.Contains("zebralookup", hit.SnippetSource!.Text, StringComparison.Ordinal);

        async Task<DocumentHit> SearchAsync(string select)
        {
            var q = new SearchQuery(ReadSource.Published, "docs", "en", ["article"], "zebralookup", [Reader.PublicVisibility], 10, QueryEngine.SearchFields(engine.Schema))
            {
                Snippet = true,
                Cut = Cut(engine, select, "article"),
            };
            return Assert.Single((await store.SearchAsync(q, Ct)).Items, h => h.EntryId == Guid.Parse(article));
        }

        // When the selection keeps every searchable field, the returned document already holds the body and summary,
        // so no extra snippet document is read, nor for a text that isn't the document's as it is now.
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET snippet_etag = ''");
        var allSearchable = await SearchAsync("heading,summary,body,sections,social,feature");
        Assert.Null(allSearchable.SnippetDocumentJson);
        Assert.Contains("zebralookup", allSearchable.Snippet!);
        Assert.Equal("How searching works.", (string?)Document(allSearchable.DocumentJson)["fields"]!["summary"]);
        // Keeping the body but omitting the summary still needs the searchable-fields document for the snippet source/section.
        var bodyOnly = await SearchAsync("heading,body,sections,social,feature");
        Assert.Contains("zebralookup", bodyOnly.SnippetDocumentJson ?? bodyOnly.SnippetSource!.Text, StringComparison.Ordinal);
        Assert.Contains("zebralookup", bodyOnly.Snippet!);

        var found = (await host.Query.GetJson("search?site=docs&q=zebralookup&select=heading&snippet=true")).Expect(HttpStatusCode.OK).Json;
        var item = Assert.Single(found["items"]!.AsArray(), i => (string?)i!["id"] == article)!;
        Assert.Equal(["heading"], item["fields"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("zebralookup", item["fields"]!.ToJsonString(), StringComparison.Ordinal);
        var snippet = item["meta"]!["snippet"]!.AsObject();
        Assert.Contains("zebralookup", snippet["text"]!.GetValue<string>().Replace(SearchSnippets.Start.ToString(), "", StringComparison.Ordinal).Replace(SearchSnippets.Stop.ToString(), "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal("""{"field":"body","index":0,"heading":"The section","level":2}""", snippet["section"]!.ToJsonString());

        // Rich text included (all searchable fields selected): the snippet section comes from the returned document.
        foreach (var select in new[] { "heading,summary,body,sections,social,feature", "heading,body,sections,social,feature" })
        {
            var body = (await host.Query.GetJson($"search?site=docs&q=zebralookup&select={select}&snippet=true")).Expect(HttpStatusCode.OK).Json;
            var withBody = Assert.Single(body["items"]!.AsArray(), i => (string?)i!["id"] == article)!;
            Assert.Equal("""{"field":"body","index":0,"heading":"The section","level":2}""",
                withBody["meta"]!["snippet"]!["section"]!.ToJsonString());
        }
    }
}
