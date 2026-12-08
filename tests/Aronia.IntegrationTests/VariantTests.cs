using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry has an invariant part and a variant per locale. Each part has its own shared draft, versions and publish
/// state; an entry is live in a locale when its invariant part and that locale's variant are published.
/// </summary>
public sealed class VariantTests
{
    [Fact]
    public async Task A_new_entry_is_written_in_the_default_locale_and_live_only_there()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)en["entry"]!["locale"]);
        Assert.Equal("en", (string?)en["entry"]!["sys"]!["requestedLocale"]);
        JsonAssert.Empty(en["entry"]!["sys"]!["alternates"]);
        // Fallback locales don't get routes.
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        var read = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)read["locale"]);
        Assert.Equal(["en"], JsonAssert.Strings(read["sys"]!["locales"]));
        var nb = (await host.Authoring.GetJson($"entries/{root}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unpublished", (string?)nb["sys"]!["status"]);
        Assert.Null(nb["fields"]!["heading"]);
        Assert.Equal("2027-03-01", (string?)nb["fields"]!["publishedOn"]);
    }

    [Fact]
    public async Task Variants_publish_independently_and_report_each_others_urls()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var added = (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Hjem", (string?)added["entry"]!["fields"]!["heading"]);
        Assert.Equal("home", (string?)added["entry"]!["fields"]!["slug"]);
        Assert.Equal("unpublished", (string?)added["entry"]!["sys"]!["status"]);

        // A draft change in en doesn't ride along when nb is published.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Home, changed" } })).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en", "nb"], JsonAssert.Strings(published["published"]!["locales"]));
        Assert.Equal("nb", (string?)Assert.Single(published["published"]!["parts"]!.AsArray())!["locale"]);

        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal("Hjem", (string?)nb["fields"]!["heading"]);
        Assert.Equal("nb", (string?)nb["locale"]);
        Assert.Equal("/en", (string?)nb["sys"]!["alternates"]!["en"]);
        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal("Home", (string?)en["fields"]!["heading"]);
        Assert.Equal("/nb", (string?)en["sys"]!["alternates"]!["nb"]);

        var authoring = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changed", (string?)authoring["sys"]!["status"]);
        Assert.Equal("/nb", (string?)authoring["sys"]!["alternates"]!["nb"]);
    }

    [Fact]
    public async Task Invariant_fields_are_shared_by_every_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        // Written through the nb read, published as the invariant part alone.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["publishedOn"] = "2027-04-01" } })).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray() })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(Assert.Single(published["published"]!["parts"]!.AsArray())!["locale"]);

        foreach (var path in new[] { "/en", "/nb" })
        {
            var entry = (await host.Query.GetJson($"sites/docs/resolve?path={path}")).Expect(HttpStatusCode.OK).Json["entry"]!;
            Assert.Equal("2027-04-01", (string?)entry["fields"]!["publishedOn"]);
        }
    }

    [Fact]
    public async Task A_variant_cant_go_live_before_the_invariant_part()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var id = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));

        var problem = (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["invariant"] = false }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "invariantNotPublished");
        Assert.Equal("entries.publish", (string?)problem["fix"]!["operation"]);
        Assert.True((bool)problem["fix"]!["input"]!["invariant"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));

        // Publishing the invariant part alone makes the entry live nowhere yet.
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(id)));
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["invariant"] = false })).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Writing_a_new_locale_creates_its_variant_and_adding_one_twice_conflicts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var written = (await host.Authoring.PatchJson($"entries/{root}", new JsonObject
        {
            ["locale"] = "nb",
            ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en", "nb"], JsonAssert.Strings(written["entry"]!["sys"]!["locales"]));
        Assert.Equal("Hjem", (string?)written["entry"]!["fields"]!["heading"]);

        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb" })).Problem(HttpStatusCode.Conflict, "conflict", "variantExists");
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "de" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "de", ["set"] = new JsonObject { ["heading"] = "x" } })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_read_in_a_locale_combines_the_revisions_of_both_parts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var start = (long)(await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json["sys"]!["revision"]!;

        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-05-01" } })).Expect(HttpStatusCode.OK);
        var afterInvariant = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        // One revision sequence per entry: publishes take numbers too, so the read moves on past the start.
        Assert.True((long)afterInvariant["sys"]!["revision"]! > start);

        // A patch based on the revision before the invariant change still applies to a localized field ...
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "New" }, ["baseRevision"] = start })).Expect(HttpStatusCode.OK);
        // ... but not to the invariant field that changed since.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-06-01" }, ["baseRevision"] = start }))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
    }

    [Fact]
    public async Task Unpublishing_a_variant_keeps_the_other_locales_live_and_its_content_as_a_draft()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var unpublished = (await host.Authoring.PostJson($"entries/{root}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unpublished", (string?)unpublished["entry"]!["sys"]!["status"]);
        Assert.Equal("Hjem", (string?)unpublished["entry"]!["fields"]!["heading"]);

        // The path was published once: route history reports it gone (a 404), rather than serving another locale.
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!;
        JsonAssert.Empty(en["sys"]!["alternates"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));

        // Publishing again brings it back.
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Equal("Hjem", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task References_fall_back_through_the_sites_locale_chain()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // The tag is live in en only; the article's nb variant shows it through the nb → en fallback.
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["tags"] = new JsonArray(tag) } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!;
        var stub = Assert.Single(nb["fields"]!["tags"]!.AsArray())!;
        Assert.Equal(tag, (string?)stub["id"]);
        Assert.Equal("tag", (string?)stub["type"]);
        Assert.Equal("Guides", (string?)stub["sys"]!["title"]);
        Assert.Equal("Kari", (string?)nb["fields"]!["author"]!["sys"]!["title"]);
        Assert.Equal(author, (string?)nb["fields"]!["author"]!["id"]);
    }
}
