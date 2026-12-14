using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>Components are embedded in an entry and addressed by keys that stay the same across reorders and versions.</summary>
public sealed class ComponentTests
{
    private static JsonObject Hero(string headline, string? key = null)
    {
        var hero = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } };
        if (key is not null)
        {
            hero["key"] = key;
        }
        return hero;
    }

    private static JsonObject Faq(params (string Question, string Answer)[] items) => new()
    {
        ["type"] = "faq",
        ["fields"] = new JsonObject
        {
            ["items"] = new JsonArray([.. items.Select(i => (JsonNode)new JsonObject
            {
                ["type"] = "faqItem",
                ["fields"] = new JsonObject { ["question"] = i.Question, ["answer"] = Doc(i.Answer) },
            })]),
        },
    };

    private static JsonObject Doc(string text) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "{{text}}" } ] } ] }
        """)!.AsObject();

    [Fact]
    public async Task Components_get_keys_that_survive_reorders_round_trips_and_publishes()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var created = (await host.Authoring.PostJson("entries", Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Hero("Welcome"), Faq(("Why?", "Because.")), Hero("Bye", "Mine1")),
        }))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        var sections = created["entry"]!["fields"]!["sections"]!.AsArray();
        Assert.Equal(3, sections.Count);
        var keys = sections.Select(s => (string)s!["key"]!).ToList();
        Assert.All(keys, k => Assert.Matches("^[A-Za-z0-9]{1,16}$", k));
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Equal("Mine1", keys[2]);
        Assert.Null(sections[0]!["sys"]!["ref"]);
        var nested = sections[1]!["fields"]!["items"]![0]!;
        Assert.Matches("^[A-Za-z0-9]{1,16}$", (string)nested["key"]!);
        Assert.Equal("faqItem", (string?)nested["type"]);

        // Sending back what was read is a no-op.
        var read = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        var same = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = read["fields"]!.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);

        // Reordering keeps every key.
        var reordered = new JsonArray(sections[2]!.DeepClone(), sections[0]!.DeepClone(), sections[1]!.DeepClone());
        var after = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections"] = reordered } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([keys[2], keys[0], keys[1]], after["entry"]!["fields"]!["sections"]!.AsArray().Select(s => (string)s!["key"]!));
        Assert.Equal(["sections#order"], after["changes"]!.AsArray().Select(c => (string?)c!["path"]));

        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["sections"]!.AsArray();
        Assert.Equal([keys[2], keys[0], keys[1]], published.Select(s => (string)s!["key"]!));
        Assert.Equal("Because.", (string?)published[2]!["fields"]!["items"]![0]!["fields"]!["answer"]!["content"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task Patches_address_component_fields_by_key()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var id = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(Hero("Welcome", "a1"), Hero("Other", "b2"), Hero("Third", "hero-code_2")),
        }));

        var patched = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = new JsonObject { ["sections[k:b2].headline"] = "Changed", ["seo.title"] = "Search title" },
        })).Expect(HttpStatusCode.OK).Json;
        // A key may have hyphens and underscores (not first), as plan keys do.
        var third = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections[k:hero-code_2].headline"] = "3rd" } }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("3rd", (string?)third["entry"]!["fields"]!["sections"]![2]!["fields"]!["headline"]);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections"] = new JsonArray(Hero("Bad", "-lead")) } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var change = patched["changes"]!.AsArray().Single(c => (string?)c!["path"] == "sections[k:b2].headline")!;
        Assert.Equal("Other", (string?)change["before"]);
        Assert.Equal("Changed", (string?)change["after"]);
        var fields = patched["entry"]!["fields"]!;
        Assert.Equal("Welcome", (string?)fields["sections"]![0]!["fields"]!["headline"]);
        Assert.Equal("Changed", (string?)fields["sections"]![1]!["fields"]!["headline"]);
        Assert.Equal("Search title", (string?)fields["seo"]!["title"]);
        Assert.False((bool)fields["seo"]!["noIndex"]!);

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections[k:zz9].headline"] = "x" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badPath");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections[k:a1].nope"] = "x" } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
    }

    [Fact]
    public async Task Shared_components_resolve_to_their_entry_and_are_required()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared hero" } });
        var id = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["sys"] = new JsonObject { ["ref"] = shared } }),
        }));

        var read = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json;
        var item = read["fields"]!["sections"]![0]!;
        Assert.Equal(shared, (string?)item["sys"]!["ref"]);
        Assert.Equal("en", (string?)item["sys"]!["locale"]); // the locale of the shared entry's document read
        Assert.Equal("Shared hero", (string?)item["fields"]!["headline"]);
        Assert.True((bool)(await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = read["fields"]!.DeepClone() })).Expect(HttpStatusCode.OK).Json["unchanged"]!);

        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.OK);
        Assert.Equal("Shared hero", (string?)resolved.Json["entry"]!["fields"]!["sections"]![0]!["fields"]!["headline"]);
        Assert.Contains($"e:{shared}", resolved.Header("Cache-Tag")!.Split(','));

        // A shared component is part of the entry, so it can't be unpublished while published content uses it.
        (await host.Authoring.PostJson($"entries/{shared}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");

        // Its own changes show up without republishing the page.
        (await host.Authoring.PatchJson($"entries/{shared}", new JsonObject { ["set"] = new JsonObject { ["headline"] = "Renamed" } })).Expect(HttpStatusCode.OK);
        var publish = (await host.Authoring.PostJson($"entries/{shared}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Renamed", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/en/guide")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["sections"]![0]!["fields"]!["headline"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1 AND $2 = ANY(cache_tags)", Guid.Parse(shared), $"e:{id}"));
        _ = publish;
    }

    [Fact]
    public async Task Invalid_components_are_refused_with_pointers()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var id = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author, parent: root));
        var faqEntry = Guid.CreateVersion7();

        async Task<JsonObject> Refused(JsonNode sections, string reason) =>
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["sections"] = sections } }))
                .Problem(reason == "unknownField" ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity, reason == "unknownField" ? "usage" : "validation", reason);

        var unknownType = await Refused(new JsonArray(new JsonObject { ["type"] = "quote", ["fields"] = new JsonObject() }), "fieldInvalid");
        Assert.Equal("/fields/sections/0/type", (string?)unknownType["errors"]![0]!["pointer"]);
        var notStandalone = await Refused(new JsonArray(new JsonObject { ["type"] = "faq", ["sys"] = new JsonObject { ["ref"] = faqEntry.ToString() } }), "fieldInvalid");
        Assert.Equal("/fields/sections/0/sys/ref", (string?)notStandalone["errors"]![0]!["pointer"]);
        var duplicate = await Refused(new JsonArray(Hero("A", "same"), Hero("B", "same")), "fieldInvalid");
        Assert.Equal("/fields/sections/1/key", (string?)duplicate["errors"]![0]!["pointer"]);
        var wrongKind = await Refused(new JsonArray(new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = 5 } }), "fieldInvalid");
        Assert.Equal("/fields/sections/0/fields/headline", (string?)wrongKind["errors"]![0]!["pointer"]);
        await Refused(new JsonArray(new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["nope"] = "x" } }), "unknownField");
    }

    [Fact]
    public async Task Required_fields_and_constraints_inside_components_are_checked_when_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var created = (await host.Authoring.PostJson("entries", Entries.Article("guide", "Guide", author, parent: root, extra: new JsonObject
        {
            ["sections"] = new JsonArray(new JsonObject
            {
                ["type"] = "faq",
                ["fields"] = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = "Q?" } }) },
            }),
        }))).Expect(HttpStatusCode.Created).Json;
        Assert.Contains(created["warnings"]!.AsArray(), w => (string?)w!["path"] == "/fields/sections/0/fields/items/0/fields/answer");

        var problem = (await host.Authoring.PostJson($"entries/{(string)created["entry"]!["id"]!}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Equal("/fields/sections/0/fields/items/0/fields/answer", (string?)problem["errors"]![0]!["pointer"]);
    }
}
