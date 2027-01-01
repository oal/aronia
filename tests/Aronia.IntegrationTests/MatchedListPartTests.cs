using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Schema;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The matched-list write paths of part 3 (issue 826): restoring a version, resolving conflicts, discarding a draft,
/// components.extract and components.inline, and the three rare patch cases, on two and three languages and in the
/// shared drafts and a changeset.
/// </summary>
public sealed class MatchedListPartTests
{
    private static JsonObject Option(string key, string? value, string? text, JsonObject? child = null, JsonArray? options = null) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text, ["options"] = options ?? new JsonArray(), ["child"] = child },
    };

    private static JsonObject Choice(string key, string? value, string? text) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Input(string key, string? label, string? name = null, JsonArray? options = null, JsonObject? shared = null, JsonObject? extra = null,
        JsonArray? choices = null, JsonArray? fixedChoices = null, JsonArray? fixedOptions = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["detail"] = null,
            ["extra"] = extra,
            ["fixed"] = fixedChoices ?? new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = shared,
            ["secret"] = null,
            ["legacy"] = null,
            ["fixedOptions"] = fixedOptions ?? new JsonArray(),
        },
    };

    private static JsonObject Extra(string key, string? note, string? code) => new()
    {
        ["key"] = key,
        ["type"] = "formExtra",
        ["fields"] = new JsonObject { ["note"] = note, ["code"] = code },
    };

    private static JsonObject Hero(string key, string? headline, string? callToAction = null) => new()
    {
        ["key"] = key,
        ["type"] = "hero",
        ["fields"] = new JsonObject
        {
            ["headline"] = headline,
            ["callToAction"] = callToAction is null ? null : new JsonObject { ["kind"] = "external", ["href"] = callToAction },
        },
    };

    private static JsonArray KeylessOptions(JsonArray options) => new([.. options.Select(node =>
    {
        var copy = (JsonObject)node!.DeepClone();
        copy.Remove("key");
        if (copy["fields"] is JsonObject fields)
        {
            if (fields["options"] is JsonArray nested)
            {
                fields["options"] = KeylessOptions(nested);
            }
            if (fields["extra"] is JsonObject extra)
            {
                extra.Remove("key");
            }
        }
        return (JsonNode)copy;
    })]);

    private static async Task<string> CreateAsync(AroniaTestHost host, string locale, params JsonObject[] inputs)
    {
        var body = new JsonObject
        {
            ["type"] = "form",
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = locale == "en" ? "Form" : locale == "nb" ? "Skjema" : locale == "de" ? "Formular" : "Formulaire",
                ["inputs"] = new JsonArray([.. inputs]),
            },
        };
        var created = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string entry, string locale, JsonObject fields, string? from = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["target"] = "shared", ["fields"] = fields };
        if (from is not null)
        {
            body["from"] = from;
        }
        return host.Authoring.PostJson($"entries/{entry}/locales", body);
    }

    private static JsonObject FieldsJson(string title, params JsonObject[] inputs) =>
        new() { ["title"] = title, ["inputs"] = new JsonArray([.. inputs]) };

    private static Task<Reply> PatchAsync(AroniaTestHost host, string entry, string locale, JsonObject set, string? changeset = null, JsonArray? ops = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["set"] = set };
        if (ops is not null)
        {
            body["ops"] = ops;
        }
        if (changeset is null)
        {
            body["target"] = "shared";
        }
        else
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PatchJson($"entries/{entry}", body);
    }

    private static async Task<JsonObject> EntryAsync(AroniaTestHost host, string entry, string locale, string? changeset = null)
    {
        var url = $"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}");
        return (await host.Authoring.GetJson(url)).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<string> CreateChangesetAsync(AroniaTestHost host, string title) =>
        (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created).Json["id"]!;

    private static JsonArray Inputs(JsonNode entry) => entry["fields"]!["inputs"]!.AsArray();

    private static List<string?> Keys(JsonNode entry) => [.. Inputs(entry).Select(i => (string?)i!["key"])];

    private static JsonObject Item(JsonNode entry, string key) =>
        Inputs(entry).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static JsonObject ItemFields(JsonNode entry, string key) => Item(entry, key)["fields"]!.AsObject();

    private static List<string?> OptionKeys(JsonNode entry, string key) =>
        [.. ItemFields(entry, key)["options"]!.AsArray().Select(o => (string?)o!["key"])];

    private static JsonObject OptionAt(JsonNode entry, string key, string optionKey) =>
        ItemFields(entry, key)["options"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["key"] == optionKey);

    private static JsonArray Items(string locale) => locale switch
    {
        "en" => new JsonArray(Input("a", "A en", "inv-a")),
        "nb" => new JsonArray(Input("a", "A nb", "inv-a")),
        "de" => new JsonArray(Input("a", "A de", "inv-a")),
        _ => throw new InvalidOperationException(),
    };

    private static async Task<string> PublishAsync(AroniaTestHost host, string entry, JsonObject? body = null)
    {
        var published = (await host.Authoring.PostJson($"entries/{entry}/publish", body)).Expect(HttpStatusCode.OK).Json;
        return (string)published["published"]!["id"]!;
    }

    private static async Task<string> LatestPublishedAsync(AroniaTestHost host, string entry, string locale)
    {
        var versions = (await host.Authoring.GetJson($"entries/{entry}/versions?locale={locale}&kind=published"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        return (string)versions[0]!["id"]!;
    }

    [Fact]
    public async Task Rule_8_restore_brings_back_texts_and_gone_items_and_keeps_added_items_in_every_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en",
            Input("a", "A en", "inv-a"),
            Input("b", "B en", "inv-b", new JsonArray(Option("o1", "v1", "Opt 1 en"), Option("o2", "v2", "Opt 2 en"))));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema",
            Input("a", "A nb", "inv-a"),
            Input("b", "B nb", "inv-b", new JsonArray(Option("o1", "v1", "Opt 1 nb"), Option("o2", "v2", "Opt 2 nb")))), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");

        // Put the drafts after that version: a is gone, b's text and one option changed, o2 is gone and o3 and c are new.
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:b]"] = Input("b", "B en draft", "inv-b", new JsonArray(Option("o1", "v1", "Opt 1 en draft"), Option("o3", "v3", "Opt 3 en"))),
        }, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" },
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en", "inv-c") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["b", "c"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["b", "c"], Keys(await EntryAsync(host, id, "nb")));

        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Contains(restored["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");

        // The version's items come back after them in its order; the item added since stays in every language.
        Assert.Equal(["a", "b", "c"], Keys(en));
        Assert.Equal(["a", "b", "c"], Keys(nb));
        // The restored language gets its texts back, including nested matched-list texts, and keeps the added item's.
        Assert.Equal("A en", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("B en", (string?)ItemFields(en, "b")["label"]);
        Assert.Equal(["o1", "o2", "o3"], OptionKeys(en, "b"));
        Assert.Equal("Opt 1 en", (string?)OptionAt(en, "b", "o1")["fields"]!["text"]);
        Assert.Equal("Opt 2 en", (string?)OptionAt(en, "b", "o2")["fields"]!["text"]);
        Assert.Equal("Opt 3 en", (string?)OptionAt(en, "b", "o3")["fields"]!["text"]);
        Assert.Equal("C en", (string?)ItemFields(en, "c")["label"]);
        // The other language keeps its own texts where it had them, and gets the restored and added keys with defaults.
        Assert.Equal("B nb", (string?)ItemFields(nb, "b")["label"]);
        Assert.Equal(["o1", "o2", "o3"], OptionKeys(nb, "b"));
        Assert.Equal("Opt 1 nb", (string?)OptionAt(nb, "b", "o1")["fields"]!["text"]);
        Assert.Null((string?)OptionAt(nb, "b", "o2")["fields"]!["text"]);
        Assert.Null((string?)OptionAt(nb, "b", "o3")["fields"]!["text"]);
        Assert.Null((string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "c")["label"]);
    }

    [Fact]
    public async Task Rule_8_restore_into_a_changeset_keeps_items_added_since_in_a_shared_draft_the_changeset_forks()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") });
        var checkpoint = (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["locale"] = "nb", ["target"] = "shared" }))
            .Expect(HttpStatusCode.Created).Json;
        var version = (string)checkpoint["versions"]![0]!["id"]!;
        // Added since the checkpoint, in the shared draft of a variant the changeset doesn't have.
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb", "inv-b") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        var changeset = await CreateChangesetAsync(host, "Restore shared variant");

        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        _ = restored;
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Equal("B nb", (string?)ItemFields(nb, "b")["label"]);
    }

    [Fact]
    public async Task Rule_8_restore_carries_to_three_languages_in_a_changeset_with_one_revision()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular", Input("a", "A de", "inv-a")))).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        var changeset = await CreateChangesetAsync(host, "Restore");

        // A change in the changeset removes a and adds b, carried to nb and de.
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" },
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["b"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["b"], Keys(await EntryAsync(host, id, "de", changeset)));

        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        var others = restored["otherLocales"]!.AsArray().Select(o => (string)o!["locale"]!).ToList();
        Assert.Equal(["de", "nb"], others);
        var revision = (long)restored["entry"]!["sys"]!["revision"]!;
        Assert.All(restored["otherLocales"]!.AsArray(), o => Assert.Equal(revision, (long)o!["revision"]!));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var inChangeset = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(inChangeset));
            Assert.Equal(revision, (long)inChangeset["sys"]!["revision"]!);
        }
        // The shared drafts and what is published stay as they were.
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en", changeset), "a")["label"]);
        Assert.Null((string?)ItemFields(await EntryAsync(host, id, "nb", changeset), "a")["label"]);
    }

    [Fact]
    public async Task Rule_9_resolving_a_conflict_carries_and_leaves_an_existing_conflict_marker()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);

        // A conflict marker on nb's matched list: its shared draft and a changeset both edit the field.
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Shared nb" })).Expect(HttpStatusCode.OK);
        var nbChange = await CreateChangesetAsync(host, "Published nb");
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Published nb" }, nbChange)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{nbChange}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains((await EntryAsync(host, id, "nb"))["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        // A conflict marker on en's matched list too.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Shared en" })).Expect(HttpStatusCode.OK);
        var enChange = await CreateChangesetAsync(host, "Published en");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Published en" }, enChange)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{enChange}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains((await EntryAsync(host, id, "en"))["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        // Resolving en with a new value that adds an item carries the item to nb, whose marker stays.
        var resolved = (await host.Authoring.PostJson($"entries/{id}/conflicts", new JsonObject
        {
            ["locale"] = "en",
            ["resolutions"] = new JsonArray(new JsonObject
            {
                ["field"] = "inputs",
                ["take"] = "value",
                ["value"] = new JsonArray(Input("a", "Resolved en", "inv-a"), Input("b", "Resolved b en", "inv-b")),
            }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(resolved["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        Assert.DoesNotContain(resolved["draft"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("Resolved en", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("Resolved b en", (string?)ItemFields(en, "b")["label"]);
        Assert.Equal("Shared nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
        Assert.Contains(nb["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");
    }

    [Fact]
    public async Task Rule_9_resolving_a_conflict_in_a_changeset_carries_to_another_language_in_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Resolve here");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Changeset en draft" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Changeset nb draft" }, changeset)).Expect(HttpStatusCode.OK);
        // A shared-published change conflicts the changeset's en draft.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Shared en published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.Contains((await EntryAsync(host, id, "en", changeset))["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        var resolved = (await host.Authoring.PostJson($"entries/{id}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["locale"] = "en",
            ["resolutions"] = new JsonArray(new JsonObject
            {
                ["field"] = "inputs",
                ["take"] = "value",
                ["value"] = new JsonArray(Input("a", "Resolved en", "inv-a"), Input("b", "Added en", "inv-b")),
            }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(resolved["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("Resolved en", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("Added en", (string?)ItemFields(en, "b")["label"]);
        Assert.Equal("Changeset nb draft", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
        // The shared drafts stay as they were.
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal("Shared en published", (string?)ItemFields(await EntryAsync(host, id, "en"), "a")["label"]);
    }

    [Fact]
    public async Task Rule_9_discarding_one_language_keeps_the_items_other_languages_have_and_discarding_all_discards_everything()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);

        // Drafts: en adds b and edits a; nb edits a and b.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en draft" }, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb draft", ["inputs[k:b].label"] = "B nb draft" })).Expect(HttpStatusCode.OK);

        var discarded = (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["target"] = "shared", ["locale"] = "nb" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)discarded["parts"]![0]!["locale"]);
        Assert.Equal("discard", (string?)discarded["parts"]![0]!["checkpoint"]!["reason"]);
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        // nb's published texts are back, while its items stay as en has them: a has its published text, b is new and empty.
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
        Assert.Equal("A en draft", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("B en", (string?)ItemFields(en, "b")["label"]);
        // The kept item is a draft change again, and the discarded texts are in the checkpoint.
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(drafts, d => (string?)d!["locale"] == "nb" && (string?)d["changeset"] is null && JsonAssert.Strings(d["changedFields"]!).Contains("inputs", StringComparer.Ordinal));
        var checkpoint = (string)discarded["parts"]![0]!["checkpoint"]!["id"]!;
        var old = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("B nb draft", (string?)FieldsOf(Item(old, "b"))["label"]);

        // Discarding every part in the layer discards everything.
        (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en"), "a")["label"]);
        Assert.Equal("A nb", (string?)ItemFields(await EntryAsync(host, id, "nb"), "a")["label"]);
    }

    [Fact]
    public async Task Never_published_language_starts_again_with_the_other_languages_items_after_move_and_remove()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular"))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Move German in and out");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("de"), ["move"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("de") })).Expect(HttpStatusCode.OK);

        // Writing only a title gives German the other languages' items with empty texts, so it can't publish an empty list.
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Formular" })).Expect(HttpStatusCode.OK);
        var de = await EntryAsync(host, id, "de");
        Assert.Equal(["a"], Keys(de));
        Assert.Null((string?)ItemFields(de, "a")["label"]);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("de") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");

        // A new item in German keeps all three languages' items the same, and the others keep their texts.
        (await PatchAsync(host, id, "de", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B de", "inv-b") }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, locale)));
        }
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        de = await EntryAsync(host, id, "de");
        Assert.Equal("A en", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(en, "b")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
        Assert.Null((string?)ItemFields(de, "a")["label"]);
        Assert.Equal("B de", (string?)ItemFields(de, "b")["label"]);
    }

    [Fact]
    public async Task Never_published_language_replace_part_starts_again_with_items_and_a_given_empty_list_stays_empty()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular"))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Move German in and out for replacePart");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("de"), ["move"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("de") })).Expect(HttpStatusCode.OK);

        var revision = (long)(await EntryAsync(host, id, "de"))["sys"]!["revision"]!;
        (await host.Authoring.PutJson($"entries/{id}/parts/de", new JsonObject
        {
            ["fields"] = new JsonObject { ["title"] = "Formular" },
            ["baseRevision"] = revision,
            ["target"] = "shared",
        })).Expect(HttpStatusCode.OK);
        var de = await EntryAsync(host, id, "de");
        Assert.Equal(["a"], Keys(de));
        Assert.Null((string?)ItemFields(de, "a")["label"]);

        // A list given as empty is the person's choice: it stays empty in every language.
        revision = (long)de["sys"]!["revision"]!;
        (await host.Authoring.PutJson($"entries/{id}/parts/de", new JsonObject
        {
            ["fields"] = new JsonObject { ["title"] = "Formular", ["inputs"] = new JsonArray() },
            ["baseRevision"] = revision,
            ["target"] = "shared",
        })).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(Keys(await EntryAsync(host, id, locale)));
        }
    }

    /// <summary>An entry live in en and nb with the item a, whose German was moved into a changeset and removed there: it reads as empty.</summary>
    private static async Task<string> WithGermanStartingAgainAsync(AroniaTestHost host)
    {
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular"))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Move German in and out");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("de"), ["move"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("de") })).Expect(HttpStatusCode.OK);
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        return id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sending_back_the_empty_list_of_a_language_that_starts_again_removes_no_items(bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        foreach (var how in new[] { "replacePart", "set", "unset" })
        {
            var id = await WithGermanStartingAgainAsync(host);
            var changeset = inChangeset ? await CreateChangesetAsync(host, "German again") : null;
            var read = await EntryAsync(host, id, "de", changeset);
            var body = how switch
            {
                "replacePart" => new JsonObject
                {
                    ["fields"] = new JsonObject { ["title"] = "Formular", ["inputs"] = Inputs(read).DeepClone() },
                    ["baseRevision"] = (long)read["sys"]!["revision"]!,
                },
                "set" => new JsonObject { ["locale"] = "de", ["set"] = new JsonObject { ["title"] = "Formular", ["inputs"] = Inputs(read).DeepClone() } },
                _ => new JsonObject { ["locale"] = "de", ["set"] = new JsonObject { ["title"] = "Formular" }, ["unset"] = new JsonArray("inputs") },
            };
            body[inChangeset ? "changeset" : "target"] = changeset ?? "shared";
            var written = (how == "replacePart"
                ? await host.Authoring.PutJson($"entries/{id}/parts/de", body)
                : await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
            Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
            Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en", changeset), "a")["label"]);
            Assert.Equal("A nb", (string?)ItemFields(await EntryAsync(host, id, "nb", changeset), "a")["label"]);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de", changeset)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_given_whole_in_a_language_that_starts_again_keeps_the_items_it_was_not_shown(bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithGermanStartingAgainAsync(host);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German again") : null;
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs"] = new JsonArray(Input("b", "B de", "inv-b")) }, changeset)).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en", changeset), "a")["label"]);
        Assert.Equal("B de", (string?)ItemFields(await EntryAsync(host, id, "de", changeset), "b")["label"]);

        // Now that German shows a, a list without it removes it everywhere.
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs"] = new JsonArray(Input("b", "B de", "inv-b")) }, changeset)).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_given_whole_in_a_language_without_a_variant_keeps_the_items_it_was_not_shown(bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German first write") : null;

        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs"] = new JsonArray(Input("b", "B de", "inv-b")),
        }, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal(["a", "b"], Keys(written["entry"]!));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en", changeset), "a")["label"]);
        Assert.Equal("A nb", (string?)ItemFields(await EntryAsync(host, id, "nb", changeset), "a")["label"]);
        Assert.Null((string?)ItemFields(await EntryAsync(host, id, "de", changeset), "a")["label"]);
        Assert.Equal("B de", (string?)ItemFields(await EntryAsync(host, id, "de", changeset), "b")["label"]);

        // Now that German has seen a, a whole list without it removes it everywhere.
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs"] = new JsonArray(Input("b", "B de", "inv-b")) }, changeset)).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_operation_in_a_language_without_a_variant_removes_the_item_it_names(bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German removes a") : null;

        var written = (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Formular" }, changeset, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Keys(written["entry"]!));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    [Fact]
    public async Task Adding_a_language_with_a_list_given_whole_keeps_the_items_it_was_not_shown()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);

        var added = (await AddLocaleAsync(host, id, "de", FieldsJson("Formular", Input("b", "B de", "inv-b")))).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(["a", "b"], Keys(added["entry"]!));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, locale)));
        }
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en"), "a")["label"]);
        Assert.Equal("A nb", (string?)ItemFields(await EntryAsync(host, id, "nb"), "a")["label"]);
        Assert.Null((string?)ItemFields(await EntryAsync(host, id, "de"), "a")["label"]);
        Assert.Equal("B de", (string?)ItemFields(await EntryAsync(host, id, "de"), "b")["label"]);
    }

    private static JsonObject StartNestedItem(string locale) => Input("a", $"A {locale}", "inv-a",
        options: new JsonArray(Option("o1", "v1", $"Opt {locale}", options: new JsonArray(Option("o1a", "v1a", $"Deep {locale}")))),
        choices: new JsonArray(Choice("c1", "cv1", $"Choice {locale}")),
        fixedChoices: new JsonArray(Choice("f1", "fv1", "Fixed start")),
        fixedOptions: new JsonArray(Option("fo1", "fov1", "Fixed option start")));

    private static JsonObject GivenNestedItem() => Input("a", "A de", "inv-a",
        options: new JsonArray(Option("o1", "v1-de", "Opt de", options: new JsonArray(Option("o2a", "v2a", "Deep 2 de")))),
        choices: new JsonArray(Choice("c2", "cv2", "Choice 2 de")),
        fixedChoices: new JsonArray(Choice("f1", "fv1-de", "Fixed de")),
        fixedOptions: new JsonArray(Option("fo1", "fov1-de", "Fixed option de")));

    private static async Task<string> NestedEntryAsync(AroniaTestHost host, bool startsAgain)
    {
        var id = await CreateAsync(host, "en", StartNestedItem("en"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", StartNestedItem("nb")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        if (!startsAgain)
        {
            return id;
        }
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular"))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Move German in and out for nested");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("de"), ["move"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("de") }))
            .Expect(HttpStatusCode.OK);
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        return id;
    }

    private static async Task<Reply> WriteNestedAsync(AroniaTestHost host, string id, string how, bool inChangeset, bool dryRun, string? changeset)
    {
        var query = dryRun ? "?dryRun=true" : "";
        var fields = new JsonObject { ["title"] = "Formular", ["inputs"] = new JsonArray(GivenNestedItem()) };
        switch (how)
        {
            case "update":
            {
                var body = new JsonObject { ["locale"] = "de", ["set"] = fields.DeepClone() };
                body[inChangeset ? "changeset" : "target"] = inChangeset ? changeset : "shared";
                return await host.Authoring.PatchJson($"entries/{id}{query}", body);
            }
            case "replacePart":
            {
                var read = await EntryAsync(host, id, "de", inChangeset ? changeset : null);
                var body = new JsonObject { ["fields"] = fields, ["baseRevision"] = (long)read["sys"]!["revision"]! };
                body[inChangeset ? "changeset" : "target"] = inChangeset ? changeset : "shared";
                return await host.Authoring.PutJson($"entries/{id}/parts/de{query}", body);
            }
            default:
            {
                var body = new JsonObject { ["locale"] = "de", ["fields"] = fields };
                body[inChangeset ? "changeset" : "target"] = inChangeset ? changeset : "shared";
                return await host.Authoring.PostJson($"entries/{id}/locales{query}", body);
            }
        }
    }

    private static string NestedSignature(JsonNode entry)
    {
        var sb = new StringBuilder();
        foreach (var item in Inputs(entry).OfType<JsonObject>())
        {
            var fields = item["fields"]!;
            sb.Append($"[{item["key"]}:{fields["label"]}:{fields["name"]}]");
            foreach (var option in fields["options"]!.AsArray().OfType<JsonObject>())
            {
                var optionFields = option["fields"]!;
                sb.Append($"opt({option["key"]}:{optionFields["value"]}:{optionFields["text"]}");
                foreach (var inner in optionFields["options"]!.AsArray().OfType<JsonObject>())
                {
                    sb.Append($"<{inner["key"]}:{inner["fields"]!["value"]}:{inner["fields"]!["text"]}>");
                }
                sb.Append(')');
            }
            foreach (var choice in fields["choices"]!.AsArray().OfType<JsonObject>())
            {
                sb.Append($"choice({choice["key"]}:{choice["fields"]!["value"]}:{choice["fields"]!["text"]})");
            }
            foreach (var fixedChoice in fields["fixed"]!.AsArray().OfType<JsonObject>())
            {
                sb.Append($"fixed({fixedChoice["key"]}:{fixedChoice["fields"]!["value"]}:{fixedChoice["fields"]!["text"]})");
            }
            foreach (var fixedOption in fields["fixedOptions"]!.AsArray().OfType<JsonObject>())
            {
                sb.Append($"fixedOption({fixedOption["key"]}:{fixedOption["fields"]!["value"]}:{fixedOption["fields"]!["text"]})");
            }
        }
        return sb.ToString();
    }

    private static string ExpectedNested(string locale) => locale switch
    {
        "de" => "[a:A de:inv-a]opt(o1:v1-de:Opt de<o1a:v1a:><o2a:v2a:Deep 2 de>)"
            + "choice(c1:cv1:)choice(c2:cv2:Choice 2 de)"
            + "fixed(f1:fv1-de:Fixed de)fixedOption(fo1:fov1-de:Fixed option de)",
        "en" => "[a:A en:inv-a]opt(o1:v1-de:Opt en<o1a:v1a:Deep en><o2a:v2a:>)"
            + "choice(c1:cv1:Choice en)choice(c2:cv2:)"
            + "fixed(f1:fv1-de:Fixed de)fixedOption(fo1:fov1-de:Fixed option de)",
        _ => "[a:A nb:inv-a]opt(o1:v1-de:Opt nb<o1a:v1a:Deep nb><o2a:v2a:>)"
            + "choice(c1:cv1:Choice nb)choice(c2:cv2:)"
            + "fixed(f1:fv1-de:Fixed de)fixedOption(fo1:fov1-de:Fixed option de)",
    };

    private static string InitialNested(string locale) => locale == "en"
        ? "[a:A en:inv-a]opt(o1:v1:Opt en<o1a:v1a:Deep en>)choice(c1:cv1:Choice en)fixed(f1:fv1:Fixed start)fixedOption(fo1:fov1:Fixed option start)"
        : "[a:A nb:inv-a]opt(o1:v1:Opt nb<o1a:v1a:Deep nb>)choice(c1:cv1:Choice nb)fixed(f1:fv1:Fixed start)fixedOption(fo1:fov1:Fixed option start)";

    [Theory]
    [InlineData("update", false, false)]
    [InlineData("update", true, false)]
    [InlineData("update", false, true)]
    [InlineData("update", true, true)]
    [InlineData("replacePart", false, false)]
    [InlineData("replacePart", true, false)]
    [InlineData("replacePart", false, true)]
    [InlineData("replacePart", true, true)]
    [InlineData("addLocale", false, false)]
    [InlineData("addLocale", true, false)]
    public async Task Nested_lists_given_whole_in_a_language_that_starts_fresh_keep_unseen_items_at_every_level(string how, bool inChangeset, bool startsAgain)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await NestedEntryAsync(host, startsAgain);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "Nested German") : null;
        var expectedStatus = how == "addLocale" ? HttpStatusCode.Created : HttpStatusCode.OK;

        var dry = (await WriteNestedAsync(host, id, how, inChangeset, dryRun: true, changeset)).Expect(expectedStatus).Json;
        Assert.Equal(ExpectedNested("de"), NestedSignature(dry["entry"]!));
        Assert.Empty(Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(InitialNested("en"), NestedSignature(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(InitialNested("nb"), NestedSignature(await EntryAsync(host, id, "nb", changeset)));
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts, d => (string?)d!["locale"] == "de" && (string?)d["changeset"]?["id"] == changeset
            && d["changedFields"]!.AsArray().Count > 0);

        var written = (await WriteNestedAsync(host, id, how, inChangeset, dryRun: false, changeset)).Expect(expectedStatus).Json;
        Assert.Equal(NestedSignature(dry["entry"]!), NestedSignature(written["entry"]!));
        Assert.Equal(
            string.Join(",", dry["otherLocales"]!.AsArray().Select(o => (string?)o!["locale"]).Order(StringComparer.Ordinal)),
            string.Join(",", written["otherLocales"]!.AsArray().Select(o => (string?)o!["locale"]).Order(StringComparer.Ordinal)));
        Assert.Equal(ExpectedNested("de"), NestedSignature(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(ExpectedNested("en"), NestedSignature(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(ExpectedNested("nb"), NestedSignature(await EntryAsync(host, id, "nb", changeset)));
        if (inChangeset)
        {
            Assert.Equal(InitialNested("en"), NestedSignature(await EntryAsync(host, id, "en")));
            Assert.Equal(InitialNested("nb"), NestedSignature(await EntryAsync(host, id, "nb")));
            Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        }
    }

    [Theory]
    [InlineData("new", false)]
    [InlineData("new", true)]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("reordered", false)]
    [InlineData("reordered", true)]
    public async Task Adding_a_language_from_another_with_a_list_keeps_copied_items_and_carries_added_ones(string scenario, bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a"), Input("b", "B nb", "inv-b")), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "Copy German in a changeset") : null;
        JsonObject[] given = scenario switch
        {
            "new" => [Input("a", "A de", "inv-a"), Input("b", "B de", "inv-b"), Input("c", "C de", "inv-c")],
            "missing" => [Input("b", "B de", "inv-b")],
            _ => [Input("b", "B de", "inv-b"), Input("a", "A de", "inv-a")],
        };
        var body = new JsonObject
        {
            ["locale"] = "de",
            ["from"] = "en",
            ["fields"] = FieldsJson("Formular", given),
        };
        body[inChangeset ? "changeset" : "target"] = inChangeset ? changeset : "shared";

        var dry = (await host.Authoring.PostJson($"entries/{id}/locales?dryRun=true", (JsonObject)body.DeepClone()))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Empty(Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));

        var added = (await host.Authoring.PostJson($"entries/{id}/locales", body)).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(NestedSignature(dry["entry"]!), NestedSignature(added["entry"]!));
        var de = await EntryAsync(host, id, "de", changeset);
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        switch (scenario)
        {
            case "new":
                Assert.Equal(["a", "b", "c"], Keys(de));
                Assert.Equal(["a", "b", "c"], Keys(en));
                Assert.Equal(["a", "b", "c"], Keys(nb));
                Assert.Equal(("A de", "B de", "C de"),
                    ((string?)ItemFields(de, "a")["label"], (string?)ItemFields(de, "b")["label"], (string?)ItemFields(de, "c")["label"]));
                Assert.Equal(("A en", "B en", null),
                    ((string?)ItemFields(en, "a")["label"], (string?)ItemFields(en, "b")["label"], (string?)ItemFields(en, "c")["label"]));
                Assert.Equal(("A nb", "B nb", null),
                    ((string?)ItemFields(nb, "a")["label"], (string?)ItemFields(nb, "b")["label"], (string?)ItemFields(nb, "c")["label"]));
                break;
            case "missing":
                Assert.Equal(["a", "b"], Keys(de));
                Assert.Equal(("A en", "B de"), ((string?)ItemFields(de, "a")["label"], (string?)ItemFields(de, "b")["label"]));
                Assert.Equal(("A en", "B en"), ((string?)ItemFields(en, "a")["label"], (string?)ItemFields(en, "b")["label"]));
                Assert.Equal(("A nb", "B nb"), ((string?)ItemFields(nb, "a")["label"], (string?)ItemFields(nb, "b")["label"]));
                break;
            default:
                Assert.Equal(["b", "a"], Keys(de));
                Assert.Equal(["b", "a"], Keys(en));
                Assert.Equal(["b", "a"], Keys(nb));
                Assert.Equal(("A de", "B de"), ((string?)ItemFields(de, "a")["label"], (string?)ItemFields(de, "b")["label"]));
                Assert.Equal(("A en", "B en"), ((string?)ItemFields(en, "a")["label"], (string?)ItemFields(en, "b")["label"]));
                Assert.Equal(("A nb", "B nb"), ((string?)ItemFields(nb, "a")["label"], (string?)ItemFields(nb, "b")["label"]));
                break;
        }
        if (inChangeset)
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
            Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        }
    }

    [Fact]
    public async Task A_language_published_with_no_list_change_receives_another_languages_carry_in_its_shared_draft()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular", Input("a", "A de", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Empty first publish");

        // Removing a in the changeset in de carries the removal to the changeset drafts of the live languages.
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(Keys(await EntryAsync(host, id, locale, changeset)));
        }
        // nb is unpublished, so it is left out of the publish; de's first publish has an empty list and doesn't change from the empty default.
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json;
        // en's published removal of a carries into both nb's and de's shared drafts.
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(Keys(await EntryAsync(host, id, locale)));
        }
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'de'", StringComparison.Ordinal));
    }

    /// <summary>An entry live in en and nb with a nested tree: o1 (holding o1x) and c1 in a, and b.</summary>
    private static async Task<string> WithNestedItemsAsync(AroniaTestHost host)
    {
        static JsonObject A(string locale) => Input("a", $"A {locale}", "inv-a",
            options: new JsonArray(Option("o1", "v1", $"O1 {locale}", options: new JsonArray(Option("o1x", "v1x", $"O1x {locale}")))),
            choices: new JsonArray(Choice("c1", "cv1", $"C1 {locale}")));
        var id = await CreateAsync(host, "en", A("en"), Input("b", "B en", "inv-b"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", A("nb"), Input("b", "B nb", "inv-b")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        return id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_first_list_that_moves_a_nested_item_keeps_it_once_with_what_it_holds(bool namesItsOldItem)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var b = Input("b", "B de", "inv-b", options: new JsonArray(Option("o1", "v1", "O1 de")));
        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs"] = namesItsOldItem ? new JsonArray(Input("a", "A de", "inv-a"), b) : new JsonArray(b),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal("[a:A en:inv-a]choice(c1:cv1:C1 en)[b:B en:inv-b]opt(o1:v1:O1 en<o1x:v1x:O1x en>)", NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal("[a:A nb:inv-a]choice(c1:cv1:C1 nb)[b:B nb:inv-b]opt(o1:v1:O1 nb<o1x:v1x:O1x nb>)", NestedSignature(await EntryAsync(host, id, "nb")));
        Assert.Equal($"[a:{(namesItsOldItem ? "A de" : "")}:inv-a]choice(c1:cv1:)[b:B de:inv-b]opt(o1:v1:O1 de<o1x:v1x:>)",
            NestedSignature(await EntryAsync(host, id, "de")));
    }

    [Fact]
    public async Task A_first_list_whose_item_leaves_out_its_nested_lists_keeps_them()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var before = NestedSignature(await EntryAsync(host, id, "en"));
        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs"] = new JsonArray(new JsonObject
            {
                ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "A de", ["name"] = "inv-a" },
            }, Input("b", "B de", "inv-b")),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal(before, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal("[a:A de:inv-a]opt(o1:v1:<o1x:v1x:>)choice(c1:cv1:)[b:B de:inv-b]", NestedSignature(await EntryAsync(host, id, "de")));
    }

    private static async Task<string> WithNestedGermanStartingAgainAsync(AroniaTestHost host)
    {
        var id = await WithNestedItemsAsync(host);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular"))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Move German in and out for nested path");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("de"), ["move"] = true,
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("de") }))
            .Expect(HttpStatusCode.OK);
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        return id;
    }

    private static async Task<string> NestedFreshAsync(AroniaTestHost host, bool startsAgain) =>
        startsAgain ? await WithNestedGermanStartingAgainAsync(host) : await WithNestedItemsAsync(host);

    private static readonly string NestedInitialEn = "[a:A en:inv-a]opt(o1:v1:O1 en<o1x:v1x:O1x en>)choice(c1:cv1:C1 en)[b:B en:inv-b]";
    private static readonly string NestedInitialNb = "[a:A nb:inv-a]opt(o1:v1:O1 nb<o1x:v1x:O1x nb>)choice(c1:cv1:C1 nb)[b:B nb:inv-b]";
    private static readonly string NestedWithO9En = "[a:A en:inv-a]opt(o1:v1:O1 en<o1x:v1x:O1x en>)opt(o9:v9:)choice(c1:cv1:C1 en)[b:B en:inv-b]";
    private static readonly string NestedWithO9Nb = "[a:A nb:inv-a]opt(o1:v1:O1 nb<o1x:v1x:O1x nb>)opt(o9:v9:)choice(c1:cv1:C1 nb)[b:B nb:inv-b]";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_nested_list_given_by_its_path_in_a_language_that_starts_fresh_keeps_unseen_items(bool inChangeset, bool startsAgain)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await NestedFreshAsync(host, startsAgain);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German nested path") : null;
        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs[k:a].options"] = new JsonArray(Option("o9", "v9", "O9 de")),
        }, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal(inChangeset ? NestedInitialEn : NestedWithO9En, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal(inChangeset ? NestedInitialNb : NestedWithO9Nb, NestedSignature(await EntryAsync(host, id, "nb")));
        Assert.Equal(NestedWithO9En, NestedSignature(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(NestedWithO9Nb, NestedSignature(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal("[a::inv-a]opt(o1:v1:<o1x:v1x:>)opt(o9:v9:O9 de)choice(c1:cv1:)[b::inv-b]",
            NestedSignature(await EntryAsync(host, id, "de", changeset)));
        if (!inChangeset)
        {
            Assert.Equal("[a::inv-a]opt(o1:v1:<o1x:v1x:>)opt(o9:v9:O9 de)choice(c1:cv1:)[b::inv-b]",
                NestedSignature(await EntryAsync(host, id, "de")));
        }

        // Once German has the list, a nested list without o1 removes it everywhere.
        (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs[k:a].options"] = new JsonArray(Option("o9", "v9", "O9 de")),
        }, changeset)).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["o9"], OptionKeys(await EntryAsync(host, id, locale, changeset), "a"));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task A_whole_item_given_by_its_path_in_a_language_that_starts_fresh_keeps_unseen_lists(bool inChangeset, bool startsAgain, bool namesOptions)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await NestedFreshAsync(host, startsAgain);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German whole item") : null;
        var fields = new JsonObject { ["label"] = "A de", ["name"] = "inv-a" };
        if (namesOptions)
        {
            fields["options"] = new JsonArray(Option("o9", "v9", "O9 de"));
        }
        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs[k:a]"] = new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = fields },
        }, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var sharedEn = inChangeset || !namesOptions ? NestedInitialEn : NestedWithO9En;
        var sharedNb = inChangeset || !namesOptions ? NestedInitialNb : NestedWithO9Nb;
        Assert.Equal(sharedEn, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal(sharedNb, NestedSignature(await EntryAsync(host, id, "nb")));
        Assert.Equal(namesOptions ? NestedWithO9En : NestedInitialEn, NestedSignature(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(namesOptions ? NestedWithO9Nb : NestedInitialNb, NestedSignature(await EntryAsync(host, id, "nb", changeset)));
        var expectedDe = namesOptions
            ? "[a:A de:inv-a]opt(o1:v1:<o1x:v1x:>)opt(o9:v9:O9 de)choice(c1:cv1:)[b::inv-b]"
            : "[a:A de:inv-a]opt(o1:v1:<o1x:v1x:>)choice(c1:cv1:)[b::inv-b]";
        Assert.Equal(expectedDe, NestedSignature(await EntryAsync(host, id, "de", changeset)));
        if (!inChangeset)
        {
            Assert.Equal(expectedDe, NestedSignature(await EntryAsync(host, id, "de")));
        }
    }

    [Theory]
    [InlineData("insert", false)]
    [InlineData("move", false)]
    [InlineData("remove", false)]
    [InlineData("insert", true)]
    [InlineData("move", true)]
    [InlineData("remove", true)]
    public async Task List_operations_on_a_nested_list_in_a_language_that_starts_fresh_keep_unseen_items_and_remove_named_ones(string kind, bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German nested ops") : null;
        var ops = kind switch
        {
            "insert" => new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs[k:a].options", ["value"] = Option("o9", "v9", "O9 de") }),
            "move" => new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs[k:a].options", ["value"] = Option("o9", "v9", "O9 de") },
                new JsonObject { ["op"] = "move", ["path"] = "inputs[k:a].options", ["key"] = "o9", ["before"] = "o1" }),
            _ => new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs[k:a].options", ["key"] = "o1" }),
        };
        var written = (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Formular" }, changeset, ops))
            .Expect(HttpStatusCode.OK).Json;
        if (kind != "remove")
        {
            Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }
        List<string?> expectedKeys = kind switch
        {
            "insert" => ["o1", "o9"],
            "move" => ["o9", "o1"],
            _ => [],
        };
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(expectedKeys, OptionKeys(entry, "a"));
        }
    }

    /// <summary>A bare option: without the nested lists the writer wasn't shown.</summary>
    private static JsonObject BareOption(string key, string value, string text) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    [Theory]
    [InlineData("two lists", "", false)]
    [InlineData("two lists", "", true)]
    [InlineData("two items", "", false)]
    [InlineData("the list and a path in it", "opt(o9:v9:)", false)]
    [InlineData("a path through the moved item", "", false)]
    [InlineData("an unset list", "", false)]
    [InlineData("set and insert", "", false)]
    [InlineData("set and insert", "", true)]
    [InlineData("remove and set", "", false)]
    [InlineData("remove and insert", "", false)]
    public async Task A_first_write_with_several_paths_moves_a_nested_item_once_with_what_it_holds(string way, string addedToA, bool inChangeset)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var changeset = inChangeset ? await CreateChangesetAsync(host, "German moves an option") : null;
        const string a = "inputs[k:a].options", b = "inputs[k:b].options";
        var o1 = BareOption("o1", "v1", "O1 de");
        static JsonObject Remove(string path, string key) => new() { ["op"] = "remove", ["path"] = path, ["key"] = key };
        static JsonObject Insert(string path, JsonObject value) => new() { ["op"] = "insert", ["path"] = path, ["value"] = value };
        var (set, ops, unset) = way switch
        {
            "two lists" => (new JsonObject { [a] = new JsonArray(), [b] = new JsonArray(o1) }, (JsonArray?)null, (JsonArray?)null),
            "two items" => (new JsonObject
            {
                ["inputs[k:a]"] = Input("a", "A de", "inv-a"), ["inputs[k:b]"] = Input("b", "B de", "inv-b", new JsonArray(o1)),
            }, null, null),
            "the list and a path in it" => (new JsonObject
            {
                ["inputs"] = new JsonArray(Input("a", "A de", "inv-a"), Input("b", "B de", "inv-b", new JsonArray(o1))),
                [a] = new JsonArray(Option("o9", "v9", "O9 de")),
            }, null, null),
            "a path through the moved item" => (new JsonObject
            {
                [a] = new JsonArray(), [b] = new JsonArray(o1), [b + "[k:o1].options"] = new JsonArray(),
            }, null, null),
            "an unset list" => (new JsonObject { [b] = new JsonArray(o1) }, null, new JsonArray(a)),
            "set and insert" => (new JsonObject { [a] = new JsonArray() }, new JsonArray(Insert(b, o1)), null),
            "remove and set" => (new JsonObject { [b] = new JsonArray(o1) }, new JsonArray(Remove(a, "o1")), null),
            _ => (new JsonObject(), new JsonArray(Remove(a, "o1"), Insert(b, o1)), null),
        };
        set["title"] = "Formular";
        var body = new JsonObject { ["locale"] = "de", ["set"] = set, ["ops"] = ops, ["unset"] = unset };
        body[inChangeset ? "changeset" : "target"] = inChangeset ? changeset : "shared";

        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        var written = (await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(NestedSignature(dry["entry"]!), NestedSignature(written["entry"]!));
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal($"[a:A {locale}:inv-a]{addedToA}choice(c1:cv1:C1 {locale})[b:B {locale}:inv-b]opt(o1:v1:O1 {locale}<o1x:v1x:O1x {locale}>)",
                NestedSignature(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.EndsWith("opt(o1:v1:O1 de<o1x:v1x:>)", NestedSignature(written["entry"]!), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("options")]
    [InlineData("choices")]
    public async Task A_nested_list_unset_in_a_language_that_starts_fresh_stays_and_is_removed_after_that(string list)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        JsonObject Body() => new()
        {
            ["locale"] = "de", ["target"] = "shared", ["set"] = new JsonObject { ["title"] = "Formular" }, ["unset"] = new JsonArray($"inputs[k:a].{list}"),
        };
        (await host.Authoring.PatchJson($"entries/{id}", Body())).Expect(HttpStatusCode.OK);
        Assert.Equal(NestedInitialEn, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal(NestedInitialNb, NestedSignature(await EntryAsync(host, id, "nb")));
        Assert.Equal("[a::inv-a]opt(o1:v1:<o1x:v1x:>)choice(c1:cv1:)[b::inv-b]", NestedSignature(await EntryAsync(host, id, "de")));

        // The language has its variant now, but no draft change of a list: a text in it makes the list the writer's.
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].label"] = "A de" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{id}", Body())).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(ItemFields(await EntryAsync(host, id, locale), "a")[list]!.AsArray());
        }
    }

    [Theory]
    [InlineData("inputs[k:a].fixedOptions", "[a:A en:inv-a]opt(o1:v1:O1 en)fixedOption(f2:w2:F2)")]
    [InlineData("inputs[k:a].fixedOptions[k:f1]", "[a:A en:inv-a]opt(o1:v1:O1 en)fixedOption(f1:w1:changed)")]
    [InlineData("inputs[k:a].options and fixedOptions", "[a:A en:inv-a]fixedOption(o1:v1:O1 de)")]
    public async Task An_invariant_list_in_an_item_given_by_its_path_follows_a_language_that_starts_fresh(string way, string expected)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var fixedOptions = new JsonArray(Option("f1", "w1", "F1", options: new JsonArray(Option("f1x", "w1x", "F1x"))));
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", new JsonArray(Option("o1", "v1", "O1 en")), fixedOptions: fixedOptions));
        var set = new JsonObject { ["title"] = "Formular" };
        if (way.EndsWith("[k:f1]", StringComparison.Ordinal))
        {
            set[way] = BareOption("f1", "w1", "changed");
        }
        else if (way.EndsWith(" and fixedOptions", StringComparison.Ordinal))
        {
            (set["inputs[k:a].options"], set["inputs[k:a].fixedOptions"]) = (new JsonArray(), new JsonArray(Option("o1", "v1", "O1 de")));
        }
        else
        {
            set[way] = new JsonArray(Option("f2", "w2", "F2"));
        }
        (await PatchAsync(host, id, "de", set)).Expect(HttpStatusCode.OK);
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(expected, NestedSignature(en));
        Assert.Empty(ItemFields(en, "a")["fixedOptions"]![0]!["fields"]!["options"]!.AsArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adding_a_language_with_a_nested_list_path_keeps_unseen_items(bool fromEnglish)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var added = (await AddLocaleAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs[k:a].options"] = new JsonArray(Option("o9", "v9", "O9 de")),
        }, fromEnglish ? "en" : null)).Expect(HttpStatusCode.Created).Json;
        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal(NestedWithO9En, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal(NestedWithO9Nb, NestedSignature(await EntryAsync(host, id, "nb")));
        Assert.Equal(fromEnglish
            ? "[a:A en:inv-a]opt(o1:v1:O1 en<o1x:v1x:O1x en>)opt(o9:v9:O9 de)choice(c1:cv1:C1 en)[b:B en:inv-b]"
            : "[a::inv-a]opt(o1:v1:<o1x:v1x:>)opt(o9:v9:O9 de)choice(c1:cv1:)[b::inv-b]",
            NestedSignature(await EntryAsync(host, id, "de")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_step_with_a_nested_path_in_a_language_without_a_variant_keeps_unseen_items(bool wholeItem)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["changeset"] = new JsonObject { ["title"] = "German nested plan" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["set"] = id,
                ["locale"] = "de",
                ["fields"] = new JsonObject
                {
                    ["title"] = "Formular",
                    [wholeItem ? "inputs[k:a]" : "inputs[k:a].options"] = wholeItem
                        ? new JsonObject
                        {
                            ["key"] = "a", ["type"] = "formInput",
                            ["fields"] = new JsonObject { ["label"] = "A de", ["name"] = "inv-a" },
                        }
                        : new JsonArray(Option("o9", "v9", "O9 de")),
                },
            }),
        };
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }))
            .Expect(HttpStatusCode.OK).Json;
        var changeset = (string)applied["changeset"]!;
        Assert.Equal(wholeItem ? NestedInitialEn : NestedWithO9En, NestedSignature(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(wholeItem ? NestedInitialNb : NestedWithO9Nb, NestedSignature(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(wholeItem
            ? "[a:A de:inv-a]opt(o1:v1:<o1x:v1x:>)choice(c1:cv1:)[b::inv-b]"
            : "[a::inv-a]opt(o1:v1:<o1x:v1x:>)opt(o9:v9:O9 de)choice(c1:cv1:)[b::inv-b]",
            NestedSignature(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal("A en", (string?)ItemFields(await EntryAsync(host, id, "en"), "a")["label"]);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("addLocale")]
    [InlineData("addLocaleFrom")]
    public async Task A_first_list_sent_without_keys_takes_the_keys_it_starts_with_and_adds_no_item(string how)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithNestedItemsAsync(host);
        var before = NestedSignature(await EntryAsync(host, id, "en"));
        var a = Input("a", "A de", "inv-a",
            options: KeylessOptions(new JsonArray(Option("o1", "v1", "O1 de", options: new JsonArray(Option("o1x", "v1x", "O1x de"))))),
            choices: KeylessOptions(new JsonArray(Choice("c1", "cv1", "C1 de"))));
        var b = Input("b", "B de", "inv-b");
        a.Remove("key");
        b.Remove("key");
        var fields = FieldsJson("Formular", a, b);
        var written = (how == "update"
            ? await PatchAsync(host, id, "de", fields)
            : await AddLocaleAsync(host, id, "de", fields, how == "addLocale" ? null : "en")).Expect(how == "update" ? HttpStatusCode.OK : HttpStatusCode.Created).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Equal(before, NestedSignature(await EntryAsync(host, id, "en")));
        Assert.Equal(before.Replace(" en", " de", StringComparison.Ordinal), NestedSignature(await EntryAsync(host, id, "de")));
    }

    [Fact]
    public async Task A_carry_into_a_published_languages_shared_draft_keeps_the_conflict_markers_of_its_other_fields()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        await PublishAsync(host, id);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular", Input("a", "A de", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "German without items");
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Changeset" }, changeset, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Shared" })).Expect(HttpStatusCode.OK);

        // The publish changes the title under the shared draft, and en's removal of a is carried into that draft.
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("de") }))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
    }

    [Fact]
    public async Task A_language_published_with_only_new_texts_has_no_draft_after_another_languages_items_change()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a"), Input("b", "B nb", "inv-b")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        // nb goes live without b by itself, so en still has b live and only a draft without it.
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) })).Expect(HttpStatusCode.OK);
        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") });
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs"] = new JsonArray(Input("a", "A nb 2", "inv-a")) })).Expect(HttpStatusCode.OK);

        await PublishAsync(host, id);
        Assert.Empty((await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Equal("A nb 2", (string?)ItemFields(await EntryAsync(host, id, "nb"), "a")["label"]);
    }

    [Fact]
    public async Task A_list_based_on_a_read_from_before_a_language_started_again_conflicts()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await WithGermanStartingAgainAsync(host);
        var revision = (long)(await EntryAsync(host, id, "de"))["sys"]!["revision"]!;
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Formular" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "de", ["target"] = "shared", ["baseRevision"] = revision, ["set"] = new JsonObject { ["inputs"] = new JsonArray() },
        })).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
    }

    [Fact]
    public async Task Rule_9_discarding_one_language_in_a_changeset_keeps_the_items_and_discarding_all_discards_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Discard");

        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb draft", ["inputs[k:b].label"] = "B nb draft" }, changeset))
            .Expect(HttpStatusCode.OK);

        var discarded = (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)discarded["parts"]![0]!["locale"]);
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
        Assert.Equal("A en", (string?)ItemFields(en, "a")["label"]);
        Assert.Equal("B en", (string?)ItemFields(en, "b")["label"]);

        // Discarding all parts in the changeset discards both languages' drafts.
        (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.DoesNotContain((await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray(),
            d => (string?)d!["changeset"]?["id"] == changeset);
    }

    private static JsonObject FieldsOf(JsonObject item) => item["fields"]!.AsObject();

    [Fact]
    public async Task Rule_11_extracting_and_inlining_a_component_of_a_matched_list_keeps_each_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);

        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        Assert.Equal("inputs[k:a].shared", (string?)extracted["path"]);
        Assert.Equal("nb", (string?)Assert.Single(extracted["entry"]!["otherLocales"]!.AsArray())!["locale"]);
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb") })
        {
            var sharedItem = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal(sharedId, (string?)sharedItem["sys"]!["ref"]);
            var component = await EntryAsync(host, sharedId, locale);
            Assert.Equal(headline, (string?)component["fields"]!["headline"]);
        }

        await PublishAsync(host, sharedId);
        var inlined = (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(sharedId, (string?)inlined["component"]!);
        Assert.Equal("inputs[k:a].shared", (string?)inlined["path"]);
        Assert.Equal("nb", (string?)Assert.Single(inlined["entry"]!["otherLocales"]!.AsArray())!["locale"]);
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb") })
        {
            var embedded = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(embedded["sys"]?["ref"]);
            Assert.Equal(headline, (string?)embedded["fields"]!["headline"]);
        }
        // The shared entry stays.
        Assert.Equal("Hero nb", (string?)(await EntryAsync(host, sharedId, "nb"))["fields"]!["headline"]);
    }

    [Fact]
    public async Task Extracting_a_component_again_in_a_changeset_keeps_a_language_taken_out_of_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        await PublishAsync(host, sharedId);
        await PublishAsync(host, id);

        var changeset = await CreateChangesetAsync(host, "Inline then extract again");
        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = "en", ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            var embedded = Item(await EntryAsync(host, id, locale, changeset), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(embedded["sys"]?["ref"]);
            Assert.Equal("Hero " + locale, (string?)embedded["fields"]!["headline"]);
        }
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("nb") }))
            .Expect(HttpStatusCode.OK);

        var again = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        var newSharedId = (string)again["component"]!;
        Assert.NotEqual(sharedId, newSharedId);
        Assert.Equal("Hero en", (string?)(await EntryAsync(host, newSharedId, "en", changeset))["fields"]!["headline"]);
        Assert.Equal("Hero nb", (string?)(await EntryAsync(host, newSharedId, "nb", changeset))["fields"]!["headline"]);
    }

    [Fact]
    public async Task Extracting_a_component_again_gives_a_language_that_read_another_ones_text_no_variant()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", null))), "en")).Expect(HttpStatusCode.Created);
        var sharedId = (string)(await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json["component"]!;
        await PublishAsync(host, sharedId, new JsonObject { ["locales"] = new JsonArray("en") });
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Inline then extract again");
        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        var again = (string)(await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json["component"]!;
        // The English text isn't stored as a Norwegian one.
        Assert.Null((string?)(await EntryAsync(host, again, "nb", changeset))["fields"]!["headline"]);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var shown = Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["shared"]!;
        Assert.Equal(again, (string?)shown["sys"]!["ref"]);
        Assert.Equal("en", (string?)shown["sys"]!["locale"]);
        Assert.Equal("Hero en", (string?)shown["fields"]!["headline"]);
    }

    [Fact]
    public async Task Rule_11_extract_and_inline_in_a_changeset_fork_published_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Shared hero");

        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        Assert.Equal("nb", (string?)Assert.Single(extracted["entry"]!["otherLocales"]!.AsArray())!["locale"]);
        foreach (var locale in new[] { "en", "nb" })
        {
            var item = Item(await EntryAsync(host, id, locale, changeset), "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal(sharedId, (string?)item["sys"]!["ref"]);
            // The shared drafts still hold the embedded components.
            var shared = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(shared["sys"]?["ref"]);
            Assert.NotNull(shared["fields"]);
        }
        Assert.Equal("Hero nb", (string?)(await EntryAsync(host, sharedId, "nb", changeset))["fields"]!["headline"]);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var inlineChangeset = await CreateChangesetAsync(host, "Inline shared hero");
        var inlined = (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = inlineChangeset,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(sharedId, (string?)inlined["component"]!);
        Assert.Equal("nb", (string?)Assert.Single(inlined["entry"]!["otherLocales"]!.AsArray())!["locale"]);
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb") })
        {
            var embedded = Item(await EntryAsync(host, id, locale, inlineChangeset), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(embedded["sys"]?["ref"]);
            Assert.Equal(headline, (string?)embedded["fields"]!["headline"]);
        }
    }

    [Fact]
    public async Task Inlining_leaves_out_a_published_language_that_is_already_embedded()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.OK).Json;
        await PublishAsync(host, (string)extracted["component"]!);
        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") });
        // Inline and publish nb alone, so nb is published embedded while en keeps the shared reference.
        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared",
        })).Expect(HttpStatusCode.OK);
        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") });
        var changeset = await CreateChangesetAsync(host, "Inline en only");

        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);

        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("Hero nb", (string?)Item(nb, "a")["fields"]!["shared"]!["fields"]!["headline"]);
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts, d => (string?)d!["changeset"]?["id"] == changeset && (string?)d["locale"] == "nb");
    }

    [Fact]
    public async Task Inlining_in_a_changeset_does_not_bring_a_live_embedded_language_from_the_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb")))))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") });
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared",
        })).Expect(HttpStatusCode.OK).Json;
        await PublishAsync(host, (string)extracted["component"]!);
        var changeset = await CreateChangesetAsync(host, "Inline nb only");

        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en", changeset);
        var component = Item(en, "a")["fields"]!["shared"]!.AsObject();
        Assert.Null(component["sys"]?["ref"]);
        Assert.Equal("Hero en", (string?)component["fields"]!["headline"]);
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts, d => (string?)d!["changeset"]?["id"] == changeset && (string?)d["locale"] == "en");
    }

    private static async Task<string> FormWithEmbeddedHeroBothPublishedAsync(AroniaTestHost host)
    {
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        return id;
    }

    private static async Task<string> FormWithSharedHeroBothPublishedAsync(AroniaTestHost host)
    {
        var id = await FormWithEmbeddedHeroBothPublishedAsync(host);
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        await PublishAsync(host, sharedId);
        await PublishAsync(host, id);
        return id;
    }

    [Fact]
    public async Task Unpublishing_a_language_keeps_it_unpublished_after_inline_in_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithSharedHeroBothPublishedAsync(host);
        var changeset = await CreateChangesetAsync(host, "Inline reaches en");
        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        Assert.Null(Item(await EntryAsync(host, id, "en", changeset), "a")["fields"]!["shared"]!["sys"]?["ref"]);

        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("en"),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("unpublished", (string?)(await EntryAsync(host, id, "en"))["sys"]!["status"]);
    }

    [Fact]
    public async Task Unpublishing_a_language_keeps_it_unpublished_after_extract_in_a_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithEmbeddedHeroBothPublishedAsync(host);
        var changeset = await CreateChangesetAsync(host, "Extract reaches en");
        (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        Assert.NotNull(Item(await EntryAsync(host, id, "en", changeset), "a")["fields"]!["shared"]!["sys"]?["ref"]);

        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("en"),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("unpublished", (string?)(await EntryAsync(host, id, "en"))["sys"]!["status"]);
    }

    [Fact]
    public async Task Extracting_in_a_changeset_ignores_another_changesets_unpublish()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithEmbeddedHeroBothPublishedAsync(host);
        var other = await CreateChangesetAsync(host, "Unpublish nb elsewhere");
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["changeset"] = other, ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Extract in B");

        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(sharedId, (string?)Item(entry, "a")["fields"]!["shared"]!["sys"]?["ref"]);
        }
    }

    [Fact]
    public async Task Extracting_in_a_changeset_reconciles_a_language_that_enters_from_its_published_version()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Extract after adding an item");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("nb") }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            var component = Item(entry, "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal(sharedId, (string?)component["sys"]!["ref"]);
        }
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
    }

    [Fact]
    public async Task Inlining_in_a_changeset_reconciles_a_language_that_enters_from_its_published_version()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        await PublishAsync(host, (string)extracted["component"]!);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Inline after adding an item");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("nb") }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            var component = Item(entry, "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(component["sys"]?["ref"]);
            Assert.Equal("Hero " + locale, (string?)component["fields"]!["headline"]);
        }
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        Assert.Null((string?)ItemFields(nb, "b")["label"]);
    }

    [Fact]
    public async Task Rule_11_extracting_refuses_when_a_shared_types_invariant_fields_differ_between_languages()
    {
        await using var host = await Hosts.StartAsync();
        var enHero = Hero("s1", "Hero en", "https://example.com/en");
        var nbHero = Hero("s1", "Hero nb", "https://example.com/nb");
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: enHero));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: nbHero)), "en"))
            .Expect(HttpStatusCode.Created);

        foreach (var dry in new[] { true, false })
        {
            var url = $"entries/{id}/components/s1/extract" + (dry ? "?dryRun=true" : "");
            var refused = (await host.Authoring.PostJson(url, new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
                .Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
            Assert.Contains("callToAction", (string?)refused["detail"]);
            Assert.Contains("localized", (string?)refused["hint"]);
        }
        // Nothing was extracted: both languages still hold the embedded component.
        foreach (var locale in new[] { "en", "nb" })
        {
            var shared = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(shared["sys"]?["ref"]);
            Assert.NotNull(shared["fields"]);
        }
    }

    [Fact]
    public async Task Rule_11_extracting_and_inlining_in_three_languages_keeps_each_languages_texts()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", FieldsJson("Formular", Input("a", "A de", "inv-a", shared: Hero("s1", "Hero de"))))).Expect(HttpStatusCode.Created);

        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        Assert.Equal(["de", "nb"], extracted["entry"]!["otherLocales"]!.AsArray().Select(o => (string)o!["locale"]!));
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb"), ("de", "Hero de") })
        {
            Assert.Equal(headline, (string?)(await EntryAsync(host, sharedId, locale))["fields"]!["headline"]);
            var item = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal(sharedId, (string?)item["sys"]!["ref"]);
        }
        await PublishAsync(host, sharedId);
        var inlined = (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["de", "nb"], inlined["entry"]!["otherLocales"]!.AsArray().Select(o => (string)o!["locale"]!));
        foreach (var (locale, headline) in new[] { ("en", "Hero en"), ("nb", "Hero nb"), ("de", "Hero de") })
        {
            var embedded = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Null(embedded["sys"]?["ref"]);
            Assert.Equal(headline, (string?)embedded["fields"]!["headline"]);
        }
    }

    [Fact]
    public async Task A_nested_list_sent_twice_without_keys_in_one_patch_keeps_its_stored_keys()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a",
            new JsonArray(Option("o1", "v1", "Opt 1 en"), Option("o2", "v2", "Opt 2 en"))));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a",
            new JsonArray(Option("o1", "v1", "Opt 1 nb"), Option("o2", "v2", "Opt 2 nb")))), "en")).Expect(HttpStatusCode.Created);

        var en = await EntryAsync(host, id, "en");
        // The outer list has its item's key but its nested options list is sent without keys; the same nested list is
        // also set by its path, without keys, in the same patch.
        var outer = (JsonArray)Inputs(en).DeepClone();
        var item = outer.OfType<JsonObject>().Single(i => (string?)i["key"] == "a");
        item["fields"]!["options"] = KeylessOptions(item["fields"]!["options"]!.AsArray());
        var inner = KeylessOptions(ItemFields(en, "a")["options"]!.AsArray());
        var body = new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = outer, ["inputs[k:a].options"] = inner },
        };
        var written = (await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
        var warnings = written["warnings"]!.AsArray();
        Assert.Contains(warnings, w => (string?)w!["code"] == "matchedListKeys" &&
            ((string?)w["message"] ?? "").Contains("took the stored keys by position and type", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => (string?)w!["code"] == "matchedListKeys" &&
            ((string?)w["message"] ?? "").Contains("goes away", StringComparison.Ordinal));
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["o1", "o2"], OptionKeys(entry, "a"));
            Assert.Equal(locale == "en" ? "Opt 1 en" : "Opt 1 nb", (string?)OptionAt(entry, "a", "o1")["fields"]!["text"]);
            Assert.Equal(locale == "en" ? "Opt 2 en" : "Opt 2 nb", (string?)OptionAt(entry, "a", "o2")["fields"]!["text"]);
        }
    }

    [Fact]
    public async Task A_moved_items_nested_list_set_by_a_path_at_its_new_place_keeps_its_stored_keys()
    {
        await using var host = await Hosts.StartAsync();
        var p = Option("p", "vp", "P en");
        p["fields"]!["options"] = new JsonArray(Option("c", "vc", "Child en"));
        var id = await CreateAsync(host, "en",
            Input("a", "A en", "inv-a", new JsonArray((JsonObject)p.DeepClone())),
            Input("b", "B en", "inv-b"));
        var pNb = Option("p", "vp", "P nb");
        pNb["fields"]!["options"] = new JsonArray(Option("c", "vc", "Child nb"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema",
            Input("a", "A nb", "inv-a", new JsonArray((JsonObject)pNb.DeepClone())),
            Input("b", "B nb", "inv-b")), "en")).Expect(HttpStatusCode.Created);

        var en = await EntryAsync(host, id, "en");
        var inputs = (JsonArray)Inputs(en).DeepClone();
        var a = inputs.OfType<JsonObject>().Single(i => (string?)i["key"] == "a");
        var b = inputs.OfType<JsonObject>().Single(i => (string?)i["key"] == "b");
        var moved = a["fields"]!["options"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["key"] == "p");
        a["fields"]!["options"] = new JsonArray();
        b["fields"]!["options"] = new JsonArray(moved.DeepClone());
        var childList = KeylessOptions(moved["fields"]!["options"]!.AsArray());
        var body = new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["inputs"] = inputs,
                ["inputs[k:b].options[k:p].options"] = childList,
            },
        };
        var written = (await host.Authoring.PatchJson($"entries/{id}", body)).Expect(HttpStatusCode.OK).Json;
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale);
            var options = ItemFields(entry, "b")["options"]!.AsArray();
            var movedP = options.OfType<JsonObject>().Single(o => (string?)o["key"] == "p");
            var children = movedP["fields"]!["options"]!.AsArray();
            Assert.Equal(["c"], children.Select(c => (string?)c!["key"]));
            Assert.Equal(locale == "en" ? "Child en" : "Child nb", (string?)children[0]!["fields"]!["text"]);
        }
    }
    [Fact]
    public async Task A_replaced_shared_reference_in_another_language_is_checkpointed_warned_and_restored()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;

        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var nb = await EntryAsync(host, id, "nb");
        var embedded = Item(nb, "a")["fields"]!["shared"]!.AsObject();
        Assert.Null(embedded["sys"]?["ref"]);
        Assert.Null(embedded["fields"]!["headline"]);
        // The language whose shared reference was replaced has a checkpoint of its draft, holding the reference.
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var checkpoint = Assert.Single(checkpoints, v => (string?)v!["reason"] == "autosave")!;
        Assert.Contains(restored["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" &&
            ((string?)w!["message"] ?? "").Contains("'nb'", StringComparison.Ordinal) &&
            ((string?)w!["message"] ?? "").Contains("inputs", StringComparison.Ordinal) &&
            ((string?)w!["message"] ?? "").Contains("checkpoint", StringComparison.OrdinalIgnoreCase));
        var saved = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}")).Expect(HttpStatusCode.OK).Json;
        var savedShared = saved["fields"]!["inputs"]![0]!["fields"]!["shared"]!;
        Assert.Equal(sharedId, (string?)(savedShared["sys"]?["ref"] ?? savedShared["ref"]));

        // Restoring the checkpoint brings the shared reference back.
        (await host.Authoring.PostJson($"entries/{id}/versions/{checkpoint["id"]}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var back = Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["shared"]!.AsObject();
        Assert.Equal(sharedId, (string?)(back["sys"]?["ref"] ?? back["ref"]));
    }

    [Fact]
    public async Task Resolving_a_conflict_that_replaces_a_shared_reference_checkpoints_and_warns_the_other_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var extracted = (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        var changeset = await CreateChangesetAsync(host, "Published label");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en changeset" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains((await EntryAsync(host, id, "en"))["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        var resolved = (await host.Authoring.PostJson($"entries/{id}/conflicts", new JsonObject
        {
            ["locale"] = "en",
            ["resolutions"] = new JsonArray(new JsonObject
            {
                ["field"] = "inputs",
                ["take"] = "value",
                ["value"] = new JsonArray(Input("a", "A en resolved", "inv-a", shared: Hero("s1", "Hero en resolved"))),
            }),
        })).Expect(HttpStatusCode.OK).Json;
        var nb = Item(await EntryAsync(host, id, "nb"), "a")["fields"]!["shared"]!.AsObject();
        Assert.Null(nb["sys"]?["ref"]);
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var checkpoint = Assert.Single(checkpoints, v => (string?)v!["reason"] == "autosave")!;
        Assert.Contains(resolved["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        var saved = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}")).Expect(HttpStatusCode.OK).Json;
        var savedShared = saved["fields"]!["inputs"]![0]!["fields"]!["shared"]!;
        Assert.Equal(sharedId, (string?)(savedShared["sys"]?["ref"] ?? savedShared["ref"]));
    }

    [Fact]
    public async Task Removing_a_whole_item_that_holds_a_shared_reference_writes_no_checkpoint()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", null, "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", null, "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        async Task<int> CheckpointsAsync(string locale) =>
            (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count;
        var enBefore = await CheckpointsAsync("en");
        var nbBefore = await CheckpointsAsync("nb");

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        Assert.Empty(Inputs(await EntryAsync(host, id, "en")));
        Assert.Empty(Inputs(await EntryAsync(host, id, "nb")));
        Assert.Equal(enBefore, await CheckpointsAsync("en"));
        Assert.Equal(nbBefore, await CheckpointsAsync("nb"));
    }

    [Fact]
    public async Task Restore_brings_back_an_item_moved_between_nested_matched_lists()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en",
            Input("a", "A en", "inv-a", new JsonArray(Option("o1", "v1", "Opt 1 en"))),
            Input("b", "B en", "inv-b"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema",
            Input("a", "A nb", "inv-a", new JsonArray(Option("o1", "v1", "Opt 1 nb"))),
            Input("b", "B nb", "inv-b")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");

        // The draft moves o1 from a's options to b's options in both languages.
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = new JsonArray(),
            ["inputs[k:b].options"] = new JsonArray(Option("o1", "v1", "Opt 1 en moved")),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(["o1"], OptionKeys(await EntryAsync(host, id, "en"), "b"));
        Assert.Equal("Opt 1 nb", (string?)OptionAt(await EntryAsync(host, id, "nb"), "b", "o1")["fields"]!["text"]);

        var restored = (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Contains(restored["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["o1"], OptionKeys(entry, "a"));
            Assert.Empty(OptionKeys(entry, "b"));
        }
        Assert.Equal("Opt 1 en", (string?)OptionAt(await EntryAsync(host, id, "en"), "a", "o1")["fields"]!["text"]);
        Assert.Equal("Opt 1 nb", (string?)OptionAt(await EntryAsync(host, id, "nb"), "a", "o1")["fields"]!["text"]);
    }

    [Fact]
    public async Task Restore_prunes_a_version_item_moved_into_an_item_added_since()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en",
            Input("a", "A en", "inv-a"),
            Input("b", "B en", "inv-b", new JsonArray(Option("o1", "v1", "Opt 1 en"))));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema",
            Input("a", "A nb", "inv-a"),
            Input("b", "B nb", "inv-b", new JsonArray(Option("o1", "v1", "Opt 1 nb")))), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");

        // The draft adds c and moves o1 from b's options into c's options.
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:b].options"] = new JsonArray(),
        }, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en", "inv-c", new JsonArray(Option("o1", "v1", "Opt 1 en moved"))) })))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(["o1"], OptionKeys(await EntryAsync(host, id, "en"), "c"));
        Assert.Equal("Opt 1 nb", (string?)OptionAt(await EntryAsync(host, id, "nb"), "c", "o1")["fields"]!["text"]);

        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "b", "c"], Keys(entry));
            Assert.Equal(["o1"], OptionKeys(entry, "b"));
            Assert.Empty(OptionKeys(entry, "c"));
        }
        Assert.Equal("Opt 1 en", (string?)OptionAt(await EntryAsync(host, id, "en"), "b", "o1")["fields"]!["text"]);
        Assert.Equal("Opt 1 nb", (string?)OptionAt(await EntryAsync(host, id, "nb"), "b", "o1")["fields"]!["text"]);
    }

    [Fact]
    public async Task Discarding_one_language_that_removes_its_draft_emits_draftSaved_with_the_revision()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en draft" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb draft" })).Expect(HttpStatusCode.OK);
        var discarded = (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["target"] = "shared", ["locale"] = "nb" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)discarded["parts"]![0]!["locale"]);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("A nb", (string?)ItemFields(nb, "a")["label"]);
        var revision = (long)nb["sys"]!["revision"]!;
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND payload ->> 'locale' = 'nb' AND CAST(payload ->> 'revision' AS BIGINT) = $2",
            Guid.Parse(id), revision));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftDiscarded' AND payload ->> 'locale' = 'nb'",
            Guid.Parse(id)));
    }

    [Fact]
    public async Task A_changeset_carry_or_writer_write_checkpoints_only_a_part_that_had_a_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Carry");
        async Task<JsonArray> CheckpointsAsync(string locale) =>
            (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint&changeset={changeset}"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

        // A dry run and a real write fork both en and nb from their published versions; neither has a draft to checkpoint.
        var body = new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }),
        };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(dry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        Assert.Empty(await CheckpointsAsync("en"));
        Assert.Empty(await CheckpointsAsync("nb"));
        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        Assert.Empty(Inputs(await EntryAsync(host, id, "en", changeset)));
        Assert.Empty(Inputs(await EntryAsync(host, id, "nb", changeset)));
        Assert.Empty(await CheckpointsAsync("en"));
        Assert.Empty(await CheckpointsAsync("nb"));

        // A writer part that already has a changeset draft still keeps its texts in a checkpoint when they are removed.
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        var enCheckpoints = await CheckpointsAsync("en");
        var enCheckpoint = Assert.Single(enCheckpoints, v => (string?)v!["reason"] == "autosave")!;
        var enSaved = (await host.Authoring.GetJson($"entries/{id}/versions/{enCheckpoint["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("B en", (string?)FieldsOf(Item(enSaved, "b"))["label"]);
        Assert.Empty(await CheckpointsAsync("nb"));
    }

    [Fact]
    public async Task A_carry_into_a_changeset_keeps_the_other_languages_end_time()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Carry with an end time");
        var until = host.Clock.GetUtcNow().AddHours(2).ToString("O");
        (await host.Authoring.PostJson($"entries/{id}/publish-until", new JsonObject
        {
            ["publishUntil"] = until, ["locales"] = new JsonArray("nb"), ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);

        // Editing en in the changeset carries the new item to nb, which the changeset forks; its end time stays.
        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal(DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)nb["sys"]!["publishUntil"]!);
        Assert.True((bool?)nb["sys"]!["publishUntilChanged"]);
        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        var part = diff["entries"]!.AsArray().Single()!["publishUntil"]!["parts"]!.AsArray().Single()!;
        Assert.Equal(DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)part["after"]!);

        // The end time still applies after nb is translated and when the changeset publishes.
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "B nb" }, changeset)).Expect(HttpStatusCode.OK);
        var translated = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)translated["sys"]!["publishUntil"]!);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var published = await EntryAsync(host, id, "nb");
        Assert.Equal(DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)published["sys"]!["publishUntil"]!);
        Assert.Equal(["a", "b"], Keys(published));
    }

    [Fact]
    public async Task Restore_brings_back_a_single_component_key_that_moved_to_another_item()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", extra: Extra("x1", "Extra en", "code")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema",
            Input("a", "A nb", "inv-a", extra: Extra("x1", "Extra nb", "code"))), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        foreach (var locale in new[] { "en", "nb" })
        {
            (await PatchAsync(host, id, locale, new JsonObject
            {
                ["inputs"] = new JsonArray(
                    Input("a", "A " + locale, "inv-a"),
                    Input("c", "C " + locale, "inv-c", extra: Extra("x1", "Moved " + locale, "code"))),
            })).Expect(HttpStatusCode.OK);
        }

        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("x1", (string?)ItemFields(en, "a")["extra"]!["key"]);
        Assert.Equal("Extra en", (string?)ItemFields(en, "a")["extra"]!["fields"]!["note"]);
        Assert.Null(ItemFields(en, "c")["extra"]);
        Assert.Equal("x1", (string?)ItemFields(nb, "a")["extra"]!["key"]);
        Assert.Equal("Moved nb", (string?)ItemFields(nb, "a")["extra"]!["fields"]!["note"]);
        Assert.Null(ItemFields(nb, "c")["extra"]);
    }

    [Fact]
    public async Task Extract_and_inline_in_a_changeset_fork_a_language_that_is_only_in_the_shared_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var extractId = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        await PublishAsync(host, extractId);
        (await AddLocaleAsync(host, extractId, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb")))))
            .Expect(HttpStatusCode.Created);
        var extractChangeset = await CreateChangesetAsync(host, "Extract nb");
        var extracted = (await host.Authoring.PostJson($"entries/{extractId}/components/s1/extract", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = extractChangeset,
        })).Expect(HttpStatusCode.OK).Json;
        var sharedId = (string)extracted["component"]!;
        Assert.Equal("Hero nb", (string?)(await EntryAsync(host, sharedId, "nb", extractChangeset))["fields"]!["headline"]);
        foreach (var locale in new[] { "en", "nb" })
        {
            var item = Item(await EntryAsync(host, extractId, locale, extractChangeset), "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal(sharedId, (string?)(item["sys"]?["ref"] ?? item["ref"]));
        }
        // The shared drafts still hold the embedded components.
        Assert.Null(Item(await EntryAsync(host, extractId, "nb"), "a")["fields"]!["shared"]!["sys"]?["ref"]);

        var inlineId = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, inlineId, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb")))))
            .Expect(HttpStatusCode.Created);
        var sharedExtract = (await host.Authoring.PostJson($"entries/{inlineId}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        await PublishAsync(host, (string)sharedExtract["component"]!);
        await PublishAsync(host, inlineId, new JsonObject { ["locales"] = new JsonArray("en") });
        var inlineChangeset = await CreateChangesetAsync(host, "Inline nb");
        var inlined = (await host.Authoring.PostJson($"entries/{inlineId}/components/s1/inline", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = inlineChangeset,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Hero nb", (string?)Item(await EntryAsync(host, inlineId, "nb", inlineChangeset), "a")["fields"]!["shared"]!["fields"]!["headline"]);
        Assert.Null(Item(await EntryAsync(host, inlineId, "nb", inlineChangeset), "a")["fields"]!["shared"]!["sys"]?["ref"]);
        // en was published and still embedded only in the changeset.
        Assert.Equal("Hero en", (string?)Item(await EntryAsync(host, inlineId, "en", inlineChangeset), "a")["fields"]!["shared"]!["fields"]!["headline"]);
        // The shared layer keeps nb's shared reference.
        Assert.NotNull(Item(await EntryAsync(host, inlineId, "nb"), "a")["fields"]!["shared"]!["sys"]?["ref"]);
    }

    [Fact]
    public async Task OtherLocales_changedFields_is_empty_when_a_carry_removes_the_last_difference_from_published()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        var reverted = (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK).Json;
        var other = Assert.Single(reverted["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb")!;
        Assert.Empty(other["changedFields"]!.AsArray());
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts, d => (string?)d!["locale"] == "nb" && (string?)d["changeset"] is null);

        // Extract then inline back to the published embedded value in the shared drafts: the other language's draft is
        // removed too, and its changedFields list is empty.
        var form = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: Hero("s1", "Hero en")));
        (await AddLocaleAsync(host, form, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: Hero("s1", "Hero nb"))), "en"))
            .Expect(HttpStatusCode.Created);
        await PublishAsync(host, form);
        var extracted = (await host.Authoring.PostJson($"entries/{form}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        await PublishAsync(host, (string)extracted["component"]!);
        var inlined = (await host.Authoring.PostJson($"entries/{form}/components/s1/inline", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        var inlinedOther = Assert.Single(inlined["entry"]!["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb")!;
        Assert.Empty(inlinedOther["changedFields"]!.AsArray());
        Assert.Null(Item(await EntryAsync(host, form, "nb"), "a")["fields"]!["shared"]!["sys"]?["ref"]);
    }

    [Fact]
    public async Task TextsLost_warning_names_the_published_version_when_no_checkpoint_is_written()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a")), "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);
        var changeset = await CreateChangesetAsync(host, "Remove published item");
        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK).Json;
        var warnings = written["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "textsLost").ToList();
        Assert.Contains(warnings, w => ((string?)w!["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.All(warnings, w =>
        {
            Assert.Contains("published version", (string?)w!["message"] ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain("checkpoint", (string?)w!["message"] ?? "", StringComparison.OrdinalIgnoreCase);
        });
    }


    [Fact]
    public async Task A_whole_list_and_a_path_inside_it_keep_nested_keys_and_the_other_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Opt 1 en"), Option("o2", "v2", "Opt 2 en"))));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", options: new JsonArray(Option("o1", "v1", "Opt 1 nb"), Option("o2", "v2", "Opt 2 nb")))), "en"))
            .Expect(HttpStatusCode.Created);
        var whole = new JsonArray(Input("a", "A whole", "inv-a", options: KeylessOptions(new JsonArray(Option("o1", "v1", "New en 1"), Option("o2", "v2", "New en 2")))));
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = whole, ["inputs[k:a].label"] = "A path" })).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["o1", "o2"], OptionKeys(en, "a"));
        Assert.Equal(["o1", "o2"], OptionKeys(nb, "a"));
        Assert.Equal("Opt 1 nb", (string?)OptionAt(nb, "a", "o1")["fields"]!["text"]);
        Assert.Equal("Opt 2 nb", (string?)OptionAt(nb, "a", "o2")["fields"]!["text"]);
        Assert.Equal("A path", (string?)ItemFields(en, "a")["label"]);
    }

    [Fact]
    public async Task Discarding_one_language_after_a_move_to_the_matched_list_keeps_the_key_there_with_its_published_text()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en", "inv-a")),
                ["ordinary"] = new JsonArray(Input("x", "X en", "inv-x")),
            },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")),
            ["ordinary"] = new JsonArray(Input("x", "X nb", "inv-x")),
        }, "en")).Expect(HttpStatusCode.Created);
        await PublishAsync(host, id);

        (await PatchAsync(host, id, "nb", new JsonObject { ["ordinary"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["ordinary"] = new JsonArray(),
            ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Input("x", "X en moved", "inv-x")),
        })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["target"] = "shared", ["locale"] = "nb" }))
            .Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Equal("X nb", (string?)ItemFields(nb, "x")["label"]);
        Assert.Empty(nb["fields"]!["ordinary"]!.AsArray());
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:x].label"] = "X nb edited" })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_option_moved_into_the_single_field_of_a_new_option_keeps_the_other_languages_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Opt en"))));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", options: new JsonArray(Option("o1", "v1", "Opt nb")))), "en"))
            .Expect(HttpStatusCode.Created);
        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = new JsonArray(Option("b", "vb", null, child: Option("o1", "v1", "Opt en moved"))),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["b"], OptionKeys(nb, "a"));
        var moved = OptionAt(nb, "a", "b")["fields"]!["child"]!.AsObject();
        Assert.Equal("o1", (string?)moved["key"]);
        Assert.Equal("Opt nb", (string?)moved["fields"]!["text"]);
    }

    [Fact]
    public async Task Restore_gives_c_in_the_single_field_and_d_in_the_list_with_its_added_child()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", options: new JsonArray(
            Option("p", "vp", "P", child: Option("c", "vc", "C"), options: new JsonArray(Option("d", "vd", "D"))))));
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        var moved = Option("d", "vd", "D", options: new JsonArray(Option("m", "vm", "M")));
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = new JsonArray(Option("p", "vp", "P", child: moved)),
        })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var p = OptionAt(await EntryAsync(host, id, "en"), "a", "p");
        Assert.Equal("c", (string?)p["fields"]!["child"]!["key"]);
        var d = Assert.Single(p["fields"]!["options"]!.AsArray())!.AsObject();
        Assert.Equal("d", (string?)d["key"]);
        Assert.Equal("m", (string?)Assert.Single(d["fields"]!["options"]!.AsArray())!["key"]);
    }

    [Fact]
    public async Task Restoring_a_version_that_had_a_key_in_an_ordinary_list_after_it_moved_to_a_matched_one_succeeds()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en", "inv-a")),
                ["ordinary"] = new JsonArray(Input("x", "X en", "inv-x")),
            },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["ordinary"] = new JsonArray(),
            ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Input("x", "X en", "inv-x")),
        })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(["a"], Keys(en));
        Assert.Equal(["x"], en["fields"]!["ordinary"]!.AsArray().Select(i => (string?)i!["key"]));
    }

    [Fact]
    public async Task Restore_keeps_an_added_child_under_c_after_c_moves_between_single_fields()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", options: new JsonArray(
            Option("p1", "v1", "P1", child: Option("c", "vc", "C")),
            Option("p2", "v2", "P2"))));
        await PublishAsync(host, id);
        var version = await LatestPublishedAsync(host, id, "en");
        var cWithChild = Option("c", "vc", "C", child: Option("m", "vm", "M"));
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = new JsonArray(Option("p1", "v1", "P1"), Option("p2", "v2", "P2", child: cWithChild)),
        })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/versions/{version}/restore", new JsonObject { ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var en = await EntryAsync(host, id, "en");
        var p1 = OptionAt(en, "a", "p1");
        var c = p1["fields"]!["child"]!.AsObject();
        Assert.Equal("c", (string?)c["key"]);
        Assert.Equal("m", (string?)c["fields"]!["child"]!["key"]);
        Assert.Null(OptionAt(en, "a", "p2")["fields"]!["child"]);
    }

    [Fact]
    public async Task Inlining_outside_a_matched_list_uses_the_reading_chain_and_the_published_text()
    {
        await using var host = await Hosts.StartAsync();
        var hero = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["headline"] = "Hero published" },
        })).Expect(HttpStatusCode.Created).Json;
        var heroId = (string)hero["entry"]!["id"]!;
        await PublishAsync(host, heroId);
        (await PatchAsync(host, heroId, "en", new JsonObject { ["headline"] = "Hero draft" })).Expect(HttpStatusCode.OK);
        var shared = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = heroId };
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(),
                ["ordinary"] = new JsonArray(Input("a", "A en", "inv-a", shared: (JsonObject)shared.DeepClone())),
            },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(),
            ["ordinary"] = new JsonArray(Input("a", "A nb", "inv-a", shared: (JsonObject)shared.DeepClone())),
        }, "en")).Expect(HttpStatusCode.Created);

        foreach (var locale in new[] { "en", "nb" })
        {
            (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = locale, ["target"] = "shared" }))
                .Expect(HttpStatusCode.OK);
            var form = await EntryAsync(host, id, locale);
            var ordinary = form["fields"]!["ordinary"]!.AsArray().OfType<JsonObject>().Single();
            var inline = ordinary["fields"]!["shared"]!.AsObject();
            Assert.Equal("Hero published", (string?)inline["fields"]!["headline"]);
        }
    }

    [Fact]
    public async Task Inlining_inside_a_matched_list_embeds_each_languages_published_text()
    {
        await using var host = await Hosts.StartAsync();
        var hero = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["headline"] = "Hero published" },
        })).Expect(HttpStatusCode.Created).Json;
        var heroId = (string)hero["entry"]!["id"]!;
        await PublishAsync(host, heroId);
        (await PatchAsync(host, heroId, "en", new JsonObject { ["headline"] = "Hero draft" })).Expect(HttpStatusCode.OK);
        var shared = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = heroId };
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", shared: (JsonObject)shared.DeepClone()));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", shared: (JsonObject)shared.DeepClone())), "en"))
            .Expect(HttpStatusCode.Created);

        (await host.Authoring.PostJson($"entries/{id}/components/s1/inline", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            var embedded = Item(await EntryAsync(host, id, locale), "a")["fields"]!["shared"]!.AsObject();
            Assert.Equal("Hero published", (string?)embedded["fields"]!["headline"]);
        }
    }

    [Fact]
    public async Task An_extra_moved_from_one_item_to_a_new_item_keeps_the_other_languages_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "en", Input("a", "A en", "inv-a", extra: Extra("e1", "Note en", "code")));
        (await AddLocaleAsync(host, id, "nb", FieldsJson("Skjema", Input("a", "A nb", "inv-a", extra: Extra("e1", "Note nb", "code"))), "en"))
            .Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(
                Input("a", "A en", "inv-a"),
                Input("b", "B en", "inv-b", extra: Extra("e1", "Note en", "code"))),
        })).Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Null(ItemFields(nb, "a")["extra"]);
        var moved = ItemFields(nb, "b")["extra"]!.AsObject();
        Assert.Equal("e1", (string?)moved["key"]);
        Assert.Equal("Note nb", (string?)moved["fields"]!["note"]);
    }
}

/// <summary>The test model with de added to the docs site's locales, for three-language tests.</summary>
internal sealed class ThreeLanguageModel : IContentModel
{
    private static readonly AsyncLocal<ContentModel?> Current = new();

    public static ContentModel Model => Current.Value ?? TestModel.TestModel.Model;

    public static void Use()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        ((JsonObject)manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de");
        var types = manifest["types"]!.AsArray().Select(t => t!.DeepClone()).OrderBy(t => (string)t["key"]!, StringComparer.Ordinal).ToArray();
        manifest["types"] = new JsonArray(types);
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        Current.Value = new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
    }

    public static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ThreeLanguageModel>(cms => cms.AddSite<Main>().AddSite<Docs>());

    public static SiteDefinition Site(string id) => ContentSchema.Parse(Model.ManifestJson).FindSite(id)!;

    internal sealed class Main : ISite
    {
        public static SiteDefinition Definition => Site("main");
    }

    internal sealed class Docs : ISite
    {
        public static SiteDefinition Definition => Site("docs");
    }
}
