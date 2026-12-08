using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>Declarative constraints of the M2 kinds: [Unique], [Pattern], [MaxItems] and plain objects.</summary>
public sealed class ModelValidationTests
{
    [Fact]
    public async Task Unique_values_are_checked_among_live_entries_when_publishing()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var second = await Entries.CreateAsync(host, Entries.Author("Kari"));

        var problem = (await host.Authoring.PostJson($"entries/{second}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notUnique");
        Assert.Equal("/fields/name", (string?)problem["errors"]![0]!["pointer"]);
        (await host.Authoring.PatchJson($"entries/{second}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Ola" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{second}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Patterns_and_list_limits_warn_on_save_and_fail_the_publish()
    {
        await using var host = await Hosts.StartAsync();
        var tag = (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "No digits 1" } })).Expect(HttpStatusCode.Created).Json;
        Assert.Contains(tag["warnings"]!.AsArray(), w => (string?)w!["path"] == "/fields/label" && (string?)w["code"] == "fieldInvalid");
        (await host.Authoring.PostJson($"entries/{(string)tag["entry"]!["id"]!}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        var (author, root) = await Entries.DocsRootAsync(host);
        var tags = new JsonArray();
        for (var i = 0; i < 4; i++)
        {
            tags.Add(await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Tag " + (char)('a' + i) } }));
        }
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["tags"] = tags } })).Expect(HttpStatusCode.OK);
        var problem = (await host.Authoring.PostJson($"entries/{root}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/tags", (string?)problem["errors"]![0]!["pointer"]);
        _ = author;
    }

    [Fact]
    public async Task Plain_objects_are_checked_field_by_field()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["seo"] = new JsonObject { ["noIndex"] = "yes" } } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["seo"] = new JsonObject { ["other"] = 1 } } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "unknownField");

        // Fields left out take their defaults; constraints inside the object are enforced when publishing.
        var patched = (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["seo"] = new JsonObject { ["title"] = new string('x', 61) } } })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)patched["entry"]!["fields"]!["seo"]!["noIndex"]!);
        var problem = (await host.Authoring.PostJson($"entries/{root}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/seo/title", (string?)problem["errors"]![0]!["pointer"]);
    }
}
