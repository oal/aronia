using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The rest of the v0 content model: rich-text restrictions, shared components in rich text, lists of plain objects.</summary>
public sealed class ModelLeftoverTests
{
    private static JsonNode Doc(params JsonNode[] blocks) => new JsonObject
    {
        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(blocks),
    };

    private static JsonObject Paragraph(string text, string? mark = null)
    {
        var node = new JsonObject { ["type"] = "text", ["text"] = text };
        if (mark is not null)
        {
            node["marks"] = new JsonArray(new JsonObject { ["type"] = mark });
        }
        return new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(node) };
    }

    private static Task<Reply> Set(AroniaTestHost host, string entry, string field, JsonNode value) =>
        host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { [field] = value } });

    [Fact]
    public async Task A_rich_text_field_refuses_the_nodes_and_marks_it_doesnt_allow()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        (await Set(host, page, "teaser", Doc(Paragraph("Short ", "bold"), Paragraph("and sweet", "italic")))).Expect(HttpStatusCode.OK);
        var heading = (await Set(host, page, "teaser", Doc(new JsonObject
        {
            ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = 2 }, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Big" }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/teaser/content/0", (string?)heading["errors"]![0]!["pointer"]);
        var code = (await Set(host, page, "teaser", Doc(Paragraph("x", "code")))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/teaser/content/0/content/0/marks/0", (string?)code["errors"]![0]!["pointer"]);
        // Other rich-text fields allow everything.
        (await Set(host, page, "body", Doc(Paragraph("x", "code")))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_shared_component_in_rich_text_is_a_required_reference_resolved_when_read()
    {
        await using var host = await Hosts.StartAsync();
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Shared hero" } });
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["content"] = Doc(Paragraph("Before"), new JsonObject
            {
                ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["ref"] = hero },
            }),
        }));

        var read = (await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK).Json;
        var node = read["fields"]!["content"]!["content"]![1]!["attrs"]!;
        Assert.Equal(hero, (string?)node["ref"]);
        Assert.Equal(hero, (string?)node["sys"]!["ref"]);
        Assert.Equal("Shared hero", (string?)node["fields"]!["headline"]);
        Assert.NotNull((string?)node["key"]);
        // What a read returns can be sent back unchanged.
        Assert.True((bool)(await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["content"] = read["fields"]!["content"]!.DeepClone() } }))
            .Expect(HttpStatusCode.OK).Json["unchanged"]!);

        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        Assert.Equal("Shared hero", (string?)resolved.Json["entry"]!["fields"]!["content"]!["content"]![1]!["attrs"]!["fields"]!["headline"]);
        var usedBy = (await host.Authoring.GetJson($"entries/{hero}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(usedBy, u => (string?)u!["from"]!["id"] == page && (string?)u!["kind"] == "component");

        // Part of the page, so it can't go while the page is published.
        (await host.Authoring.PostJson($"entries/{hero}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        // A component type that isn't standalone can't be shared.
        (await Set(host, page, "content", Doc(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "faq", ["ref"] = hero } })))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task A_list_of_plain_objects_keeps_keyed_items_validated_like_the_object()
    {
        await using var host = await Hosts.StartAsync();
        var target = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAsync(host, Entries.LandingPage("links", site: "main", parent: target));

        var written = (await Set(host, page, "links", new JsonArray(
            new JsonObject { ["fields"] = new JsonObject { ["label"] = "Home", ["target"] = new JsonObject { ["kind"] = "internal", ["ref"] = target } } },
            new JsonObject { ["key"] = "ext1", ["fields"] = new JsonObject { ["label"] = "Elsewhere", ["target"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com" } } })))
            .Expect(HttpStatusCode.OK).Json;
        var links = written["entry"]!["fields"]!["links"]!.AsArray();
        Assert.Equal(2, links.Count);
        Assert.Matches("^[A-Za-z0-9]{4}$", (string?)links[0]!["key"]);
        Assert.Equal("ext1", (string?)links[1]!["key"]);
        Assert.Equal("/", (string?)links[0]!["fields"]!["target"]!["url"]);

        // The reference inside an item is in the reference index.
        var usedBy = (await host.Authoring.GetJson($"entries/{target}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(usedBy, u => (string?)u!["from"]!["id"] == page && ((string?)u!["path"])!.StartsWith("links[k:", StringComparison.Ordinal));

        // Items are checked like the object when publishing: a required field, a constraint, the list's maximum.
        (await Set(host, page, "links", new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["label"] = null } }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        (await Set(host, page, "links", new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["label"] = new string('x', 41) } }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await Set(host, page, "links", new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["nope"] = 1 } }))).Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        (await Set(host, page, "links", new JsonArray(
            new JsonObject { ["key"] = "same", ["fields"] = new JsonObject { ["label"] = "a" } },
            new JsonObject { ["key"] = "same", ["fields"] = new JsonObject { ["label"] = "b" } }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        (await Set(host, page, "links", new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["label"] = "Fine" } }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/links")).Expect(HttpStatusCode.OK);
        Assert.Equal("Fine", (string?)resolved.Json["entry"]!["fields"]!["links"]![0]!["fields"]!["label"]);
    }
}
