using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Undo of matched-list writes (issue 826): one entries.update puts back the items, their order, shared values
/// and each language's own texts, with one revision, for entries.update, components.extract and components.inline.
/// </summary>
public sealed class MatchedListUndoTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Input(string key, string? label, string? name = null, JsonObject? shared = null, JsonArray? options = null,
        JsonObject? detail = null, string? secret = null, string? legacy = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = detail,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = shared,
            ["secret"] = secret,
            ["legacy"] = legacy,
        },
    };

    private static JsonObject Detail(string text) => new() { ["value"] = "v", ["text"] = text };

    private static string Text(JsonNode entry, string key, string field) =>
        (string?)Item(entry, key)["fields"]![field] ?? "";

    private static JsonObject Note(string key, string? text, string? code = null) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = code },
    };

    private static JsonObject Option(string key, string? value, string? text) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text, ["options"] = new JsonArray(), ["child"] = null },
    };

    /// <summary>A copy with " en" in its text changed to " nb", for the other language's own texts.</summary>
    private static JsonNode? Norwegian(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    copy[key] = Norwegian(value);
                }
                return copy;
            case JsonArray list:
                var copied = new JsonArray();
                foreach (var value in list)
                {
                    copied.Add(Norwegian(value));
                }
                return copied;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(text.Replace(" en", " nb", StringComparison.Ordinal));
            default:
                return node?.DeepClone();
        }
    }

    private static JsonObject Hero(string key, string? headline) => new()
    {
        ["key"] = key,
        ["type"] = "hero",
        ["fields"] = new JsonObject { ["headline"] = headline, ["callToAction"] = null },
    };

    private static JsonObject Fields(string title, params JsonObject[] inputs) =>
        new() { ["title"] = title, ["inputs"] = new JsonArray([.. inputs.Select(i => (JsonNode?)i.DeepClone())]) };

    private static async Task<string> CreateFormAsync(AroniaTestHost host, params JsonObject[] en)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = Fields("Form", en),
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        var nb = new JsonArray([.. en.Select(item => Norwegian(item.DeepClone()))]);
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["target"] = "shared",
            ["fields"] = Fields("Skjema", [.. nb.OfType<JsonObject>()]),
        })).Expect(HttpStatusCode.Created);
        return id;
    }

    private static async Task<string> CreateSingleLanguageFormAsync(AroniaTestHost host, params JsonObject[] en)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = Fields("Form", en),
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static async Task<string> CreateFormFromPartsAsync(AroniaTestHost host, JsonObject[] en, JsonObject[] nb, string? site = null)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["site"] = site,
            ["fields"] = Fields("Form", en),
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared", ["fields"] = Fields("Skjema", nb),
        })).Expect(HttpStatusCode.Created);
        return id;
    }

    private static Task<Reply> PatchAsync(AroniaTestHost host, string entry, string locale, JsonObject set, JsonArray? ops = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["target"] = "shared", ["set"] = set };
        if (ops is not null)
        {
            body["ops"] = ops;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    private static async Task<JsonObject> EntryAsync(AroniaTestHost host, string entry, string locale, string? changeset = null)
    {
        return (await host.Authoring.GetJson($"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}"))).Expect(HttpStatusCode.OK).Json;
    }

    private static JsonArray Inputs(JsonNode entry) => entry["fields"]!["inputs"]!.AsArray();

    private static List<string?> Keys(JsonNode entry) => [.. Inputs(entry).Select(i => (string?)i!["key"])];

    private static JsonObject Item(JsonNode entry, string key) =>
        Inputs(entry).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static string? Label(JsonNode entry, string key) => (string?)Item(entry, key)["fields"]!["label"];

    private static async Task<JsonObject> ApplyUndoAsync(AroniaTestHost host, string entry, JsonObject result)
    {
        var undo = result["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        return (await host.Authoring.PatchJson($"entries/{entry}", undo)).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task AssertSameRevisionAsync(AroniaTestHost host, string entry, long revision, params string[] locales)
    {
        foreach (var locale in locales)
        {
            var drafts = (await host.Authoring.GetJson($"entries/{entry}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var draft = drafts.OfType<JsonObject>().Single(d => (string?)d["locale"] == locale && d["changeset"] is null);
            Assert.Equal(revision, (long)draft["revision"]!);
        }
    }

    [Fact]
    public async Task Undo_of_removing_an_item_brings_back_every_languages_texts_in_one_revision()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        var undone = await ApplyUndoAsync(host, id, removed);
        var revision = (long)undone["entry"]!["sys"]!["revision"]!;
        foreach (var (locale, label) in new[] { ("en", "B en"), ("nb", "B nb") })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(label, Label(entry, "b"));
            Assert.Equal(locale == "en" ? "A en" : "A nb", Label(entry, "a"));
        }
        await AssertSameRevisionAsync(host, id, revision, "en", "nb");
    }

    [Fact]
    public async Task Undo_of_moving_an_item_puts_back_the_order_and_each_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var moved = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["b", "a"], Keys(await EntryAsync(host, id, "nb")));

        await ApplyUndoAsync(host, id, moved);
        foreach (var (locale, a, b) in new[] { ("en", "A en", "B en"), ("nb", "A nb", "B nb") })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(a, Label(entry, "a"));
            Assert.Equal(b, Label(entry, "b"));
        }
    }

    [Fact]
    public async Task Undo_of_replacing_an_item_brings_back_its_old_type_and_every_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var replaced = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:b]"] = Note("b", "Note en", "c1") })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("formNote", (string?)Item(await EntryAsync(host, id, "nb"), "b")["type"]);

        await ApplyUndoAsync(host, id, replaced);
        foreach (var (locale, label) in new[] { ("en", "B en"), ("nb", "B nb") })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal("formInput", (string?)Item(entry, "b")["type"]);
            Assert.Equal(label, Label(entry, "b"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Undo_of_extracting_and_inlining_a_component_brings_back_every_languages_texts(bool extract)
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", shared: Hero("s1", "Hero en")));
        if (!extract)
        {
            var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract",
                new JsonObject { ["locale"] = "en", ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
            (await host.Authoring.PostJson($"entries/{(string)extracted["component"]!}/publish")).Expect(HttpStatusCode.OK);
        }
        var component = extract ? "extract" : "inline";
        var written = (await host.Authoring.PostJson($"entries/{id}/components/s1/{component}",
            new JsonObject { ["locale"] = "en", ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(written["entry"]!["undo"]);

        await ApplyUndoAsync(host, id, written["entry"]!.AsObject());
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb") })
        {
            var entry = await EntryAsync(host, id, locale);
            var shared = Item(entry, "a")["fields"]!["shared"]!.AsObject();
            if (extract)
            {
                Assert.Null(shared["sys"]?["ref"]);
                Assert.Equal(headline, (string?)shared["fields"]!["headline"]);
            }
            else
            {
                Assert.NotNull(shared["sys"]?["ref"]);
            }
        }
        if (!extract)
        {
            var extractedId = (string?)Item(await EntryAsync(host, id, "en"), "a")["fields"]!["shared"]!["sys"]!["ref"];
            Assert.Equal("Hero nb", (string?)(await EntryAsync(host, extractedId!, "nb"))["fields"]!["headline"]);
        }
    }

    [Fact]
    public async Task Undo_of_an_undo_puts_the_removal_back()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undone = await ApplyUndoAsync(host, id, removed);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.NotNull(undone["undo"]);

        await ApplyUndoAsync(host, id, undone);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal("A nb", Label(await EntryAsync(host, id, "nb"), "a"));
    }

    [Fact]
    public async Task Undo_keeps_a_text_someone_wrote_in_another_language_meanwhile_and_says_so()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb, later" })).Expect(HttpStatusCode.OK);

        var undone = await ApplyUndoAsync(host, id, removed);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb, later", Label(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
        Assert.Contains(undone["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsKept");
    }

    [Fact]
    public async Task Undo_that_would_write_another_language_is_refused_when_the_grant_does_not_cover_it()
    {
        const string Limited = "limited@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
            });
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited", ["content:read", "content:write"], Ct));
        var refused = (await limited.PatchJson($"entries/{id}", undo)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains("nb", (string?)refused["detail"]);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Undo_checks_an_edit_lease_on_another_language()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor",
            });
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["target"] = "shared" })).Expect(HttpStatusCode.OK);

        var undone = await ApplyUndoAsync(host, id, removed);
        Assert.Contains(undone["warnings"]!.AsArray(), w => (string?)w!["code"] == "leasedBy" && ((string?)w!["message"])!.Contains("'nb'"));
        Assert.Equal("B nb", Label(await EntryAsync(host, id, "nb"), "b"));
    }

    [Fact]
    public async Task Undo_of_removing_a_nested_item_brings_back_its_text_in_every_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", options: new JsonArray(
            Option("o1", "one", "One en"), Option("o2", "two", "Two en")))); 
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs[k:a].options", ["key"] = "o2" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Single(Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["options"]!.AsArray());

        await ApplyUndoAsync(host, id, removed);
        foreach (var (locale, text) in new[] { ("en", "Two en"), ("nb", "Two nb") })
        {
            var options = Item(await EntryAsync(host, id, locale), "a")["fields"]!["options"]!.AsArray();
            Assert.Equal(["o1", "o2"], options.Select(o => (string?)o!["key"]));
            Assert.Equal(text, (string?)options[1]!["fields"]!["text"]);
        }
    }

    [Fact]
    public async Task Undo_in_a_changeset_puts_back_every_languages_texts_there_and_leaves_the_shared_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Undo" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var undone = (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        var revision = (long)undone["entry"]!["sys"]!["revision"]!;
        foreach (var (locale, title) in new[] { ("en", "Form"), ("nb", "Skjema") })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(title, (string?)entry["fields"]!["title"]);
            Assert.Equal(locale == "en" ? "B en" : "B nb", Label(entry, "b"));
            var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var draft = drafts.OfType<JsonObject>().Single(d => (string?)d["locale"] == locale && (string?)d["changeset"]?["id"] == changeset);
            Assert.Equal(revision, (long)draft["revision"]!);
        }
    }



    [Fact]
    public async Task Undo_of_clearing_a_localized_plain_object_brings_back_its_text_in_every_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en", detail: Detail("Detail en"))],
            [Input("a", "A nb", detail: Detail("Detail nb"))]);
        var cleared = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail"] = null })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["detail"]);

        await ApplyUndoAsync(host, id, cleared);
        var nb = Item(await EntryAsync(host, id, "nb"), "a");
        Assert.Equal("Detail nb", (string?)nb["fields"]!["detail"]!["text"]);
        Assert.Equal("A nb", Label(await EntryAsync(host, id, "nb"), "a"));
    }

    [Fact]
    public async Task Undo_names_versions_in_restoreTexts_and_carries_no_other_languages_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.AsObject();
        Assert.Null(undo["otherLocales"]);
        var restore = undo["restoreTexts"]!.AsObject();
        Assert.Equal(["nb"], restore.Select(p => p.Key));
        Assert.True(Guid.TryParse((string?)restore["nb"], out _));
        Assert.DoesNotContain("A nb", removed.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("B nb", removed.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_refuses_a_restored_value_the_actor_may_not_change_in_shared_draft_and_changeset(bool changeset)
    {
        const string Kari = "kari@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            });
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb", secret: "Secret nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        string? cs = null;
        if (changeset)
        {
            cs = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Undo secret" }))
                .Expect(HttpStatusCode.Created).Json["id"]!;
        }
        var body = new JsonObject { ["locale"] = "en" };
        if (cs is not null)
        {
            body["changeset"] = cs;
        }
        else
        {
            body["target"] = "shared";
        }
        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" });
        var removed = (await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        (await kari.PatchJson($"entries/{id}", undo)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", cs)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", cs)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_refuses_to_write_a_retired_field_back_in_shared_draft_and_changeset(bool changeset)
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        // A retired field can't be written through the API: put its stored value in place as an older model wrote it.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
            var data = (JsonObject)draft.Data.DeepClone();
            data["inputs"]![1]!["fields"]!["legacy"] = "Legacy nb";
            await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
            await session.CommitAsync(Ct);
        }
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        string? cs = null;
        if (changeset)
        {
            cs = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Undo legacy" }))
                .Expect(HttpStatusCode.Created).Json["id"]!;
        }
        var body = new JsonObject { ["locale"] = "en" };
        if (cs is not null)
        {
            body["changeset"] = cs;
        }
        else
        {
            body["target"] = "shared";
        }
        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" });
        var removed = (await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", cs)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", cs)));
    }

    [Theory]
    [InlineData("number")]
    [InlineData("unknown")]
    public async Task Undo_validates_values_read_from_the_version(string what)
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var versionId = Guid.Parse((string)undo["restoreTexts"]!["nb"]!);
        // A version from an older or hand-made model holding a number in a text field, or an unknown field.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var version = (await session.Content.GetVersionsAsync([versionId], Ct)).Single();
            var data = (JsonObject)version.Data.DeepClone();
            if (what == "number")
            {
                data["inputs"]![1]!["fields"]!["label"] = 42;
            }
            else
            {
                data["inputs"]![1]!["fields"]!["bogus"] = "value";
            }
            var badId = Guid.CreateVersion7();
            var number = await session.Content.GetLastVersionNumberAsync(version.EntryId, version.Locale, Ct) + 1;
            await session.Content.InsertVersionAsync(version with { Id = badId, Number = number, Data = data }, Ct);
            await session.CommitAsync(Ct);
            undo["restoreTexts"]!["nb"] = badId.ToString();
        }
        var refused = await host.Authoring.PatchJson($"entries/{id}", undo);
        if (what == "number")
        {
            refused.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        }
        else
        {
            refused.Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        }
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Undo_with_a_gone_version_brings_the_item_back_empty_and_warns_naming_the_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        undo["restoreTexts"]!["nb"] = Guid.CreateVersion7().ToString();

        var undone = (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        var warnings = undone["warnings"]!.AsArray();
        Assert.Contains(warnings, w => (string?)w!["code"] == "textsNotRestored" &&
            ((string?)w["message"])!.Contains("'nb'", StringComparison.Ordinal));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Null(Item(nb, "b")["fields"]!["label"]);
    }

    [Fact]
    public async Task Undo_in_a_changeset_gives_the_items_to_a_language_added_since()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Added since" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        // A language added after the removal, published without 'b'.
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["from"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "de", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));
        // More events than any fixed page may read: finding the variant created since the removal can't depend on a limit.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var events = Enumerable.Range(0, 1001).Select(i => new EventRecord(Guid.CreateVersion7(), "entry.auditNoop", EventRetention.Audit,
                Guid.Parse(id), null, Actor.System.ToRef(), new JsonObject { ["n"] = i }, [], host.Clock.GetUtcNow())).ToList();
            await session.Events.AppendAsync(events, Ct);
            await session.CommitAsync(Ct);
        }

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        await host.Authoring.PatchJson($"entries/{id}", undo);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a", "b"], Keys(de));
        Assert.Null(Label(de, "b"));
    }

    [Fact]
    public async Task Undo_in_a_changeset_leaves_an_unnamed_published_language_out_of_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Undo stays out" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        // Only English is in the changeset; Norwegian stays published on its own.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["title"] = "Form edited" },
        })).Expect(HttpStatusCode.OK);
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["en"], drafts.Where(d => d!["changeset"] is not null).Select(d => (string?)d!["locale"]).Order(StringComparer.Ordinal));

        // An undo-style write with restoreTexts: Norwegian isn't named and isn't in the changeset, so it stays out.
        var written = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["baseRevision"] = (long)(await EntryAsync(host, id, "en", changeset))["sys"]!["revision"]!,
            ["restoreTexts"] = new JsonObject(),
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(written["otherLocales"]!.AsArray());
        var afterDrafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(["en"], afterDrafts.Where(d => d!["changeset"] is not null).Select(d => (string?)d!["locale"]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Undo_with_restoreTexts_does_not_bring_an_unnamed_published_language_into_the_changeset()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb"), Input("c", "C nb")]);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "c" }),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["from"] = "en", ["target"] = "shared",
            ["fields"] = Fields("Formular", Input("a", "A de"), Input("b", "B de")),
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Undo unnamed de" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["de", "en", "nb"], (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .OfType<JsonObject>().Where(d => d["changeset"] is not null).Select(d => (string)d["locale"]!).Order(StringComparer.Ordinal));
        // Take en and de out of the changeset, leaving nb.
        foreach (var part in new[] { "en", "de" })
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove",
                new JsonObject { ["parts"] = new JsonArray(part) })).Expect(HttpStatusCode.OK);
        }
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        undo["restoreTexts"]!.AsObject().Remove("de");
        undo["baseRevision"] = (await EntryAsync(host, id, "en", changeset))["sys"]!["revision"]!.DeepClone();
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK);

        var drafted = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .OfType<JsonObject>().Where(d => d["changeset"] is not null).Select(d => (string)d["locale"]!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["en", "nb"], drafted);
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
        }
        Assert.Equal("B nb", Label(await EntryAsync(host, id, "nb", changeset), "b"));
    }

    [Fact]
    public async Task Undo_treats_a_version_from_an_unseen_changeset_as_gone_and_refuses_another_language()
    {
        const string Kari = "kari@example.com";
        EditedModel.Use(m =>
        {
            ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "main")!)["locales"] = new JsonArray("en", "nb");
        });
        await using var host = await EditedModel.StartAsync(configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Kari}:Site"] = "main",
        });
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")], site: "main");
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        // A real checkpoint in a changeset on docs, which Kari (limited to main) may not see.
        var (_, docsRoot) = await Entries.DocsRootAsync(host);
        var hidden = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Hidden docs" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{docsRoot}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = hidden, ["set"] = new JsonObject { ["heading"] = "Hidden" },
        })).Expect(HttpStatusCode.OK);
        var checkpoint = (await host.Authoring.PostJson($"entries/{docsRoot}/checkpoints",
            new JsonObject { ["locale"] = "en", ["changeset"] = hidden })).Expect(HttpStatusCode.Created).Json;
        var hiddenVersion = (string)checkpoint["versions"]![0]!["id"]!;
        // A version of this entry but another language.
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Draft en" })).Expect(HttpStatusCode.OK);
        var enCheckpoint = (await host.Authoring.PostJson($"entries/{id}/checkpoints",
            new JsonObject { ["locale"] = "en", ["target"] = "shared" })).Expect(HttpStatusCode.Created).Json;
        var enVersion = (string)enCheckpoint["versions"]![0]!["id"]!;

        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        undo["restoreTexts"]!["nb"] = hiddenVersion;
        undo["baseRevision"] = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        var unseen = (await kari.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(unseen["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsNotRestored" &&
            ((string?)w["message"])!.Contains("'nb'", StringComparison.Ordinal));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Null(Label(await EntryAsync(host, id, "nb"), "b"));

        var wrongLanguage = (JsonObject)removed["undo"]!["input"]!.DeepClone();
        wrongLanguage.Remove("entry");
        wrongLanguage["restoreTexts"] = new JsonObject { ["nb"] = enVersion };
        wrongLanguage["baseRevision"] = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        (await kari.PatchJson($"entries/{id}", wrongLanguage)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Undo_in_a_changeset_brings_in_no_language_when_the_removal_changed_none()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        // English is published with 'b', Norwegian stays live without it.
        (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Only English" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(removed["otherLocales"]!.AsArray());

        var undone = await ApplyUndoAsync(host, id, removed);
        Assert.Empty(undone["otherLocales"]!.AsArray());
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    [Fact]
    public async Task Undo_that_brings_back_no_text_is_not_refused_for_a_broken_reference_in_another_item()
    {
        await using var host = await Hosts.StartAsync();
        var target = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["target"] = "shared", ["fields"] = new JsonObject { ["headline"] = "Target" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var hero = Hero("s1", "Hero nb");
        hero["fields"]!["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target };
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en", shared: Hero("s1", "Hero en")), Input("b", "B en")],
            [Input("a", "A nb", shared: hero), Input("b", null)]);
        (await host.Authoring.PostJson($"entries/{target}/delete")).Expect(HttpStatusCode.OK);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;

        await ApplyUndoAsync(host, id, removed);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Undo_refusal_names_the_language_it_is_about()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        // A retired field can't be written through the API: put its stored value in place as an older model wrote it.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
            var data = (JsonObject)draft.Data.DeepClone();
            data["inputs"]![1]!["fields"]!["legacy"] = "Legacy nb";
            await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
            await session.CommitAsync(Ct);
        }
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");

        var refused = (await host.Authoring.PatchJson($"entries/{id}", undo)).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        Assert.Contains("'nb'", (string?)refused["detail"]);
        Assert.Contains(refused["errors"]!.AsArray(), e => (string?)e!["locale"] == "nb");
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Undo_does_not_refuse_for_a_broken_reference_in_an_item_it_does_not_bring_back()
    {
        await using var host = await Hosts.StartAsync();
        var target = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["target"] = "shared", ["fields"] = new JsonObject { ["headline"] = "Target" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var hero = Hero("s1", "Hero nb");
        hero["fields"]!["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target };
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en", shared: Hero("s1", "Hero en")), Input("b", "B en")],
            [Input("a", "A nb", shared: hero), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{target}/delete")).Expect(HttpStatusCode.OK);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        await ApplyUndoAsync(host, id, removed);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", Label(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
    }

    [Fact]
    public async Task Undo_in_a_changeset_gives_the_items_to_a_language_added_since_when_baseRevision_is_newer()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Added since newer base" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        // A language added after the removal, published without 'b'.
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["from"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "de", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));
        // Another write in the changeset moves the form's revision past the removal and past 'de' being added.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["title"] = "Form edited" },
        })).Expect(HttpStatusCode.OK);

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var newer = (long)(await EntryAsync(host, id, "en", changeset))["sys"]!["revision"]!;
        Assert.True(newer > (long)undo["baseRevision"]!);
        undo["baseRevision"] = newer;
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a", "b"], Keys(de));
        Assert.Null(Label(de, "b"));
    }

    [Fact]
    public async Task Undo_in_a_changeset_gives_the_items_to_a_language_added_since_when_its_event_is_gone()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Added since pruned" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        // A language added after the removal, published without 'b'.
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["from"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "de", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));
        // Event retention has removed the event that added 'de'.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.events WHERE entry_id = $1 AND type = 'entry.variantCreated'", Guid.Parse(id));

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a", "b"], Keys(de));
        Assert.Null(Label(de, "b"));
    }

    [Fact]
    public async Task Undo_keeps_a_text_written_meanwhile_and_warns_with_a_newer_baseRevision()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb, later" })).Expect(HttpStatusCode.OK);
        // Another write in the language written bumps its revision past the one at which nb changed.
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Form edited" })).Expect(HttpStatusCode.OK);
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var newer = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        Assert.True(newer > (long)undo["baseRevision"]!);
        undo["baseRevision"] = newer;

        var undone = (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("A nb, later", Label(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
        Assert.Contains(undone["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsKept");
    }

    [Fact]
    public async Task Undo_with_an_older_version_brings_back_only_the_items_and_objects_the_undo_brings_back()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en",
                options: new JsonArray(Option("o1", "v1", "One en"), Option("o2", "v2", "Two en")), detail: Detail("Detail en"))],
            [Input("a", "A nb"), Input("b", "B nb",
                options: new JsonArray(Option("o1", "v1", "One nb"), Option("o2", "v2", "Two nb")), detail: Detail("Detail nb"))]);
        // A version of nb from before 'o2' and the detail object were removed.
        var checkpoint = (await host.Authoring.PostJson($"entries/{id}/checkpoints",
            new JsonObject { ["locale"] = "nb", ["target"] = "shared" })).Expect(HttpStatusCode.Created).Json;
        var oldVersion = (string)checkpoint["versions"]!.AsArray()
            .Single(v => (string?)v!["locale"] == "nb")!["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs[k:b].options", ["key"] = "o2" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:b].detail"] = null })).Expect(HttpStatusCode.OK);
        var removed = (await PatchAsync(host, id, "en", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        undo["restoreTexts"]!["nb"] = oldVersion;
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb");
        var b = Item(nb, "b");
        Assert.Equal("B nb", (string?)b["fields"]!["label"]);
        Assert.Equal(["o1"], b["fields"]!["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Equal("One nb", (string?)b["fields"]!["options"]![0]!["fields"]!["text"]);
        Assert.Null(b["fields"]!["detail"]);
        Assert.Equal("A nb", Label(nb, "a"));
    }
    [Fact]
    public async Task Undo_of_replacing_the_whole_list_brings_back_the_removed_item_and_drops_the_added_one()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var replaced = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(Input("a", "A en"), Input("c", "C en")),
        })).Expect(HttpStatusCode.OK).Json;
        var nbAfter = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "c"], Keys(nbAfter));
        Assert.Equal("A nb", Label(nbAfter, "a"));
        Assert.Null(Label(nbAfter, "c"));

        await ApplyUndoAsync(host, id, replaced);
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal("B en", Label(en, "b"));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", Label(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
    }

    [Fact]
    public async Task Undo_of_inserting_an_item_with_a_named_version_removes_it_from_every_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en", detail: Detail("Detail en"))],
            [Input("a", "A nb", detail: Detail("Detail nb"))]);
        // Inserting loses no text by itself; clearing the detail in the same write makes the undo name nb's version.
        var inserted = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail"] = null }, new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.True(Guid.TryParse((string?)inserted["undo"]!["input"]!["restoreTexts"]!["nb"], out _));

        await ApplyUndoAsync(host, id, inserted);
        foreach (var (locale, detail) in new[] { ("en", "Detail en"), ("nb", "Detail nb") })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a"], Keys(entry));
            Assert.Equal(locale == "en" ? "A en" : "A nb", Label(entry, "a"));
            Assert.Equal(detail, (string?)Item(entry, "a")["fields"]!["detail"]!["text"]);
        }
    }

    [Fact]
    public async Task Undo_of_inserting_a_nested_item_with_a_named_version_removes_it_from_every_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormFromPartsAsync(host,
            [Input("a", "A en", detail: Detail("Detail en"), options: new JsonArray(Option("o1", "one", "One en")))],
            [Input("a", "A nb", detail: Detail("Detail nb"), options: new JsonArray(Option("o1", "one", "One nb")))]);
        var inserted = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail"] = null }, new JsonArray(
            new JsonObject
            {
                ["op"] = "insert",
                ["path"] = "inputs[k:a].options",
                ["value"] = Option("o2", "two", "Two en"),
            }))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["o1", "o2"], Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.True(Guid.TryParse((string?)inserted["undo"]!["input"]!["restoreTexts"]!["nb"], out _));

        await ApplyUndoAsync(host, id, inserted);
        foreach (var (locale, text, detail) in new[] { ("en", "One en", "Detail en"), ("nb", "One nb", "Detail nb") })
        {
            var item = Item(await EntryAsync(host, id, locale), "a");
            var options = item["fields"]!["options"]!.AsArray();
            Assert.Equal(["o1"], options.Select(o => (string?)o!["key"]));
            Assert.Equal(text, (string?)options[0]!["fields"]!["text"]);
            Assert.Equal(detail, (string?)item["fields"]!["detail"]!["text"]);
        }
    }

    [Fact]
    public async Task Undo_in_a_changeset_gives_the_items_to_a_single_language_entry_when_baseRevision_is_newer()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var id = await CreateSingleLanguageFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Single language added since" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        var removed = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        // A language added after the removal, published without 'b'.
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["from"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "de", new JsonObject(), new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));
        // Another write in the changeset moves the form's revision past the removal and past 'de' being added.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["title"] = "Form edited" },
        })).Expect(HttpStatusCode.OK);

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        Assert.True(undo["undoneRevision"] is not null);
        Assert.True(undo["restoreTexts"] is not null);
        var newer = (long)(await EntryAsync(host, id, "en", changeset))["sys"]!["revision"]!;
        Assert.True(newer > (long)undo["baseRevision"]!);
        undo["baseRevision"] = newer;
        (await host.Authoring.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a", "b"], Keys(de));
        Assert.Null(Label(de, "b"));
    }

}
