using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>Drafts may be incomplete; required fields and constraints are enforced when a publish is validated.</summary>
public sealed class PublishValidationTests
{
    [Fact]
    public async Task Required_fields_warn_on_save_and_fail_the_publish()
    {
        await using var host = await Hosts.StartAsync();

        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "landingPage",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["summary"] = "Only a summary" },
        })).Expect(HttpStatusCode.Created);
        var warnings = created.Json["warnings"]!.AsArray().Select(w => ((string?)w!["code"], (string?)w["path"])).ToList();
        Assert.Contains(("requiredMissing", "/fields/heading"), warnings);
        Assert.Contains(("requiredMissing", "/fields/publishedOn"), warnings);
        Assert.Contains(("requiredMissing", "/fields/slug"), warnings);
        var id = (string)created.Json["entry"]!["id"]!;

        var problem = (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        var pointers = problem["errors"]!.AsArray().Select(e => (string?)e!["pointer"]).ToList();
        Assert.Equal(["/fields/slug", "/fields/heading", "/fields/publishedOn"], pointers);
        Assert.NotNull(problem["hint"]);
        Assert.NotNull(problem["traceId"]);

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2027-03-01" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Constraints_warn_on_save_and_fail_the_publish()
    {
        await using var host = await Hosts.StartAsync();
        var body = Entries.LandingPage("home", new string('x', 81), site: "main", extra: new JsonObject { ["readingMinutes"] = 601 });

        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        Assert.Contains(created.Json["warnings"]!.AsArray(), w => (string?)w!["path"] == "/fields/heading" && (string?)w["code"] == "fieldInvalid");
        var id = (string)created.Json["entry"]!["id"]!;

        var problem = (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal(["/fields/heading", "/fields/readingMinutes"], problem["errors"]!.AsArray().Select(e => (string?)e!["pointer"]));
    }

    [Fact]
    public async Task Invalid_slugs_fail_the_publish()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("Not A Slug", site: "main"));
        var problem = (await host.Authoring.PostJson($"entries/{id}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/slug", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_value_of_the_wrong_kind_fails_the_write_and_changes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        var problem = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["readingMinutes"] = "five" } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/readingMinutes", (string?)problem["errors"]![0]!["pointer"]);

        var entry = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, (long)entry.Json["sys"]!["revision"]!);
    }

    [Fact]
    public async Task Rich_text_is_validated_on_save()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var problem = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["set"] = new JsonObject
            {
                ["body"] = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "html", "text": "<script>alert(1)</script>" } ] }"""),
            },
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/body/content/0", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Unknown_types_fields_and_properties_are_usage_errors()
    {
        await using var host = await Hosts.StartAsync();
        (await host.Authoring.PostJson("entries", new JsonObject { ["type"] = "nope" })).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["nope"] = 1 } })).Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["sett"] = new JsonObject() })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PostJson("entries", new JsonObject { ["fields"] = new JsonObject() })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries/not-an-id")).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        (await host.Authoring.GetJson($"entries/{Guid.CreateVersion7()}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["target"] = "changeset" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_site_has_one_root_page()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var second = await Entries.CreateAsync(host, Entries.LandingPage("other-root", site: "main"));

        var problem = (await host.Authoring.PostJson($"entries/{second}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/sys/parent", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Two_pages_cannot_share_a_path()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", site: "main", parent: root));
        var twin = await Entries.CreateAsync(host, Entries.LandingPage("about", site: "main", parent: root));

        var problem = (await host.Authoring.PostJson($"entries/{twin}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "routeTaken");
        Assert.Equal("/fields/slug", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_page_under_an_unpublished_parent_cannot_be_published()
    {
        await using var host = await Hosts.StartAsync();
        var parent = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var child = await Entries.CreateAsync(host, Entries.LandingPage("child", site: "main", parent: parent));

        var problem = (await host.Authoring.PostJson($"entries/{child}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "parentNotLive");
        Assert.Equal("entries.publish", (string?)problem["fix"]!["operation"]);
        Assert.Equal(parent, (string?)problem["fix"]!["input"]!["entry"]);
    }

    [Fact]
    public async Task A_parent_must_be_a_page_in_the_same_site()
    {
        await using var host = await Hosts.StartAsync();
        var docsRoot = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "docs"));
        (await host.Authoring.PostJson("entries", Entries.LandingPage("child", site: "main", parent: docsRoot)))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");

        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari" } });
        (await host.Authoring.PostJson("entries", Entries.LandingPage("child", site: "main", parent: author)))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
    }

    [Fact]
    public async Task Pages_need_a_site_when_the_host_serves_several()
    {
        await using var host = await Hosts.StartAsync();
        (await host.Authoring.PostJson("entries", Entries.LandingPage("home"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Publishing_without_draft_changes_is_a_no_op()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));

        var again = (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        Assert.True((bool)again.Json["unchanged"]!);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));
    }
}
