using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 1187: a language's first publish changes the matched list from the empty default, so its new items are
/// carried to the shared drafts of the other languages, also while a changeset is open.
/// </summary>
public sealed class MatchedListFirstPublishTests
{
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

    private static Task<Reply> PatchAsync(AroniaTestHost host, string entry, string locale, JsonObject set,
        string? changeset = null, JsonArray? ops = null)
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
        string from = "shared", bool move = false)
    {
        var body = new JsonObject
        {
            ["entry"] = entry,
            ["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]),
            ["from"] = from,
        };
        if (move)
        {
            body["move"] = true;
        }
        return host.Authoring.PostJson($"changesets/{changeset}/entries", body);
    }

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

    private static JsonArray Op(string op, string path, string? key = null, string? before = null, JsonObject? value = null)
    {
        var item = new JsonObject { ["op"] = op, ["path"] = path };
        if (key is not null)
        {
            item["key"] = key;
        }
        if (before is not null)
        {
            item["before"] = before;
        }
        if (value is not null)
        {
            item["value"] = value;
        }
        return new JsonArray(item);
    }

    [Fact]
    public async Task A_first_publish_carries_its_new_items_to_the_other_languages_shared_drafts()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a");
        (await AddLocaleAsync(host, id, "nb", "a")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", "a")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);

        var changeset = await CreateChangesetAsync(host, "Only de has c in the shared layer");
        // de has a changeset draft already, so moving nb from shared brings en along without moving de's shared draft.
        (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject(), ops: Op("insert", "inputs", value: Input("c", "Gamma")))).Expect(HttpStatusCode.OK);
        // The shared insert already carried c to en and nb. Moving nb from shared brings en along and discards both
        // shared drafts, leaving only de's shared draft with c, so only de's first publish can put it back.
        (await AddEntryAsync(host, changeset, id, ["nb"], move: true)).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "de")));

        (await PublishAsync(host, id, "de")).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "c"], Keys(entry));
            Assert.Equal(locale == "de" ? "A de" : "A " + locale, (string?)FieldsOf(InputAt(entry, "a"))["label"]);
            Assert.Equal(locale == "de" ? "Gamma" : null, (string?)FieldsOf(InputAt(entry, "c"))["label"]);
        }
    }

    /// <summary>
    /// Issue 1187, seed 89cBJE1urMG1: de's shared insert carries c to en and nb, a changeset takes de (from published)
    /// and then nb and en (from shared, with move, discarding their shared drafts), and de's first publish from the
    /// shared draft carries c back into en's and nb's shared drafts.
    /// </summary>
    [Fact]
    public async Task A_first_publish_over_a_changeset_carries_its_new_items_to_the_other_languages_shared_drafts()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "a");
        (await AddLocaleAsync(host, id, "nb", "a")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", "a")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Publishing properties");

        // Step 0: de enters from published (never published, so it starts empty).
        (await AddEntryAsync(host, changeset, id, ["de"], from: "published")).Expect(HttpStatusCode.OK);
        // Step 1: de inserts c in its shared draft; shared en and nb receive it with no text.
        (await PatchAsync(host, id, "de", new JsonObject(), ops: Op("insert", "inputs", value: Input("c", "Gamma")))).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb")));
        // Step 2: de's changeset draft already exists.
        (await AddEntryAsync(host, changeset, id, ["de"], move: true)).Expect(HttpStatusCode.OK);
        // Step 3: de's changeset draft lacks c.
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, Op("move", "inputs", key: "c", before: "a")))
            .Expect(HttpStatusCode.NotFound);
        // Step 4: nb's shared draft already has c.
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: Op("insert", "inputs", value: Input("c", ""))))
            .Expect(HttpStatusCode.BadRequest);
        // Step 5: nb enters from shared with move; en comes along and both shared drafts are discarded.
        (await AddEntryAsync(host, changeset, id, ["nb"], move: true)).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        // Step 6: de's first publish changes the list from the empty default, so c goes into en's and nb's shared drafts.
        (await PublishAsync(host, id, "de")).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "c"], Keys(entry));
            Assert.Equal("A " + locale, (string?)FieldsOf(InputAt(entry, "a"))["label"]);
            Assert.Null((string?)FieldsOf(InputAt(entry, "c"))["label"]);
        }
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "de")));
        Assert.Equal("Gamma", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de"), "c"))["label"]);

        // Step 7: discarding en's changeset draft takes de's list with en's published texts.
        (await host.Authoring.PostJson($"entries/{id}/drafts/discard",
            new JsonObject { ["changeset"] = changeset, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        var discarded = await EntryAsync(host, id, "en", changeset);
        Assert.Equal(["a", "c"], Keys(discarded));
        Assert.Equal("A en", (string?)FieldsOf(InputAt(discarded, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(discarded, "c"))["label"]);
        // Step 8: de's changeset draft conflicts with its first publish, so scheduling is refused.
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule",
            new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.Conflict);
    }
}
