using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Media.NetVips;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Reading;

/// <summary>
/// The M19-A review's findings on typed reads: several sites, content the model has outgrown, what rich text carries,
/// required fields without a target, paging, a host per locale, and what many containers cost.
/// </summary>
public sealed class ShelfReadTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose() => Directory.Delete(_blobs, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Ns = Guid.Parse("7c1f5b1e-2d3a-4e0b-9a55-6f0e4d3c2b1b");

    private static Guid Id(string key) => Aronia.Plans.DeterministicId.Create(Ns, key);

    [Include(nameof(Memo.Keeper))]
    private sealed class MemoTemplate;

    [Include(nameof(Note.Keeper))]
    [Include(nameof(Note.Body), nameof(Quote.By))]
    private sealed class NoteTemplate;

    [Include(nameof(Quote.By))]
    private sealed class QuoteView;

    private static ReadIncludes Includes() => ReadIncludes.From([(typeof(Memo), typeof(MemoTemplate)), (typeof(Quote), typeof(QuoteView))]);

    private async Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null, params string[] steps)
    {
        var host = await AroniaTestHost.StartAsync<ReadingModel>(
            cms => cms.AddSite<ShelfSite>().AddSite<AnnexSite>().AddSite<TownsSite>().UseFileSystemBlobs(_blobs).UseNetVips(), configuration: configuration);
        var all = string.Join(",\n", (string[])[
            """{ "create": "keeper", "key": "nora", "fields": { "name": "Nora" } }""",
            """{ "create": "quote", "key": "shared", "fields": { "text": "Shared", "by": { "$key": "nora" } } }""",
            """{ "create": "note", "key": "home", "site": "shelf", "locale": "en", "fields": { "slug": "home", "heading": "Home", "mood": "calm" } }""",
            .. steps]);
        var plan = JsonNode.Parse($$"""{ "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Seed" }, "publish": true, "steps": [ {{all}} ] }""")!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        return host;
    }

    private static string Page(string key, string fields, string type = "note", string site = "shelf", string parent = "home", string locale = "en") =>
        $$"""{ "create": "{{type}}", "key": "{{key}}", "site": "{{site}}", "parent": { "$key": "{{parent}}" }, "locale": "{{locale}}", "fields": { "slug": "{{key}}", "heading": "{{key}}", {{fields}} } }""";

    private static Task<SiteReader> OpenAsync(AroniaTestHost host, string? site = "shelf", ReadIncludes? includes = null, ReadRequest? request = null) =>
        host.Services.GetRequiredService<SiteReaders>().OpenAsync((request ?? new()) with { Site = site }, includes, Ct).AsTask();

    private static async Task<T> ResolveAsync<T>(SiteReader site, string path) where T : class =>
        Assert.IsType<T>(Assert.IsType<ResolvedPage>(await site.ResolveAsync(path, Ct)).Page.Entry);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_site_reads_with_the_includes_of_the_types_it_has(bool annexFirst)
    {
        await using var host = await StartAsync(steps: """{ "create": "memo", "key": "memo", "site": "annex", "locale": "en", "fields": { "slug": "memo", "heading": "Memo", "keeper": { "$key": "nora" } } }""");
        var includes = Includes();
        async Task Annex() => Assert.Equal("Nora", (await ResolveAsync<Memo>(await OpenAsync(host, "annex", includes), "/")).Keeper!.Entry!.Name);
        async Task Shelf() => Assert.Equal("Home", (await ResolveAsync<Note>(await OpenAsync(host, "shelf", includes), "/en")).Heading);
        if (annexFirst)
        {
            await Annex();
            await Shelf();
        }
        else
        {
            await Shelf();
            await Annex();
        }
    }

    private const string Body = """
        "body": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
          { "type": "paragraph", "content": [ { "type": "text", "text": "Go ", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "$key": "home" }, "newTab": true } } ] } ] },
          { "type": "component", "attrs": { "key": "own", "componentType": "quote", "fields": { "text": "Own", "by": { "$key": "nora" } } } },
          { "type": "component", "attrs": { "key": "lent", "componentType": "quote", "ref": { "$key": "shared" } } } ] }
        """;

    [Fact]
    public async Task What_the_model_no_longer_has_is_left_out_of_a_read()
    {
        await using var host = await StartAsync(steps: Page("old", "\"mood\": \"loud\", \"tone\": \"loud\", \"tones\": [ \"calm\", \"loud\" ], \"keeper\": { \"$key\": \"nora\" }, " + Body + """
            , "blocks": [
              { "type": "tray1", "key": "a", "fields": { "items": [ { "type": "tray11", "key": "b", "fields": { "items": [] } }, { "type": "quote", "key": "c", "fields": { "text": "In" } } ] } },
              { "type": "tray11", "key": "d", "fields": { "items": [] } },
              { "type": "quote", "key": "e", "ref": { "$key": "shared" } } ]
            """));
        // As content a deploy left behind: a component type, an enum member and an entry type the code dropped.
        await Database.ExecuteAsync(host, """UPDATE aronia.published_documents SET doc = replace(replace(doc::text, '"tray11"', '"gone"'), '"loud"', '"shrill"')::jsonb WHERE entry_id = $1::uuid""", Id("old").ToString());
        (await host.Query.GetJson("sites/shelf/resolve?path=/en/old")).Expect(HttpStatusCode.OK);

        var note = await ResolveAsync<Note>(await OpenAsync(host), "/en/old");
        Assert.Equal(["a", "e"], note.Blocks.Select(b => b.Key));
        Assert.Equal(["c"], ((Tray1)note.Blocks[0].Value!).Items.Select(b => b.Key));
        // No value where there needn't be one, and the enum's first member where there must.
        Assert.Equal(((Tone?)null, Tone.Plain), (note.Tone, note.Mood));
        Assert.Equal([Tone.Calm], note.Tones);

        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{type}', '\"gone\"'), type = 'gone' WHERE entry_id = $1::uuid", Id("nora").ToString());
        var whole = await ResolveAsync<Note>(await OpenAsync(host, includes: ReadIncludes.From([(typeof(Note), typeof(NoteTemplate))])), "/en/old");
        Assert.Equal((Id("nora"), "Nora", (Keeper?)null), (whole.Keeper!.Id, whole.Keeper.Title, whole.Keeper.Entry));

        // Writing and migrating stay strict.
        var stored = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT (doc->'fields')::text FROM aronia.published_documents WHERE entry_id = $1::uuid", Id("old").ToString()))!)!.AsObject();
        Assert.Throws<JsonException>(() => ReadingModel.Model.Find<Note>()!.FromFields(stored));
    }

    [Fact]
    public async Task Rich_text_is_what_was_written_however_it_was_read()
    {
        await using var host = await StartAsync(steps: Page("text", "\"mood\": \"calm\", " + Body));
        var site = await OpenAsync(host, includes: ReadIncludes.From([(typeof(Note), typeof(NoteTemplate))]));
        var resolved = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/text", Ct));
        var note = (Note)resolved.Page.Entry;
        Assert.Contains("\"url\"", resolved.Page.Document["fields"]!["body"]!.ToJsonString(), StringComparison.Ordinal);

        var written = RichText<IBlock>.FromJson((JsonObject)JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
              { "type": "paragraph", "content": [ { "type": "text", "text": "Go ", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{Id("home")}}" }, "newTab": true } } ] } ] },
              { "type": "component", "attrs": { "key": "own", "componentType": "quote", "fields": { "text": "Own", "by": { "id": "{{Id("nora")}}" } } } },
              { "type": "component", "attrs": { "key": "lent", "componentType": "quote", "ref": "{{Id("shared")}}" } } ] }
            """)!);
        Assert.Equal(written, note.Body!);
        Assert.DoesNotContain("sys", note.Body!.ToString(), StringComparison.Ordinal);
        Assert.Equal(written.GetHashCode(), note.Body.GetHashCode());

        var fields = ReadingModel.Model.Find<Note>()!.ToFields(note);
        fields["slug"] = "text";
        var reply = (await host.Authoring.PatchJson($"entries/{Id("text")}", new JsonObject { ["locale"] = "en", ["set"] = fields })).Expect(HttpStatusCode.OK);
        Assert.True((bool)reply.Json["unchanged"]!, reply.Json.ToJsonString());
    }

    [Fact]
    public async Task References_of_components_in_rich_text_are_expanded_for_every_front_end()
    {
        await using var host = await StartAsync(steps: Page("text", "\"mood\": \"calm\", " + Body));
        var rest = (await host.Query.GetJson("sites/shelf/resolve?path=/en/text&select=" + Uri.EscapeDataString("*,body{...quote{*,by{*}}}"))).Expect(HttpStatusCode.OK);
        var nodes = rest.Json["entry"]!["fields"]!["body"]!["content"]!.AsArray();
        Assert.Equal(["Nora", "Nora"], nodes.Skip(1).Select(n => (string?)n!["attrs"]!["fields"]!["by"]!["fields"]!["name"]));
        // Without a selection they are references as everywhere else, and a type the field doesn't allow is refused.
        var plain = (await host.Query.GetJson("sites/shelf/resolve?path=/en/text")).Expect(HttpStatusCode.OK);
        Assert.Null(plain.Json["entry"]!["fields"]!["body"]!["content"]![1]!["attrs"]!["fields"]!["by"]!["fields"]);
        (await host.Query.GetJson("sites/shelf/resolve?path=/en/text&select=" + Uri.EscapeDataString("body{...keeper{name}}"))).Expect(HttpStatusCode.BadRequest);

        // A component view's include reaches there too.
        var site = await OpenAsync(host, includes: Includes());
        var page = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/text", Ct)).Page;
        Assert.Equal("Nora", (string?)page.Document["fields"]!["body"]!["content"]![1]!["attrs"]!["fields"]!["by"]!["fields"]!["name"]);
    }

    [Fact]
    public async Task A_required_field_whose_target_is_hidden_is_something_a_template_can_ask()
    {
        await using var host = await StartAsync();
        var sha = (string)(await MediaTests.UploadAsync(host, MediaTests.Jpeg(64, 48), "Ridge.jpg")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Ns}}", "changeset": { "title": "Label" }, "publish": true, "steps": [
              { "create": "image", "key": "photo", "locale": "en", "fields": { "blob": { "sha256": "{{sha}}" }, "alt": "A ridge" } },
              {{Page("label", $$"""
                "cover": { "$key": "photo" }, "source": { "kind": "internal", "ref": { "id": "{{Id("home")}}" } },
                "lead": { "type": "quote", "key": "l", "ref": "{{Id("shared")}}" }, "place": { "street": "Main Street" }
                """, "label").Replace("""{ "$key": "home" }""", $$"""{ "id": "{{Id("home")}}" }""", StringComparison.Ordinal)}} ] }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK);
        var live = await ResolveAsync<Label>(await OpenAsync(host), "/en/label");
        Assert.Equal(("A ridge", "/en", "Shared", "Main Street"), (live.Cover.File!.Alt, live.Source.Url, ((Quote)live.Lead.Value!).Text, live.Place.Street));

        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = ANY($1)", (object)new[] { Id("photo"), Id("home"), Id("shared") });
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = doc #- '{fields,place}' WHERE entry_id = $1::uuid", Id("label").ToString());
        var label = await ResolveAsync<Label>(await OpenAsync(host), "/en/label");
        Assert.Equal((Guid.Empty, (AssetFile?)null), (label.Cover.Id, label.Cover.File));
        Assert.Equal(((string?)null, (string?)null), (label.Source.Url, label.Source.Title));
        Assert.Equal(((IBlock?)null, false), (label.Lead.Value, label.Lead.IsShared));
        Assert.Equal(((string?)null, (Ref<Keeper>?)null), (label.Place.Street, label.Place.Keeper));
        // Anything a template prints of it works, and so does all of it as JSON.
        Assert.Contains("\"Street\":null", JsonSerializer.Serialize(label), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_entry_serializes_with_what_was_read_and_never_throws()
    {
        await using var host = await StartAsync(steps: Page("json", """
            "mood": "calm", "keeper": { "$key": "nora" }, "blocks": [ { "type": "quote", "key": "e", "ref": { "$key": "shared" } } ],
            """ + Body));
        var page = Assert.IsType<ResolvedPage>(await (await OpenAsync(host)).ResolveAsync("/en/json", Ct)).Page;
        var json = JsonNode.Parse(JsonSerializer.Serialize((Note)page.Entry))!;
        Assert.Equal(Id("nora").ToString(), (string?)json["Keeper"]!["Id"]);
        Assert.Equal("Nora", (string?)json["Keeper"]!["Title"]);
        Assert.False(json["Keeper"]!.AsObject().ContainsKey("Entry"));
        Assert.Equal("doc", (string?)json["Body"]!["type"]);
        Assert.Equal("e", (string?)json["Blocks"]![0]!["Key"]);
        Assert.Contains("\"title\":\"json\"", JsonSerializer.Serialize(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_path_is_resolved_in_its_own_locale()
    {
        await using var host = await StartAsync();
        await AddNbAsync(host, "home", "hjem", "Hjem");
        var site = await OpenAsync(host);
        Assert.Equal("Hjem", (await ResolveAsync<Note>(site, "/nb")).Heading);
        Assert.Equal("nb", site.Locale);
        Assert.Equal("Home", (await ResolveAsync<Note>(site, "/en")).Heading);
        Assert.Equal("en", site.Locale);
        // A path with nothing at it still says its locale, for what a 404 page reads.
        Assert.IsType<ResolvedNothing>(await site.ResolveAsync("/nb/ingenting", Ct));
        Assert.Equal("nb", site.Locale);
    }

    private static async Task AddNbAsync(AroniaTestHost host, string key, string slug, string heading, JsonObject? more = null)
    {
        var fields = new JsonObject { ["slug"] = slug, ["heading"] = heading };
        foreach (var (name, value) in more ?? [])
        {
            fields[name] = value?.DeepClone();
        }
        (await host.Authoring.PostJson($"entries/{Id(key)}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = fields })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{Id(key)}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Rich_text_another_locale_lends_has_its_links_and_components_expanded()
    {
        // The Norwegian document has no link or component of its own, so on its own it needs no expanding; the body it
        // borrows from English does.
        await using var host = await StartAsync(steps: Page("text", "\"mood\": \"calm\", " + Body));
        await AddNbAsync(host, "home", "hjem", "Hjem");
        await AddNbAsync(host, "text", "tekst", "Tekst");
        var rest = (await host.Query.GetJson("sites/shelf/resolve?path=/nb/tekst")).Expect(HttpStatusCode.OK);
        var body = rest.Json["entry"]!["fields"]!["body"]!["content"]!.AsArray();
        Assert.Equal("/nb", (string?)body[0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["sys"]!["url"]);
        Assert.True((bool)body[0]!["content"]![0]!["marks"]![0]!["attrs"]!["newTab"]!);
        Assert.Equal("Shared", (string?)body[2]!["attrs"]!["fields"]!["text"]);

        var site = await OpenAsync(host, request: new ReadRequest { Locale = "nb" });
        var page = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/nb/tekst", Ct)).Page;
        Assert.True(JsonNode.DeepEquals(rest.Json["entry"]!["fields"]!["body"], page.Document["fields"]!["body"]));
        Assert.Equal("Go ", ((Note)page.Entry).Body!.ToPlainText());
    }

    [Fact]
    public async Task A_shared_components_rich_text_has_its_links_expanded_on_a_page_with_none_of_its_own()
    {
        // The page's own document has no link and no component in rich text, so its own rich text needs no walk; the shared
        // saying's words, which come in as the saying is expanded, do.
        await using var host = await StartAsync(steps: [
            """{ "create": "saying", "key": "linked", "fields": { "text": "Linked", "words": { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Home", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "$key": "home" } } } ] } ] } ] } } }""",
            Page("lends", "\"mood\": \"calm\", \"blocks\": [ { \"type\": \"saying\", \"key\": \"lent\", \"ref\": { \"$key\": \"linked\" } } ]")]);
        var rest = (await host.Query.GetJson("sites/shelf/resolve?path=/en/lends")).Expect(HttpStatusCode.OK);
        var words = rest.Json["entry"]!["fields"]!["blocks"]![0]!["fields"]!["words"]!;
        Assert.Equal("/en", (string?)words["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["sys"]!["url"]);

        var site = await OpenAsync(host);
        var page = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/en/lends", Ct)).Page;
        Assert.True(JsonNode.DeepEquals(rest.Json["entry"]!["fields"]!["blocks"], page.Document["fields"]!["blocks"]));
    }

    [Fact]
    public async Task Fields_fall_back_and_decimals_are_exact()
    {
        await using var host = await StartAsync(steps: Page("priced", "\"mood\": \"calm\", \"summary\": \"In English.\", \"price\": \"12345678901234567.89\""));
        await AddNbAsync(host, "home", "hjem", "Hjem");
        await AddNbAsync(host, "priced", "priset", "Priset");
        var site = await OpenAsync(host);
        var resolved = Assert.IsType<ResolvedPage>(await site.ResolveAsync("/nb/priset", Ct));
        var note = (Note)resolved.Page.Entry;
        Assert.Equal(("Priset", "In English.", 12345678901234567.89m), (note.Heading, note.Summary, note.Price));
        Assert.True(JsonNode.DeepEquals((await host.Query.GetJson("sites/shelf/resolve?path=/nb/priset")).Expect(HttpStatusCode.OK).Json["entry"], resolved.Page.Document));
        Assert.Equal(["Priset"], (await site.Query<Note>().Where(n => n.Price, Is.EqualTo, 12345678901234567.89m).ToListAsync(Ct)).Select(n => n.Title));
        // The engine compares decimals for equality only, in process too (ARN0038 reports it at build time).
#pragma warning disable ARN0038
        var order = await Assert.ThrowsAsync<ProblemException>(() => site.Query<Note>().Where(n => n.Price, Is.GreaterThan, 1m).ToListAsync(Ct));
#pragma warning restore ARN0038
        Assert.Equal("notFilterable", order.Problem.Reason);
    }

    [Fact]
    public async Task A_host_per_locale_reads_each_locales_urls()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sites:towns:Locales:en:Origin"] = "https://www.example.com",
            ["Aronia:Sites:towns:Locales:nb:Origin"] = "https://www.example.no",
        }, """{ "create": "note", "key": "town", "site": "towns", "locale": "en", "fields": { "slug": "town", "heading": "Town", "mood": "calm" } }""", Page("inn", "\"mood\": \"calm\"", site: "towns", parent: "town"));
        await AddNbAsync(host, "town", "by", "By");

        var nb = await OpenAsync(host, "towns", request: new ReadRequest { Locale = "nb" });
        var rest = (await host.Query.GetJson("sites/towns/resolve?path=/inn&locale=nb")).Expect(HttpStatusCode.OK);
        // The inn has no Norwegian: the Norwegian host serves the English, whose own host has its canonical URL.
        var inn = Assert.IsType<ResolvedPage>(await nb.ResolveAsync("/inn", Ct));
        Assert.True(JsonNode.DeepEquals(rest.Json["entry"], inn.Page.Document));
        Assert.Equal(("inn", "en", "/inn", "nb"), (inn.Page.Title, inn.Page.Locale, inn.Page.Url, inn.Page.UrlLocale));
        Assert.Equal(("/inn", "en", "nb"), (inn.Canonical, inn.CanonicalLocale, inn.Locale));
        Assert.Equal(("By", "/", "nb"), (inn.Breadcrumbs[0].Title, inn.Breadcrumbs[0].Url, inn.Breadcrumbs[0].UrlLocale));
        Assert.Equal("Town", (await ResolveAsync<Note>(await OpenAsync(host, "towns", request: new ReadRequest { Locale = "en" }), "/")).Heading);
        // A path alone doesn't say the locale.
        var ambiguous = await Assert.ThrowsAsync<ProblemException>(async () => await (await OpenAsync(host, "towns")).ResolveAsync("/", Ct));
        Assert.Equal("missingLocale", ambiguous.Problem.Reason);
    }

    [Fact]
    public async Task A_private_site_is_personal_and_a_preview_token_is_for_its_site_while_it_lasts()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Query:PrivateSites:0"] = "shelf" });
        var reader = await OpenAsync(host);
        Assert.True(reader.Personal);
        Assert.Equal("Home", (await ResolveAsync<Note>(reader, "/en")).Heading);
        Assert.False((await OpenAsync(host, "annex")).Personal);

        var created = (await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "shelf", ["shared"] = true, ["changesets"] = new JsonArray() })).Expect(HttpStatusCode.Created).Json;
        var token = new ReadRequest { PreviewToken = (string)created["secret"]! };
        Assert.True((await OpenAsync(host, request: token)).Scope.Preview);
        Assert.Equal(ProblemCode.Refused, (await Assert.ThrowsAsync<ProblemException>(() => OpenAsync(host, "annex", request: token))).Problem.Code);
        (await host.Authoring.PostJson($"tokens/{(string)(created["token"] ?? created)["id"]!}/revoke")).Expect(HttpStatusCode.OK);
        Assert.Equal(ProblemCode.Unauthenticated, (await Assert.ThrowsAsync<ProblemException>(() => OpenAsync(host, request: token))).Problem.Code);
    }

    [Fact]
    public async Task A_list_is_read_page_by_page_with_the_engines_cursor()
    {
        await using var host = await StartAsync(steps: [.. Enumerable.Range(1, 5).Select(i => Page($"n{i}", $"\"mood\": \"calm\", \"rank\": {i}"))]);
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, Id("n2").ToString(), cs, new JsonObject { ["rank"] = 9 }, null)).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "shelf", shared: true, cs);

        async Task<List<string?>> Walk(ReadRequest? request)
        {
            var titles = new List<string?>();
            string? next = null;
            do
            {
                // A reader per page, as a request each.
                var page = await (await OpenAsync(host, request: request)).Query<Note>().WhereExists(n => n.Rank).OrderBy(n => n.Rank).Take(2).After(next).ToPageAsync(Ct);
                titles.AddRange(page.Items.Select(i => i.Title));
                Assert.InRange(page.Items.Count, 1, 2);
                next = page.Next;
            }
            while (next is not null);
            return titles;
        }
        Assert.Equal(["n1", "n2", "n3", "n4", "n5"], await Walk(null));
        Assert.Equal(["n1", "n3", "n4", "n5", "n2"], await Walk(new ReadRequest { PreviewToken = token }));

        var first = await (await OpenAsync(host)).Query<Note>().WhereExists(n => n.Rank).OrderBy(n => n.Rank).Take(2).ToPageAsync(Ct);
        var other = await Assert.ThrowsAsync<ProblemException>(async () => await (await OpenAsync(host)).Query<Note>().OrderByDescending(n => n.Rank).After(first.Next).ToPageAsync(Ct));
        Assert.Equal("badCursor", other.Problem.Reason);
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task Includes_in_many_containers_cost_a_read_next_to_nothing()
    {
        await using var host = await StartAsync();
        var includes = Includes();
        async Task<double> MeasureAsync(ReadIncludes? with)
        {
            var watch = Stopwatch.StartNew();
            await ResolveAsync<Note>(await OpenAsync(host, includes: with), "/en");
            return watch.Elapsed.TotalMilliseconds;
        }
        await MeasureAsync(null);
        var cold = await MeasureAsync(includes);
        // The cost is the processor's, so no statement shows it. Each pair is read under the same load, and the median leaves out the pairs it changed in.
        var pairs = new List<(double Without, double Declared)>();
        for (var i = 0; i < 101; i++)
        {
            pairs.Add((await MeasureAsync(null), await MeasureAsync(includes)));
        }
        static double Median(IEnumerable<double> values) => values.Order().ElementAt(50);
        var more = Median(pairs.Select(p => p.Declared - p.Without));
        TestContext.Current.TestOutputHelper?.WriteLine($"A resolve with twelve component types: {Median(pairs.Select(p => p.Without)):0.00} ms without includes, {more:0.00} ms more with one in every container ({cold:0.0} ms the first time).");
        // Twelve types nested four deep are twenty thousand places: every one checked again per read was 23 ms.
        Assert.InRange(more, double.MinValue, 5);
    }
}
