using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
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

    private static JsonObject Input(string key, string? label, string? name = null, JsonObject? shared = null, JsonArray? options = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = shared,
            ["secret"] = null,
            ["legacy"] = null,
        },
    };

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


}
