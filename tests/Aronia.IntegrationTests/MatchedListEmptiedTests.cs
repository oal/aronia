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

    private static async Task<IReadOnlyList<JsonObject>> EmptyAsync(AroniaTestHost host, string entry, string locale, string? changeset,
        string how, params string[] keys)
    {
        var replies = new List<JsonObject>();
        switch (how)
        {
            case "remove":
                foreach (var key in keys)
                {
                    replies.Add((await PatchAsync(host, entry, locale, new JsonObject(), changeset, ops: Remove(key))).Expect(HttpStatusCode.OK).Json);
                }
                break;
            case "set":
                replies.Add((await PatchAsync(host, entry, locale, new JsonObject { ["inputs"] = new JsonArray() }, changeset)).Expect(HttpStatusCode.OK).Json);
                break;
            case "unset":
                replies.Add((await PatchAsync(host, entry, locale, new JsonObject(), changeset, unset: ["inputs"])).Expect(HttpStatusCode.OK).Json);
                break;
            default:
                throw new InvalidOperationException(how);
        }
        return replies;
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

    private static void AssertWarned(JsonObject reply, string code, string locale)
    {
        Assert.Contains(reply["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == code && ((string?)w["message"] ?? "").Contains($"'{locale}'", StringComparison.Ordinal));
    }

    private static void AssertAnyWarned(IEnumerable<JsonObject> replies, string code, string locale)
    {
        Assert.Contains(replies, r => r["warnings"] is JsonArray warnings && warnings.Any(w =>
            (string?)w!["code"] == code && ((string?)w["message"] ?? "").Contains($"'{locale}'", StringComparison.Ordinal)));
    }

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

        var emptied = await EmptyAsync(host, id, "de", changeset, how, keys);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(how == "remove" ? "en[] nb[a,b] de[]" : "en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertWarned(added, "textsLost", "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en", StringComparison.Ordinal));
        if (how == "remove")
        {
            Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
                v.ToJsonString().Contains("B en", StringComparison.Ordinal));
        }
        Assert.NotEmpty(emptied);
    }

    /// <summary>The language entering later comes from the published version or from its shared draft.</summary>
    [Theory]
    [InlineData("published")]
    [InlineData("shared")]
    public async Task Emptied_list_reaches_a_language_entering_from_published_or_shared(string from)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 from " + from);
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);

        (await EmptyAsync(host, id, "de", changeset, "remove", "a")).Single();
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        if (from == "shared")
        {
            (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en shared" })).Expect(HttpStatusCode.OK);
        }
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from)).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertWarned(added, "textsLost", "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en", StringComparison.Ordinal));
    }

    /// <summary>A language that is already in the changeset loses the items too.</summary>
    [Fact]
    public async Task Emptied_list_reaches_a_language_already_in_the_changeset()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 en first");
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);

        var written = (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops: Remove("a"))).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertWarned(written, "textsLost", "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en", StringComparison.Ordinal));
    }

    /// <summary>
    /// Emptying in the shared layer leaves an edit that a changeset entering later sees. A language already in the
    /// changeset loses the items when the emptied never-published language enters after it.
    /// </summary>
    [Fact]
    public async Task Emptied_shared_list_reaches_a_language_when_the_language_enters_after_it()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var emptied = (await PatchAsync(host, id, "de", new JsonObject(), ops: Remove("a"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en[] nb[] de[]", await ShowAsync(host, id));
        AssertWarned(emptied, "textsLost", "en");
        AssertWarned(emptied, "textsLost", "nb");
        var changeset = await CreateChangesetAsync(host, "Issue 1163 shared first");
        (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[] de[]", await ShowAsync(host, id, changeset));
        AssertWarned(added, "textsLost", "en");
        Assert.Contains(await CheckpointsAsync(host, id, "en", changeset), v =>
            v.ToJsonString().Contains("A en", StringComparison.Ordinal));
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

    /// <summary>An unrelated write after emptying keeps the removal recorded.</summary>
    [Fact]
    public async Task An_unrelated_write_after_emptying_keeps_the_removal()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1163 then title");
        (await UnpublishAsync(host, id, "nb")).Expect(HttpStatusCode.OK);
        (await EmptyAsync(host, id, "de", changeset, "remove", "a")).Single();
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Neues Formular" }, changeset)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("en[] nb[a] de[]", await ShowAsync(host, id, changeset));
        AssertWarned(added, "textsLost", "en");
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
}
