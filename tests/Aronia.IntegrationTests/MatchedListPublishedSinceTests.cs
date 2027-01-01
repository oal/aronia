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

    private static JsonArray Insert(string key, string label) =>
        new(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input(key, label) });

    private static JsonArray Remove(string key) =>
        new(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key });

    private static async Task<string> ShowAsync(AroniaTestHost host, string entry, string changeset)
    {
        var languages = new List<string>();
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            languages.Add($"{locale}[{string.Join(",", Keys(await EntryAsync(host, entry, locale, changeset)))}]");
        }
        return string.Join(" ", languages);
    }

    /// <summary>
    /// de was never published, and its shared draft was edited before c was published and carried into it. Removing c there
    /// is a removal, also in the languages that the changeset has already.
    /// </summary>
    [Fact]
    public async Task An_item_removed_in_the_shared_drafts_goes_when_a_never_published_language_enters_with_an_older_edit()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].label"] = "Edited" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        var cs = await CreateChangesetAsync(host, "Older shared edit");
        (await AddEntryAsync(host, cs, id, ["en", "nb"], from: "published")).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject(), ops: Remove("c"))).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, cs, id, ["de"])).Expect(HttpStatusCode.OK);
        Assert.Equal("en[a,b] nb[a,b] de[a,b]", await ShowAsync(host, id, cs));
    }

    /// <summary>
    /// Nothing was live when de was edited in the changeset, so its list removed nothing, and a later edit there doesn't
    /// make it a change of what was published since.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_draft_edited_before_anything_was_live_takes_out_nothing(bool again)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        foreach (var l in new[] { "nb", "de" })
        {
            (await AddLocaleAsync(host, id, l, "a", "b")).Expect(HttpStatusCode.Created);
        }
        var cs = await CreateChangesetAsync(host, "Before anything is live");
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].label"] = "Edited" }, cs)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, cs, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        if (again)
        {
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:b].label"] = "Edited again" }, cs)).Expect(HttpStatusCode.OK);
        }
        (await AddEntryAsync(host, cs, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
        Assert.Equal("en[a,b,c] nb[a,b,c]", (await ShowAsync(host, id, cs)).Split(" de")[0]);
    }

    /// <summary>The same when de is published itself after its edit in the changeset.</summary>
    [Fact]
    public async Task A_draft_edited_before_its_language_was_live_takes_out_nothing()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        foreach (var l in new[] { "nb", "de" })
        {
            (await AddLocaleAsync(host, id, l, "a", "b")).Expect(HttpStatusCode.Created);
        }
        var cs = await CreateChangesetAsync(host, "Before de is live");
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].label"] = "Edited" }, cs)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, cs, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        foreach (var l in new[] { "nb", "de" })
        {
            (await PatchAsync(host, id, l, new JsonObject { ["inputs[k:c].label"] = "C " + l })).Expect(HttpStatusCode.OK);
        }
        (await PublishAsync(host, id, "en", "nb", "de")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, cs, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
        Assert.Equal("en[a,b,c] nb[a,b,c]", (await ShowAsync(host, id, cs)).Split(" de")[0]);
    }

    /// <summary>
    /// de is added in the changeset from en's draft there, which is older than c. Its base is the version en's draft was
    /// edited from, not what is live.
    /// </summary>
    [Theory]
    [InlineData("write")]
    [InlineData("addLocale")]
    public async Task A_language_added_from_an_older_draft_takes_out_nothing(string how)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        (await AddLocaleAsync(host, id, "nb", "a", "b")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        var cs = await CreateChangesetAsync(host, "Older en draft");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Edited" }, cs)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "de", ["changeset"] = cs, ["from"] = "en", ["fields"] = new JsonObject { ["title"] = "Formular" } })).Expect(HttpStatusCode.Created);
        if (how == "write")
        {
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].label"] = "A de" }, cs)).Expect(HttpStatusCode.OK);
        }
        Assert.Equal("en[a,b] nb[a,b,c] de[a,b]", await ShowAsync(host, id, cs));
        (await AddEntryAsync(host, cs, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
        Assert.Equal("en[a,b] nb[a,b,c] de[a,b]", await ShowAsync(host, id, cs));
    }

    /// <summary>de is new in the changeset and removes b there. nb, which enters when de is alone, loses b too.</summary>
    [Fact]
    public async Task A_removal_in_a_language_added_in_the_changeset_reaches_a_language_entering_later()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        (await AddLocaleAsync(host, id, "nb", "a", "b")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        var cs = await CreateChangesetAsync(host, "New language");
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "de", ["changeset"] = cs, ["from"] = "en", ["fields"] = new JsonObject { ["title"] = "Formular" } })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "de", new JsonObject(), cs, ops: Remove("b"))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, cs, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, cs, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
        Assert.Equal("en[a] nb[a] de[a]", await ShowAsync(host, id, cs));
    }

    /// <summary>
    /// Issue 1166: de's changeset draft is edited before c is published, in one live language or both, and c gets a text in every
    /// shared draft. changesets.updateScheduled compares de's list with the version it was edited from, so c and its texts stay
    /// in every language, with the draft's edit.
    /// </summary>
    [Theory]
    [InlineData("label", false)]
    [InlineData("insert", false)]
    [InlineData("remove", false)]
    [InlineData("move", false)]
    [InlineData("label", true)]
    [InlineData("insert", true)]
    [InlineData("remove", true)]
    [InlineData("move", true)]
    public async Task UpdateScheduled_keeps_an_item_published_since_a_changeset_draft_was_edited(string action, bool publishAll)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Edited before c was published");
        await ApplyDraftActionAsync(host, id, "de", changeset, action);
        if (action == "insert")
        {
            // A new item needs a label in every language that publishes. Give x in the shared drafts before c is added.
            (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("x", "X en"))).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:x].label"] = "X nb" })).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:x].label"] = "X de" })).Expect(HttpStatusCode.OK);
        }
        (await RemoveEntryAsync(host, changeset, id, "en", "nb")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:c].label"] = "C de" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, publishAll ? ["en", "nb"] : ["en"])).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/schedule",
            new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;

        if (action != "remove")
        {
            Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }
        var expected = ActionKeys(action).Concat(["c"]).ToArray();
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(expected, Keys(entry));
            Assert.Equal("C " + locale, (string?)FieldsOf(InputAt(entry, "c"))["label"]);
        }
    }

    /// <summary>
    /// Issue 1167: nb's changeset draft is discarded after en's older draft (without c) and after c was published in
    /// every language. nb takes en's list and the version that list was edited from, so adding de from published keeps c.
    /// </summary>
    [Theory]
    [InlineData("label", "a,b,c")]
    [InlineData("insert", "a,b,c,x")]
    [InlineData("remove", "a,c")]
    [InlineData("move", "b,a,c")]
    public async Task Discarding_a_changeset_draft_takes_the_base_of_the_list_it_takes(string action, string expected)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Older en draft");
        await ApplyDraftActionAsync(host, id, "en", changeset, "label");

        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:c].label"] = "C de" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb", "de")).Expect(HttpStatusCode.OK);

        await ApplyDraftActionAsync(host, id, "nb", changeset, action);
        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK);

        var keys = expected.Split(',');
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(action == "label" && locale != "de" ? ["a", "b"] : keys, Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>
    /// The source of a discard has its own changeset draft, edited before c was published. What it added, removed or
    /// moved goes with its list, still based on the version it was edited from: c stays, and a real removal goes.
    /// </summary>
    [Theory]
    [InlineData("label", "a,b,c")]
    [InlineData("insert", "a,b,x,c")]
    [InlineData("remove", "a,c")]
    [InlineData("move", "b,a,c")]
    public async Task Discarding_a_changeset_draft_takes_the_source_drafts_change_and_base(string action, string expected)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Source edited before c was published");
        await ApplyDraftActionAsync(host, id, "en", changeset, action);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        await ApplyDraftActionAsync(host, id, "nb", changeset, "label");

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK);

        var keys = expected.Split(',');
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(action == "label" && locale != "de" ? ["a", "b"] : keys, Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>The source language of a discard was never published. Its draft's stored base is still what the list it gives was edited from.</summary>
    [Fact]
    public async Task Discarding_a_changeset_draft_with_a_never_published_source_takes_its_base()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        foreach (var locale in new[] { "nb", "de" })
        {
            (await AddLocaleAsync(host, id, locale, "a", "b")).Expect(HttpStatusCode.Created);
        }
        (await PublishAsync(host, id, "nb", "de")).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Never published source");
        await ApplyDraftActionAsync(host, id, "en", changeset, "label");

        (await PatchAsync(host, id, "nb", new JsonObject(), ops: Insert("c", "C nb"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:c].label"] = "C de" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "nb", "de")).Expect(HttpStatusCode.OK);
        await ApplyDraftActionAsync(host, id, "nb", changeset, "label");

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK);

        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
    }

    /// <summary>c was published in one live language only; the entering language still keeps it after the discard takes an older list.</summary>
    [Fact]
    public async Task Discarding_a_changeset_draft_keeps_an_item_published_in_one_language()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Older en draft");
        await ApplyDraftActionAsync(host, id, "en", changeset, "label");
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: Insert("c", "C nb"))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);
        await ApplyDraftActionAsync(host, id, "nb", changeset, "label");

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>A discard takes the items of a language in the changeset, not of the default language that was taken out of it.</summary>
    [Fact]
    public async Task Discarding_a_changeset_draft_takes_the_items_of_a_language_in_the_changeset()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Without en");
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["en"], from: "shared")).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "nb", "de" })
        {
            Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>
    /// After a discard, nb's list has en's items and nb's own published texts. A text written in nb afterwards is a change of
    /// nb's text, so changesets.updateScheduled keeps it beside a text that only the shared draft changed.
    /// </summary>
    [Fact]
    public async Task UpdateScheduled_keeps_a_text_written_after_a_discard()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Written after a discard");
        await ApplyDraftActionAsync(host, id, "en", changeset, "insert");
        await ApplyDraftActionAsync(host, id, "nb", changeset, "label");
        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Written nb", ["inputs[k:x].label"] = "X nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:x].label"] = "X de" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "Shared nb" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/schedule",
            new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;

        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        Assert.Equal(["a: Written nb", "b: Shared nb", "x: X nb"],
            Inputs(await EntryAsync(host, id, "nb", changeset)).Select(i => $"{i!["key"]}: {i["fields"]!["label"]}"));
    }

    /// <summary>
    /// Every publish is carried into the shared drafts, so a shared list that a discard takes is a change of the language's own
    /// published version. What was added or removed there reaches a language that is in a changeset already.
    /// </summary>
    [Theory]
    [InlineData(false, "a,b,c")]
    [InlineData(true, "a,b")]
    public async Task Discarding_a_shared_draft_keeps_the_languages_own_base(bool remove, string expected)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb", "de"]);
        if (remove)
        {
            (await PatchAsync(host, id, "nb", new JsonObject(), ops: Insert("c", "C nb"))).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:c].label"] = "C de" })).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id, "nb", "de")).Expect(HttpStatusCode.OK);
        }
        var changeset = await CreateChangesetAsync(host, "Has de already");
        await ApplyDraftActionAsync(host, id, "de", changeset, "label");
        if (remove)
        {
            (await PatchAsync(host, id, "nb", new JsonObject(), ops: Remove("c"))).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id, "en")).Expect(HttpStatusCode.OK);
        }
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Discarded nb" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["target"] = "shared", ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(expected.Split(','), Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>
    /// A language added in the changeset from another language's changeset draft takes its list and the version that
    /// list was edited from, so an item published since is not a removal there.
    /// </summary>
    [Fact]
    public async Task A_language_added_from_an_older_changeset_draft_takes_its_base()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a", "b");
        (await AddLocaleAsync(host, id, "nb", "a", "b")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Older nb draft");
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Edited nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Insert("c", "C en"))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en")).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de",
            ["changeset"] = changeset,
            ["from"] = "nb",
            ["fields"] = new JsonObject { ["title"] = "Formular" },
        })).Expect(HttpStatusCode.Created);
        (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);

        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "de", changeset)));
    }

    /// <summary>
    /// Only a matched list has another language's version as its base. A title in conflict has no original value when its
    /// language was never published before, rather than another language's title.
    /// </summary>
    [Fact]
    public async Task A_never_published_languages_title_has_no_base_from_another_language()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a", "b"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Title before de is live");
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Neues Formular" }, changeset)).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "de")).Expect(HttpStatusCode.OK);

        var conflicts = (await EntryAsync(host, id, "de", changeset))["sys"]!["conflicts"]!.AsArray();

        var marker = Assert.Single(conflicts)!;
        Assert.Equal("title", (string?)marker["field"]);
        Assert.Null(marker["base"]);
    }
}
