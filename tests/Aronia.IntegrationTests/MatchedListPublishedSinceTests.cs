using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 1164: a changeset draft is compared with the version its field was edited from, not with what is published
/// now. An item published after the edit isn't an item the draft removed, so it stays in languages that have it,
/// including one that enters the changeset later.
/// </summary>
public sealed class MatchedListPublishedSinceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Input(string key, string? label) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = "inv-" + key,
            ["options"] = new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["fixedOptions"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
        },
    };

    private static JsonObject Fields(string title, params JsonObject[] inputs) =>
        new() { ["title"] = title, ["inputs"] = new JsonArray([.. inputs]) };

    private static async Task<string> CreateAsync(AroniaTestHost host, params string[] keys)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = Fields("Form", [.. keys.Select(k => Input(k, k.ToUpperInvariant() + " en"))]),
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string entry, string locale, params string[] keys)
    {
        var title = locale == "nb" ? "Skjema" : locale == "de" ? "Formular" : "Form";
        return host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = locale,
            ["target"] = "shared",
            ["fields"] = Fields(title, [.. keys.Select(k => Input(k, k.ToUpperInvariant() + " " + locale))]),
        });
    }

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

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry, params string[] locales) =>
        host.Authoring.PostJson($"entries/{entry}/publish", locales.Length == 0
            ? new JsonObject()
            : new JsonObject { ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]) });

    private static Task<Reply> AddEntryAsync(AroniaTestHost host, string changeset, string entry, IReadOnlyList<string> parts,
        string from = "shared") =>
        host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = entry,
            ["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]),
            ["from"] = from,
        });

    private static Task<Reply> RemoveEntryAsync(AroniaTestHost host, string changeset, string entry, params string[] parts) =>
        host.Authoring.PostJson($"changesets/{changeset}/entries/{entry}/remove", parts.Length == 0
            ? new JsonObject()
            : new JsonObject { ["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]) });

    private static JsonArray Inputs(JsonNode entry) => entry["fields"]!["inputs"]!.AsArray();

    private static List<string?> Keys(JsonNode entry) => [.. Inputs(entry).Select(i => (string?)i!["key"])];

    private static JsonObject InputAt(JsonNode entry, string key) =>
        Inputs(entry).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static JsonObject FieldsOf(JsonObject item) => item["fields"]!.AsObject();

    private static async Task<AroniaTestHost> StartThreeLocalesAsync()
    {
        EditedModel.Use(m =>
        {
            var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
            site["urlStrategy"] = "localePrefixExceptDefault";
            site["locales"] = new JsonArray("en", "nb", "de");
            site["defaultLocale"] = "en";
        });
        return await EditedModel.StartAsync();
    }

    private static async Task<string> CreateWithLocalesAsync(AroniaTestHost host, string[] keys, string[] published)
    {
        var id = await CreateAsync(host, keys);
        foreach (var locale in new[] { "nb", "de" })
        {
            (await AddLocaleAsync(host, id, locale, keys)).Expect(HttpStatusCode.Created);
        }
        (await PublishAsync(host, id, published)).Expect(HttpStatusCode.OK);
        return id;
    }

    private static async Task ApplyDraftActionAsync(AroniaTestHost host, string id, string locale, string changeset, string action)
    {
        var reply = action switch
        {
            "label" => await PatchAsync(host, id, locale, new JsonObject { [$"inputs[k:a].label"] = "Changed " + locale }, changeset),
            "insert" => await PatchAsync(host, id, locale, new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X " + locale) })),
            "remove" => await PatchAsync(host, id, locale, new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" })),
            "move" => await PatchAsync(host, id, locale, new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" })),
            _ => throw new InvalidOperationException(action),
        };
        reply.Expect(HttpStatusCode.OK);
    }

    private static string[] ActionKeys(string action) => action switch
    {
        "label" => ["a", "b"],
        "insert" => ["a", "b", "x"],
        "remove" => ["a"],
        "move" => ["b", "a"],
        _ => throw new InvalidOperationException(action),
    };

    /// <summary>
    /// Issue 1164's steps with each draft edit: c is added and published in all three live languages after en's
    /// changeset edit, and de enters from published. de and live nb keep c, and take en's edit.
    /// </summary>
    [Theory]
    [InlineData("label")]
    [InlineData("insert")]
    [InlineData("remove")]
    [InlineData("move")]
    public async Task Entering_from_published_after_a_publish_keeps_the_new_item(string action)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Edited before c was published");
        await ApplyDraftActionAsync(host, id, "en", changeset, action);
        (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "nb", "de" })
        {
            (await PatchAsync(host, id, locale, new JsonObject { ["inputs[k:c].label"] = "C " + locale })).Expect(HttpStatusCode.OK);
        }
        (await PublishAsync(host, id, "en", "nb", "de")).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK).Json;

        if (action != "remove")
        {
            Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }
        var expected = ActionKeys(action).Concat(["c"]).ToArray();
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal("C de", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de", changeset), "c"))["label"]);
        Assert.Equal("C nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "c"))["label"]);
        // en's published version lacks c: its draft gets c only when the entering language's difference carries
        // the published shape, not for a text-only edit.
        Assert.Equal(action == "label" ? ActionKeys(action) : expected, Keys(await EntryAsync(host, id, "en", changeset)));
    }

    /// <summary>
    /// The same when the entering language comes from its shared draft, which has c from the publish's carry. Its
    /// difference includes c, so c reaches the changeset's older en draft too, and every language in the changeset
    /// ends alike.
    /// </summary>
    [Theory]
    [InlineData("label")]
    [InlineData("insert")]
    [InlineData("remove")]
    [InlineData("move")]
    public async Task Entering_from_shared_after_a_publish_keeps_the_new_item_and_brings_it_to_the_changeset(string action)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Edited before c was published");
        await ApplyDraftActionAsync(host, id, "en", changeset, action);
        (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        // de stays unpublished after its publish so its shared draft holds c, and enters from there.
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK).Json;

        if (action != "remove")
        {
            Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }
        var expected = ActionKeys(action).Concat(["c"]).ToArray();
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(expected, Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Null((string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "c"))["label"]);
        Assert.Equal("C nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "c"))["label"]);
    }

    /// <summary>
    /// c is published in one live language only. When that is en, the entering de doesn't have c and gets en's edit
    /// without a phantom removal. When that is de, entering de keeps c, and carrying en's edit into de gives de a
    /// shape difference, so its list (with c) reaches the rest of the changeset.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task An_item_published_in_one_language_is_kept_in_that_language(string published)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Edited before c was published");
        await ApplyDraftActionAsync(host, id, "en", changeset, "insert");
        (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, published, new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C " + published) }))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, published)).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var expected = published == "de" ? new[] { "a", "b", "x", "c" } : new[] { "a", "b", "x" };
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "nb", changeset)));
        if (published == "de")
        {
            Assert.Equal("C de", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de", changeset), "c"))["label"]);
            Assert.Null((string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "c"))["label"]);
        }
    }

    /// <summary>
    /// A changeset draft whose language was never published is kept from taking out an item another language
    /// published since. Its own edit still reaches the languages in the changeset, and its base stays the live list
    /// it started from.
    /// </summary>
    [Theory]
    [InlineData("label")]
    [InlineData("insert")]
    [InlineData("remove")]
    [InlineData("move")]
    public async Task A_never_published_drafts_edit_reaches_the_languages_without_removing_the_new_item(string action)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Never published edited before c");
        await ApplyDraftActionAsync(host, id, "de", changeset, action);
        (await RemoveEntryAsync(host, changeset, id, "en", "nb")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK).Json;

        if (action != "remove")
        {
            Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }
        var expected = ActionKeys(action).Concat(["c"]).ToArray();
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "en", changeset)));
        // A text-only edit gives the entering nb no shape difference, so de keeps the base list it started from.
        // Any other edit makes nb's list (with c) reach de too.
        Assert.Equal(action == "label" ? ActionKeys(action) : expected, Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(action == "label" ? "Changed de" : "A de",
            (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de", changeset), "a"))["label"]);
    }

    /// <summary>
    /// Two items published in two publishes after the draft's edit are both kept, by an entering language from
    /// published and from shared, and by a live language.
    /// </summary>
    [Theory]
    [InlineData("published")]
    [InlineData("shared")]
    public async Task Two_items_published_in_two_publishes_are_both_kept(string from)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Edited before c and d");
        await ApplyDraftActionAsync(host, id, "en", changeset, "insert");
        (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);

        foreach (var key in new[] { "c", "d" })
        {
            (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input(key, key.ToUpperInvariant() + " en") }))).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { [$"inputs[k:{key}].label"] = key.ToUpperInvariant() + " nb" })).Expect(HttpStatusCode.OK);
            if (from == "published")
            {
                (await PatchAsync(host, id, "de", new JsonObject { [$"inputs[k:{key}].label"] = key.ToUpperInvariant() + " de" })).Expect(HttpStatusCode.OK);
            }
            if (from == "published")
            {
                (await PublishAsync(host, id, "en", "nb", "de")).Expect(HttpStatusCode.OK);
            }
            else
            {
                (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
            }
        }

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: from)).Expect(HttpStatusCode.OK).Json;

        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var expected = new[] { "a", "b", "x", "c", "d" };
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(expected, Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>
    /// An item the draft really removed goes from every language in the changeset, while an item published since
    /// stays.
    /// </summary>
    [Fact]
    public async Task An_item_the_draft_removed_still_goes_when_another_was_published_since()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Remove b before c");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "nb", "de" })
        {
            (await PatchAsync(host, id, locale, new JsonObject { ["inputs[k:c].label"] = "C " + locale })).Expect(HttpStatusCode.OK);
        }
        (await PublishAsync(host, id, "en", "nb", "de")).Expect(HttpStatusCode.OK);

        (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK);

        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }
}
