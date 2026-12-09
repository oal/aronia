using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>The M1 path over HTTP: create and patch the shared draft, publish, resolve on the Query API.</summary>
public sealed class EntryFlowTests
{
    [Fact]
    public async Task Create_patch_publish_and_resolve_over_http()
    {
        await using var host = await Hosts.StartAsync();

        var created = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", "Home", site: "main"))).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        Assert.Equal($"/api/authoring/v1/entries/{id}", created.Response.Headers.Location?.ToString());
        Assert.Equal("unpublished", (string?)created.Json["entry"]!["sys"]!["status"]);
        Assert.Equal(1, (long)created.Json["draft"]!["revision"]!);
        Assert.Equal("shared", (string?)created.Json["target"]!["kind"]);

        var patched = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = new JsonObject { ["summary"] = "The front page" },
            ["baseRevision"] = 1,
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(2, (long)patched.Json["entry"]!["sys"]!["revision"]!);
        var change = Assert.Single(patched.Json["changes"]!.AsArray());
        Assert.Equal("summary", (string?)change!["path"]);
        Assert.Null(change["before"]);
        Assert.Equal("The front page", (string?)change["after"]);
        Assert.Equal("entries.update", (string?)patched.Json["undo"]!["operation"]);
        Assert.Equal("\"2\"", patched.Header("ETag"));

        var published = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("published", (string?)published.Json["entry"]!["sys"]!["status"]);
        Assert.Equal("/", (string?)published.Json["entry"]!["sys"]!["url"]);
        Assert.Equal(1, (int)published.Json["published"]!["number"]!);
        Assert.Null(published.Json["draft"]);
        Assert.Equal("/", (string?)published.Json["links"]!["live"]);

        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        Assert.Equal("entry", (string?)resolved.Json["kind"]);
        var entry = resolved.Json["entry"]!;
        Assert.Equal(id, (string?)entry["id"]);
        Assert.Equal("landingPage", (string?)entry["type"]);
        Assert.Equal("en", (string?)entry["locale"]);
        Assert.Equal("Home", (string?)entry["sys"]!["title"]);
        Assert.Equal("/", (string?)entry["sys"]!["url"]);
        Assert.Equal("The front page", (string?)entry["fields"]!["summary"]);
        Assert.Equal("2027-03-01", (string?)entry["fields"]!["publishedOn"]);
        Assert.Equal("/", (string?)resolved.Json["route"]!["path"]);
        Assert.Empty(resolved.Json["breadcrumbs"]!.AsArray());
        Assert.Equal(host.Services.GetSchemaHash(), resolved.Header("Aronia-Schema"));
        Assert.Equal($"e:{id}", resolved.Header("Cache-Tag"));
        Assert.StartsWith("public", resolved.Header("Cache-Control"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Child_pages_resolve_under_their_parent_with_breadcrumbs()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("hello-world", "Hello", site: "main", parent: root));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("more", "More", site: "main", parent: child));

        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/hello-world/more/")).Expect(HttpStatusCode.OK);

        Assert.Equal("/hello-world/more", (string?)resolved.Json["entry"]!["sys"]!["url"]);
        Assert.Equal(child, (string?)resolved.Json["entry"]!["sys"]!["parent"]);
        var crumbs = resolved.Json["breadcrumbs"]!.AsArray();
        Assert.Equal(2, crumbs.Count);
        Assert.Equal(root, (string?)crumbs[0]!["id"]);
        Assert.Equal("Home", (string?)crumbs[0]!["sys"]!["title"]);
        Assert.Equal("/", (string?)crumbs[0]!["sys"]!["url"]);
        Assert.Equal("/hello-world", (string?)crumbs[1]!["sys"]!["url"]);
        Assert.Equal("landingPage", (string?)crumbs[1]!["type"]);
    }

    [Fact]
    public async Task The_query_api_serves_published_content_only()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Published heading", site: "main"));
        await Entries.CreateAsync(host, Entries.LandingPage("draft-only", "Never published", site: "main", parent: id));

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Draft heading" } })).Expect(HttpStatusCode.OK);

        var authoring = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        Assert.Equal("changed", (string?)authoring.Json["sys"]!["status"]);
        Assert.Equal("Draft heading", (string?)authoring.Json["fields"]!["heading"]);

        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        Assert.Equal("Published heading", (string?)resolved.Json["entry"]!["fields"]!["heading"]);

