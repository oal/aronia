using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A component type is removed, and a later deploy says with <c>[RenamedFrom]</c> what it was renamed to (#419): what is served, drafted and stored has the same type key after every deploy
/// (docs/spec/04-schema.md#reading-old-versions).
/// </summary>
public sealed class LateComponentRenameTests
{
    /// <summary>The test model with its hero under another key, <paramref name="spec"/> being <c>key&lt;earlier</c>, and a headline of another key when it says <c>key&lt;earlier title</c>.</summary>
    private static Action<JsonObject> Model(int version, string spec) => m =>
    {
        var parts = spec.Split(' ');
        var type = parts[0].Split('<');
        EditedModel.RenameType(m, "hero", type[0]);
        var component = SchemaPlanTests.Type(m, type[0]);
        component.Remove("renamedFrom");
        if (type.Length > 1)
        {
            component["renamedFrom"] = new JsonArray(type[1]);
        }
        if (parts.Contains("title"))
        {
            var headline = EditedModel.Field(m, type[0], "headline");
            (headline["key"], headline["renamedFrom"]) = ("title", new JsonArray("headline"));
        }
        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(EditedModel.Field(m, "landingPage", "content").DeepClone());
        // An unrelated change that projects the notes again.
        var tagline = EditedModel.Field(m, "note", "tagline");
        tagline["placeholder"] = $"Model {version}";
        if (parts.Contains("unrelated"))
        {
            (tagline["key"], tagline["renamedFrom"]) = ("byline", new JsonArray("tagline"));
        }
    };

    private static JsonObject Holding(string headline)
    {
        JsonObject Fields() => new() { ["headline"] = headline };
        return new()
        {
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "a", ["fields"] = Fields() }),
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["key"] = "b", ["componentType"] = "hero", ["fields"] = Fields() } }),
            },
        };
    }

    private static void AssertHolds(string type, string headline, string where, JsonNode fields)
    {
        var (section, inText) = (fields["sections"]![0]!, fields["content"]!["content"]![0]!["attrs"]!);
        string? Headline(JsonNode of) => (string?)(of["fields"]!["title"] ?? of["fields"]!["headline"]);
        Assert.Equal($"{where}: {type} {headline}, {type} {headline}", $"{where}: {section["type"]} {Headline(section)}, {inText["componentType"]} {Headline(inText)}");
    }

    [Theory]
    // Each deploy's type, and the one the components are of then.
    [InlineData("hero; banner; banner<hero; banner unrelated", "hero hero banner banner")]
    [InlineData("hero; banner<hero; poster; poster<banner; poster unrelated", "hero banner banner poster poster")]
    // One that is gone stays the same, whatever projects the documents again; and so it is when it comes back.
    [InlineData("hero; banner<hero; poster; poster unrelated; banner unrelated", "hero banner banner banner banner")]
    // The former type's renamed field is read by the type that names it, and by the type itself when it comes back.
    [InlineData("hero; hero title; banner title; banner<hero title; banner title unrelated", "hero hero hero banner banner")]
    [InlineData("hero; hero title; banner title; hero title unrelated", "hero hero hero hero")]
    public async Task What_is_served_drafted_and_stored_has_the_same_type_after_every_deploy(string deploys, string types)
    {
        var models = deploys.Split("; ");
        EditedModel.Use(Model(1, "hero"));
        var host = await EditedModel.StartAsync();
        try
        {
            var fields = Holding("Ride");
            fields["heading"] = "Note";
            var note = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
            (await Cs.PatchAsync(host, note, null, new JsonObject { ["heading"] = "Edited" })).Expect(HttpStatusCode.OK);
            var drafted = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "Note" } });
            var changeset = await Cs.CreateAsync(host);
            (await Cs.PatchAsync(host, drafted, changeset, Holding("Walk"))).Expect(HttpStatusCode.OK);
            for (var i = 0; i < models.Length; i++)
            {
                if (i > 0)
                {
                    EditedModel.Use(Model(i + 1, models[i]));
                    var next = await host.RestartAsync();
                    await host.DisposeAsync();
                    host = next;
                }
                var type = types.Split(' ')[i];
                AssertHolds(type, "Ride", $"{models[i]}, served", (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!);
                AssertHolds(type, "Ride", $"{models[i]}, authored", (await Cs.EntryAsync(host, note, null, "en"))["fields"]!);
                AssertHolds(type, "Walk", $"{models[i]}, drafted", (await Cs.EntryAsync(host, drafted, changeset, "en"))["fields"]!);
                var stored = await Database.ScalarTextAsync(host, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", note);
                AssertHolds(type, "Ride", $"{models[i]}, stored", JsonNode.Parse(stored!)!["fields"]!);
            }
            if (models[^1].StartsWith(types.Split(' ')[^1], StringComparison.Ordinal))
            {
                // The model has the type: what was there before all of it is published again.
                (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
                (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
                foreach (var (entry, headline) in new[] { (note, "Ride"), (drafted, "Walk") })
                {
                    AssertHolds(types.Split(' ')[^1], headline, "published", (await host.Query.GetJson($"entries/{entry}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!);
                }
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>The key of a removed type goes to a new one: what is stored under an earlier key of the removed type stays the removed type's, as it was served.</summary>
    [Fact]
    public async Task A_removed_types_earlier_key_used_again_doesnt_take_its_components()
    {
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        var fields = Holding("Ride");
        fields["heading"] = "Note";
        var note = await Entries.CreateAndPublishAsync(first, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
        EditedModel.Use(Model(2, "banner<hero"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, "poster"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Model(4, "hero unrelated"));
        await using var host = await third.RestartAsync();

        AssertHolds("banner", "Ride", "served", (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!);
        AssertHolds("banner", "Ride", "authored", (await Cs.EntryAsync(host, note, null, "en"))["fields"]!);
    }

    /// <summary>The step says what is renamed, and isn't there when nothing is stored under the key.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_rename_is_planned_where_a_component_is_stored(bool stored)
    {
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        if (stored)
        {
            // In a draft alone.
            (await first.Authoring.PostJson("entries", new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = Holding("Ride") })).Expect(HttpStatusCode.Created);
        }
        EditedModel.Use(Model(2, "banner"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, "banner<hero"));
        await using var host = await second.RestartAsync();

        var steps = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();
        Assert.Equal(stored ? ["banner from hero"] : [], steps.Where(s => (string?)s!["kind"] == "rename").Select(s => $"{s!["type"]} from {s["from"]}"));
    }

    /// <summary>
    /// A type that reads a key otherwise than the removed one it names is refused while a component is stored with it, and as the step says the removed type can come back instead (#419).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_type_that_reads_a_stored_key_differently_is_refused(bool stored)
    {
        // The headline is renamed to title in hero, and both are fields of banner.
        static Action<JsonObject> Both(int version, string spec) => m =>
        {
            Model(version, spec)(m);
            var type = spec.Split('<', ' ')[0];
            var title = EditedModel.Field(m, type, "headline").DeepClone();
            title["key"] = "title";
            SchemaPlanTests.Type(m, type)["fields"]!.AsArray().Add(title);
        };
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        var fields = stored ? Holding("Ride") : [];
        fields["heading"] = "Note";
        var note = await Entries.CreateAndPublishAsync(first, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
        EditedModel.Use(Model(2, "hero title"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Both(3, "banner"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Both(4, "banner<hero"));
        if (!stored)
        {
            await using var named = await third.RestartAsync();
            return;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => third.RestartAsync());
        Assert.Contains("the stored key 'headline' isn't the same field in both", error.ToString(), StringComparison.Ordinal);

        EditedModel.Use(Model(5, "hero title"));
        await using var host = await third.RestartAsync();
        AssertHolds("hero", "Ride", "served", (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!);
    }
}
