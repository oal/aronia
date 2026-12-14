using System.Net;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Plans;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Messages that say what to do: a plan too large to dry-run, an object-list item's shape, keys shared in a part.</summary>
public sealed class MessageFixTests
{
    [Fact]
    public async Task The_dry_run_of_a_publishing_plan_too_large_to_dry_run_says_so()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "3", ["Aronia:Plans:ChunkSize"] = "2" });
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        var body = new JsonObject
        {
            ["plan"] = System.Text.Json.JsonSerializer.SerializeToNode(new PlanDocument
            {
                Namespace = Guid.Parse("2b7e0c4a-5d1f-4c3e-8a9b-6f0d1e2c3b4a"),
                Changeset = new PlanChangeset { Title = "Authors" },
                Steps = [.. Enumerable.Range(0, 5).Select(i => new PlanStep { Create = "author", Key = $"a{i}", Fields = new JsonObject { ["name"] = $"Author {i}" } })],
                Publish = true,
            }, AroniaJson.Context.PlanDocument),
        };

        var dry = (await agent.PostJson("plans/apply?dryRun=true", body)).Expect(HttpStatusCode.OK);
        Assert.NotNull(dry.Header("Aronia-Confirm-Token"));
        Assert.Empty(dry.Json["steps"]!.AsArray());
        var warning = Assert.Single(dry.Json["warnings"]!.AsArray())!;
        Assert.Equal("notDryRun", (string?)warning["code"]);
        Assert.Equal(5, (int?)warning["count"]);
        var message = (string)warning["message"]!;
        Assert.Contains("5 steps", message, StringComparison.Ordinal);
        Assert.Contains("can't be dry-run", message, StringComparison.Ordinal);
        Assert.Contains("publish: false", message, StringComparison.Ordinal);
        Assert.Contains("changesets.validate", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_object_list_item_with_its_fields_on_the_item_is_told_to_put_them_in_fields()
    {
        await using var host = await Hosts.StartAsync();
        var refused = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["label"] = "Docs", ["target"] = null }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/links/0/label", (string?)refused["errors"]![0]!["pointer"]);
        Assert.Contains("goes in the item's 'fields'", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal("An item of a list of objects is { key, fields: { … } }: put 'label' and 'target' in 'fields'.", (string?)refused["hint"]);

        // A property that is no field of the object keeps the plain message.
        var stray = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["fields"] = new JsonObject { ["label"] = "Docs" }, ["colour"] = "red" }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("'colour', which doesn't belong there", (string?)stray["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_shared_by_a_list_item_and_a_component_is_named_as_an_item_key_unique_in_the_part()
    {
        await using var host = await Hosts.StartAsync();
        var refused = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["promos"] = new JsonArray(new JsonObject { ["key"] = "i1", ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = "Hi" } }),
            ["links"] = new JsonArray(new JsonObject { ["key"] = "i1", ["fields"] = new JsonObject { ["label"] = "Docs" } }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("/fields/links/0/key", (string?)refused["errors"]![0]!["pointer"]);
        var detail = (string)refused["detail"]!;
        Assert.Contains("The key 'i1' is used more than once", detail, StringComparison.Ordinal);
        Assert.Contains("unique across every list and component in the part", detail, StringComparison.Ordinal);
        Assert.Contains("Give each component and item its own key", (string?)refused["hint"], StringComparison.Ordinal);

        // Two components are named as such, and so are two items.
        var components = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["promos"] = new JsonArray(
                new JsonObject { ["key"] = "p1", ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = "A" } },
                new JsonObject { ["key"] = "p1", ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = "B" } }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("The component key 'p1' is used more than once", (string?)components["detail"], StringComparison.Ordinal);
        Assert.Contains("Give each component its own key", (string?)components["hint"], StringComparison.Ordinal);
        var items = (await host.Authoring.PostJson("entries", Entries.LandingPage("home", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(
                new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["label"] = "A" } },
                new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["label"] = "B" } }),
        }))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("The item key 'l1' is used more than once", (string?)items["detail"], StringComparison.Ordinal);
        Assert.Contains("Give each item its own key", (string?)items["hint"], StringComparison.Ordinal);
    }
}
