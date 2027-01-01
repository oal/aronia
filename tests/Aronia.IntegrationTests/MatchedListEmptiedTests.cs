using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Issue 1163: an emptied matched list in a language that was never published is an edit, even though it equals the
/// empty default. Its removal of the items reaches the languages that enter the changeset later, as any other carry
/// does, keeping lost texts in a checkpoint and warning <c>textsLost</c>.
/// </summary>
public sealed class MatchedListEmptiedTests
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

    private static Task<Reply> PatchAsync(AroniaTestHost host, string entry, string locale, JsonObject set, string? changeset = null,
        JsonArray? ops = null, string[]? unset = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["set"] = set };
        if (ops is not null)
        {
            body["ops"] = ops;
        }
        if (unset is not null)
        {
            body["unset"] = new JsonArray([.. unset.Select(f => (JsonNode)f)]);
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

    private static Task<Reply> AddEntryAsync(AroniaTestHost host, string changeset, string entry, IReadOnlyList<string> parts, string from = "shared") =>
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

    private static JsonArray Remove(string key) => new(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key });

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

    private static async Task EmptyAsync(AroniaTestHost host, string entry, string locale, string? changeset, string how, params string[] keys)
    {
        if (how == "remove")
        {
            foreach (var key in keys)
            {
                (await PatchAsync(host, entry, locale, new JsonObject(), changeset, ops: Remove(key))).Expect(HttpStatusCode.OK);
            }
            return;
        }
        var set = how == "set" ? new JsonObject { ["inputs"] = new JsonArray() } : new JsonObject();
        (await PatchAsync(host, entry, locale, set, changeset, unset: how == "unset" ? ["inputs"] : null)).Expect(HttpStatusCode.OK);
    }

    private static async Task<string> ShowAsync(AroniaTestHost host, string entry, string? changeset = null)
    {
        var languages = new List<string>();
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            languages.Add($"{locale}[{string.Join(",", Keys(await EntryAsync(host, entry, locale, changeset)))}]");
        }
        return string.Join(" ", languages);
    }

    private static async Task<IReadOnlyList<JsonObject>> CheckpointsAsync(AroniaTestHost host, string entry, string locale, string? changeset)
    {
        var filter = $"locale={locale}&kind=checkpoint" + (changeset is null ? "" : $"&changeset={changeset}");
        var items = (await host.Authoring.GetJson($"entries/{entry}/versions?{filter}"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var result = new List<JsonObject>();
        foreach (var checkpoint in items)
        {
            result.Add((await host.Authoring.GetJson($"entries/{entry}/versions/{(string)checkpoint!["id"]!}")).Expect(HttpStatusCode.OK).Json);
        }
        return result;
    }

    /// <summary>The languages a write warned about losing texts in are exactly these.</summary>
    private static void AssertTextsLost(JsonObject reply, params string[] locales) =>
        Assert.Equal(locales, reply["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "textsLost")
            .SelectMany(w => w!["locales"]!.AsArray().Select(l => (string?)l)).Order(StringComparer.Ordinal));

    private static Task<Reply> UnpublishAsync(AroniaTestHost host, string entry, params string[] locales) =>
        host.Authoring.PostJson($"entries/{entry}/unpublish", new JsonObject
        {
            ["target"] = "shared",
            ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]),
        });

    /// <summary>
    /// Issue 1163's steps: en and nb published, de never published, all three with item a. nb is unpublished, de
    /// empties its list in a changeset, en is taken out and added again from the published version. The removal wins:
    /// en loses the items too, with a checkpoint of its text and a textsLost warning.
    /// </summary>
    [Theory]
    [InlineData("remove")]
    [InlineData("set")]
    [InlineData("unset")]
    public async Task Emptied_list_in_a_never_published_language_removes_the_items_from_a_language_entering_later(string how)
    {
        await using var host = await StartThreeLocalesAsync();
        var keys = how == "remove" ? new[] { "a", "b" } : new[] { "a" };
        var id = await CreateWithLocalesAsync(host, keys, ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 " + how);
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);

        await EmptyAsync(host, id, "de", changeset, how, keys);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(how == "remove" ? "en[] nb[a,b] de[]" : "en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertTextsLost(added, "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en", StringComparison.Ordinal));
        if (how == "remove")
        {
            Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
                v.ToJsonString().Contains("B en", StringComparison.Ordinal));
        }
    }

    /// <summary>A language that enters later from its shared draft loses the items too, with the text it had there.</summary>
    [Fact]
    public async Task Emptied_list_reaches_a_language_entering_from_its_shared_draft()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 from shared");
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);

        await EmptyAsync(host, id, "de", changeset, "remove", "a");
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en shared" })).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "shared")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertTextsLost(added, "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en shared", StringComparison.Ordinal));
    }

    /// <summary>
    /// In the shared layer the emptied list is still an edit of de's draft, and its first publish leaves the list
    /// empty rather than taking the live languages' items again.
    /// </summary>
    [Fact]
    public async Task Emptied_list_in_the_shared_layer_stays_empty_through_a_first_publish()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        (await PatchAsync(host, id, "de", new JsonObject(), ops: Remove("a"))).Expect(HttpStatusCode.OK);

        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var deDraft = Assert.Single(drafts.OfType<JsonObject>(), d => (string?)d["locale"] == "de" && d["changeset"] is null);
        Assert.Contains("inputs", deDraft["changedFields"]!.AsArray().Select(f => (string?)f));

        (await PublishAsync(host, id, "de")).Expect(HttpStatusCode.OK);

        Assert.Equal("en[] nb[] de[]", await ShowAsync(host, id));
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
    }

    /// <summary>
    /// A never-published language whose shared draft was moved into a changeset and left as an empty shell still counts
    /// removing the item it starts from as an edit of that shared draft.
    /// </summary>
    [Fact]
    public async Task Emptied_list_in_a_shell_left_by_a_fork_move_is_an_edit()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Shell left by move");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id,
            ["parts"] = new JsonArray("de"),
            ["from"] = "shared",
            ["move"] = true,
        })).Expect(HttpStatusCode.OK);

        await EmptyAsync(host, id, "de", null, "remove", "a");

        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var deDraft = Assert.Single(drafts.OfType<JsonObject>(), d => (string?)d["locale"] == "de" && d["changeset"] is null);
        Assert.Contains("inputs", deDraft["changedFields"]!.AsArray().Select(f => (string?)f));
    }

    /// <summary>
    /// A language added while the list it starts from is empty does not edit the matched list: its draft lists only
    /// the fields it actually gave.
    /// </summary>
    [Fact]
    public async Task Adding_a_language_with_an_empty_matched_list_does_not_edit_the_list()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host);

        (await AddLocaleAsync(host, id, "nb")).Expect(HttpStatusCode.Created);

        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var nbDraft = Assert.Single(drafts.OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
        Assert.DoesNotContain("inputs", nbDraft["changedFields"]!.AsArray().Select(f => (string?)f));
    }

    /// <summary>An unrelated write after emptying keeps the removal recorded.</summary>
    [Fact]
    public async Task An_unrelated_write_after_emptying_keeps_the_removal()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 then title");
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);
        await EmptyAsync(host, id, "de", changeset, "remove", "a");
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Neues Formular" }, changeset)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertTextsLost(added, "en");
    }

    /// <summary>A never-published language whose list never had an item stays untouched and only receives.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_that_never_had_an_item_is_untouched_and_only_receives(bool edited)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host);
        (await AddLocaleAsync(host, id, "nb")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "de")).Expect(HttpStatusCode.Created);
        Assert.Empty(Keys(await EntryAsync(host, id, "de")));
        var changeset = await CreateChangesetAsync(host, "Untouched de");
        if (edited)
        {
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Form edited" }, changeset)).Expect(HttpStatusCode.OK);
        }

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(edited ? ["b"] : [], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(edited ? ["b"] : [], Keys(await EntryAsync(host, id, "de", changeset)));
        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
    }

    /// <summary>
    /// Issue 1164 with an emptied list: an item published after the emptying stays when the emptied language's removal
    /// reaches a language that enters later.
    /// </summary>
    [Fact]
    public async Task An_item_published_after_the_emptying_stays()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Empty before c");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops: Remove("a"))).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, "en", "nb")).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en", "nb")).Expect(HttpStatusCode.OK);

        (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);

        Assert.Equal(["c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["c"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["c"], Keys(await EntryAsync(host, id, "de", changeset)));
    }

    /// <summary>
    /// A removal that reaches a never-published language while it enters with a write of its title is recorded there too,
    /// so a language that enters later loses the items.
    /// </summary>
    [Fact]
    public async Task A_removal_received_while_entering_with_another_write_is_an_edit()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "de enters with a title");
        await EmptyAsync(host, id, "en", changeset, "remove", "a");
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Neues Formular" }, changeset)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en", "nb")).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[] de[]", await ShowAsync(host, id, changeset));
        AssertTextsLost(added, "en", "nb");
    }

    /// <summary>A never-published language moved out of a changeset brings its emptied list as a conflict, as a published one does.</summary>
    [Fact]
    public async Task Emptied_list_moved_out_of_a_changeset_is_a_conflict()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "de moves out");
        await EmptyAsync(host, id, "de", changeset, "remove", "a");

        var moved = (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove",
            new JsonObject { ["move"] = true, ["parts"] = new JsonArray("de") })).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[a] nb[a] de[a]", await ShowAsync(host, id));
        var warning = Assert.Single(moved["warnings"]!.AsArray())!;
        Assert.Equal("fieldConflict", (string?)warning["code"]);
        Assert.Equal(["de"], warning["locales"]!.AsArray().Select(l => (string?)l));
        var draft = Assert.Single((await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray(),
            d => d!["changeset"] is null)!;
        Assert.Equal("de", (string?)draft["locale"]);
        Assert.Equal(1, (int)draft["conflicts"]!);
    }

    /// <summary>
    /// A first publish from the shared draft doesn't fill a list that was emptied in a changeset: it is a conflict there.
    /// </summary>
    [Fact]
    public async Task A_first_publish_elsewhere_conflicts_with_the_emptied_list()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "de is published elsewhere");
        await EmptyAsync(host, id, "de", changeset, "remove", "a");

        (await PublishAsync(host, id, "de")).Expect(HttpStatusCode.OK);

        Assert.Equal("en[] nb[] de[]", await ShowAsync(host, id, changeset));
        var conflict = Assert.Single((await EntryAsync(host, id, "de", changeset))["sys"]!["conflicts"]!.AsArray())!;
        Assert.Equal("inputs", (string?)conflict["field"]);
    }

    /// <summary>Emptying an empty list again is no write, whether the list was emptied before or never had an item.</summary>
    [Theory]
    [InlineData("a")]
    [InlineData(null)]
    public async Task Emptying_an_empty_list_writes_nothing(string? key)
    {
        await using var host = await StartThreeLocalesAsync();
        string[] keys = key is null ? [] : [key];
        var id = await CreateWithLocalesAsync(host, keys, ["en", "nb"]);
        await EmptyAsync(host, id, "de", null, "remove", keys);
        var before = await host.Authoring.GetJson($"entries/{id}/drafts");

        var again = (await PatchAsync(host, id, "de", new JsonObject { ["inputs"] = new JsonArray() })).Expect(HttpStatusCode.OK).Json;

        Assert.True((bool)again["unchanged"]!);
        Assert.Equal(before.Json.ToJsonString(), (await host.Authoring.GetJson($"entries/{id}/drafts")).Json.ToJsonString());
    }
}
