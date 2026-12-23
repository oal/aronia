using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// References follow the locale being read (docs/spec/06-api.md#entries-components-and-references-on-the-wire): a
/// document served from a fallback locale resolves every reference, link, shared component, asset and breadcrumb in
/// the reading locale's own fallback chain, while its own fields stay in the locale it was served from.
/// </summary>
public sealed class ReferenceLocaleTests
{
    private static JsonObject InternalLink(string target, string text = "the target") => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "{{text}}", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    private static JsonObject Link(string target, string? anchor = null)
    {
        var link = new JsonObject { ["kind"] = "internal", ["ref"] = target };
        if (anchor is not null)
        {
            link["anchor"] = anchor;
        }
        return link;
    }

    private static void AssertStub(JsonNode? sys, string? title, string? url, string? locale) =>
        Assert.Equal((title, url, locale), ((string?)sys!["title"], (string?)sys!["url"], (string?)sys!["locale"]));

    private static JsonObject RichLinkAttrs(JsonNode fields) =>
        (JsonObject)fields["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!;

    private static JsonObject CanonicalArticle(string slug, string heading, string author, string? parent = null, JsonObject? extra = null)
    {
        var article = Entries.Article(slug, heading, author, parent, extra: extra);
        article["site"] = "canonical";
        return article;
    }

    private static async Task AddNbAsync(Aronia.Testing.AroniaTestHost host, string id, JsonObject fields)
    {
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = fields })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    private static async Task<string[]> EventTagsAsync(Aronia.Testing.AroniaTestHost host, string type, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host);
        await using var command = connection.Command(
            "SELECT cache_tags FROM aronia.events WHERE type = $1 AND entry_id = $2::uuid ORDER BY position DESC LIMIT 1", type, Guid.Parse(entry));
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return TestDb.Texts(reader, 0);
    }

    [Fact]
    public async Task A_fallback_document_on_a_prefixed_site_resolves_references_in_the_reading_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        // The target is live in both locales, with its own title and path in each; the tag too.
        var target = await Entries.CreateAsync(host, Entries.Article("target", "Target en", author, parent: root));
        await AddNbAsync(host, target, new JsonObject { ["slug"] = "mal", ["heading"] = "Mål" });
        var onlyEn = await Entries.CreateAndPublishAsync(host, Entries.Article("only", "Only en", author, parent: root));
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Tag en" } });
        await AddNbAsync(host, tag, new JsonObject { ["label"] = "Stikkord nb" });
        // A shared component live in both locales, whose own link points at the target.
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Hero en", ["callToAction"] = Link(target) },
        });
        await AddNbAsync(host, hero, new JsonObject { ["headline"] = "Helten nb" });
        // An asset live in both locales: its stub takes the reading locale's alt.
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "image", ["fields"] = new JsonObject { ["alt"] = "Bilde en" } });
        await AddNbAsync(host, image, new JsonObject { ["alt"] = "Bilde nb" });

        // The source is live in en only, so reading it in nb serves en's document.
        var source = await Entries.CreateAndPublishAsync(host, Entries.Article("source", "Kilde en", author, parent: root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = target },
            ["callToAction"] = Link(target, "top"),
            ["body"] = InternalLink(target),
            ["tags"] = new JsonArray(tag),
            ["sections"] = new JsonArray(new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = hero }),
            ["hero"] = new JsonObject { ["id"] = image },
            ["feature"] = new JsonObject { ["key"] = "f1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Embedded en", ["callToAction"] = Link(target) } },
        }));
        // Its own fields stay en's, while every reference resolves nb's target.
        var read = (await host.Query.GetJson($"entries/{source}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)read["locale"]);
        Assert.Equal("nb", (string?)read["sys"]!["requestedLocale"]);
        Assert.Equal("Kilde en", (string?)read["fields"]!["heading"]);
        var fields = read["fields"]!;
        AssertStub(fields["related"]!["sys"], "Mål", "/nb/mal", "nb");
        Assert.Equal("""/nb/mal#top""", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["callToAction"]!["locale"]);
        var link = RichLinkAttrs(fields);
        AssertStub(link["ref"]!["sys"], "Mål", "/nb/mal", "nb");
        Assert.Equal("/nb/mal", (string?)link["url"]);
        Assert.Equal("nb", (string?)link["ref"]!["sys"]!["locale"]);
        var tagStub = fields["tags"]!.AsArray().Single()!;
        Assert.Equal(tag, (string?)tagStub["id"]);
        Assert.Equal("Stikkord nb", (string?)tagStub["sys"]!["title"]);
        // An asset's stub comes from its document in the reading locale too.
        Assert.Equal(("Bilde nb", "Bilde nb"), ((string?)fields["hero"]!["alt"], (string?)fields["hero"]!["sys"]!["title"]));
        // A shared component is expanded in the reading locale too, with its own reference resolved the same way.
        var sections = fields["sections"]!.AsArray();
        var shared = sections.Single(s => (string?)s!["key"] == "s1")!;
        Assert.Equal("nb", (string?)shared["sys"]!["locale"]);
        Assert.Equal("Helten nb", (string?)shared["fields"]!["headline"]);
        Assert.Equal("/nb/mal", (string?)shared["fields"]!["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)shared["fields"]!["callToAction"]!["locale"]);
        // An embedded component's fields stay en's (they belong to the served document), while its link follows nb.
        Assert.Equal("Embedded en", (string?)fields["feature"]!["fields"]!["headline"]);
        Assert.Equal("/nb/mal", (string?)fields["feature"]!["fields"]!["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["feature"]!["fields"]!["callToAction"]!["locale"]);
        // A target live only in en keeps en's document, title and own URL.
        var onlySource = await Entries.CreateAndPublishAsync(host, Entries.Article("only-source", "Only source", author, parent: root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = onlyEn },
        }));
        var onlyRead = (await host.Query.GetJson($"entries/{onlySource}?site=docs&locale=nb&select=related")).Expect(HttpStatusCode.OK).Json;
        AssertStub(onlyRead["fields"]!["related"]!["sys"], "Only en", "/en/only", "en");

        // Expanded references are the target's nb document, nested levels included.
        var expanded = (await host.Query.GetJson($"entries/{source}?site=docs&locale=nb&select=" +
            Uri.EscapeDataString("related{heading},sections{...hero{headline,callToAction}}"))).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Mål", (string?)expanded["related"]!["fields"]!["heading"]);
        Assert.Equal("nb", (string?)expanded["related"]!["locale"]);
        Assert.Equal("/nb/mal", (string?)expanded["related"]!["sys"]!["url"]);
        var expandedHero = expanded["sections"]!.AsArray().Single(s => (string?)s!["key"] == "s1")!;
        Assert.Equal("Helten nb", (string?)expandedHero["fields"]!["headline"]);
        Assert.Equal("/nb/mal", (string?)expandedHero["fields"]!["callToAction"]!["url"]);

        // The same through a listing.
        var listed = (await host.Query.GetJson("entries?site=docs&type=article&locale=nb&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Single(i => (string?)i!["id"] == source)!;
        Assert.Equal("Mål", (string?)listed["fields"]!["related"]!["sys"]!["title"]);
        Assert.Equal("/nb/mal", (string?)listed["fields"]!["related"]!["sys"]!["url"]);
    }

    [Fact]
    public async Task A_host_per_locales_fallback_document_uses_the_reading_locales_title_content_and_urls()
    {
        await using var host = await Hosts.StartWithHostsAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAsync(host, new JsonObject { ["type"] = "article", ["site"] = "hosts", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-01-01", ["author"] = author } });
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        // The target is live in both locales: reading nb shows nb's title and content, its own path on nb's host.
        var target = await Entries.CreateAsync(host, new JsonObject { ["type"] = "article", ["site"] = "hosts", ["parent"] = root, ["fields"] = new JsonObject { ["slug"] = "target", ["heading"] = "Target en", ["publishedOn"] = "2027-01-01", ["author"] = author } });
        await AddNbAsync(host, target, new JsonObject { ["slug"] = "mal", ["heading"] = "Mål" });
        // Another is live only in en under the target: nb's host serves it at nb's fallback route.
        var onlyEn = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "article", ["site"] = "hosts", ["parent"] = target, ["fields"] = new JsonObject { ["slug"] = "only", ["heading"] = "Only en", ["publishedOn"] = "2027-01-01", ["author"] = author } });
        var source = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "article", ["site"] = "hosts", ["parent"] = root,
            ["fields"] = new JsonObject
            {
                ["slug"] = "source", ["heading"] = "Source en", ["publishedOn"] = "2027-01-01", ["author"] = author,
                ["related"] = new JsonObject { ["id"] = target },
                ["callToAction"] = Link(target),
                ["body"] = InternalLink(target),
            },
        });
        // Reading nb serves en's document at nb's fallback route; its references resolve in nb.
        var resolved = (await host.Query.GetJson("sites/hosts/resolve?path=/source&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)resolved["entry"]!["locale"]);
        Assert.Equal("nb", (string?)resolved["route"]!["locale"]);
        var fields = resolved["entry"]!["fields"]!;
        AssertStub(fields["related"]!["sys"], "Mål", "/mal", "nb");
        Assert.Equal("/mal", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["callToAction"]!["locale"]);
        AssertStub(RichLinkAttrs(fields)["ref"]!["sys"], "Mål", "/mal", "nb");
        // The en-only target has en's title, at nb's fallback route.
        var onlySource = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "article", ["site"] = "hosts", ["parent"] = root,
            ["fields"] = new JsonObject
            {
                ["slug"] = "only-source", ["heading"] = "Only source", ["publishedOn"] = "2027-01-01", ["author"] = author,
                ["related"] = new JsonObject { ["id"] = onlyEn },
            },
        });
        var onlyFields = (await host.Query.GetJson("sites/hosts/resolve?path=/only-source&locale=nb")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!;
        AssertStub(onlyFields["related"]!["sys"], "Only en", "/mal/only", "nb");

        var expanded = (await host.Query.GetJson($"entries/{source}?site=hosts&locale=nb&select=related{{heading}}")).Expect(HttpStatusCode.OK).Json;
        var related = expanded["fields"]!["related"]!;
        Assert.Equal("nb", (string?)related["locale"]);
        Assert.Equal("Mål", (string?)related["fields"]!["heading"]);
        Assert.Equal("/mal", (string?)related["sys"]!["url"]);
        Assert.Equal("nb", (string?)related["sys"]!["locale"]);

        // Breadcrumbs of a page served from a fallback document read the ancestors in nb.
        var deep = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "article", ["site"] = "hosts", ["parent"] = onlyEn, ["fields"] = new JsonObject { ["slug"] = "deep", ["heading"] = "Deep", ["publishedOn"] = "2027-01-01", ["author"] = author } });
        var crumbs = (await host.Query.GetJson("sites/hosts/resolve?path=/mal/only/deep&locale=nb")).Expect(HttpStatusCode.OK).Json["breadcrumbs"]!.AsArray();
        Assert.Equal([root, target, onlyEn], crumbs.Select(c => (string?)c!["id"]));
        Assert.Equal(["Hjem", "Mål", "Only en"], crumbs.Select(c => (string?)c!["sys"]!["title"]));
        Assert.Equal(["/", "/mal", "/mal/only"], crumbs.Select(c => (string?)c!["sys"]!["url"]));
        Assert.Equal(["nb", "nb", "nb"], crumbs.Select(c => (string?)c!["sys"]!["locale"]));
    }

    [Fact]
    public async Task A_page_served_by_canonical_fallback_routing_is_read_in_its_routes_locale()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // Use the canonical site's tree: a root page in both locales, a target in both, a source in en only.
        var home = await Entries.CreateAsync(host, CanonicalArticle("home", "Home", author));
        (await host.Authoring.PostJson($"entries/{home}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem nb" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{home}/publish")).Expect(HttpStatusCode.OK);
        var target = await Entries.CreateAsync(host, CanonicalArticle("target", "Target en", author, parent: home));
        (await host.Authoring.PostJson($"entries/{target}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "mal", ["heading"] = "Mål" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{target}/publish")).Expect(HttpStatusCode.OK);
        var source = await Entries.CreateAndPublishAsync(host, CanonicalArticle("source", "Source en", author, parent: home, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = target },
            ["callToAction"] = Link(target),
            ["body"] = InternalLink(target),
        }));
        // `/nb/source` is nb's fallback route, serving en's document.
        var served = (await Routes.ResolveAsync(host, "/nb/source", "canonical")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(source, (string?)served["entry"]!["id"]);
        Assert.Equal("en", (string?)served["entry"]!["locale"]);
        Assert.Equal("Source en", (string?)served["entry"]!["fields"]!["heading"]);
        var fields = served["entry"]!["fields"]!;
        AssertStub(fields["related"]!["sys"], "Mål", "/nb/mal", "nb");
        Assert.Equal("/nb/mal", (string?)fields["callToAction"]!["url"]);
        Assert.Equal("nb", (string?)fields["callToAction"]!["locale"]);
        Assert.Equal("/nb/mal", (string?)RichLinkAttrs(fields)["url"]);
        var expanded = (await host.Query.GetJson($"entries/{source}?site=canonical&locale=nb&select=related{{heading}}")).Expect(HttpStatusCode.OK).Json["fields"]!["related"]!;
        Assert.Equal("nb", (string?)expanded["locale"]);
        Assert.Equal("Mål", (string?)expanded["fields"]!["heading"]);
        Assert.Equal("/nb/mal", (string?)expanded["sys"]!["url"]);
    }

    [Fact]
    public async Task Visibility_in_the_reading_locale_does_not_fall_back_to_another_locales_document()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        var target = await Entries.CreateAsync(host, Entries.Article("target", "Target en", author, parent: root));
        await AddNbAsync(host, target, new JsonObject { ["slug"] = "mal", ["heading"] = "Mål" });
        // The nb document is for members only, while the en document remains public (one document's visibility, as a
        // stored restricted variant leaves the entry's own visibility unchanged).
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid AND locale = 'nb'", target);
        var source = await Entries.CreateAndPublishAsync(host, Entries.Article("source", "Source", author, parent: root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = target },
            ["callToAction"] = Link(target),
            ["body"] = InternalLink(target),
        }));
        // A direct read in nb is refused (not served from en), and so is the reference.
        (await host.Query.GetJson($"entries/{target}?site=docs&locale=nb")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
        var read = (await host.Query.GetJson($"entries/{source}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Null(read["related"]);
        Assert.Null(read["callToAction"]);
        Assert.Null(RichLinkAttrs(read)["url"]);
        Assert.Null(RichLinkAttrs(read)["ref"]!["sys"]!["url"]);
        // A member sees nb's document, title and URL.
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var member = (await host.Query.GetJson($"entries/{source}?site=docs&locale=nb", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token))).Expect(HttpStatusCode.OK).Json["fields"]!;
        AssertStub(member["related"]!["sys"], "Mål", "/nb/mal", "nb");
        Assert.Equal("/nb/mal", (string?)member["callToAction"]!["url"]);
    }

    [Fact]
    public async Task Publishing_or_unpublishing_the_target_in_the_reading_locale_purges_the_page_that_showed_its_fallback()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" });
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target en", author, parent: root));
        var source = await Entries.CreateAndPublishAsync(host, Entries.Article("source", "Source", author, parent: root, extra: new JsonObject
        {
            ["related"] = new JsonObject { ["id"] = target },
        }));
        var page = await host.Query.GetJson($"entries/{source}?site=docs&locale=nb&select=related");
        page.Expect(HttpStatusCode.OK);
        Assert.Equal("Target en", (string?)page.Json["fields"]!["related"]!["sys"]!["title"]);
        Assert.Contains($"e:{source}", page.Header("Cache-Tag")!.Split(','));
        // Making it live in nb changes what the page shows: the event carries the page's tag.
        await AddNbAsync(host, target, new JsonObject { ["slug"] = "mal", ["heading"] = "Mål" });
        Assert.Contains($"e:{source}", await EventTagsAsync(host, "entry.published", target));
        page = await host.Query.GetJson($"entries/{source}?site=docs&locale=nb&select=related");
        page.Expect(HttpStatusCode.OK);
        Assert.Equal("Mål", (string?)page.Json["fields"]!["related"]!["sys"]!["title"]);
        // Taking it down in nb shows the fallback again, and purges the page again.
        (await host.Authoring.PostJson($"entries/{target}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Contains($"e:{source}", await EventTagsAsync(host, "entry.unpublished", target));
        page = (await host.Query.GetJson($"entries/{source}?site=docs&locale=nb&select=related")).Expect(HttpStatusCode.OK);
        Assert.Equal("Target en", (string?)page.Json["fields"]!["related"]!["sys"]!["title"]);
    }

    [Fact]
    public async Task Breadcrumbs_of_a_canonical_fallback_page_read_the_ancestors_in_the_routes_locale()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // The root page is the site's tree root, live in both locales with different titles and paths.
        var root = await Entries.CreateAsync(host, CanonicalArticle("home", "Home en", author));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem nb" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var page = await Entries.CreateAndPublishAsync(host, CanonicalArticle("only", "Only en", author, parent: root));
        // The child is live in en only: nb's fallback route serves its en document.
        var served = (await Routes.ResolveAsync(host, "/nb/only", "canonical")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(page, (string?)served["entry"]!["id"]);
        Assert.Equal("en", (string?)served["entry"]!["locale"]);
        var crumbs = served["breadcrumbs"]!.AsArray();
        Assert.Equal([root], crumbs.Select(c => (string?)c!["id"]));
        Assert.Equal(["Hjem nb"], crumbs.Select(c => (string?)c!["sys"]!["title"]));
        Assert.Equal(["/nb"], crumbs.Select(c => (string?)c!["sys"]!["url"]));
        Assert.Equal(["nb"], crumbs.Select(c => (string?)c!["sys"]!["locale"]));
    }
}
