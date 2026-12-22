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
        EditedModel.Field(m, "faq", "items")["components"]!.AsArray().Add(type[0]);
        var kicker = EditedModel.Field(m, type[0], "kicker");
        kicker["retired"] = false;
        if (parts.Contains("switch"))
        {
            (kicker["kind"], kicker["nullable"], kicker["constraints"]) = ("boolean", true, new JsonObject());
        }
        if (parts.Contains("eyebrow"))
        {
            (kicker["key"], kicker["renamedFrom"]) = ("eyebrow", new JsonArray("kicker"));
        }
        if (parts.Contains("bare"))
        {
            SchemaPlanTests.Type(m, type[0])["fields"]!.AsArray().Remove(kicker);
        }
        if (parts.FirstOrDefault(p => p.StartsWith("mood=", StringComparison.Ordinal)) is { } mood)
        {
            // The members, the first of them renamed from calm unless it is calm.
            var members = mood[5..].Split(',');
            m["enums"]!.AsArray().Add(new JsonObject
            {
                ["name"] = "Mood", ["values"] = new JsonArray([.. members.Select(v => (JsonNode)v)]),
                ["renamedFrom"] = members[0] == "calm" ? null : new JsonObject { [members[0]] = new JsonArray("calm") },
            });
            SchemaPlanTests.Type(m, type[0])["fields"]!.AsArray().Add(new JsonObject
            {
                ["key"] = "mood", ["kind"] = "enum", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
                ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["enum"] = "Mood",
            });
        }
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
    // The former type's renamed field is read by the type itself when it comes back.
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

    /// <summary>The step says what is renamed, and what goes with a field the new type lacks. Neither is there when nothing is stored for it.</summary>
    [Theory]
    [InlineData("banner<hero", true, "rename banner from hero")]
    [InlineData("banner<hero bare", true, "rename banner from hero, prune banner.kicker from hero")]
    [InlineData("banner<hero bare", false, "")]
    public async Task The_rename_is_planned_where_a_component_is_stored(string named, bool stored, string planned)
    {
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        if (stored)
        {
            // In a draft alone.
            var fields = Holding("Ride");
            fields["sections"]![0]!["fields"]!["kicker"] = "New";
            (await first.Authoring.PostJson("entries", new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields })).Expect(HttpStatusCode.Created);
        }
        EditedModel.Use(Model(2, "banner bare"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, named));
        await using var host = await second.RestartAsync();
        if (planned.Contains("prune", StringComparison.Ordinal))
        {
            // Values go, so a person says so.
            await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        }

        var steps = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();
        Assert.Equal(planned, string.Join(", ", steps.Where(s => s!["from"] is not null).Select(s => $"{s!["kind"]} {s["type"]}{(s["field"] is { } field ? $".{field}" : "")} from {s["from"]}")));
    }

    /// <summary>A type that comes back without a field drops its values only when a person says so, also those stored under a key the field had before.</summary>
    [Fact]
    public async Task A_field_a_type_comes_back_without_is_pruned_when_confirmed()
    {
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        var fields = Holding("Ride");
        fields["sections"]![0]!["fields"]!["kicker"] = "New";
        var note = (await first.Authoring.PostJson("entries", new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!.ToString();
        EditedModel.Use(Model(2, "hero eyebrow"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, "banner"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Model(4, "hero bare"));
        await using var host = await third.RestartAsync();

        var draft = await Database.ScalarTextAsync(host, "SELECT string_agg(data::text, ' ') FROM aronia.drafts WHERE entry_id = $1::uuid", note);
        Assert.Contains("\"New\"", draft, StringComparison.Ordinal);
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        draft = await Database.ScalarTextAsync(host, "SELECT string_agg(data::text, ' ') FROM aronia.drafts WHERE entry_id = $1::uuid", note);
        Assert.DoesNotContain("\"New\"", draft, StringComparison.Ordinal);
    }

    /// <summary>A type that could read a value otherwise than the removed one it names is refused while a component of that one is stored, and as the step says the removed type can come back instead.</summary>
    [Theory]
    [InlineData("hero; hero title; banner title; banner<hero title; hero title", "one of them has had a field key renamed, removed or used again")]
    [InlineData("hero; banner switch; banner<hero switch; hero", "their fields 'kicker' hold values of different kinds, classes or enums")]
    [InlineData("hero mood=calm; hero mood=quiet; hero mood=quiet,calm; banner mood=quiet,calm; banner<hero mood=quiet,calm; hero mood=quiet,calm", "an enum member's key in one of them has gone to another member")]
    public async Task A_type_that_could_read_a_value_differently_is_refused(string deploys, string why)
    {
        var models = deploys.Split("; ");
        EditedModel.Use(Model(1, models[0]));
        var host = await EditedModel.StartAsync();
        try
        {
            var fields = Holding("Ride");
            fields["heading"] = "Note";
            fields["sections"]![0]!["fields"]![models[0].Contains("mood", StringComparison.Ordinal) ? "mood" : "kicker"] = "calm";
            var note = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
            for (var i = 1; i < models.Length; i++)
            {
                EditedModel.Use(Model(i + 1, models[i]));
                if (i == models.Length - 2)
                {
                    var error = await Assert.ThrowsAnyAsync<Exception>(() => host.RestartAsync());
                    Assert.Contains($"Read the components of the removed type 'hero' as 'banner': {why}", error.ToString(), StringComparison.Ordinal);
                    continue;
                }
                var next = await host.RestartAsync();
                await host.DisposeAsync();
                host = next;
            }
            var served = (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
            AssertHolds("hero", "Ride", "served", served);
            var values = served["sections"]![0]!["fields"]!;
            Assert.Equal(models[0].Contains("mood", StringComparison.Ordinal) ? "quiet" : "calm", (string?)(values["mood"] ?? values["kicker"]));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>Wherever the only component is.</summary>
    [Theory]
    [InlineData("draft")]
    [InlineData("changeset")]
    [InlineData("version")]
    [InlineData("deleted")]
    [InlineData("nested")]
    [InlineData("text")]
    [InlineData("nowhere")]
    public async Task A_component_of_a_removed_type_is_found(string where)
    {
        EditedModel.Use(Model(1, "hero"));
        await using var first = await EditedModel.StartAsync();
        var fields = Holding("Ride");
        fields.Remove(where == "text" ? "sections" : "content");
        if (where == "nested")
        {
            fields["sections"] = new JsonArray(new JsonObject { ["type"] = "faq", ["key"] = "f", ["fields"] = new JsonObject { ["items"] = fields["sections"]!.DeepClone() } });
        }
        var note = await Entries.CreateAndPublishAsync(first, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "Note" } });
        if (where != "nowhere")
        {
            (await Cs.PatchAsync(first, note, where == "changeset" ? await Cs.CreateAsync(first) : null, fields)).Expect(HttpStatusCode.OK);
        }
        if (where is "version" or "deleted" or "nested")
        {
            (await first.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        }
        if (where == "version")
        {
            (await Cs.PatchAsync(first, note, null, new JsonObject { ["sections"] = new JsonArray() })).Expect(HttpStatusCode.OK);
            (await first.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        }
        if (where == "deleted")
        {
            (await first.Authoring.PostJson($"entries/{note}/unpublish")).Expect(HttpStatusCode.OK);
            (await first.Authoring.PostJson($"entries/{note}/delete")).Expect(HttpStatusCode.OK);
        }
        EditedModel.Use(Model(2, "banner switch"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, "banner<hero switch"));
        if (where == "nowhere")
        {
            await using var named = await second.RestartAsync();
            return;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => second.RestartAsync());
        Assert.Contains("Read the components of the removed type 'hero' as 'banner'", error.ToString(), StringComparison.Ordinal);
    }
}
