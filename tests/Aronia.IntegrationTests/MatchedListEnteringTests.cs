using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Matched-list languages entering a changeset, from the shared drafts or from the published version, by addEntry,
/// updateScheduled or a write. Every language that enters is reconciled with the languages already there, using
/// each side's difference from its base.
/// </summary>
public sealed class MatchedListEnteringTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(AroniaTestHost host, TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");

    private static JsonObject Input(string key, string? label, string? name = null, JsonArray? options = null) => new()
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

    private static async Task<string> CreateAsync(AroniaTestHost host, string title, params JsonObject[] inputs)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = Fields(title, inputs),
        })).Expect(HttpStatusCode.Created);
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

    private static async Task<JsonObject> PublishedEntryAsync(AroniaTestHost host, string entry, string locale)
    {
        var versions = (await host.Authoring.GetJson($"entries/{entry}/versions?locale={locale}&kind=published&limit=1"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var id = (string)versions[0]!["id"]!;
        return (await host.Authoring.GetJson($"entries/{entry}/versions/{id}")).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<string> CreateChangesetAsync(AroniaTestHost host, string title) =>
        (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created).Json["id"]!;

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry, JsonObject? body = null) =>
        host.Authoring.PostJson($"entries/{entry}/publish", body ?? new JsonObject());

    private static Task<Reply> PublishChangesetAsync(AroniaTestHost host, string changeset) =>
        host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject());

    private static Task<Reply> RemoveEntryAsync(AroniaTestHost host, string changeset, string entry, params string[] parts) =>
        host.Authoring.PostJson($"changesets/{changeset}/entries/{entry}/remove", parts.Length == 0
            ? new JsonObject()
            : new JsonObject { ["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]) });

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

    private static async Task DeleteSharedDraftAsync(AroniaTestHost host, string entry, string locale)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        await session.Content.DeleteDraftAsync(Guid.Parse(entry), locale, null, Ct);
        await session.CommitAsync(Ct);
    }

    private static Task<Reply> DiscardSharedAsync(AroniaTestHost host, string entry) =>
        host.Authoring.PostJson($"entries/{entry}/drafts/discard", new JsonObject { ["target"] = "shared" });

    private static Task<Reply> AddWholeEntryAsync(AroniaTestHost host, string changeset, string entry) =>
        host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = entry });

    private static async Task<string> CreateWithListsAsync(AroniaTestHost host, JsonObject fields)
    {
        var created = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = fields,
        });
        return (string)created.Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
    }

    private static Task<AroniaTestHost> StartThreeLocalesAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        StartLocalesAsync(configuration, ["en", "nb", "de"], "en");

    private static async Task<AroniaTestHost> StartLocalesAsync(IReadOnlyDictionary<string, string?>? configuration, string[] locales, string defaultLocale)
    {
        UseLocales(locales, defaultLocale);
        return await EditedModel.StartAsync(configuration);
    }

    private static void UseLocales(string[] locales, string defaultLocale) =>
        EditedModel.Use(m =>
        {
            var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
            site["urlStrategy"] = "localePrefixExceptDefault";
            site["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
            site["defaultLocale"] = defaultLocale;
        });

    /// <summary>en live as [a, b], nb only in the shared drafts as [a, b].</summary>
    private static async Task<string> LiveEnWithSharedNbAsync(AroniaTestHost host)
    {
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb"))))
            .Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        return id;
    }

    /// <summary>Both en and nb live, with the given item keys in both.</summary>
    private static async Task<string> BothLiveAsync(AroniaTestHost host, string[] keys)
    {
        var en = keys.Select(k => Input(k, k.ToUpperInvariant() + " en")).ToArray();
        var nb = keys.Select(k => Input(k, k.ToUpperInvariant() + " nb")).ToArray();
        var id = await CreateAsync(host, "Form", en);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", nb), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        return id;
    }

    [Fact]
    public async Task Entering_from_shared_carries_item_removals_to_the_other_languages()
    {
        // Removing b from nb in a changeset removes it from en there.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            var changeset = await CreateChangesetAsync(host, "Remove b from nb");
            (await PatchAsync(host, id, "nb", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        }

        // The same by sending the whole list.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            var changeset = await CreateChangesetAsync(host, "Set whole list in nb");
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs"] = new JsonArray(Input("a", "A nb")) }, changeset))
                .Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }

        // The same when en is in the changeset with a title change, nb removed b in shared, and addEntry takes nb.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            var changeset = await CreateChangesetAsync(host, "addEntry nb after removing b in shared");
            (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "Edited en" }, changeset)).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
            (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
        }
    }

    [Fact]
    public async Task Entering_from_published_receives_the_changesets_item_changes()
    {
        // Addition in en, then nb removed and its title edited in the changeset: nb gets b with empty texts.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            var changeset = await CreateChangesetAsync(host, "Add b");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal(["a", "b"], Keys(nb));
            Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
        }

        // The same with a removal in en.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a", "b"]);
            var changeset = await CreateChangesetAsync(host, "Remove b");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        }

        // The same with addEntry from published.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            var changeset = await CreateChangesetAsync(host, "addEntry from published");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal(["a", "b"], Keys(nb));
            Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        }

        // And with a removal in en and addEntry from published.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a", "b"]);
            var changeset = await CreateChangesetAsync(host, "addEntry from published after removal");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
        }
    }

    [Fact]
    public async Task UpdateScheduled_merges_a_matched_list_by_item_key_instead_of_replacing_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await BothLiveAsync(host, ["a"]);
        var changeset = await CreateChangesetAsync(host, "Scheduled items");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "B nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);

        // Only the shared draft changes, on item a in Norwegian.
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)updated["updated"]!);
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb shared", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("B nb", (string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal("B en", (string?)FieldsOf(InputAt(en, "b"))["label"]);
    }

    [Fact]
    public async Task UpdateScheduled_reports_a_changed_order_only_when_both_sides_reordered_differently()
    {
        // Both sides reordered the list in different ways: the shared order wins, and the field is reported replaced
        // with a checkpoint of the changeset draft.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a", "b", "c"]);
            var changeset = await CreateChangesetAsync(host, "Scheduled order conflict");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "a" }))).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }))).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            foreach (var locale in new[] { "en", "nb" })
            {
                var entry = await EntryAsync(host, id, locale, changeset);
                Assert.Equal(["b", "a", "c"], Keys(entry));
                var taken = updated["taken"]!.AsArray().Single(t => (string?)t!["locale"] == locale)!;
                Assert.Contains("inputs", taken["replaced"]!.AsArray().Select(f => (string?)f));
            }
            var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=en&kind=checkpoint&changeset={changeset}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.NotEmpty(checkpoints);
            var nbCheckpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint&changeset={changeset}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.NotEmpty(nbCheckpoints);
        }

        // Both sides ended in the same order: nothing is reported.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a", "b", "c"]);
            var changeset = await CreateChangesetAsync(host, "Scheduled same order");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "a" }))).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "a" }))).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            Assert.Empty(updated["taken"]!.AsArray());
            Assert.Equal(["c", "a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["c", "a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        }
    }

    [Fact]
    public async Task UpdateScheduled_merges_shared_additions_and_lets_the_shared_text_win_a_conflict()
    {
        // An item added in the shared draft comes into the changeset, beside the one added there.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            var changeset = await CreateChangesetAsync(host, "Scheduled shared addition");
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "B nb" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            foreach (var locale in new[] { "en", "nb" })
            {
                var entry = await EntryAsync(host, id, locale, changeset);
                Assert.Equal(["a", "b", "c"], Keys(entry));
                Assert.Equal("B " + locale, (string?)FieldsOf(InputAt(entry, "b"))["label"]);
                Assert.Equal("C " + locale, (string?)FieldsOf(InputAt(entry, "c"))["label"]);
                var taken = updated["taken"]!.AsArray().Single(t => (string?)t!["locale"] == locale)!;
                Assert.Empty(taken["replaced"]!.AsArray());
            }
        }

        // Both changed a's Norwegian text: the shared draft wins, as for any other field.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            var changeset = await CreateChangesetAsync(host, "Scheduled conflict");
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb changeset" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb shared" })).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal("A nb shared", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
            var taken = updated["taken"]!.AsArray().Single()!;
            Assert.Contains("inputs", taken["replaced"]!.AsArray().Select(f => (string?)f));
        }
    }

    [Fact]
    public async Task UpdateScheduled_never_published_language_text_in_a_matched_list_follows_the_ordinary_field()
    {
        // An ordinary field: the shared draft's text wins over the changeset's changed text.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema shared", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Never published ordinary");
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "shared")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema changeset" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema shared newer" })).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal("Skjema shared newer", (string?)nb["fields"]!["title"]);
            Assert.Contains("title", updated["taken"]!.AsArray().Single()!["replaced"]!.AsArray().Select(f => (string?)f));
        }

        // Ordinary field when the shared draft did not change after the fork.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema shared", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Never published ordinary unchanged shared");
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "shared")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema changeset" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal("Skjema shared", (string?)nb["fields"]!["title"]);
            Assert.Contains("title", updated["taken"]!.AsArray().Single()!["replaced"]!.AsArray().Select(f => (string?)f));
        }

        // A text in a matched list does the same, and names the field replaced.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Never published item");
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "shared")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb changeset" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb shared newer" })).Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal("A nb shared newer", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
            Assert.Contains("inputs", updated["taken"]!.AsArray().Single()!["replaced"]!.AsArray().Select(f => (string?)f));
            var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint&changeset={changeset}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.NotEmpty(checkpoints);
        }

        // The same when the shared draft did not change after the fork: the shared text still wins, as for the ordinary field.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Never published item unchanged shared");
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "shared")).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb changeset" }, changeset)).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);

            var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
            var nb = await EntryAsync(host, id, "nb", changeset);
            Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
            Assert.Contains("inputs", updated["taken"]!.AsArray().Single()!["replaced"]!.AsArray().Select(f => (string?)f));
            var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint&changeset={changeset}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.NotEmpty(checkpoints);
        }
    }

    [Fact]
    public async Task A_write_that_enters_from_shared_ends_with_the_written_invariant_value()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en", "original"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb", "original"))))
            .Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        var changeset = await CreateChangesetAsync(host, "Two invariant values");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "en-name" }, changeset))
            .Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].name"] = "nb-name" }, changeset))
            .Expect(HttpStatusCode.OK);

        Assert.Equal("nb-name", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "a"))["name"]);
        Assert.Equal("nb-name", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["name"]);
    }

    [Fact]
    public async Task addEntry_from_published_receives_another_languages_item_after_remove_and_readd()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de")))).Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        await DeleteSharedDraftAsync(host, id, "nb");

        var changeset = await CreateChangesetAsync(host, "nb adds b, en is re-added, de enters");
        (await PatchAsync(host, id, "nb", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb") }))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], from: "shared")).Expect(HttpStatusCode.OK);

        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "de", changeset)));
    }

    [Fact]
    public async Task Entering_from_every_drafted_language_reconciles_three_languages()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("x", "X en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("x", "X nb")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de"), Input("x", "X de")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("de") })).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "x"], Keys(await EntryAsync(host, id, locale)));
        }

        var changeset = await CreateChangesetAsync(host, "Three languages");
        (await PatchAsync(host, id, "de", new JsonObject { ["title"] = "Formular edited" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "x" }))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("y", "Y en") }))).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["en"])).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["a", "y"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Equal("A en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "a"))["label"]);
        Assert.Equal("Y en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "y"))["label"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["label"]);
        Assert.Equal("A de", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de", changeset), "a"))["label"]);
    }

    [Fact]
    public async Task Reconciling_conflicting_shared_values_warns_names_the_item_and_checkpoints()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"), Input("c", "C en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb"), Input("c", "C nb"))))
            .Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        var changeset = await CreateChangesetAsync(host, "Both changed name and order");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "en-name" }, changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].name"] = "nb-name" }, ops: new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "b" }))).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK).Json;
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["b", "a", "c"], Keys(entry));
            Assert.Equal("en-name", (string?)FieldsOf(InputAt(entry, "a"))["name"]);
        }
        Assert.Contains(added["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'a'", StringComparison.Ordinal) &&
            ((string?)w["message"] ?? "").Contains("checkpoint", StringComparison.OrdinalIgnoreCase));

        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint&changeset={changeset}"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var found = false;
        foreach (var checkpoint in checkpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}"))
                .Expect(HttpStatusCode.OK).Json.ToJsonString();
            if (read.Contains("nb-name", StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        Assert.True(found, "a changeset checkpoint of nb holds the shared invariant value that lost");
    }

    [Fact]
    public async Task A_write_that_brings_languages_along_is_refused_before_the_first_write_when_right_is_missing()
    {
        const string Limited = "limited@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
        });
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb 2" })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Limited write");
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited",
            ["content:read", "content:write"], Ct));

        foreach (var dry in new[] { true, false })
        {
            var refused = (await limited.PatchJson($"entries/{id}" + (dry ? "?dryRun=true" : ""), new JsonObject
            {
                ["locale"] = "en",
                ["changeset"] = changeset,
                ["set"] = new JsonObject { ["inputs[k:a].label"] = "New en" },
            })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            Assert.Contains("'nb'", (string?)refused["detail"]);
        }
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(id), Guid.Parse(changeset)));
        Assert.Equal("A en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en"), "a"))["label"]);
        Assert.Equal("A nb 2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);
    }

    [Fact]
    public async Task A_write_that_enters_from_shared_reconciles_conflicting_shared_values_before_the_write()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"), Input("c", "C en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb"), Input("c", "C nb"))))
            .Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        var changeset = await CreateChangesetAsync(host, "Write after shared changed");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "en-name" }, changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].name"] = "nb-name" }, ops: new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "b" }))).Expect(HttpStatusCode.OK);

        var written = (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset))
            .Expect(HttpStatusCode.OK).Json;
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["b", "a", "c"], Keys(entry));
            Assert.Equal("en-name", (string?)FieldsOf(InputAt(entry, "a"))["name"]);
        }
        Assert.Contains(written["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'a'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_write_that_changes_nothing_leaves_a_published_language_out_of_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        var before = await EntryAsync(host, id, "nb");
        var changeset = await CreateChangesetAsync(host, "The same again");
        var same = new JsonObject { ["inputs"] = Inputs(before).DeepClone() };

        // Alone, and beside a language the changeset has.
        foreach (var title in new[] { null, "Form edited" })
        {
            if (title is not null)
            {
                (await PatchAsync(host, id, "en", new JsonObject { ["title"] = title }, changeset)).Expect(HttpStatusCode.OK);
            }
            var revision = (long)(await EntryAsync(host, id, "nb"))["sys"]!["revision"]!;
            var written = (await PatchAsync(host, id, "nb", (JsonObject)same.DeepClone(), changeset)).Expect(HttpStatusCode.OK).Json;
            Assert.True((bool)written["unchanged"]!);
            Assert.Empty(written["changes"]!.AsArray());
            Assert.Equal(revision, (long)(await EntryAsync(host, id, "nb"))["sys"]!["revision"]!);
            var drafted = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            Assert.Equal(title is null ? [] : ["en"], drafted.Where(d => d!["changeset"] is not null).Select(d => (string?)d!["locale"]).Order(StringComparer.Ordinal));
        }

        // The next write that does change something enters as before.
        (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema endret" }, changeset)).Expect(HttpStatusCode.OK);
        (await PublishChangesetAsync(host, changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("Skjema endret", (string?)(await EntryAsync(host, id, "nb"))["fields"]!["title"]);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
    }

    [Fact]
    public async Task A_write_that_changes_nothing_leaves_a_language_taken_down_out_of_the_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        var same = new JsonObject { ["inputs"] = Inputs(await EntryAsync(host, id, "nb")).DeepClone() };
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject { ["target"] = "shared", ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "The same again");

        var written = (await PatchAsync(host, id, "nb", same, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)written["unchanged"]!);
        (await PublishChangesetAsync(host, changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal("unpublished", (string?)(await EntryAsync(host, id, "nb"))["sys"]!["status"]);
    }

    [Fact]
    public async Task Untouched_never_published_language_does_not_carry_its_empty_list_to_a_live_language()
    {
        // Discard the shared drafts, then edit only nb's title in a changeset.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            (await DiscardSharedAsync(host, id)).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Title only after discard");
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
            (await PublishChangesetAsync(host, changeset)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }

        // Move nb to another changeset, then edit only nb's title in a second changeset.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            var first = await CreateChangesetAsync(host, "Move nb");
            (await AddEntryAsync(host, first, id, ["nb"], move: true)).Expect(HttpStatusCode.OK);
            var second = await CreateChangesetAsync(host, "Title only after move");
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, second)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", second)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
            (await PublishChangesetAsync(host, second)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }

        // addEntry with from published on a never-published language.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await LiveEnWithSharedNbAsync(host);
            var changeset = await CreateChangesetAsync(host, "From published on never published");
            (await AddEntryAsync(host, changeset, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
            (await PublishChangesetAsync(host, changeset)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }
    }

    [Fact]
    public async Task AddLocale_in_a_changeset_for_a_shared_only_language_seeds_its_matched_list()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "de", new JsonObject { ["title"] = "Formular" })).Expect(HttpStatusCode.Created);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de")));

        var changeset = await CreateChangesetAsync(host, "German in changeset");
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["changeset"] = changeset, ["fields"] = new JsonObject { ["title"] = "Formular" },
        })).Expect(HttpStatusCode.Created);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a"], Keys(de));
        Assert.Null((string?)FieldsOf(InputAt(de, "a"))["label"]);
        Assert.Equal("inv-a", (string?)FieldsOf(InputAt(de, "a"))["name"]);
    }

    [Fact]
    public async Task Texts_lost_when_a_shared_only_language_enters_a_changeset_names_the_shared_draft()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        var input = Input("a", "A de");
        input["fields"]!["extra"] = new JsonObject
        {
            ["key"] = "x", ["type"] = "formExtra", ["fields"] = new JsonObject { ["note"] = "Note de" },
        };
        (await AddLocaleAsync(host, id, "de", Fields("Formular", input))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Edit German component");
        var written = (await PatchAsync(host, id, "de", new JsonObject
        {
            ["inputs[k:a].extra"] = new JsonObject
            {
                ["key"] = "y", ["type"] = "formExtra", ["fields"] = new JsonObject { ["note"] = "Note de edited" },
            },
        }, changeset)).Expect(HttpStatusCode.OK).Json;
        var warning = written["warnings"]!.AsArray().OfType<JsonObject>().SingleOrDefault(w =>
            (string?)w["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'de'", StringComparison.Ordinal));
        Assert.True(warning is not null, written.ToJsonString());
        var message = (string?)warning!["message"] ?? "";
        Assert.Contains("kept in the shared draft", message, StringComparison.Ordinal);
        Assert.DoesNotContain("checkpoint", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "de", changeset)));
    }

    [Fact]
    public async Task A_live_language_entering_a_changeset_by_carry_receives_the_existing_difference_first()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await BothLiveAsync(host, ["a"]);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de")), from: "en")).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Carry after another language left");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Empty(Keys(await EntryAsync(host, id, "nb", changeset)));

        // Inserting b in nb brings live en in: en first gets the changeset's removal of a, then b.
        (await PatchAsync(host, id, "nb", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb") }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(["a"], Keys(en));
        Assert.Equal("A en", (string?)FieldsOf(InputAt(en, "a"))["label"]);
    }

    [Fact]
    public async Task A_live_language_that_a_carry_changes_and_changes_back_stays_out_of_the_changeset()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")), from: "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de")), from: "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Carry that changes back");

        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", null, "inv-b") }))).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"], move: true)).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(drafts["items"]!.AsArray().OfType<JsonObject>(),
            d => (string?)d["locale"] == "nb" && (string?)d["changeset"]?["id"] == changeset);
    }

    [Fact]
    public async Task UpdateScheduled_gives_a_shared_items_return_to_every_language_and_refuses_missing_text()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Form", Input("a", "A nb")), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", Fields("Form", Input("a", "A de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Merge brings an item back");
        (await AddEntryAsync(host, changeset, id, ["nb", "de"], move: true)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Empty(Keys(await EntryAsync(host, id, locale, changeset)));
        }
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Gamma" })).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        var problem = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains(problem["errors"]!.AsArray(), e =>
            (string?)e!["locale"] == "de" && (string?)e["code"] == "requiredMissing");
    }

    [Fact]
    public async Task UpdateScheduled_carries_a_merge_that_brings_an_item_back_to_every_language()
    {
        static JsonObject Note(string key, string? text) => new()
        {
            ["key"] = key,
            ["type"] = "formNote",
            ["fields"] = new JsonObject { ["text"] = text, ["code"] = "code-" + key },
        };
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", Note("a", "A en"));
        (await AddLocaleAsync(host, id, "de", Fields("Form", Note("a", "A de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Merge brings an item back");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Note("c", "C en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].text"] = "Gamma" })).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject()))
            .Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "c"], Keys(entry));
            Assert.Equal("code-a", (string?)FieldsOf(InputAt(entry, "a"))["code"]);
            Assert.Equal("code-c", (string?)FieldsOf(InputAt(entry, "c"))["code"]);
        }
        var en = await EntryAsync(host, id, "en", changeset);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal("Gamma", (string?)FieldsOf(InputAt(en, "a"))["text"]);
        Assert.Equal("C en", (string?)FieldsOf(InputAt(en, "c"))["text"]);
        Assert.Equal("A de", (string?)FieldsOf(InputAt(de, "a"))["text"]);
        Assert.Null((string?)FieldsOf(InputAt(de, "c"))["text"]);
    }

    private static async Task<int> RunDueAsync(AroniaTestHost host) =>
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    [Fact]
    public async Task UpdateScheduled_brings_a_shared_items_text_back_when_every_language_changed_something()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"), NoteItem("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb"), NoteItem("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Bring a back");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].text"] = "A en shared" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].text"] = "B nb shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
        }
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("A en shared", (string?)FieldsOf(InputAt(en, "a"))["text"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["text"]);
        Assert.Equal("B nb shared", (string?)FieldsOf(InputAt(nb, "b"))["text"]);

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["text"]);
    }

    [Fact]
    public async Task UpdateScheduled_brings_a_shared_items_text_back_from_published_when_only_one_language_has_a_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"), NoteItem("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb"), NoteItem("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Bring a back in one language");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].text"] = "A en shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
        }
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("A en shared", (string?)FieldsOf(InputAt(en, "a"))["text"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["text"]);

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["text"]);
    }

    [Fact]
    public async Task UpdateScheduled_takes_a_required_text_from_each_languages_own_draft_or_published_version()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Required text");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en shared" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "B nb shared" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Equal("A en shared", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "a"))["label"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["label"]);

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateScheduled_refuses_a_missing_required_text_naming_the_item_and_language_and_offers_unschedule(bool approvalRequired)
    {
        await using var setup = await StartThreeLocalesAsync();
        var host = setup;
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Form", Input("a", "A nb"), Input("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", Fields("Form", Input("a", "A de"), Input("b", "B de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Missing required text");
        (await AddEntryAsync(host, changeset, id, ["nb", "de"], move: true)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Gamma" })).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        UseLocales(["en", "nb", "de"], "en");
        await using var restarted = approvalRequired
            ? await setup.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" })
            : null;
        host = restarted ?? setup;

        var problem = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject()))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains(problem["errors"]!.AsArray(), e =>
            (string?)e!["locale"] == "de" && (string?)e["code"] == "requiredMissing");
        Assert.Contains("'a'", (string?)problem["detail"]);
        Assert.Contains("'de'", (string?)problem["detail"]);
        Assert.Contains("'a'", (string?)problem["hint"]);
        Assert.Contains("'de'", (string?)problem["hint"]);
        Assert.Equal("changesets.unschedule", (string?)problem["fix"]!["operation"]);

        // The fix works: unschedule, then leave de out as the hint says.
        (await host.Authoring.PostJson($"changesets/{problem["fix"]!["input"]!["changeset"]}/unschedule", new JsonObject())).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "de")).Expect(HttpStatusCode.OK);
        if (!approvalRequired)
        {
            // Scheduling and updating again works too.
            await ScheduleAsync(host, changeset);
            (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject())).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task UpdateScheduled_brings_a_shared_item_back_to_three_languages_in_site_order()
    {
        await using var host = await StartLocalesAsync(null, ["de", "en", "nb"], "en");
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"), NoteItem("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb"), NoteItem("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", NoteItem("a", "A de"), NoteItem("b", "B de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Three languages");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].text"] = "A en shared" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:b].text"] = "B de shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(locale == "en" ? "A en shared" : "A " + locale, (string?)FieldsOf(InputAt(entry, "a"))["text"]);
        }
        Assert.Equal("B de shared", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "de", changeset), "b"))["text"]);

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(locale == "en" ? "A en shared" : "A " + locale, (string?)FieldsOf(InputAt(entry, "a"))["text"]);
        }
    }

    [Fact]
    public async Task UpdateScheduled_keeps_a_removal_in_one_language_and_a_text_brought_back_in_another()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"), NoteItem("b", "B en"), NoteItem("c", "C en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb"), NoteItem("b", "B nb"), NoteItem("c", "C nb")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Opposite changes");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject(), ops: Op("remove", "b"))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].text"] = "A nb shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "c"], Keys(entry));
        }
        Assert.Equal("A en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "a"))["text"]);
        Assert.Equal("A nb shared", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["text"]);
    }

    [Fact]
    public async Task UpdateScheduled_brings_back_a_removed_nested_option_and_single_component_in_every_language()
    {
        static JsonObject Item(string locale, string optionText, string extraNote)
        {
            var item = Input("a", "A " + locale, options: new JsonArray(Option("o1", optionText), Option("o2", "O2 " + locale)));
            item["fields"]!["extra"] = new JsonObject
            {
                ["key"] = "x1",
                ["type"] = "formExtra",
                ["fields"] = new JsonObject { ["note"] = extraNote, ["code"] = "inv-x1" },
            };
            return item;
        }
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Item("en", "O en", "Extra en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Item("nb", "O nb", "Extra nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Nested bring back");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].extra"] = null }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs[k:a].options", ["key"] = "o1" }))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);

        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options[k:o1].text"] = "O en shared",
            ["inputs[k:a].extra.note"] = "Extra en shared",
        })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["o1", "o2"], FieldsOf(InputAt(en, "a"))["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Equal(["o1", "o2"], FieldsOf(InputAt(nb, "a"))["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Equal("O en shared", (string?)FieldsOf(InputAt(en, "a"))["options"]![0]!["fields"]!["text"]);
        Assert.Equal("O nb", (string?)FieldsOf(InputAt(nb, "a"))["options"]![0]!["fields"]!["text"]);
        Assert.Equal("Extra en shared", (string?)FieldsOf(InputAt(en, "a"))["extra"]!["fields"]!["note"]);
        Assert.Equal("Extra nb", (string?)FieldsOf(InputAt(nb, "a"))["extra"]!["fields"]!["note"]);
    }

    [Fact]
    public async Task UpdateScheduled_keeps_a_component_the_changeset_replaced_and_warns()
    {
        static JsonObject Extra(string key, string note) => new()
        {
            ["key"] = key,
            ["type"] = "formExtra",
            ["fields"] = new JsonObject { ["note"] = note, ["code"] = "inv-" + key },
        };
        static JsonObject Item(string locale)
        {
            var item = Input("a", "A " + locale);
            item["fields"]!["extra"] = Extra("x1", "Old " + locale);
            return item;
        }
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Item("en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Item("nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Replaced");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].extra"] = Extra("x2", "New en") }, changeset)).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].extra.note"] = "Old en shared" })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal("x2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, locale, changeset), "a"))["extra"]!["key"]);
        }
    }

    private static JsonObject NoteItem(string key, string? text, string? code = null) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = code ?? "code-" + key },
    };

    private static JsonArray Op(string op, string key, JsonObject? value = null)
    {
        var one = new JsonObject { ["op"] = op, ["path"] = "inputs" };
        one[value is null ? "key" : "value"] = value is null ? key : value;
        return new JsonArray(one);
    }

    /// <summary>The default language en is never published and enters by its shared draft, before nb in the site's order.</summary>
    [Theory]
    [InlineData("remove", "b:B nb:code-b")]
    [InlineData("move", "b:B nb:code-b a:A nb:code-a")]
    [InlineData("set", "a:A nb:changed b:B nb:code-b")]
    public async Task UpdateScheduled_keeps_the_changesets_items_when_a_never_published_language_enters(string change, string expected)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"), NoteItem("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb"), NoteItem("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Never published default language");
        (await PatchAsync(host, id, "nb", change == "set" ? new JsonObject { ["inputs[k:a].code"] = "changed" } : new JsonObject(), changeset,
            change == "set" ? null : Op(change, "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema 2" })).Expect(HttpStatusCode.OK);

        await UpdateScheduledAsync(host, changeset, id);

        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(expected, string.Join(" ", Inputs(nb).Select(i => $"{i!["key"]}:{i["fields"]!["text"]}:{i["fields"]!["code"]}")));
        Assert.Equal(Keys(nb), Keys(await EntryAsync(host, id, "en", changeset)));
    }

    [Fact]
    public async Task A_live_language_stays_out_when_the_writer_enters_and_removes_the_item_the_changeset_gave_both()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateAsync(host, "Form", NoteItem("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", NoteItem("a", "A nb")), "en")).Expect(HttpStatusCode.Created);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", NoteItem("a", "A de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Writer enters");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, Op("insert", "b", NoteItem("b", "B de")))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb", "en")).Expect(HttpStatusCode.OK);

        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "b"))).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(["de"], written["otherLocales"]!.AsArray().Select(o => (string)o!["locale"]!));
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(drafts["items"]!.AsArray(), d => (string?)d!["locale"] == "nb" && (string?)d["changeset"]?["id"] == changeset);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    [Theory]
    [InlineData("title", false)]
    [InlineData("inputs", true)]
    [InlineData(null, true)]
    public async Task A_carry_into_a_live_language_meets_only_claims_on_the_list(string? field, bool refused)
    {
        await using var host = await StartThreeLocalesAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = "true",
        });
        var id = await BothLiveAsync(host, ["a"]);
        var changeset = await CreateChangesetAsync(host, "Claimed field");
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["changeset"] = changeset, ["field"] = field })).Expect(HttpStatusCode.OK);

        var written = await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("insert", "b", Input("b", "B en")));

        if (refused)
        {
            written.Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
            return;
        }
        written.Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    [Fact]
    public async Task A_live_language_that_stays_out_gives_no_warning_about_its_claims()
    {
        await using var host = await StartThreeLocalesAsync(new Dictionary<string, string?> { ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor" });
        var id = await BothLiveAsync(host, ["a"]);
        var changeset = await CreateChangesetAsync(host, "Claim on a language left out");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("insert", "b", Input("b", "B en")))).Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["changeset"] = changeset, ["field"] = "inputs" })).Expect(HttpStatusCode.OK);

        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "b"))).Expect(HttpStatusCode.OK).Json;

        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "leasedBy");
        Assert.Empty(written["otherLocales"]!.AsArray());
    }

    [Fact]
    public async Task Differences_of_languages_published_alone_stay_in_the_changeset()
    {
        // addEntry for the whole entry after nb was published alone: b stays in live nb and en's shared draft.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb") }))).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));

            var changeset = await CreateChangesetAsync(host, "Whole entry from published");
            (await AddWholeEntryAsync(host, changeset, id)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
            (await PublishChangesetAsync(host, changeset)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }

        // A title edit in en and then nb: b stays in live nb and in en's shared draft.
        await using (var host = await Hosts.StartAsync())
        {
            var id = await BothLiveAsync(host, ["a"]);
            (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb") }))).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Titles");
            (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Form edited" }, changeset)).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
            (await PublishChangesetAsync(host, changeset)).Expect(HttpStatusCode.OK);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        }
    }

    [Fact]
    public async Task A_language_removed_and_published_alone_does_not_put_its_old_item_back_on_title_edits()
    {
        await using var host = await Hosts.StartAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        var changeset = await CreateChangesetAsync(host, "Titles after en removed b");
        (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Form edited" }, changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        (await PublishChangesetAsync(host, changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a", "b"], Keys(await PublishedEntryAsync(host, id, "nb")));
        Assert.Equal("B nb", (string?)FieldsOf(InputAt(await PublishedEntryAsync(host, id, "nb"), "b"))["label"]);
    }

    [Fact]
    public async Task Aligning_an_untouched_matched_list_leaves_a_touched_matched_list_alone()
    {
        EditedModel.Use(m =>
        {
            var site = m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
            site["urlStrategy"] = "localePrefixExceptDefault";
            site["locales"] = new JsonArray("en", "nb", "de");
            site["defaultLocale"] = "en";
            var form = m["types"]!.AsArray().Single(t => (string?)t!["key"] == "form")!;
            var ordinary = form["fields"]!.AsArray().Single(f => (string?)f!["key"] == "ordinary")!;
            ordinary["matched"] = true;
        });
        await using var host = await EditedModel.StartAsync();
        var id = await CreateWithListsAsync(host, new JsonObject
        {
            ["title"] = "Form",
            ["inputs"] = new JsonArray(Input("a", "A en", "en-name")),
            ["ordinary"] = new JsonArray(Input("x", "X en")),
        });
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "de", new JsonObject
        {
            ["title"] = "Formular",
            ["inputs"] = new JsonArray(Input("a", "A de", "de-name")),
            ["ordinary"] = new JsonArray(Input("x", "X de", "en-name"), Input("y", "Y de")),
        })).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("de") })).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "Nb label", "en-name")),
            ["ordinary"] = new JsonArray(),
        })).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Two matched lists");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "ordinary", ["value"] = Input("z", "Z de") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema edited" }, changeset)).Expect(HttpStatusCode.OK);

        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal("en-name", (string?)FieldsOf(InputAt(nb, "a"))["name"]);
        Assert.Equal("Nb label", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        var ordinary = nb["fields"]!["ordinary"]!.AsArray();
        Assert.Contains(ordinary.OfType<JsonObject>(), i => (string?)i["key"] == "z");
    }

    private static JsonObject Option(string key, string text) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = "v-" + key, ["text"] = text, ["options"] = new JsonArray(), ["child"] = null },
    };

    private static async Task ScheduleAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);

    /// <summary>Updates the scheduled changeset, and checks which languages report <c>inputs</c> replaced and that each has a checkpoint.</summary>
    private static async Task UpdateScheduledAsync(AroniaTestHost host, string changeset, string entry, params string[] replaced)
    {
        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(replaced, updated["taken"]!.AsArray().Where(t => t!["replaced"]!.AsArray().Any(f => (string?)f == "inputs"))
            .Select(t => (string)t!["locale"]!).Order(StringComparer.Ordinal));
        foreach (var locale in replaced)
        {
            Assert.NotEmpty((await host.Authoring.GetJson($"entries/{entry}/versions?locale={locale}&kind=checkpoint&changeset={changeset}"))
                .Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        }
    }

    [Fact]
    public async Task UpdateScheduled_names_and_checkpoints_a_text_in_an_item_the_shared_draft_removed()
    {
        await using var host = await Hosts.StartAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        var changeset = await CreateChangesetAsync(host, "Typed in a removed item");
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "Typed nb" }, changeset)).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);

        await UpdateScheduledAsync(host, changeset, id, "nb");

        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    [Fact]
    public async Task UpdateScheduled_keeps_one_copy_of_an_option_both_sides_moved()
    {
        static JsonObject[] Form(string locale, string holder) =>
            [.. new[] { "a", "b", "c" }.Select(k => Input(k, k + " " + locale, options: k == holder ? [Option("o1", "O " + locale)] : []))];
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Form("en", "a"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Form("nb", "a")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Option moved twice");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray([.. Form("en", "b")]) }, changeset)).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray([.. Form("en", "c")]) })).Expect(HttpStatusCode.OK);

        await UpdateScheduledAsync(host, changeset, id, "en", "nb");

        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Empty(FieldsOf(InputAt(entry, "a"))["options"]!.AsArray());
            Assert.Empty(FieldsOf(InputAt(entry, "b"))["options"]!.AsArray());
            Assert.Equal("O " + locale, (string?)Assert.Single(FieldsOf(InputAt(entry, "c"))["options"]!.AsArray())!["fields"]!["text"]);
        }
    }

    [Fact]
    public async Task UpdateScheduled_removes_an_item_from_a_never_published_language_too()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de"), Input("b", "B de")))).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Never published German");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C de") }))).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb" })
        {
            (await PatchAsync(host, id, locale, new JsonObject { ["inputs[k:c].label"] = "C " + locale }, changeset)).Expect(HttpStatusCode.OK);
        }
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);

        await UpdateScheduledAsync(host, changeset, id, "de");

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "c"], Keys(entry));
            Assert.Equal("C " + locale, (string?)FieldsOf(InputAt(entry, "c"))["label"]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extract_and_inline_follow_a_component_the_changeset_moved_into_a_language_that_enters(bool extract)
    {
        static JsonObject With(JsonObject input, JsonObject hero)
        {
            input["fields"]!["shared"] = hero;
            return input;
        }
        static JsonObject Hero(string locale) => new()
        {
            ["key"] = "s1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Hero " + locale, ["callToAction"] = null },
        };
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", With(Input("a", "A en"), Hero("en")), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", With(Input("a", "A nb"), Hero("nb")), Input("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var moved = Hero("en");
        if (!extract)
        {
            var shared = (string)(await host.Authoring.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
                .Expect(HttpStatusCode.OK).Json["component"]!;
            (await PublishAsync(host, shared)).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
            moved = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = shared };
        }
        var changeset = await CreateChangesetAsync(host, "Moved component");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray(Input("a", "A en"), With(Input("b", "B en"), moved)) }, changeset))
            .Expect(HttpStatusCode.OK);
        (await RemoveEntryAsync(host, changeset, id, "nb")).Expect(HttpStatusCode.OK);

        var result = (await host.Authoring.PostJson($"entries/{id}/components/s1/{(extract ? "extract" : "inline")}",
            new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;

        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Null(FieldsOf(InputAt(entry, "a"))["shared"]);
            var component = FieldsOf(InputAt(entry, "b"))["shared"]!;
            if (extract)
            {
                Assert.Equal((string)result["component"]!, (string?)component["sys"]!["ref"]);
                var hero = await EntryAsync(host, (string)result["component"]!, locale, changeset);
                Assert.Equal("Hero " + locale, (string?)hero["fields"]!["headline"]);
            }
            else
            {
                Assert.Null(component["sys"]?["ref"]);
                Assert.Equal("Hero " + locale, (string?)component["fields"]!["headline"]);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateScheduled_leaves_an_item_out_that_a_shared_draft_only_carried(bool added)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await BothLiveAsync(host, ["a", "b"]);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        // Publishing only en carries the change into nb's shared draft, which nobody edits.
        (await (added
            ? PatchAsync(host, id, "en", new JsonObject(), ops: Op("insert", "c", Input("c", "C en")))
            : PatchAsync(host, id, "en", new JsonObject { ["inputs[k:b].name"] = "renamed" }))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var key = added ? "c" : "b";
        var changeset = await CreateChangesetAsync(host, "Removes what was carried");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", key))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "New title" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK);

        Assert.DoesNotContain(key, Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.DoesNotContain(key, Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    [Theory]
    [InlineData("inputs[k:a].label")]
    [InlineData("inputs[k:a].options[k:o2].text")]
    public async Task UpdateScheduled_brings_an_item_back_without_the_child_the_changeset_moved_out(string edited)
    {
        await using var host = await StartThreeLocalesAsync();
        static JsonObject[] Items(string locale) =>
            [Input("a", "A " + locale, options: new JsonArray(Option("o1", "O1 " + locale), Option("o2", "O2 " + locale))), Input("b", "B " + locale)];
        var id = await CreateAsync(host, "Form", Items("en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Items("nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Moves a child out and removes its parent");
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(Input("b", "B en", options: new JsonArray(Option("o1", "O1 en")))),
        }, changeset)).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject { [edited] = "Edited" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["a", "b"], Keys(entry));
            Assert.Equal(["o2"], FieldsOf(InputAt(entry, "a"))["options"]!.AsArray().Select(o => (string?)o!["key"]));
            var moved = Assert.Single(FieldsOf(InputAt(entry, "b"))["options"]!.AsArray())!.AsObject();
            Assert.Equal("O1 " + locale, (string?)FieldsOf(moved)["text"]);
        }
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("legacy")]
    public async Task UpdateScheduled_brings_an_item_back_with_its_protected_value(string field)
    {
        await using var host = await StartThreeLocalesAsync(new Dictionary<string, string?> { ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor" });
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb")), "en")).Expect(HttpStatusCode.Created);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            foreach (var draft in (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Where(d => d.Locale is "en" or "nb"))
            {
                var data = (JsonObject)draft.Data.DeepClone();
                data["inputs"]![0]!["fields"]![field] = "Kept " + draft.Locale;
                await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
            }
            await session.CommitAsync(Ct);
        }
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Removes a protected value");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, Op("remove", "a"))).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Edited" })).Expect(HttpStatusCode.OK);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari",
            ["content:read", "content:write", "content:publish"], Ct));

        (await kari.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK);

        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal("Kept " + locale, (string?)FieldsOf(InputAt(await EntryAsync(host, id, locale, changeset), "a"))[field]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateScheduled_removes_an_item_in_a_language_where_the_changeset_changed_its_value(bool another)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await BothLiveAsync(host, another ? ["a", "b"] : ["a"]);
        (await AddLocaleAsync(host, id, "de", Fields("Formular", another ? [Input("a", "A de"), Input("b", "B de")] : [Input("a", "A de")]), "en")).Expect(HttpStatusCode.Created);
        var changeset = await CreateChangesetAsync(host, "Changes a value of an item that goes");
        // de moves into the changeset, so its shared draft starts again: b with an empty text, or no items, which is no change.
        (await AddEntryAsync(host, changeset, id, ["de"], move: true)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].name"] = "changed" }, changeset)).Expect(HttpStatusCode.OK);
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Op("remove", "a"))).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;

        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(another ? ["b"] : [], Keys(entry));
            if (another)
            {
                Assert.Equal("B " + locale, (string?)FieldsOf(InputAt(entry, "b"))["label"]);
            }
        }
        Assert.Contains(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost" && ((string)w["message"]!).Contains("'de'", StringComparison.Ordinal));
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=de&kind=checkpoint&changeset={changeset}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var texts = new List<string>();
        foreach (var checkpoint in checkpoints)
        {
            texts.Add((await host.Authoring.GetJson($"entries/{id}/versions/{(string)checkpoint!["id"]!}")).Expect(HttpStatusCode.OK).Json.ToJsonString());
        }
        Assert.Contains(texts, t => t.Contains("A de", StringComparison.Ordinal) && t.Contains("changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateScheduled_treats_an_option_moved_out_of_an_item_the_shared_drafts_removed_alike_in_every_language()
    {
        static JsonObject[] Items(string locale) =>
        [
            Input("a", "A " + locale, options: new JsonArray(Option("o1", "O1 " + locale))),
            Input("b", "B " + locale, options: new JsonArray(Option("o2", "O2 " + locale))),
        ];
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Items("en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Items("nb")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Moves an option");
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en", options: new JsonArray(Option("o2", "O2 en"), Option("o1", "O1 en")))),
        }, changeset)).Expect(HttpStatusCode.OK);
        Assert.Equal(["o2", "o1"], Options(await EntryAsync(host, id, "nb", changeset)));
        await ScheduleAsync(host, changeset);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: Op("remove", "a"))).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["b"], Keys(en));
        Assert.Equal(["b"], Keys(nb));
        Assert.Equal(Options(en), Options(nb));
        if (Options(nb).Contains("o1"))
        {
            Assert.Equal("O1 nb", (string?)FieldsOf(InputAt(nb, "b"))["options"]!.AsArray().Single(o => (string?)o!["key"] == "o1")!["fields"]!["text"]);
        }
        else
        {
            Assert.Contains(updated["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        }

        static List<string?> Options(JsonNode entry) => [.. FieldsOf(InputAt(entry, "b"))["options"]!.AsArray().Select(o => (string?)o!["key"])];
    }

    private static Task<Reply> RemoveEntryWithMoveAsync(AroniaTestHost host, string changeset, string entry, bool move, params string[] parts) =>
        host.Authoring.PostJson($"changesets/{changeset}/entries/{entry}/remove", new JsonObject
        {
            ["parts"] = new JsonArray([.. parts.Select(p => (JsonNode)p)]),
            ["move"] = move,
        });

    private static async Task<string> CreateWithLocalesAsync(AroniaTestHost host, string[] keys, string[] published)
    {
        var inputs = keys.Select(k => Input(k, k.ToUpperInvariant() + " en")).ToArray();
        var id = await CreateAsync(host, "Form", inputs);
        foreach (var (locale, title) in new[] { ("nb", "Skjema"), ("de", "Formular") })
        {
            var other = keys.Select(k => Input(k, k.ToUpperInvariant() + " " + locale)).ToArray();
            (await AddLocaleAsync(host, id, locale, Fields(title, other))).Expect(HttpStatusCode.Created);
        }
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray([.. published.Select(p => (JsonNode)p)]) }))
            .Expect(HttpStatusCode.OK);
        return id;
    }

    /// <summary>
    /// Issue 1160: moving all languages into a changeset, changing one language's items, taking the others out
    /// and adding one back leaves every language in the changeset with the same items. Spec 03, "Layers and
    /// revisions": "leaving every language in the changeset with the same items, order and invariant values except
    /// differences only between published versions".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_and_readding_a_language_in_a_changeset_keeps_the_languages_alike(bool moveOut)
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1160");
        (await AddEntryAsync(host, changeset, id, ["en", "nb", "de"], move: true)).Expect(HttpStatusCode.OK);

        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost" &&
            ((string?)w["message"] ?? "").Contains("'de'", StringComparison.Ordinal));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        var checkpointHoldsDe = false;
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=de&kind=checkpoint&changeset={changeset}"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        foreach (var checkpoint in checkpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}"))
                .Expect(HttpStatusCode.OK).Json.ToJsonString();
            if (read.Contains("A de", StringComparison.Ordinal))
            {
                checkpointHoldsDe = true;
                break;
            }
        }
        Assert.True(checkpointHoldsDe, "a checkpoint of de holds its removed text");

        (await RemoveEntryWithMoveAsync(host, changeset, id, moveOut, "nb", "de")).Expect(HttpStatusCode.OK);
        var added = (await AddEntryAsync(host, changeset, id, ["de"])).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost" &&
            ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
        Assert.Equal("C en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "c"))["label"]);
    }

    [Fact]
    public async Task Adding_nb_back_leaves_de_out_of_the_changeset()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1160 nb");
        (await AddEntryAsync(host, changeset, id, ["en", "nb", "de"], move: true)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await RemoveEntryWithMoveAsync(host, changeset, id, false, "nb", "de")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK);

        Assert.Equal(["c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["c"], Keys(await EntryAsync(host, id, "nb", changeset)));
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts.OfType<JsonObject>(),
            d => (string?)d["locale"] == "de" && (string?)d["changeset"]?["id"] == changeset);
    }

    /// <summary>
    /// Issue 1160: a language entering later receives the item insertion, removal and move, and the invariant
    /// change, of a language already in the changeset. Spec 03, "Layers and revisions".
    /// </summary>
    [Theory]
    [InlineData("insert", "a,c")]
    [InlineData("remove", "")]
    [InlineData("move", "b,a")]
    [InlineData("invariant", "a")]
    public async Task A_change_to_one_language_reaches_who_enters_later(string action, string expected)
    {
        await using var host = await StartThreeLocalesAsync();
        string[] keys = action == "move" ? ["a", "b"] : ["a"];
        var id = await CreateWithLocalesAsync(host, keys, ["en", "nb"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1160 " + action);
        (await AddEntryAsync(host, changeset, id, ["en", "nb", "de"], move: true)).Expect(HttpStatusCode.OK);
        var set = new JsonObject();
        JsonArray? ops = action switch
        {
            "insert" => [new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }],
            "remove" => [new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }],
            "move" => [new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }],
            "invariant" => null,
            _ => throw new InvalidOperationException(),
        };
        if (action == "invariant")
        {
            set = new JsonObject { ["inputs[k:a].name"] = "en-name" };
        }
        (await PatchAsync(host, id, "en", set, changeset, ops)).Expect(HttpStatusCode.OK);
        (await RemoveEntryWithMoveAsync(host, changeset, id, false, "nb", "de")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"])).Expect(HttpStatusCode.OK);

        var expectedKeys = expected.Length == 0 ? Array.Empty<string?>() : expected.Split(',').Select(k => (string?)k).ToArray();
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(expectedKeys, Keys(entry));
            if (action == "invariant")
            {
                Assert.Equal("en-name", (string?)FieldsOf(InputAt(entry, "a"))["name"]);
            }
        }
    }

    [Fact]
    public async Task Two_languages_removed_and_readded_keep_the_languages_alike()
    {
        // Both published.
        await using (var host = await StartLocalesAsync(null, ["en", "nb"], "en"))
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
            var changeset = await CreateChangesetAsync(host, "Issue 1160 two published");
            (await AddEntryAsync(host, changeset, id, ["en", "nb"], move: true)).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryWithMoveAsync(host, changeset, id, false, "nb")).Expect(HttpStatusCode.OK);
            (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK);
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, "nb", changeset)));
        }
        // One published, one never published.
        await using (var host = await StartLocalesAsync(null, ["en", "de"], "en"))
        {
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
            (await AddLocaleAsync(host, id, "de", Fields("Formular", Input("a", "A de")))).Expect(HttpStatusCode.Created);
            var changeset = await CreateChangesetAsync(host, "Issue 1160 two shared");
            (await AddEntryAsync(host, changeset, id, ["en", "de"], move: true)).Expect(HttpStatusCode.OK);
            (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
            (await RemoveEntryWithMoveAsync(host, changeset, id, false, "de")).Expect(HttpStatusCode.OK);
            (await AddEntryAsync(host, changeset, id, ["de"])).Expect(HttpStatusCode.OK);
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, "en", changeset)));
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, "de", changeset)));
        }
    }

    [Fact]
    public async Task All_languages_published_keep_the_changesets_items_alike()
    {
        await using var host = await StartThreeLocalesAsync();
        var id = await CreateWithLocalesAsync(host, ["a"], ["en", "nb", "de"]);
        var changeset = await CreateChangesetAsync(host, "Issue 1160 all published");
        (await AddEntryAsync(host, changeset, id, ["en", "nb", "de"], move: true)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await RemoveEntryWithMoveAsync(host, changeset, id, false, "nb", "de")).Expect(HttpStatusCode.OK);
        (await AddEntryAsync(host, changeset, id, ["de"])).Expect(HttpStatusCode.OK);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.Equal(["c"], Keys(await EntryAsync(host, id, locale, changeset)));
        }
    }

    /// <summary>
    /// An item published after the changeset's draft was edited isn't an item that the draft removed. A language
    /// that enters the changeset leaves it alone in the live languages that nobody asked to change.
    /// </summary>
    [Theory]
    [InlineData("label")]
    [InlineData("insert")]
    [InlineData("neverPublished")]
    public async Task A_language_entering_later_removes_no_item_published_since(string draft)
    {
        await using var host = await StartThreeLocalesAsync();
        string[] published = draft == "neverPublished" ? ["en", "nb"] : ["en", "nb", "de"];
        var id = await CreateWithLocalesAsync(host, ["a"], published);
        var changeset = await CreateChangesetAsync(host, "Edited before");
        switch (draft)
        {
            case "label":
                (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Changed en" }, changeset)).Expect(HttpStatusCode.OK);
                break;
            case "insert":
                (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
                    new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
                (await RemoveEntryAsync(host, changeset, id, "nb", "de")).Expect(HttpStatusCode.OK);
                break;
            default:
                (await AddEntryAsync(host, changeset, id, ["de"])).Expect(HttpStatusCode.OK);
                break;
        }

        // c is published outside the changeset in every live language but nb, where it has no text yet.
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        if (published.Contains("de"))
        {
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:c].label"] = "C de" })).Expect(HttpStatusCode.OK);
        }
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray([.. published.Where(l => l != "nb").Select(l => (JsonNode)l)]) }))
            .Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["nb"], from: "published")).Expect(HttpStatusCode.OK).Json;

        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var untouched = await EntryAsync(host, id, draft == "neverPublished" ? "en" : "de", changeset);
        Assert.Equal(draft == "insert" ? ["a", "b", "c"] : ["a", "c"], Keys(untouched));
        Assert.Equal(draft == "neverPublished" ? "C en" : "C de", (string?)FieldsOf(InputAt(untouched, "c"))["label"]);
        Assert.Equal(draft == "insert" ? ["a", "b"] : ["a"], Keys(await EntryAsync(host, id, "nb", changeset)));
    }

    /// <summary>
    /// Issue 1161: nb's shared draft has nothing that the changeset lacks, but an item that en's shared draft brings back
    /// comes back in nb too. So nb's shared draft is taken: the result names it, and it is discarded.
    /// </summary>
    [Fact]
    public async Task A_language_that_only_gets_an_item_back_is_taken_by_updateScheduled()
    {
        await using var host = await StartLocalesAsync(null, ["en", "nb"], "en");
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Brought back");
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "New nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "New nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "New en" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);

        var updated = (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject())).Expect(HttpStatusCode.OK).Json;

        var taken = updated["taken"]!.AsArray().Select(t => $"{t!["locale"]}: {t["fields"]!.ToJsonString()} {t["replaced"]!.ToJsonString()}").Order();
        Assert.Equal(["en: [\"inputs\"] [\"inputs\"]", "nb: [\"inputs\"] [\"inputs\"]"], taken);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("New nb", (string?)FieldsOf(InputAt(nb, "b"))["label"]);
        var drafts = (await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.DoesNotContain(drafts, d => d!["changeset"] is null);
    }
}
