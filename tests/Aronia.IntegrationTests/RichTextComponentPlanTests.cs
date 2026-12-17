using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Schema plans and components inside rich text (docs/spec/04-schema.md#applying-plans): renamed, pruned and looked for as
/// those in component fields are, however deep rich text and components nest in each other.
/// </summary>
public sealed class RichTextComponentPlanTests
{
    private static JsonObject Field(string key, string kind, string more = "") => (JsonObject)JsonNode.Parse(
        $$"""{ "key": "{{key}}", "kind": "{{kind}}", "format": null, "required": false, "nullable": {{(kind is "richText" or "objects" ? "false" : "true")}}, "localized": false, "default": null, "constraints": {}, "builtIn": false{{more}} }""")!;

    private static JsonObject RichText(string key, string components)
    {
        var field = Field(key, "richText", $""", "components": {components}""");
        field["default"] = Doc();
        return field;
    }

    /// <summary>
    /// A callout has rich text that takes callouts and accordions, whose answers take callouts; a note has a story that takes
    /// callouts. No component field holds a callout.
    /// </summary>
    private static void Older(JsonObject m)
    {
        var links = Field("links", "objects", """, "object": "LinkItem" """);
        links["default"] = new JsonArray();
        m["types"]!.AsArray().Add(new JsonObject
        {
            ["key"] = "callout", ["name"] = "Callout", ["kind"] = "component", ["localized"] = false, ["titleField"] = null, ["route"] = null, ["standalone"] = false,
            ["fields"] = new JsonArray(Field("heading", "text"), Field("source", "ref", """, "targets": ["tag"] """), links, RichText("body", """["callout", "faq"]""")),
        });
        m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray().Add(Field("hint", "text"));
        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(RichText("story", """["callout"]"""));
        EditedModel.Field(m, "faqItem", "answer")["components"] = new JsonArray("callout");
    }

    private static Action<JsonObject> Newer(Action<JsonObject> change) => m =>
    {
        Older(m);
        change(m);
    };

    private static JsonObject Doc(params JsonObject[] blocks) =>
        new() { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray([.. blocks]) };

    private static JsonObject Node(string type, string key, JsonObject fields) =>
        new() { ["type"] = "component", ["attrs"] = new JsonObject { ["key"] = key, ["componentType"] = type, ["fields"] = fields } };

    private static JsonObject Component(string type, string key, JsonObject fields) => new() { ["type"] = type, ["key"] = key, ["fields"] = fields };

    private static JsonObject Callout(string key, JsonObject values, params JsonObject[] inside)
    {
        values["heading"] = "Callout " + key;
        values["body"] = Doc(inside);
        return Node("callout", key, values);
    }

    /// <summary>A callout with the values, or a callout that holds an accordion whose answer holds it (as deep as components nest).</summary>
    private static JsonObject Story(bool nested, JsonObject values) => !nested
        ? Callout("in", values)
        : Callout("out", [], Node("faq", "f", new JsonObject
        {
            ["items"] = new JsonArray(Component("faqItem", "i", new JsonObject { ["question"] = "Why?", ["answer"] = Doc(Callout("in", values)) })),
        }));

    private static JsonObject Note(JsonObject fields)
    {
        fields["heading"] = "A note";
        return new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields };
    }

    private static async Task<string> TagAsync(AroniaTestHost host) =>
        await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Bikes" } });

    /// <summary>A note published with the values and drafted, in the shared draft and in a changeset.</summary>
    private static async Task<string> SeedAsync(AroniaTestHost host, JsonObject fields)
    {
        var note = await Entries.CreateAndPublishAsync(host, Note(fields));
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Drafted" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, note, await Cs.CreateAsync(host), new JsonObject { ["tagline"] = "In a changeset" })).Expect(HttpStatusCode.OK);
        return note;
    }

    private static Task<long> HoldingAsync(AroniaTestHost host, string entry, string table, string text) =>
        Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table} WHERE entry_id = $1::uuid AND CAST({(table is "drafts" or "versions" ? "data" : "doc")} AS text) LIKE $2", entry, "%\"" + text + "\"%");

    private static async Task AssertGoneAsync(AroniaTestHost host, string entry, string text)
    {
        foreach (var table in new[] { "published_documents", "draft_documents", "drafts" })
        {
            Assert.True(await HoldingAsync(host, entry, table, text) == 0, $"{table} still holds '{text}'");
        }
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", $"e:{entry}"));
    }

    private static async Task<JsonNode> PruneStepAsync(AroniaTestHost host) =>
        (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "prune")!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_component_is_renamed_in_rich_text(bool nested)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var note = await SeedAsync(older, new JsonObject { ["story"] = Doc(Story(nested, [])) });

        EditedModel.Use(Newer(m =>
        {
            EditedModel.RenameType(m, "callout", "aside");
            EditedModel.RenameType(m, "faq", "accordion");
        }));
        await using var host = await older.RestartAsync();

        await AssertGoneAsync(host, note, "callout");
        await AssertGoneAsync(host, note, "faq");
        var served = (await host.Query.GetJson($"entries/{note}?site=main")).Expect(HttpStatusCode.OK).Json["fields"]!["story"]!["content"]![0]!["attrs"]!;
        Assert.Equal(("aside", nested ? "Callout out" : "Callout in"), ((string?)served["componentType"], (string?)served["fields"]!["heading"]));
    }

    /// <summary>A callout only in the answer of an accordion in a component field: the field the component is in says nothing of it.</summary>
    [Fact]
    public async Task A_component_in_rich_text_inside_a_component_field_is_renamed()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var faq = Component("faq", "f", new JsonObject { ["items"] = new JsonArray(Component("faqItem", "i", new JsonObject { ["question"] = "Why?", ["answer"] = Doc(Callout("o", [], Callout("in", []))) })) });
        var note = await SeedAsync(older, new JsonObject { ["sections"] = new JsonArray(faq) });

        EditedModel.Use(Newer(m => EditedModel.RenameType(m, "callout", "aside")));
        await using var host = await older.RestartAsync();

        await AssertGoneAsync(host, note, "callout");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_field_is_pruned_from_a_component_in_rich_text(bool nested)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var tag = await TagAsync(older);
        var note = await SeedAsync(older, new JsonObject { ["story"] = Doc(Story(nested, new JsonObject { ["source"] = tag })) });
        Assert.NotEmpty((await older.Authoring.GetJson($"entries/{tag}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        EditedModel.Use(Newer(m => SchemaPlanTests.Type(m, "callout")["fields"]!.AsArray().Remove(EditedModel.Field(m, "callout", "source"))));
        await using var host = await older.RestartAsync();
        Assert.True((bool)(await PruneStepAsync(host))["destructive"]!);
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        await AssertGoneAsync(host, note, "source");
        Assert.Empty((await host.Authoring.GetJson($"entries/{tag}/references")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.DoesNotContain("source", (await host.Query.GetJson($"entries/{note}?site=main")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_field_is_pruned_from_an_object_in_a_component_in_rich_text(bool nested)
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var links = new JsonArray(new JsonObject { ["key"] = "l", ["fields"] = new JsonObject { ["label"] = "More", ["hint"] = "Opens here" } });
        var note = await SeedAsync(older, new JsonObject { ["story"] = Doc(Story(nested, new JsonObject { ["links"] = links })) });

        EditedModel.Use(Newer(m =>
        {
            var fields = m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "LinkItem")!["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["key"] == "hint"));
        }));
        await using var host = await older.RestartAsync();
        Assert.True((bool)(await PruneStepAsync(host))["destructive"]!);
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        await AssertGoneAsync(host, note, "hint");
    }

    /// <summary>Only an earlier version holds the value: pruning the field still removes something, and no version shows it afterwards, nor once the key is another field's.</summary>
    [Fact]
    public async Task Earlier_versions_are_looked_through_and_read_without_the_pruned_field()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var tag = await TagAsync(older);
        var note = await Entries.CreateAndPublishAsync(older, Note(new JsonObject { ["story"] = Doc(Story(true, new JsonObject { ["source"] = tag })) }));
        (await Cs.PatchAsync(older, note, null, new JsonObject { ["story"] = Doc(Story(false, [])) })).Expect(HttpStatusCode.OK);
        (await older.Authoring.PostConfirmed($"entries/{note}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        var first = await Database.ScalarTextAsync(older, "SELECT CAST(id AS text) FROM aronia.versions WHERE entry_id = $1::uuid AND CAST(data AS text) LIKE $2", note, $"%{tag}%");
        Task<Reply> First(AroniaTestHost on, string note) => on.Authoring.GetJson($"entries/{note}/versions/{first}");
        Assert.Contains(tag, (await First(older, note)).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);

        EditedModel.Use(Newer(m => SchemaPlanTests.Type(m, "callout")["fields"]!.AsArray().Remove(EditedModel.Field(m, "callout", "source"))));
        await using var pruned = await older.RestartAsync();
        Assert.True((bool)(await PruneStepAsync(pruned))["destructive"]!);
        await SchemaPlanTests.ApplyAsync(pruned, allowDestructive: true);
        Assert.DoesNotContain(tag, (await First(pruned, note)).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);

        EditedModel.Use(Newer(m => EditedModel.Field(m, "callout", "source")["renamedFrom"] = null));
        await using var again = await pruned.RestartAsync();
        Assert.DoesNotContain(tag, (await First(again, note)).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_field_no_component_in_rich_text_has_a_value_in_is_pruned_without_confirming()
    {
        EditedModel.Use(Older);
        await using var older = await EditedModel.StartAsync();
        var note = await SeedAsync(older, new JsonObject { ["story"] = Doc(Callout("a", [])) });

        EditedModel.Use(Newer(m => SchemaPlanTests.Type(m, "faqItem")["fields"]!.AsArray().Remove(EditedModel.Field(m, "faqItem", "question"))));
        await using var host = await older.RestartAsync();

        // Applied as the host started: nothing is destroyed.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", $"e:{note}"));
        Assert.Equal(1, await HoldingAsync(host, note, "published_documents", "callout"));
    }
}
