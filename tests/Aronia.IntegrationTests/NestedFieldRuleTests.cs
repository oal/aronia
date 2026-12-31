using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A <c>[Retired]</c> field is read-only at every depth: inside a plain object, an item of a list of plain objects and a
/// component, whether a patch names its path or writes a whole value around it (issue #37).
/// </summary>
public sealed class NestedFieldRuleTests
{
    private static JsonObject Hero(string key, string headline) =>
        new() { ["key"] = key, ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = headline } };

    private static JsonObject Set(string? locale, params (string Path, JsonNode? Value)[] values)
    {
        var set = new JsonObject();
        foreach (var (path, value) in values)
        {
            set[path] = value;
        }
        var body = new JsonObject { ["set"] = set };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return body;
    }

    private static async Task<JsonObject> FieldsAsync(AroniaTestHost host, string id, string? locale = null) =>
        (JsonObject)(await host.Authoring.GetJson($"entries/{id}" + (locale is null ? "" : $"?locale={locale}"))).Expect(HttpStatusCode.OK).Json["fields"]!;

    [Fact]
    public async Task A_retired_field_in_a_plain_object_is_read_only()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("seo", "Seo", author, parent: root,
            extra: new JsonObject { ["seo"] = new JsonObject { ["title"] = "T" } }));
        // The value was written before the field was retired.
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{seo,robots}', '"old"') WHERE entry_id = $1::uuid AND data ? 'seo'""", article);
        Assert.Equal("old", (string?)(await FieldsAsync(host, article, "en"))["seo"]!["robots"]);

        var refused = (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("seo.robots", "new")))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        Assert.Equal("/fields/seo/robots", (string?)refused["errors"]![0]!["pointer"]);
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("seo", new JsonObject { ["title"] = "T", ["robots"] = "new" }))))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        // A whole object written without it keeps it (a writer that doesn't know the field leaves it alone).
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("seo", new JsonObject { ["title"] = "T1" })))).Expect(HttpStatusCode.OK);
        Assert.Equal("old", (string?)(await FieldsAsync(host, article, "en"))["seo"]!["robots"]);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["unset"] = new JsonArray("seo") }))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");

        // Writing back what was read is fine, beside a change to the object's other fields.
        var seo = (await FieldsAsync(host, article, "en"))["seo"]!.DeepClone();
        seo["title"] = "T2";
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("seo", seo)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("seo.robots", "old"), ("seo.title", "T3")))).Expect(HttpStatusCode.OK);
        var fields = await FieldsAsync(host, article, "en");
        Assert.Equal("T3", (string?)fields["seo"]!["title"]);
        Assert.Equal("old", (string?)fields["seo"]!["robots"]);

        // An object that never had a value for it may leave it empty.
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("social", new JsonObject { ["title"] = "S" })))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("social", new JsonObject { ["title"] = "S", ["robots"] = "x" }))))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
    }

    [Fact]
    public async Task A_retired_field_in_a_list_of_plain_objects_is_read_only_and_an_item_holding_it_can_still_be_removed()
    {
        await using var host = await Hosts.StartAsync();
        var links = new JsonArray(
            new JsonObject { ["key"] = "a", ["fields"] = new JsonObject { ["label"] = "A" } },
            new JsonObject { ["key"] = "b", ["fields"] = new JsonObject { ["label"] = "B" } });
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["links"] = links }));
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{links,0,fields,note}', '"old"') WHERE entry_id = $1::uuid AND data ? 'links'""", page);

        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links[k:a].note", "new")))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links[k:a]", new JsonObject { ["fields"] = new JsonObject { ["label"] = "A", ["note"] = "new" } }))))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        var read = (await FieldsAsync(host, page))["links"]!;
        var changed = read.DeepClone();
        changed[0]!["fields"]!["note"] = "new";
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links", changed)))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        // A new item, by an op or in a whole list, can't carry a value for it either.
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "links", ["after"] = "b",
                ["value"] = new JsonObject { ["key"] = "c", ["fields"] = new JsonObject { ["label"] = "C", ["note"] = "new" } },
            }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");

        // The list sent again without keys (a seed's) matches its items by place and keeps the value; an explicit null
        // in a whole item does too (typed plans write every property).
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links", new JsonArray(
            new JsonObject { ["fields"] = new JsonObject { ["label"] = "A" } },
            new JsonObject { ["fields"] = new JsonObject { ["label"] = "B", ["note"] = null } }))))).Expect(HttpStatusCode.OK);
        Assert.Equal("old", (string?)(await FieldsAsync(host, page))["links"]![0]!["fields"]!["note"]);
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links[k:a]", new JsonObject { ["fields"] = new JsonObject { ["label"] = "A", ["note"] = null } }))))
            .Expect(HttpStatusCode.OK);
        Assert.Equal("old", (string?)(await FieldsAsync(host, page))["links"]![0]!["fields"]!["note"]);

        // A copy leaves it out: a retired value is never written to a new entry.
        var copy = (await host.Authoring.PostJson($"entries/{page}/duplicate")).Expect(HttpStatusCode.Created).Json["entry"]!;
        Assert.Null(copy["fields"]!["links"]![0]!["fields"]!["note"]);
        Assert.Equal("A", (string?)copy["fields"]!["links"]![0]!["fields"]!["label"]);

        // Writing back what was read, a new item without it and removing the item that holds it are fine.
        var kept = read.DeepClone();
        kept[1]!["fields"]!["label"] = "B2";
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("links", kept)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "links", ["after"] = "b",
                ["value"] = new JsonObject { ["key"] = "c", ["fields"] = new JsonObject { ["label"] = "C" } },
            }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "links", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(["b", "c"], (await FieldsAsync(host, page))["links"]!.AsArray().Select(l => (string?)l!["key"]));
    }

    /// <summary>No write gives a part two components with one key; content from before that rule, or written around it, may have them.</summary>
    [Fact]
    public async Task Duplicate_component_keys_already_stored_stop_only_a_write_to_a_field_that_holds_keys()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("sections", "Sections", author, parent: root,
            extra: new JsonObject { ["sections"] = new JsonArray(Hero("a", "A"), Hero("b", "B")) }));
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{sections,1,key}', '"a"') WHERE entry_id = $1::uuid AND data ? 'sections'""", article);

        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("summary", "Edited")))).Expect(HttpStatusCode.OK);
        var fields = await FieldsAsync(host, article, "en");
        Assert.Equal("Edited", (string?)fields["summary"]);
        Assert.Equal(["a", "a"], fields["sections"]!.AsArray().Select(s => (string?)s!["key"]));

        var insert = new JsonObject
        {
            ["locale"] = "en",
            ["set"] = new JsonObject { ["summary"] = "Edited again" },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = Hero("c", "C") }),
        };
        (await host.Authoring.PatchJson($"entries/{article}", insert)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("Edited", (string?)(await FieldsAsync(host, article, "en"))["summary"]);

        // Giving each its own key puts it right.
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("sections", new JsonArray(Hero("a", "A"), Hero("b", "B")))))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", insert)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_retired_field_on_a_component_is_read_only()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("sections", "Sections", author, parent: root,
            extra: new JsonObject { ["sections"] = new JsonArray(Hero("a", "A"), Hero("b", "B")) }));
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{sections,0,fields,kicker}', '"old"') WHERE entry_id = $1::uuid AND data ? 'sections'""", article);

        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("sections[k:a].kicker", "new")))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("sections[k:b].kicker", "new")))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "sections", ["after"] = "b",
                ["value"] = new JsonObject { ["key"] = "c", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "C", ["kicker"] = "new" } },
            }),
        })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");

        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("sections[k:a].headline", "A2")))).Expect(HttpStatusCode.OK);
        var sections = (await FieldsAsync(host, article, "en"))["sections"]!;
        Assert.Equal("old", (string?)sections[0]!["fields"]!["kicker"]);
        (await host.Authoring.PatchJson($"entries/{article}", Set("en", ("sections", sections.DeepClone())))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "sections", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_retired_field_on_a_rich_text_component_is_read_only_kept_by_a_whole_document_and_left_out_of_a_copy()
    {
        await using var host = await Hosts.StartAsync();
        static JsonObject Doc(params JsonObject[] fields) => new()
        {
            ["type"] = "doc",
            ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
            ["content"] = new JsonArray([.. fields.Select(f => (JsonNode)new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject { ["key"] = "h1", ["componentType"] = "hero", ["fields"] = f },
            })]),
        };
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main",
            extra: new JsonObject { ["content"] = Doc(new JsonObject { ["headline"] = "H" }) }));
        await Database.ExecuteAsync(host, """UPDATE aronia.drafts SET data = jsonb_set(data, '{content,content,0,attrs,fields,kicker}', '"old"') WHERE entry_id = $1::uuid AND data ? 'content'""", page);

        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("content", Doc(new JsonObject { ["headline"] = "H", ["kicker"] = "new" })))))
            .Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await host.Authoring.PatchJson($"entries/{page}", Set(null, ("content", Doc(new JsonObject { ["headline"] = "H2" }))))).Expect(HttpStatusCode.OK);
        var content = (await FieldsAsync(host, page))["content"]!;
        Assert.Equal("H2", (string?)content["content"]![0]!["attrs"]!["fields"]!["headline"]);
        Assert.Equal("old", (string?)content["content"]![0]!["attrs"]!["fields"]!["kicker"]);

        var copy = (await host.Authoring.PostJson($"entries/{page}/duplicate")).Expect(HttpStatusCode.Created).Json["entry"]!;
        Assert.Null(copy["fields"]!["content"]!["content"]![0]!["attrs"]!["fields"]!["kicker"]);
    }
}
