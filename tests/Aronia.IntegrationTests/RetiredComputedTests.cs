using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A retired field's stored value never stops a type with <c>[Computed]</c> values from being published (#939): a readable
/// retired value still reaches the getter, and only a value the C# type can't read is left out of the read. What is stored
/// is not changed.
/// </summary>
public sealed class RetiredComputedTests
{
    private static JsonObject RichHero(JsonNode? kicker) => new()
    {
        ["type"] = "doc",
        ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
        ["content"] = new JsonArray(
            new JsonObject { ["type"] = "paragraph", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "One two" }) },
            new JsonObject
            {
                ["type"] = "component",
                ["attrs"] = new JsonObject
                {
                    ["key"] = "h1",
                    ["componentType"] = "hero",
                    ["fields"] = new JsonObject { ["headline"] = "Hello", ["kicker"] = kicker?.DeepClone() },
                },
            }
        ),
    };

    /// <summary>Writes <paramref name="json"/> into the shared draft's field at <paramref name="path"/>, as an earlier model could have stored it.</summary>
    private static Task PutAsync(AroniaTestHost host, string entry, string path, string json, string locale = "")
    {
        var top = path.Split(',')[0];
        var changed = TestDb.Either(
            $"CASE WHEN '{top}' = ANY(changed_fields) THEN changed_fields ELSE array_append(changed_fields, '{top}') END",
            $"CASE WHEN EXISTS (SELECT 1 FROM json_each(changed_fields) WHERE value = '{top}') THEN changed_fields ELSE json_insert(changed_fields, '$[#]', '{top}') END");
        return Database.ExecuteAsync(host,
            $"UPDATE aronia.drafts SET data = jsonb_set(data, '{{{path}}}', '{json}'), changed_fields = {changed} WHERE entry_id = $1::uuid AND locale = $2 AND changeset_id IS NULL",
            Guid.Parse(entry), locale);
    }

    private static async Task<JsonObject> ServedAsync(AroniaTestHost host, string entry, string locale = "en", string site = "main") =>
        (await host.Query.GetJson($"entries/{entry}?site={site}&locale={locale}")).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();

    private static async Task<JsonObject> DraftFieldsAsync(AroniaTestHost host, string entry, string? locale = null) =>
        (await host.Authoring.GetJson($"entries/{entry}" + (locale is null ? "" : $"?locale={locale}"))).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();

    [Fact]
    public async Task A_number_in_a_retired_field_of_a_list_item_doesnt_stop_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Hello", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = new JsonObject { ["label"] = "A" } }),
        }));
        await PutAsync(host, page, "links,0,fields,note", "5");

        // The draft shows the computed values that publishing will store.
        var draft = await DraftFieldsAsync(host, page);
        Assert.Equal("HELLO", (string?)draft["headingUpper"]);
        Assert.Equal(5, (int?)draft["links"]![0]!["fields"]!["note"]);

        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, page);
        Assert.Equal(("HELLO", 0, 5), ((string?)served["headingUpper"], (int?)served["words"], (int?)served["links"]![0]!["fields"]!["note"]));
    }

    [Fact]
    public async Task A_number_in_a_retired_field_at_the_top_level_doesnt_stop_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com", ["bio"] = "Writes." },
        });
        await PutAsync(host, author, "nickname", "5");

        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, author);
        Assert.Equal(("Email: kari@example.com", 5), ((string?)served["emailLine"], (int?)served["nickname"]));
    }

    [Fact]
    public async Task A_number_in_a_retired_field_inside_a_component_doesnt_stop_publishing()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Hello", site: "main", extra: new JsonObject
        {
            ["content"] = RichHero(null),
        }));
        await PutAsync(host, page, "content,content,1,attrs,fields,kicker", "5");

        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, page);
        Assert.Equal(("HELLO", 2, 5), ((string?)served["headingUpper"], (int?)served["words"], (int?)served["content"]!["content"]![1]!["attrs"]!["fields"]!["kicker"]));
    }

    [Fact]
    public async Task A_retired_list_holding_a_gone_component_doesnt_stop_publishing()
    {
        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "promos")["retired"] = true);
        await using var host = await EditedModel.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Hello", site: "main"));
        await PutAsync(host, page, "promos", """[{"key":"p","type":"goneComponent","fields":{}}]""");

        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, page);
        Assert.Equal(("HELLO", "goneComponent"), ((string?)served["headingUpper"], (string?)served["promos"]![0]!["type"]));
    }

    [Fact]
    public async Task A_number_in_a_localized_retired_field_doesnt_stop_publishing()
    {
        EditedModel.Use(m => EditedModel.Field(m, "author", "bio")["retired"] = true);
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com" },
        });
        (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["fields"] = new JsonObject(),
        })).Expect(HttpStatusCode.Created);
        await PutAsync(host, author, "bio", "5", "nb");

        (await host.Authoring.PostJson($"entries/{author}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, author, "nb", "docs");
        Assert.Equal(("Email: kari@example.com", 5), ((string?)served["emailLine"], (int?)served["bio"]));
    }

    [Fact]
    public async Task A_readable_retired_value_still_reaches_a_computed_field_while_an_unreadable_one_is_left_out()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        var page = await Entries.CreateAsync(older, Entries.LandingPage("home", "Hello", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = new JsonObject { ["label"] = "A" } }),
        }));
        await PutAsync(older, page, "links,0,fields,note", "5");

        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "heading")["retired"] = true);
        await using var host = await older.RestartAsync();
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var served = await ServedAsync(host, page);
        Assert.Equal(("HELLO", 5), ((string?)served["headingUpper"], (int?)served["links"]![0]!["fields"]!["note"]));
    }

    [Fact]
    public async Task A_non_retired_field_with_a_wrong_value_is_refused_as_before()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", "Hello", site: "main", extra: new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = new JsonObject { ["label"] = "A" } }),
        }));
        await PutAsync(host, page, "links,0,fields,note", "5");
        await PutAsync(host, page, "publishedOn", "\"not-a-date\"");

        var refused = (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("A computed field couldn't be computed", (string?)refused["title"]);
        Assert.Contains("not-a-date", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal(["/fields/headingUpper", "/fields/words"], refused["errors"]!.AsArray().Select(e => (string?)e!["pointer"]).Order(StringComparer.Ordinal));
    }
}