        (await host.Query.GetJson("sites/main/resolve?path=/draft-only")).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Nulls_are_never_omitted_and_every_field_is_present()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));

        var entry = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json["entry"]!.AsObject();

        var fields = entry["fields"]!.AsObject();
        Assert.Equal(
            ["alias", "body", "content", "eventStart", "extra", "featured", "heading", "headingUpper", "history", "keywords", "links", "location", "opensAt", "price", "promos",
                "publishedOn", "rating", "readingMinutes", "scores", "slug", "status", "summary", "tagline", "teaser", "title", "views", "words"],
            fields.Select(f => f.Key).Order(StringComparer.Ordinal));
        // 'title' is the deprecated alias of the renamed 'heading' ([RenamedFrom("title")]).
        Assert.Equal((string?)fields["heading"], (string?)fields["title"]);
        // Computed values are computed when the entry is published.
        Assert.Equal("HELLO", (string?)fields["headingUpper"]);
        Assert.Equal(0, (int)fields["words"]!);
        Assert.Equal("0", (string?)fields["price"]);
        Assert.Equal("draft", (string?)fields["status"]);
        JsonAssert.Empty(fields["keywords"]);
        Assert.True(fields.ContainsKey("summary") && fields["summary"] is null);
        Assert.Equal("Welcome", (string?)fields["tagline"]);
        Assert.Equal(0, (int)fields["readingMinutes"]!);
        Assert.False((bool)fields["featured"]!);
        Assert.Equal("doc", (string?)fields["body"]!["type"]);

        var sys = entry["sys"]!.AsObject();
        foreach (var key in new[] { "site", "version", "status", "title", "url", "alternates", "createdAt", "updatedAt", "publishedAt", "firstPublishedAt", "parent", "requestedLocale" })
        {
            Assert.True(sys.ContainsKey(key), $"sys.{key} is missing");
        }
        Assert.True(sys["parent"] is null);
        Assert.Equal("2027-03-01T09:00:00Z", (string?)sys["publishedAt"]);
    }

    [Fact]
    public async Task Resolve_reports_unknown_sites_and_missing_paths_as_problems()
    {
        await using var host = await Hosts.StartAsync();

        (await host.Query.GetJson("sites/nope/resolve?path=/")).Problem(HttpStatusCode.NotFound, "not_found", "site");
        (await host.Query.GetJson("sites/main/resolve?path=/missing")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        (await host.Query.GetJson("sites/main/resolve")).Problem(HttpStatusCode.BadRequest, "usage", "badPath");
    }

    [Fact]
    public async Task Pages_in_a_prefixed_site_get_a_route_in_every_locale()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Docs", site: "docs"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guide", "Guide", site: "docs", parent: root));

        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb/guide")).Expect(HttpStatusCode.OK);
        Assert.Equal("nb", (string?)nb.Json["entry"]!["locale"]);
        Assert.Equal("nb", (string?)nb.Json["entry"]!["sys"]!["requestedLocale"]);
        Assert.Equal("/nb/guide", (string?)nb.Json["entry"]!["sys"]!["url"]);
        Assert.Equal("/nb", (string?)nb.Json["breadcrumbs"]![0]!["sys"]!["url"]);

        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
        Assert.Equal("en", (string?)en.Json["entry"]!["locale"]);
        (await host.Query.GetJson("sites/docs/resolve?path=/guide")).Expect(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Republishing_a_parent_with_a_new_slug_moves_its_subtree()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var parent = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guides", "Guides", site: "main", parent: root));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("intro", "Intro", site: "main", parent: parent));

        (await host.Authoring.PatchJson($"entries/{parent}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "docs" } })).Expect(HttpStatusCode.OK);
        // Routes come from published state only: the draft slug changes nothing yet.
        (await host.Query.GetJson("sites/main/resolve?path=/guides/intro")).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{parent}/publish")).Expect(HttpStatusCode.OK);

        var moved = (await host.Query.GetJson("sites/main/resolve?path=/docs/intro")).Expect(HttpStatusCode.OK);
        Assert.Equal("/docs/intro", (string?)moved.Json["entry"]!["sys"]!["url"]);
        // Route history: the old URLs of the page and its subtree redirect to the new ones.
        var redirect = (await host.Query.GetJson("sites/main/resolve?path=/guides/intro")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("redirect", (string?)redirect["kind"]);
        Assert.Equal("/docs/intro", (string?)redirect["location"]);
        Assert.Equal(301, (int?)redirect["status"]);
        Assert.Equal("/docs", (string?)(await host.Query.GetJson("sites/main/resolve?path=/guides")).Json["location"]);
    }

    [Fact]
    public async Task Typed_values_round_trip_through_the_generated_serializers()
    {
        await using var host = await Hosts.StartAsync();
        var page = new TestModel.LandingPage
        {
            Heading = "Typed",
            Summary = "From C#",
            ReadingMinutes = 7,
            Views = 1234567890123,
            Rating = 4.5,
            Featured = true,
            PublishedOn = new DateOnly(2027, 3, 1),
            OpensAt = new TimeOnly(9, 30),
            EventStart = new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.FromHours(1)),
            Body = RichText.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Hi" } ] } ] }"""),
            Price = 19.90m,
            Status = TestModel.PageStatus.InReview,
            Keywords = ["alpha", "beta"],
            Scores = [3, 7],
            History = [TestModel.PageStatus.Draft, TestModel.PageStatus.Published],
            Alias = "typed-alias",
            Location = new GeoPoint(59.91, 10.75),
            Extra = System.Text.Json.JsonDocument.Parse("""{ "any": [1, "two", null] }""").RootElement.Clone(),
            Content = RichText<TestModel.ISection>.FromJson(System.Text.Json.Nodes.JsonNode.Parse("""
                { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
                  { "type": "paragraph", "content": [ { "type": "text", "text": "Two words" } ] },
                  { "type": "component", "attrs": { "key": "Ab12", "componentType": "faq", "fields": { "items": [] } } } ] }
                """)!.AsObject()),
            Promos = [new Component<TestModel.Promo>(new TestModel.BigPromo { Text = "Big", Wide = true }), new Component<TestModel.Promo>(new TestModel.Promo { Text = "Small" })],
            Links = [new TestModel.LinkItem { Label = "Example", Target = Link.External("https://example.com") }, new TestModel.LinkItem { Label = "None" }],
        };

        var created = await host.CreateAsync(page, TestModel.MainSite.Definition, slug: "typed");
        await host.PublishAsync(created.Entry.Id);

        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        var info = TestModel.TestModel.Model.Find<TestModel.LandingPage>()!;
        var fields = resolved.Json["entry"]!["fields"]!.AsObject();
        var read = info.FromFields(fields);
        // Lists and JSON compare by reference in a record, so they are compared on their own.
        Assert.Equal(page.Keywords, read.Keywords);
        Assert.Equal(page.Scores, read.Scores);
        Assert.Equal(page.History, read.History);
        Assert.Equal(page.Extra!.Value.GetRawText().Replace(" ", ""), read.Extra!.Value.GetRawText());
        Assert.Equal(page.Promos.Select(p => p.Value), read.Promos.Select(p => p.Value));
        Assert.IsType<TestModel.BigPromo>(read.Promos[0].Value);
        Assert.Equal(page with
        {
            EventStart = page.EventStart!.Value.ToUniversalTime(),
            Keywords = read.Keywords, Scores = read.Scores, History = read.History, Extra = read.Extra, Promos = read.Promos, Links = read.Links, Price = 19.9m,
        }, read);
        Assert.Equal(page.Links, read.Links);
        Assert.Equal("2027-03-01T09:00:00Z", (string?)fields["eventStart"]);
        Assert.Equal("19.9", (string?)fields["price"]);
        Assert.Equal("inReview", (string?)fields["status"]);
        Assert.Equal(59.91, (double)fields["location"]!["lat"]!);
        Assert.Equal("Ab12", (string?)fields["content"]!["content"]![1]!["attrs"]!["key"]);
        // Computed when published: the words of both rich-text fields, and the heading in capitals.
        Assert.Equal(3, (int)fields["words"]!);
        Assert.Equal("TYPED", (string?)fields["headingUpper"]);
    }
}

internal static class ServiceProviderExtensions
{
    public static string GetSchemaHash(this IServiceProvider services) =>
        ((Aronia.Schema.SchemaRegistry)services.GetService(typeof(Aronia.Schema.SchemaRegistry))!).Schema.Hash;
}
