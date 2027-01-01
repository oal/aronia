using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Matched lists in publishing, changesets and sync (issue 826 part 3b): rule 12's incomplete language and its fix,
/// rule 13 carrying after a publish, languages entering a changeset later, rule 14's approvals, rule 16's sync, and
/// carried-only drafts of languages that have ended.
/// </summary>
public sealed class MatchedListPublishingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string At(AroniaTestHost host, TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");

    private static JsonObject Input(string key, string? label, string? name = null, JsonArray? options = null, JsonArray? choices = null,
        JsonArray? fixedOptions = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["fixedOptions"] = fixedOptions ?? new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
        },
    };

    private static JsonObject Option(string key, string? value, string? text, JsonObject? child = null) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text, ["options"] = new JsonArray(), ["child"] = child },
    };

    private static JsonObject Choice(string key, string? value, string? text) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Note(string key, string? text, string? code) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = code },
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

    private static async Task<JsonArray> DraftsAsync(AroniaTestHost host, string entry)
    {
        return (await host.Authoring.GetJson($"entries/{entry}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
    }

    private static async Task<string> CreateChangesetAsync(AroniaTestHost host, string title) =>
        (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created).Json["id"]!;

    private static JsonArray Inputs(JsonNode entry) => entry["fields"]!["inputs"]!.AsArray();

    private static List<string?> Keys(JsonNode entry) => [.. Inputs(entry).Select(i => (string?)i!["key"])];

    private static JsonObject InputAt(JsonNode entry, string key) =>
        Inputs(entry).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static JsonObject FieldsOf(JsonObject item) => item["fields"]!.AsObject();

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry, JsonObject? body = null) =>
        host.Authoring.PostJson($"entries/{entry}/publish", body);

    private static Task<Reply> SetUntilAsync(AroniaTestHost host, string entry, string? until, IReadOnlyList<string>? locales = null, string? changeset = null)
    {
        var body = new JsonObject { ["publishUntil"] = until };
        if (locales is not null)
        {
            body["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]);
        }
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        else
        {
            body["target"] = "shared";
        }
        return host.Authoring.PostJson($"entries/{entry}/publish-until", body);
    }

    private static Task<int> RunDueAsync(AroniaTestHost host) =>
        host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    private static async Task<bool> LiveAsync(AroniaTestHost host, string entry, string locale) =>
        await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = $2", Guid.Parse(entry), locale) > 0;

    private static async Task<JsonObject> FormWithBothPublishedAsync(AroniaTestHost host, params JsonObject[] inputs)
    {
        var nbInputs = inputs.Select(item =>
        {
            var copy = (JsonObject)item.DeepClone();
            copy["fields"]!["label"] = "nb " + (string?)copy["fields"]!["label"];
            return copy;
        }).ToArray();
        var id = await CreateAsync(host, "Form", inputs);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", nbInputs), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        return new JsonObject { ["id"] = id };
    }

    [Fact]
    public async Task Rule_13_a_changeset_publish_applies_only_the_item_difference_to_the_shared_draft_of_a_language_left_out()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        // nb exists only in the shared drafts, so rule 4 skips it in the changeset.
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);

        var changeset = await CreateChangesetAsync(host, "Add b");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.DoesNotContain((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is JsonObject);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("inv-a", (string?)FieldsOf(InputAt(nb, "a"))["name"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal("inv-b", (string?)FieldsOf(InputAt(nb, "b"))["name"]);
        // en published the item, nb only got it in its shared draft.
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.False(await LiveAsync(host, id, "nb"));
    }

    [Fact]
    public async Task Rule_13_a_text_only_publish_carries_nothing_and_gives_no_empty_draft()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        Assert.DoesNotContain((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en, edited" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
        Assert.Equal("nb A en", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);
    }

    [Fact]
    public async Task Rule_13_a_removal_carried_by_a_publish_checkpoints_and_warns_the_left_out_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Remove a");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal) &&
            ((string?)w["message"] ?? "").Contains("checkpoint", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Inputs(await EntryAsync(host, id, "nb")));
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var found = false;
        foreach (var checkpoint in checkpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}"))
                .Expect(HttpStatusCode.OK).Json.ToJsonString();
            if (read.Contains("A nb", StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        Assert.True(found, "a checkpoint of nb holds its removed text");
    }

    [Fact]
    public async Task Rule_13_other_changesets_keep_their_own_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);

        var first = await CreateChangesetAsync(host, "First");
        var second = await CreateChangesetAsync(host, "Second");
        (await PatchAsync(host, id, "en", new JsonObject(), first, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Second nb" }, second)).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK);
        // The second changeset's nb draft is untouched: its text stays and it stays in the second changeset.
        var secondNb = await EntryAsync(host, id, "nb", second);
        Assert.Equal("Second nb", (string?)FieldsOf(InputAt(secondNb, "a"))["label"]);
        var sharedNb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(sharedNb));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(sharedNb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(sharedNb, "b"))["label"]);
    }

    [Fact]
    public async Task Rule_13_a_scheduled_changeset_carries_to_the_shared_draft_when_it_is_due()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Scheduled add");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Null((string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "b"))["label"]);
    }

    [Fact]
    public async Task Rule_12_an_incomplete_language_stops_the_changeset_and_offers_removeEntry_with_parts()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Add b");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);

        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        var problem = validation["problem"]!.AsObject();
        Assert.Equal("requiredMissing", (string?)problem["reason"]);
        Assert.Equal("changesets.removeEntry", (string?)problem["fix"]!["operation"]);
        Assert.Equal(changeset, (string?)problem["fix"]!["input"]!["changeset"]);
        Assert.Equal(id, (string?)problem["fix"]!["input"]!["entry"]);
        Assert.Equal(["nb"], problem["fix"]!["input"]!["parts"]!.AsArray().Select(p => (string?)p));

        var refused = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Equal("changesets.removeEntry", (string?)refused["fix"]!["operation"]);
        Assert.Equal(["nb"], refused["fix"]!["input"]!["parts"]!.AsArray().Select(p => (string?)p));

        // The fix moves the draft to the shared one, so nothing is lost. The changeset then publishes en.
        Assert.True((bool)refused["fix"]!["input"]!["move"]!);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("nb"), ["move"] = true }))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Rule_1_a_write_from_shared_carries_the_changesets_difference_into_the_entering_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        // nb exists only in the shared drafts and is never published.
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);

        var changeset = await CreateChangesetAsync(host, "Enter nb alone");
        // en gains b in the changeset; nb stays only in the shared drafts, so rule 4 skips it.
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        // A text write to nb in the changeset forks its shared draft into the changeset alone: it takes en's items.
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb edited" }, changeset))
            .Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb edited", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal("inv-b", (string?)FieldsOf(InputAt(nb, "b"))["name"]);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", changeset)));
        // Its shared draft stays as it was.
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Rule_1_addEntry_of_one_shared_draft_language_carries_the_changesets_difference_into_it()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Add nb");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject
        {
            ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);

        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal("inv-b", (string?)FieldsOf(InputAt(nb, "b"))["name"]);
    }

    [Fact]
    public async Task A_carried_only_draft_does_not_bring_back_a_language_that_has_ended()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, id, until, ["nb"])).Expect(HttpStatusCode.OK);

        // en changes an invariant value in the shared drafts after nb's end time, and the whole entry publishes.
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, id, "nb"));
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" })).Expect(HttpStatusCode.OK);
        var published = (await PublishAsync(host, id)).Expect(HttpStatusCode.OK).Json;
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal) &&
            ((string?)w["message"] ?? "").Contains("the language is left out", StringComparison.Ordinal));
        // The carried-only nb draft is kept.
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task A_draft_someone_wrote_in_publishes_even_when_the_language_has_ended()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, id, until, ["nb"])).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, id, "nb"));

        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb written" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, id, "nb"));
        Assert.Equal("A nb written", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);
    }

    [Fact]
    public async Task A_carried_only_changeset_draft_does_not_bring_back_a_language_that_has_ended()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, id, until, ["nb"])).Expect(HttpStatusCode.OK);

        var changeset = await CreateChangesetAsync(host, "Invariant edit");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" }, changeset)).Expect(HttpStatusCode.OK);
        var nbInChangeset = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("inv-a2", (string?)FieldsOf(InputAt(nbInChangeset, "a"))["name"]);

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, id, "nb"));
        // Publishing the changeset now leaves nb out and warns.
        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        // The carried-only draft survives as nb's shared draft.
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task A_child_moved_into_an_invariant_component_list_and_the_matched_list_keeps_its_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en", options: new JsonArray(
            Option("k1", "v1", "K1", Option("k2", "v2", "K2 en")))));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb", options: new JsonArray(
            Option("k1", "v1", "K1", Option("k2", "v2", "K2 nb"))))), "en")).Expect(HttpStatusCode.Created);

        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = new JsonArray(Option("k2", "v2", "K2 en")),
            ["inputs[k:a].fixedOptions"] = new JsonArray(Option("k1", "v1", "K1")),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var nb = await EntryAsync(host, id, "nb");
        var fields = FieldsOf(InputAt(nb, "a"));
        Assert.Equal(["k2"], fields["options"]!.AsArray().Select(o => (string?)o!["key"]));
        Assert.Equal("K2 nb", (string?)fields["options"]![0]!["fields"]!["text"]);
        Assert.Equal(["k1"], fields["fixedOptions"]!.AsArray().Select(o => (string?)o!["key"]));
    }

    [Fact]
    public async Task Moving_a_choice_with_an_unknown_field_into_an_invariant_list_warns_and_checkpoints()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en", choices: new JsonArray(Choice("c1", "cv1", "C en"))));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb", choices: new JsonArray(Choice("c1", "cv1", "C en")))), "en"))
            .Expect(HttpStatusCode.Created);

        // A stored field the model no longer has, in nb's choice.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var drafts = await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct);
            var nbDraft = drafts.Single(d => d.Locale == "nb");
            var data = (JsonObject)nbDraft.Data.DeepClone();
            data["inputs"]![0]!["fields"]!["choices"]![0]!["fields"]!["obsolete"] = "stored value";
            await session.Content.SaveDraftAsync(nbDraft with { Data = data }, Ct);
            await session.CommitAsync(Ct);
        }

        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].choices"] = new JsonArray(),
            ["inputs[k:a].fixed"] = new JsonArray(Choice("c1", "cv1", "C en")),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.Empty(FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["choices"]!.AsArray());
        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var found = false;
        foreach (var checkpoint in checkpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}"))
                .Expect(HttpStatusCode.OK).Json.ToJsonString();
            if (read.Contains("stored value", StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        Assert.True(found, "a checkpoint of nb holds the unknown field's value");
    }

    [Fact]
    public async Task Rule_13_a_direct_publish_carries_to_a_left_out_language_without_a_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        // A shared write carries b to nb's shared draft; removing that draft leaves nb published with only a.
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            await session.Content.DeleteDraftAsync(Guid.Parse(id), "nb", null, Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));

        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("nb A en", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task Rule_13_a_plan_that_publishes_carries_to_a_left_out_language()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);

        var plan = new JsonObject
        {
            ["version"] = 1,
            ["changeset"] = new JsonObject { ["title"] = "Plan adds b" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["set"] = id,
                ["locale"] = "en",
                ["fields"] = new JsonObject
                {
                    ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en")),
                },
            }),
            ["publish"] = true,
        };
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
    }

    [Fact]
    public async Task A_carried_only_changeset_draft_is_left_out_by_the_due_worker_and_kept()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var until = At(host, TimeSpan.FromHours(1));
        (await SetUntilAsync(host, id, until, ["nb"])).Expect(HttpStatusCode.OK);

        var changeset = await CreateChangesetAsync(host, "Due after nb ends");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) }))
            .Expect(HttpStatusCode.OK);
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)validation["valid"]!, validation.ToJsonString());

        host.Clock.Advance(TimeSpan.FromHours(3));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1", Guid.Parse(changeset)));
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Equal("inv-a2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en"), "a"))["name"]);
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task A_carried_only_draft_does_not_bring_back_a_language_unpublished_by_hand()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        Assert.False(await LiveAsync(host, id, "nb"));

        // The shared write carries the invariant change into nb's empty draft, which is now carried-only.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" })).Expect(HttpStatusCode.OK);
        var published = (await PublishAsync(host, id)).Expect(HttpStatusCode.OK).Json;
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_never_live_carried_language_publishes_with_the_entrys_first_publish()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using (var session = await storage.BeginAsync(Ct))
        {
            var nbDraft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
            await session.Content.SaveDraftAsync(nbDraft with { CarriedOnly = true }, Ct);
            await session.CommitAsync(Ct);
        }

        var published = (await PublishAsync(host, id)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(published["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.True(await LiveAsync(host, id, "nb"));
    }

    private static Task<Reply> UpdateScheduledAsync(AroniaTestHost host, string changeset) =>
        host.Authoring.PostJson($"changesets/{changeset}/update-scheduled");

    private static async Task<string> PublishedTwoLanguageFormAsync(AroniaTestHost host)
    {
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        return id;
    }

    private static async Task ChangeSharedItemsAsync(AroniaTestHost host, string id)
    {
        // Add c, move it before a and remove b in the shared drafts; matched carry keeps both languages in step.
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") },
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "c", ["before"] = "a" },
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:c].label"] = "C nb" })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UpdateScheduled_takes_in_every_language_with_a_shared_draft_together()
    {
        await using var host = await Hosts.StartAsync();
        var id = await PublishedTwoLanguageFormAsync(host);
        var changeset = await CreateChangesetAsync(host, "One language");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Campaign en" }, changeset))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);

        await ChangeSharedItemsAsync(host, id);
        var result = (await UpdateScheduledAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.Contains(result["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languagesEntered" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.DoesNotContain(result["warnings"]!.AsArray(), w => (string?)w!["code"] == "localeLeftOut");

        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["c", "a"], Keys(en));
        Assert.Equal(["c", "a"], Keys(nb));
        Assert.Equal("Campaign en", (string?)FieldsOf(InputAt(en, "a"))["label"]);
        Assert.Equal("C en", (string?)FieldsOf(InputAt(en, "c"))["label"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("C nb", (string?)FieldsOf(InputAt(nb, "c"))["label"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateScheduled_brings_an_item_removed_in_a_never_published_language_back_only_for_a_change_beyond_its_texts(bool sharedEdit)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        foreach (var locale in new[] { "nb", "de" })
        {
            (await AddLocaleAsync(host, id, locale, Fields("Form", Input("a", "A " + locale), Input("b", "B " + locale)), "en")).Expect(HttpStatusCode.Created);
        }
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "nb") })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Item removed in German");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("en", "nb") }))
            .Expect(HttpStatusCode.OK);
        if (sharedEdit)
        {
            (await PatchAsync(host, id, "de", new JsonObject { ["inputs[k:a].name"] = "inv-shared" })).Expect(HttpStatusCode.OK);
        }

        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);
        (await UpdateScheduledAsync(host, changeset)).Expect(HttpStatusCode.OK);
        string[] expected = sharedEdit ? ["a", "b"] : ["b"];
        Assert.Equal(expected, Keys(await EntryAsync(host, id, "de", changeset)));

        host.Clock.Advance(TimeSpan.FromHours(2));
        await RunDueAsync(host);
        foreach (var locale in new[] { "en", "nb", "de" })
        {
            Assert.True(await LiveAsync(host, id, locale));
            var versions = (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=published&limit=1")).Expect(HttpStatusCode.OK).Json;
            var entry = (await host.Authoring.GetJson($"entries/{id}/versions/{versions["items"]![0]!["id"]}")).Expect(HttpStatusCode.OK).Json;
            // en and nb were taken out of the changeset, so they keep the item whatever de does.
            string[] keys = locale == "de" ? expected : ["a", "b"];
            Assert.Equal(keys, Keys(entry).Order(StringComparer.Ordinal));
            Assert.All(keys, key => Assert.Equal($"{key.ToUpperInvariant()} {locale}", (string?)FieldsOf(InputAt(entry, key))["label"]));
        }
    }

    [Fact]
    public async Task UpdateScheduled_keeps_both_drafted_languages_alike()
    {
        await using var host = await Hosts.StartAsync();
        var id = await PublishedTwoLanguageFormAsync(host);
        var changeset = await CreateChangesetAsync(host, "Both languages");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Campaign en" }, changeset))
            .Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Campaign nb" }, changeset))
            .Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);

        await ChangeSharedItemsAsync(host, id);
        var result = (await UpdateScheduledAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        Assert.DoesNotContain(result["warnings"]!.AsArray(), w => (string?)w!["code"] == "localeLeftOut");

        foreach (var locale in new[] { "en", "nb" })
        {
            var entry = await EntryAsync(host, id, locale, changeset);
            Assert.Equal(["c", "a"], Keys(entry));
            Assert.Equal(locale == "en" ? "Campaign en" : "Campaign nb", (string?)FieldsOf(InputAt(entry, "a"))["label"]);
            Assert.Equal(locale == "en" ? "C en" : "C nb", (string?)FieldsOf(InputAt(entry, "c"))["label"]);
        }

        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.True(await RunDueAsync(host) >= 1);
        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal(["c", "a"], Keys(await EntryAsync(host, id, locale)));
        }
    }


    private static async Task<string> SharedOnlyTwoLanguageFormAsync(AroniaTestHost host, params JsonObject[] enInputs)
    {
        var nbInputs = enInputs.Select(item =>
        {
            var copy = (JsonObject)item.DeepClone();
            copy["fields"]!["label"] = "nb " + (string?)copy["fields"]!["label"];
            return copy;
        }).ToArray();
        var id = await CreateAsync(host, "Form", enInputs);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", nbInputs))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        return id;
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("move")]
    [InlineData("remove")]
    [InlineData("invariant")]
    public async Task Rule_7_a_changeset_item_change_needs_the_right_to_every_language_even_one_only_in_shared_drafts(string kind)
    {
        const string Limited = "limited@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
        });
        var id = await SharedOnlyTwoLanguageFormAsync(host, Input("a", "A en"), Input("b", "B en"));
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited",
            ["content:read", "content:write", "content:publish"], Ct));
        var changeset = await CreateChangesetAsync(host, "Limited item change");
        JsonObject Body() => kind switch
        {
            "insert" => new JsonObject
            {
                ["locale"] = "en", ["changeset"] = changeset,
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }),
            },
            "move" => new JsonObject
            {
                ["locale"] = "en", ["changeset"] = changeset,
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }),
            },
            "remove" => new JsonObject
            {
                ["locale"] = "en", ["changeset"] = changeset,
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
            },
            _ => new JsonObject
            {
                ["locale"] = "en", ["changeset"] = changeset,
                ["set"] = new JsonObject { ["inputs[k:a].name"] = "inv-a2" },
            },
        };

        foreach (var dry in new[] { true, false })
        {
            var refused = (await limited.PatchJson($"entries/{id}" + (dry ? "?dryRun=true" : ""), Body()))
                .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            Assert.Contains("'nb'", (string?)refused["detail"]);
            Assert.Contains("matched list", (string?)refused["detail"]);
        }
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(id), Guid.Parse(changeset)));

        // Someone with the right to every language makes the change; its publish carries it to nb's shared draft.
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Rule_7_a_publish_warns_but_never_refuses_an_edit_lease_on_a_carried_language()
    {
        const string Kari = "kari@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = "true",
        });
        var id = await SharedOnlyTwoLanguageFormAsync(host, Input("a", "A en"));
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK);
        var oldRevision = (long)(await EntryAsync(host, id, "nb"))["sys"]!["revision"]!;

        var changeset = await CreateChangesetAsync(host, "Lease on nb");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Expect(HttpStatusCode.OK).Json;
        var leaseWarning = Assert.Single(published["warnings"]!.AsArray(), w => (string?)w!["code"] == "leasedBy")!;
        Assert.Contains("'nb'", (string?)leaseWarning["message"]);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Null((string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "b"))["label"]);

        // The lease holder saving with the older base gets the ordinary field conflict.
        var conflict = (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["baseRevision"] = oldRevision,
            ["set"] = new JsonObject { ["inputs[k:a].label"] = "Kari nb" },
        })).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("inputs", (string?)Assert.Single(conflict["fields"]!.AsArray())!["field"]);
    }

    [Fact]
    public async Task Rule_7_a_publish_of_allowed_items_asks_no_more_rights_for_the_carried_language()
    {
        const string Limited = "limited@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
        });
        var id = await SharedOnlyTwoLanguageFormAsync(host, Input("a", "A en"));
        var changeset = await CreateChangesetAsync(host, "Publish allowed item");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited",
            ["content:read", "content:write", "content:publish"], Ct));

        (await limited.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Rule_13_a_language_taken_down_by_the_same_publish_gets_the_carry_as_a_carried_only_draft()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Unpublish nb and add b");
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["changeset"] = changeset, ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("nb A en", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = 'nb' AND carried_only", Guid.Parse(id)));
        // Publishing the whole entry keeps nb down: its draft is carried only.
        var whole = (await PublishAsync(host, id)).Expect(HttpStatusCode.OK).Json;
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Contains(whole["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");
    }

    [Fact]
    public async Task Rule_13_carries_the_published_change_to_a_language_whose_carried_only_draft_was_skipped()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Add b in en");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        // nb is unpublished, then someone adds c to its shared draft: the changeset has b, shared has c.
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C nb") }))).Expect(HttpStatusCode.OK);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.False(await LiveAsync(host, id, "nb"));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b", "c"], Keys(nb));
        Assert.Equal("nb A en", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
        Assert.Equal("C nb", (string?)FieldsOf(InputAt(nb, "c"))["label"]);
    }

    [Fact]
    public async Task UpdateScheduled_keeps_a_merged_draft_carried_only_when_both_are()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Carried only through update");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" }, changeset))
            .Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) }))
            .Expect(HttpStatusCode.OK);

        // A shared write creates the shared drafts: en is written by the editor, nb only carried to.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a3" })).Expect(HttpStatusCode.OK);
        var updated = (await UpdateScheduledAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)updated["updated"]!);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb' AND carried_only",
            Guid.Parse(id), Guid.Parse(changeset)));

        host.Clock.Advance(TimeSpan.FromHours(3));
        await RunDueAsync(host);
        Assert.Equal("published", (string?)await Database.ScalarTextAsync(host,
            "SELECT state FROM aronia.changesets WHERE id = $1", Guid.Parse(changeset)));
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Equal("inv-a3", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en"), "a"))["name"]);
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task Rule_13_another_scheduled_changesets_languageNotLive_warning_does_not_leak_into_an_unrelated_publish()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Ends before its publish");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" }, changeset))
            .Expect(HttpStatusCode.OK);
        var scheduled = (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(2)) }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Contains(scheduled["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");

        // Validating the changeset itself reports that its nb draft will be left out.
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(validation["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");

        // Publishing an unrelated entry must not show the other scheduled changeset's warning.
        var other = await CreateAsync(host, "Other", Input("a", "Other en"));
        var published = (await PublishAsync(host, other)).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(published["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");
        // The same when the unrelated entry is published from its own changeset.
        var otherChangeset = await CreateChangesetAsync(host, "Other changeset");
        (await PatchAsync(host, other, "en", new JsonObject { ["inputs[k:a].label"] = "Other edited" }, otherChangeset))
            .Expect(HttpStatusCode.OK);
        var otherPublished = (await host.Authoring.PostJson($"changesets/{otherChangeset}/publish"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(otherPublished["warnings"]!.AsArray(), w => (string?)w!["code"] == "languageNotLive");
    }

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

    private static Task<Reply> UpdateScheduledLocalesAsync(AroniaTestHost host, string changeset, IReadOnlyList<string> locales) =>
        host.Authoring.PostJson($"changesets/{changeset}/update-scheduled", new JsonObject
        {
            ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]),
        });

    [Fact]
    public async Task AddEntry_from_shared_keeps_the_entering_drafts_items()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Add en from shared");

        (await AddEntryAsync(host, changeset, id, ["en"])).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal("X en", (string?)FieldsOf(InputAt(en, "x"))["label"]);
    }

    [Fact]
    public async Task AddEntry_with_move_from_shared_keeps_the_entering_drafts_items_and_texts()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Move en from shared");

        (await AddEntryAsync(host, changeset, id, ["en"], move: true)).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal("X en", (string?)FieldsOf(InputAt(en, "x"))["label"]);
    }

    [Fact]
    public async Task AddEntry_with_move_keeps_the_removal_and_invariant_change_of_the_entering_draft()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form",
            Input("a", "A en", "inv-a"), Input("d", "D en", "inv-d"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb", "inv-a"), Input("d", "D nb", "inv-d")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);

        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a-changed" }, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "d" }))).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Move en with changes");
        (await AddEntryAsync(host, changeset, id, ["en"], move: true)).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en", changeset);
        Assert.Equal(["a"], Keys(en));
        Assert.Equal("A en", (string?)FieldsOf(InputAt(en, "a"))["label"]);
        Assert.Equal("inv-a-changed", (string?)FieldsOf(InputAt(en, "a"))["name"]);
    }

    [Fact]
    public async Task AddEntry_from_shared_carries_its_item_change_to_the_changesets_other_draft()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Both languages");
        (await PatchAsync(host, id, "nb", new JsonObject { ["summary"] = "Scheduled nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);

        (await AddEntryAsync(host, changeset, id, ["en"])).Expect(HttpStatusCode.OK);

        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Equal("X en", (string?)FieldsOf(InputAt(en, "x"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "x"))["label"]);
    }

    [Fact]
    public async Task Publish_with_other_entries_leaves_an_ended_carried_only_language_out()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        Assert.False(await LiveAsync(host, id, "nb"));
        // The invariant edit carries into nb's shell as a carried-only draft.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" })).Expect(HttpStatusCode.OK);

        var other = await CreateAsync(host, "Other", Input("a", "Other en"));
        var published = (await PublishAsync(host, other, new JsonObject { ["with"] = new JsonArray(id) }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True(await LiveAsync(host, other, "en"));
        Assert.True(await LiveAsync(host, id, "en"));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdateScheduled_taken_in_language_is_the_source_for_its_new_item()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Update one language");
        (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "Scheduled en" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Note("x", "X nb", "code-x") }))).Expect(HttpStatusCode.OK);

        var updated = (await UpdateScheduledLocalesAsync(host, changeset, ["nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)updated["updated"]!);
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Null((string?)FieldsOf(InputAt(en, "x"))["text"]);
        Assert.Equal("code-x", (string?)FieldsOf(InputAt(en, "x"))["code"]);
        Assert.Equal("X nb", (string?)FieldsOf(InputAt(nb, "x"))["text"]);
    }

    [Fact]
    public async Task A_publish_carry_gets_its_own_revision_after_the_publishs()
    {
        await using var host = await Hosts.StartAsync();
        var id = await SharedOnlyTwoLanguageFormAsync(host, Input("a", "A en"));
        var changeset = await CreateChangesetAsync(host, "Carry to shared");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var enRevision = await Database.ScalarAsync(host,
            "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'en'", Guid.Parse(id));
        var nbRevision = await Database.ScalarAsync(host,
            "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(id));
        Assert.True(nbRevision > enRevision, $"carry revision {nbRevision} should be after the publish's {enRevision}");
        Assert.Equal(nbRevision, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT max((payload ->> 'revision')::bigint) FROM aronia.events WHERE entry_id = $1::uuid AND type = 'entry.draftSaved' AND payload ->> 'locale' = 'nb'",
            "SELECT max(CAST(json_extract(payload, '$.revision') AS INTEGER)) FROM events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND json_extract(payload, '$.locale') = 'nb'"),
            Guid.Parse(id)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Validate_leaves_out_a_carried_only_language_that_has_ended()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);

        var validation = (await host.Authoring.PostJson($"entries/{id}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)validation["valid"]!, validation.ToJsonString());
    }

    [Fact]
    public async Task A_changeset_with_only_a_skipped_carried_only_draft_gives_nothing_to_shared_drafts()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Only skipped nb");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await RunDueAsync(host));
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject
        {
            ["parts"] = new JsonArray("en"),
        })).Expect(HttpStatusCode.OK);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" &&
            ((string?)w["message"] ?? "").Contains("the language is left out", StringComparison.Ordinal));
        Assert.False(await LiveAsync(host, id, "nb"));
        // Nothing was published, so the carried-only draft's item is in no shared draft.
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Contains((await DraftsAsync(host, id)).OfType<JsonObject>(), d => (string?)d["locale"] == "nb" && d["changeset"] is null);
    }

    [Fact]
    public async Task Moving_a_shared_draft_into_a_changeset_moves_every_shared_draft_together()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:x].label"] = "X nb" })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Move en");

        var moved = (await AddEntryAsync(host, changeset, id, ["en"], move: true)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(moved["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languagesEntered" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));

        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Equal("X en", (string?)FieldsOf(InputAt(en, "x"))["label"]);
        Assert.Equal("X nb", (string?)FieldsOf(InputAt(nb, "x"))["label"]);
        Assert.DoesNotContain((await DraftsAsync(host, id)).OfType<JsonObject>(), d => d["changeset"] is null && (string?)d["locale"] is "en" or "nb");
    }

    [Fact]
    public async Task UpdateScheduled_takes_every_shared_draft_together()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Update shared");
        (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "Scheduled en" }, changeset)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["summary"] = "Scheduled nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
            .Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:x].label"] = "X nb" })).Expect(HttpStatusCode.OK);

        var result = (await UpdateScheduledAsync(host, changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)result["updated"]!);
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Equal("X en", (string?)FieldsOf(InputAt(en, "x"))["label"]);
        Assert.Equal("X nb", (string?)FieldsOf(InputAt(nb, "x"))["label"]);
        // Both languages moved into the changeset, so no shared draft is left behind with an empty item.
        Assert.DoesNotContain((await DraftsAsync(host, id)).OfType<JsonObject>(), d => d["changeset"] is null);
    }

    private static async Task DiscardSharedAsync(AroniaTestHost host, string entry, string? locale = null)
    {
        var body = new JsonObject { ["target"] = "shared" };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        (await host.Authoring.PostJson($"entries/{entry}/drafts/discard", body)).Expect(HttpStatusCode.OK);
    }

    private static async Task DeleteSharedDraftAsync(AroniaTestHost host, string entry, string locale)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        await session.Content.DeleteDraftAsync(Guid.Parse(entry), locale, null, Ct);
        await session.CommitAsync(Ct);
    }

    /// <summary>Live en and nb with different items: en [a, b], nb [a, z], no shared drafts.</summary>
    private static async Task<string> LiveFormWithDifferentItemsAsync(AroniaTestHost host)
    {
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb")), "en"))
            .Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" },
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("z", "Z nb") }))).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await DeleteSharedDraftAsync(host, id, "en");
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "z"], Keys(await EntryAsync(host, id, "nb")));
        return id;
    }

    [Fact]
    public async Task Rule_1_addEntry_from_shared_brings_every_language_with_a_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en 2" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb 2" })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Add en from shared");

        var added = (await AddEntryAsync(host, changeset, id, ["en"])).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(added["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languagesEntered" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.Equal("A en 2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "en", changeset), "a"))["label"]);
        Assert.Equal("A nb 2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["label"]);
    }

    [Fact]
    public async Task Rule_1_a_limited_actor_adding_one_shared_draft_is_refused_naming_the_languages_that_come_along()
    {
        const string Limited = "limited@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
        });
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en 2" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb 2" })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Limited add");
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited",
            ["content:read", "content:write"], Ct));

        foreach (var dry in new[] { true, false })
        {
            var refused = (await limited.PostJson($"changesets/{changeset}/entries" + (dry ? "?dryRun=true" : ""), new JsonObject
            {
                ["entry"] = id, ["from"] = "shared", ["parts"] = new JsonArray("en"),
            })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
            Assert.Contains("'nb'", (string?)refused["detail"]);
            Assert.Contains("matched list", (string?)refused["detail"]);
        }
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(id), Guid.Parse(changeset)));
        Assert.Equal("A nb 2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);

        (await AddEntryAsync(host, changeset, id, ["en"])).Expect(HttpStatusCode.OK);
        Assert.Equal("A nb 2", (string?)FieldsOf(InputAt(await EntryAsync(host, id, "nb", changeset), "a"))["label"]);
    }

    [Fact]
    public async Task Rule_2_adding_a_language_with_only_a_title_change_or_from_published_leaves_another_live_language_alone()
    {
        await using var host = await Hosts.StartAsync();
        var id = await LiveFormWithDifferentItemsAsync(host);
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Edited form" })).Expect(HttpStatusCode.OK);

        var first = await CreateChangesetAsync(host, "Title change only");
        var added = (await AddEntryAsync(host, first, id, ["en"])).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "languagesEntered");
        Assert.Equal(["a", "z"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", first)));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", Guid.Parse(id), Guid.Parse(first)));

        var second = await CreateChangesetAsync(host, "From published");
        (await AddEntryAsync(host, second, id, ["en"], from: "published")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "z"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en", second)));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", Guid.Parse(id), Guid.Parse(second)));
    }

    [Fact]
    public async Task Rule_3_a_write_to_an_unpublished_shared_language_and_addEntry_give_the_same_result()
    {
        async Task<(string EnKeys, string NbKeys, string? EnA, string? NbA, string? NbX)> RunAsync(bool useAddEntry)
        {
            await using var host = await Hosts.StartAsync();
            var id = await CreateAsync(host, "Form", Input("a", "A en"));
            (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
            (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("x", "X nb"))))
                .Expect(HttpStatusCode.Created);
            await DeleteSharedDraftAsync(host, id, "en");
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
            Assert.Equal(["a", "x"], Keys(await EntryAsync(host, id, "nb")));
            var changeset = await CreateChangesetAsync(host, useAddEntry ? "Add nb" : "Write nb");
            if (useAddEntry)
            {
                (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Edited nb" })).Expect(HttpStatusCode.OK);
                (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK);
            }
            else
            {
                (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Edited nb" }, changeset)).Expect(HttpStatusCode.OK);
            }
            var en = await EntryAsync(host, id, "en", changeset);
            var nb = await EntryAsync(host, id, "nb", changeset);
            return (string.Join(",", Keys(en)), string.Join(",", Keys(nb)), (string?)FieldsOf(InputAt(en, "a"))["label"], (string?)FieldsOf(InputAt(nb, "a"))["label"],
                (string?)FieldsOf(InputAt(nb, "x"))["label"]);
        }

        var written = await RunAsync(false);
        var added = await RunAsync(true);
        Assert.Equal(written, added);
        Assert.Equal("a,x", written.EnKeys);
        Assert.Equal("a,x", written.NbKeys);
        Assert.Equal("A en", written.EnA);
        Assert.Equal("A nb", written.NbA);
        Assert.Equal("X nb", written.NbX);
    }

    [Fact]
    public async Task Rule_3_carries_each_sides_item_difference_into_the_other_when_a_shared_language_enters()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");

        var changeset = await CreateChangesetAsync(host, "Both add");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X nb") }))).Expect(HttpStatusCode.OK);

        var added = (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(added["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b", "x"], Keys(en));
        Assert.Equal(["a", "b", "x"], Keys(nb));
        Assert.Equal("A en", (string?)FieldsOf(InputAt(en, "a"))["label"]);
        Assert.Equal("B en", (string?)FieldsOf(InputAt(en, "b"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(en, "x"))["label"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("X nb", (string?)FieldsOf(InputAt(nb, "x"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(nb, "b"))["label"]);
    }

    [Fact]
    public async Task Rule_1_a_changeset_write_from_shared_carries_its_item_change_into_the_languages_that_come_along()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb")))).Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en 2" })).Expect(HttpStatusCode.OK);
        var changeset = await CreateChangesetAsync(host, "Write nb from shared");

        var written = (await PatchAsync(host, id, "nb", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X nb") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languagesEntered" && ((string?)w["message"] ?? "").Contains("'en'", StringComparison.Ordinal));
        var en = await EntryAsync(host, id, "en", changeset);
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "x"], Keys(en));
        Assert.Equal(["a", "x"], Keys(nb));
        Assert.Equal("A en 2", (string?)FieldsOf(InputAt(en, "a"))["label"]);
        Assert.Null((string?)FieldsOf(InputAt(en, "x"))["label"]);
        Assert.Equal("A nb", (string?)FieldsOf(InputAt(nb, "a"))["label"]);
        Assert.Equal("X nb", (string?)FieldsOf(InputAt(nb, "x"))["label"]);
    }

    [Fact]
    public async Task A_carried_only_changeset_draft_that_loses_its_changes_stays_carried_only()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        var changeset = await CreateChangesetAsync(host, "Add and remove b");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "Edited en" }, changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);

        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb' AND carried_only",
            Guid.Parse(id), Guid.Parse(changeset)));
        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(published["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.False(await LiveAsync(host, id, "nb"));
        Assert.True(await LiveAsync(host, id, "en"));
    }

    [Fact]
    public async Task Discarding_a_carried_shared_draft_clears_carried_only()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["target"] = "shared", ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }))).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = 'nb' AND carried_only", Guid.Parse(id)));

        await DiscardSharedAsync(host, id);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = 'nb' AND carried_only", Guid.Parse(id)));
    }

    [Fact]
    public async Task Validate_leaves_out_a_carried_only_language_when_the_worker_has_not_run_yet()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothPublishedAsync(host, Input("a", "A en"));
        var id = (string)setup["id"]!;
        (await SetUntilAsync(host, id, At(host, TimeSpan.FromHours(1)), ["nb"])).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].name"] = "inv-a2" })).Expect(HttpStatusCode.OK);

        var validation = (await host.Authoring.PostJson($"entries/{id}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)validation["valid"]!, validation.ToJsonString());
        Assert.Contains(validation["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "languageNotLive" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rule_3_carrying_a_removal_into_an_entering_draft_checkpoints_and_warns()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", Fields("Skjema", Input("a", "A nb"), Input("b", "B nb"))))
            .Expect(HttpStatusCode.Created);
        await DeleteSharedDraftAsync(host, id, "en");
        var changeset = await CreateChangesetAsync(host, "Remove b then enter nb");
        (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }))).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));

        var added = (await AddEntryAsync(host, changeset, id, ["nb"])).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(added["warnings"]!.AsArray(), w =>
            (string?)w!["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb", changeset)));

        var checkpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=checkpoint&changeset={changeset}"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var found = false;
        foreach (var checkpoint in checkpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint["id"]}"))
                .Expect(HttpStatusCode.OK).Json.ToJsonString();
            if (read.Contains("B nb", StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        Assert.True(found, "a changeset checkpoint of nb holds its removed text");
    }

    private static async Task<string> GermanChangesetFormAsync(AroniaTestHost host, bool enPublished, bool enSharedDraft = true)
    {
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"), Input("c", "C en"));
        (await AddLocaleAsync(host, id, "de", Fields("Form de", Input("a", "A de"), Input("b", "B de"), Input("c", "C de")), "en"))
            .Expect(HttpStatusCode.Created);
        if (enPublished)
        {
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
            if (enSharedDraft)
            {
                (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Form en shared" })).Expect(HttpStatusCode.OK);
            }
        }
        else
        {
            // Publish only the invariant part, so the entry can publish de first while en stays a shared draft.
            (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray(), ["invariant"] = true })).Expect(HttpStatusCode.OK);
        }
        return id;
    }

    private static async Task<List<string?>> PublishGermanChangesetAsync(AroniaTestHost host, string id, JsonArray ops, bool scheduled)
    {
        var changeset = await CreateChangesetAsync(host, "German change");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, ops)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("en") }))
            .Expect(HttpStatusCode.OK);
        if (scheduled)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = At(host, TimeSpan.FromHours(1)) }))
                .Expect(HttpStatusCode.OK);
            host.Clock.Advance(TimeSpan.FromHours(2));
            Assert.True(await RunDueAsync(host) >= 1);
        }
        else
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        }
        return Keys(await EntryAsync(host, id, "en"));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("c")]
    public async Task First_publish_of_de_removing_an_item_keeps_en_in_order(string removed)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished: true);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = removed }), scheduled: false);
        Assert.Equal(["a", "b", "c"], keys);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("c")]
    public async Task First_publish_of_de_removing_an_item_keeps_a_shared_only_ens_order(string removed)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished: false);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = removed }), scheduled: false);
        Assert.Equal(["a", "b", "c"], keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_publish_of_de_with_en_published_and_no_shared_draft_keeps_en_in_order(bool scheduled)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished: true, enSharedDraft: false);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }), scheduled);
        Assert.Equal(["a", "b", "c"], keys);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task First_publish_of_de_adding_an_item_carries_it_to_en(bool enPublished, bool scheduled)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("d", "D de") }), scheduled);
        Assert.Equal(["a", "b", "c", "d"], keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_publish_of_de_moving_an_item_carries_the_move_to_en(bool enPublished)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }), scheduled: false);
        Assert.Equal(["b", "a", "c"], keys);
    }

    [Theory]
    [InlineData(true, "a")]
    [InlineData(true, "b")]
    [InlineData(true, "c")]
    [InlineData(false, "a")]
    [InlineData(false, "b")]
    [InlineData(false, "c")]
    public async Task First_publish_of_de_in_a_scheduled_changeset_keeps_en_order(bool enPublished, string removed)
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await GermanChangesetFormAsync(host, enPublished);
        var keys = await PublishGermanChangesetAsync(host, id, new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = removed }), scheduled: true);
        Assert.Equal(["a", "b", "c"], keys);
    }

    [Fact]
    public async Task Publishing_an_added_item_leaves_one_waiting_in_another_languages_shared_draft_in_its_place()
    {
        ThreeLanguageModel.Use();
        await using var host = await ThreeLanguageModel.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"), Input("b", "B en"));
        (await AddLocaleAsync(host, id, "de", Fields("Form de", Input("a", "A de"), Input("b", "B de")), "en")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, id, new JsonObject { ["locales"] = new JsonArray("en", "de") })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["before"] = "a", ["value"] = Input("x", "X en") }))).Expect(HttpStatusCode.OK);

        // de is published already, so the publish has an old version to compare with, and neither version has x.
        var changeset = await CreateChangesetAsync(host, "German change");
        (await PatchAsync(host, id, "de", new JsonObject(), changeset, new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C de") }))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/entries/{id}/remove", new JsonObject { ["parts"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(["x", "a", "b", "c"], Keys(await EntryAsync(host, id, "en")));
    }

    [Fact]
    public async Task Publishing_a_changeset_that_leaves_the_list_as_it_was_keeps_the_shared_drafts_conflict_marker()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateAsync(host, "Form", Input("a", "A en"));
        (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);

        // en's shared draft and a changeset both change the list: a conflict marker on inputs.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Shared en" })).Expect(HttpStatusCode.OK);
        var first = await CreateChangesetAsync(host, "First");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Published en" }, first)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/publish")).Expect(HttpStatusCode.OK);
        var shared = await EntryAsync(host, id, "en");
        Assert.Equal("Shared en", (string?)FieldsOf(InputAt(shared, "a"))["label"]);
        Assert.Contains(shared["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        // A second changeset changes only the title: the published list stays as it was, and the marker stays too.
        var second = await CreateChangesetAsync(host, "Second");
        (await PatchAsync(host, id, "en", new JsonObject { ["title"] = "Renamed" }, second)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/publish")).Expect(HttpStatusCode.OK);
        shared = await EntryAsync(host, id, "en");
        Assert.Equal("Shared en", (string?)FieldsOf(InputAt(shared, "a"))["label"]);
        Assert.Contains(shared["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");
    }
}
