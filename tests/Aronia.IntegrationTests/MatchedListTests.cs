using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Sqlite;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Matched lists in the write paths (issue 826 part 2): carrying a change of items to the entry's other languages,
/// the pure function's rules at the API, layers, revisions, conflicts, checkpoints, leases and rights, new languages,
/// nested lists and references, and whole lists without unique keys.
/// </summary>
public sealed class MatchedListTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Option(string key, string? value = null, string? text = null) => new()
    {
        ["key"] = key,
        ["type"] = "formOption",
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Choice(string key, string? value = null, string? text = null) => new()
    {
        ["key"] = key,
        ["fields"] = new JsonObject { ["value"] = value, ["text"] = text },
    };

    private static JsonObject Extra(string key, string? note = null, string? code = null) => new()
    {
        ["key"] = key,
        ["type"] = "formExtra",
        ["fields"] = new JsonObject { ["note"] = note, ["code"] = code },
    };

    private static JsonObject Shared(string type, string reference) => new() { ["type"] = type, ["ref"] = reference };

    private static JsonObject Input(string key, string? label, string? name = null, JsonArray? options = null, JsonArray? choices = null,
        JsonObject? extra = null, JsonArray? @fixed = null, string? tag = null, string? fixedTag = null, JsonObject? shared = null,
        JsonObject? detail = null, string? secret = null, string? legacy = null)
    {
        var fields = new JsonObject
        {
            ["label"] = label,
            ["name"] = name,
            ["options"] = options ?? new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["detail"] = detail,
            ["extra"] = extra,
            ["fixed"] = @fixed ?? new JsonArray(),
            ["tag"] = tag,
            ["fixedTag"] = fixedTag,
            ["shared"] = shared,
            ["secret"] = secret,
            ["legacy"] = legacy,
        };
        return new JsonObject { ["key"] = key, ["type"] = "formInput", ["fields"] = fields };
    }

    private static JsonObject Note(string key, string? text, string? code) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = code },
    };

    private static JsonObject Form(string title = "Form", params JsonObject[] inputs) => new()
    {
        ["type"] = "form",
        ["locale"] = "en",
        ["target"] = "shared",
        ["fields"] = new JsonObject { ["title"] = title, ["inputs"] = new JsonArray([.. inputs]) },
    };

    private static async Task<string> CreateFormAsync(AroniaTestHost host, params JsonObject[] inputs)
    {
        var created = (await host.Authoring.PostJson("entries", Form("Form", inputs))).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string entry, string locale, string? from = null, JsonObject? fields = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["target"] = "shared" };
        if (from is not null)
        {
            body["from"] = from;
        }
        if (fields is not null)
        {
            body["fields"] = fields;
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

    private static JsonArray Inputs(JsonNode entry) => entry["fields"]!["inputs"]!.AsArray();

    private static List<string?> Keys(JsonNode entry) => [.. Inputs(entry).Select(i => (string?)i!["key"])];

    private static JsonObject Fields(JsonNode item) => item["fields"]!.AsObject();

    private static JsonObject InputAt(JsonNode entry, string key) =>
        Inputs(entry).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static JsonObject Keyless(JsonObject item)
    {
        var copy = (JsonObject)item.DeepClone();
        copy.Remove("key");
        return copy;
    }

    private static JsonObject NestedOption(string key, string? value, string? text, params JsonObject[] options)
    {
        var item = Option(key, value, text);
        item["fields"]!["options"] = new JsonArray([.. options.Select(o => (JsonNode)o.DeepClone())]);
        return item;
    }

    private static async Task<bool> CheckpointHoldsAsync(AroniaTestHost host, string id, string locale, string text)
    {
        var versions = (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint&limit=100"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        foreach (var version in versions)
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{version!["id"]}")).Expect(HttpStatusCode.OK).Json;
            if (read.ToJsonString().Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<JsonObject> EntryAsync(AroniaTestHost host, string entry, string locale, string? changeset = null)
    {
        var url = $"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}");
        return (await host.Authoring.GetJson(url)).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<JsonObject> FormWithBothLanguagesAsync(AroniaTestHost host, params JsonObject[] en)
    {
        var id = await CreateFormAsync(host, en);
        var nb = new JsonArray([.. en.Select(item =>
        {
            var copy = (JsonObject)item.DeepClone();
            copy["fields"]!["label"] = ((string?)copy["fields"]!["label"] ?? "") is { } label && label.Contains(" en", StringComparison.Ordinal)
                ? label.Replace(" en", " nb", StringComparison.Ordinal) : "nb";
            return (JsonNode?)copy;
        })]);
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject { ["title"] = "Skjema", ["inputs"] = nb })).Expect(HttpStatusCode.Created);
        return new JsonObject { ["id"] = id };
    }

    private static async Task<string> IdAsync(AroniaTestHost host, string type, JsonObject fields)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = type, ["locale"] = "en", ["target"] = "shared", ["fields"] = fields.DeepClone(),
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        return id;
    }

    [Fact]
    public async Task Rule_2_a_change_of_items_carries_only_the_difference_into_another_language()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        var id = (string)setup["id"]!;

        var written = (await PatchAsync(host, id, "en",
            new JsonObject { ["inputs[k:b].name"] = "inv-b2", ["inputs[k:b].label"] = "B en, edited" },
            ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en", "inv-c") },
                new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = "b", ["before"] = "a" }))).Expect(HttpStatusCode.OK).Json;

        // The other language took the writer's order, the new item, and the changed invariant value, but not its text edit.
        Assert.Equal(["b", "a", "c"], Keys(written["entry"]!));
        Assert.Equal(["b", "a", "c"], Keys(await EntryAsync(host, id, "nb")));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("B en, edited", (string?)Fields(InputAt(written["entry"]!, "b"))["label"]);
        Assert.Equal("B nb", (string?)Fields(InputAt(nb, "b"))["label"]);
        Assert.Equal("inv-b2", (string?)Fields(InputAt(nb, "b"))["name"]);
        Assert.Equal("A nb", (string?)Fields(InputAt(nb, "a"))["label"]);
        var added = InputAt(nb, "c");
        Assert.Equal("formInput", (string?)added["type"]);
        Assert.Null((string?)Fields(added)["label"]);
        Assert.Equal("inv-c", (string?)Fields(added)["name"]);

        // The result names the other language and its new revision; that part is at that revision.
        var other = Assert.Single(written["otherLocales"]!.AsArray())!;
        Assert.Equal("nb", (string?)other["locale"]);
        var revision = (long)other["revision"]!;
        Assert.Contains("inputs", JsonAssert.Strings(other["changedFields"]));
        Assert.Equal(revision, (long)nb["sys"]!["revision"]!);
    }

    [Fact]
    public async Task Rule_3_new_items_get_the_same_key_type_and_invariant_values_and_empty_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", fields: new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.Created);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a"], Keys(nb));
        Assert.Null((string?)Fields(InputAt(nb, "a"))["label"]);
        Assert.Equal("inv-a", (string?)Fields(InputAt(nb, "a"))["name"]);
        // Publishing needs the required text: the draft accepted it, and the missing field is named.
        var refused = (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains("/fields/inputs/0/fields/label", refused["errors"]!.AsArray().Select(e => (string?)e!["pointer"]));

        // An item added later is empty in nb too and can't publish there until its text is written.
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Null((string?)Fields(InputAt(nb, "b"))["label"]);
        Assert.Equal("inv-b", (string?)Fields(InputAt(nb, "b"))["name"]);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "A nb", ["title"] = "Skjema" })).Expect(HttpStatusCode.OK);
        var secondRefused = (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        Assert.Contains("/fields/inputs/1/fields/label", secondRefused["errors"]!.AsArray().Select(e => (string?)e!["pointer"]));
    }

    [Fact]
    public async Task Rule_4_in_a_changeset_a_published_language_is_forked_from_its_published_version()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Matched");

        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        var other = Assert.Single(written["otherLocales"]!.AsArray())!;
        Assert.Equal("nb", (string?)other["locale"]);
        // The changeset's nb view has the new item, while what is published and the shared draft stay as they were.
        var nbInChangeset = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nbInChangeset));
        Assert.Equal("A nb", (string?)Fields(InputAt(nbInChangeset, "a"))["label"]);
        Assert.Null((string?)Fields(InputAt(nbInChangeset, "b"))["label"]);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", Guid.Parse(id), Guid.Parse(changeset)));
    }

    [Fact]
    public async Task Rule_4_a_language_the_changeset_takes_down_is_skipped_and_a_write_from_shared_brings_shared_draft_languages()
    {
        await using var host = await Hosts.StartAsync();
        // Taken down: a published nb with an unpublish recorded in the changeset.
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Down");
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject { ["changeset"] = changeset, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var written = (await PatchAsync(host, id, "en", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(written["otherLocales"]!.AsArray());
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", Guid.Parse(id), Guid.Parse(changeset)));

        // Only in the shared drafts: never published, with an nb shared draft; a write from the shared draft brings it along.
        var draft = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, draft, "nb", "en", new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.Created);
        var draftChangeset = await Cs.CreateAsync(host, "Draft");
        var draftWritten = (await PatchAsync(host, draft, "en", new JsonObject { ["summary"] = "Only en" }, draftChangeset,
            ops: new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(draftWritten["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        Assert.Equal(["a"], Keys(await EntryAsync(host, draft, "nb")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, draft, "nb", draftChangeset)));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", Guid.Parse(draft), Guid.Parse(draftChangeset)));
    }

    [Fact]
    public async Task Rule_5_the_operation_takes_one_revision_and_each_part_gets_its_own_draft_saved_event()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        var before = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved'", Guid.Parse(id));

        var written = (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        var revision = (long)written["otherLocales"]![0]!["revision"]!;
        Assert.Equal((long)written["entry"]!["sys"]!["revision"]!, revision);
        Assert.Equal(before + 2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved'", Guid.Parse(id)));
        var events = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND CAST(payload ->> 'revision' AS BIGINT) = $2 AND payload ->> 'locale' IN ('en', 'nb')",
            Guid.Parse(id), revision);
        Assert.Equal(2, events);
        foreach (var locale in new[] { "en", "nb" })
        {
            var draftRevision = await Database.ScalarAsync(host,
                "SELECT revision FROM aronia.drafts WHERE entry_id = $1 AND locale = $2 AND changeset_id IS NULL", Guid.Parse(id), locale);
            Assert.Equal(revision, draftRevision);
        }
    }

    [Fact]
    public async Task Rule_5_someone_editing_another_language_with_an_older_base_gets_fieldConflict()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        var nbRevision = (long)(await EntryAsync(host, id, "nb"))["sys"]!["revision"]!;

        // The en write carries a change to nb's inputs.
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);

        // Editing nb's inputs from the older revision conflicts on the field that changed.
        var refused = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["baseRevision"] = nbRevision, ["set"] = new JsonObject { ["inputs[k:a].label"] = "Late nb" },
        })).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("inputs", (string?)Assert.Single(refused["fields"]!.AsArray())!["field"]);
    }

    [Fact]
    public async Task Rule_6_a_carried_change_applies_to_the_draft_and_leaves_an_existing_conflict_marker()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Conflicting");
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Shared nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Changeset nb" }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        var conflicted = await EntryAsync(host, id, "nb");
        Assert.Contains(conflicted["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");

        // Removing the item in en carries to nb's draft, and the conflict marker stays on the field.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        var after = await EntryAsync(host, id, "nb");
        Assert.Empty(Inputs(after));
        Assert.Contains(after["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "inputs");
    }

    [Fact]
    public async Task Rule_6_a_removed_items_texts_are_checkpointed_even_when_written_and_removed_in_the_same_autosave_interval()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        // Both languages write their own text in the item, then en removes it in the same autosave bucket.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "Mine en" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].label"] = "Min nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray() })).Expect(HttpStatusCode.OK);

        foreach (var (locale, text) in new[] { ("en", "Mine en"), ("nb", "Min nb") })
        {
            var versions = (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var removal = versions.FirstOrDefault(v => (string?)v!["reason"] == "autosave");
            Assert.NotNull(removal);
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{removal!["id"]}")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal(text, (string?)Fields(InputAt(read, "a"))["label"]);
        }
    }

    [Fact]
    public async Task Rule_6_a_second_removal_in_the_same_tick_still_checkpoints_every_lost_text()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;

        // Removing a writes checkpoints for both languages; the later writes all share one tick with them.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:b].label"] = "B nb" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs"] = new JsonArray() })).Expect(HttpStatusCode.OK);

        foreach (var (locale, text) in new[] { ("en", "B en"), ("nb", "B nb") })
        {
            var versions = (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var found = false;
            foreach (var version in versions)
            {
                var read = (await host.Authoring.GetJson($"entries/{id}/versions/{version!["id"]}")).Expect(HttpStatusCode.OK).Json;
                var item = Inputs(read).OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == "b");
                if ((string?)item?["fields"]!["label"] == text)
                {
                    found = true;
                    break;
                }
            }
            Assert.True(found, $"a checkpoint holds the '{locale}' text '{text}' of the removed item");
        }
    }

    [Fact]
    public async Task Rule_4_a_text_edit_in_a_changeset_to_a_language_only_in_shared_drafts_does_not_carry()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "nb", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "en", "nb", new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en", "inv-a")) }))
            .Expect(HttpStatusCode.Created);
        var changeset = await Cs.CreateAsync(host, "Carry");

        var written = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].label"] = "A en, edited" }, changeset))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Empty(written["otherLocales"]!.AsArray());
        var enChangeset = await EntryAsync(host, id, "en", changeset);
        Assert.Equal("A en, edited", (string?)Fields(InputAt(enChangeset, "a"))["label"]);
        var nbChangeset = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal("A nb", (string?)Fields(InputAt(nbChangeset, "a"))["label"]);
    }

    [Fact]
    public async Task Rule_7_a_lease_on_another_language_warns_or_refuses_the_whole_write()
    {
        async Task<AroniaTestHost> StartAsync(bool blocking) => await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor",
                ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
            });

        await using (var host = await StartAsync(false))
        {
            var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
            var id = (string)setup["id"]!;
            using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
            (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["target"] = "shared" })).Expect(HttpStatusCode.OK);
            var written = (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
            var warning = Assert.Single(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "leasedBy")!;
            Assert.Contains("('nb')", (string?)warning["message"]);
            Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        }

        await using (var host = await StartAsync(true))
        {
            var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
            var id = (string)setup["id"]!;
            using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
            (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["target"] = "shared" })).Expect(HttpStatusCode.OK);
            var refused = (await PatchAsync(host, id, "en", new JsonObject(), ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
            Assert.Contains("nb", (string?)refused["detail"]);
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
            Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        }
    }

    [Fact]
    public async Task Rule_7_sys_rights_says_whether_a_limited_grant_may_change_matched_items()
    {
        const string Limited = "limited@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
            });
        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited", ["content:read", "content:write"], Ct));

        // One language, the one the grant covers: changing items reaches no other language.
        var one = (await limited.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.True((bool)one["matchedItems"]!);
        (await limited.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].label"] = "A en, edited" },
        })).Expect(HttpStatusCode.OK);

        // A second language the grant doesn't cover: changing items would reach it, so it may not.
        (await AddLocaleAsync(host, id, "nb", fields: new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.Created);
        var two = (await limited.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK).Json["sys"]!["rights"]!;
        Assert.False((bool)two["matchedItems"]!);
        Assert.Contains("content.write", JsonAssert.Strings(two["variant"]));
        Assert.Empty(JsonAssert.Strings(two["invariant"]));
        (await limited.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }),
        })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task Rule_7_a_grant_limited_to_some_languages_edits_texts_and_is_refused_when_it_would_alter_another_language()
    {
        const string Limited = "limited@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
            });
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited", ["content:read", "content:write"], Ct));

        // Editing a text in en touches no other language, so it is allowed.
        (await limited.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].label"] = "A en, mine" },
        })).Expect(HttpStatusCode.OK);
        Assert.Equal("A nb", (string?)Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["label"]);

        // Adding an item would alter nb, which the grant doesn't cover: refused with the reason saying so, dry or real, and nothing written.
        var op = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") });
        var dry = (await limited.PatchJson($"entries/{id}?dryRun=true", new JsonObject { ["locale"] = "en", ["target"] = "shared", ["ops"] = op.DeepClone() }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains("'nb'", (string?)dry["detail"]);
        Assert.Contains("matched list", (string?)dry["detail"]);
        var real = (await limited.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "en", ["target"] = "shared", ["ops"] = op.DeepClone() }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal((string?)dry["detail"], (string?)real["detail"]);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb")));
        var written = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND actor ->> 'id' = $2", Guid.Parse(id), Limited);
        Assert.Equal(1, written);
    }

    [Fact]
    public async Task Rule_10_a_new_language_without_from_gets_the_items_of_the_default_language_with_empty_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host,
            Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Option en")), choices: new JsonArray(Choice("c1", "cv1", "Choice en")),
                extra: Extra("e1", "Extra en", "extra-code"), @fixed: new JsonArray(Choice("f1", "fv1", "Fixed en"))));
        (await AddLocaleAsync(host, id, "nb", fields: new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.Created);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a"], Keys(nb));
        var input = InputAt(nb, "a");
        Assert.Null((string?)Fields(input)["label"]);
        Assert.Equal("inv-a", (string?)Fields(input)["name"]);
        // Nested matched lists keep their keys, types and invariant values, with empty texts.
        var option = Assert.Single(Fields(input)["options"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal("o1", (string?)option["key"]);
        Assert.Equal("v1", (string?)option["fields"]!["value"]);
        Assert.Null((string?)option["fields"]!["text"]);
        var choice = Assert.Single(Fields(input)["choices"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal("c1", (string?)choice["key"]);
        Assert.Equal("cv1", (string?)choice["fields"]!["value"]);
        Assert.Null((string?)choice["fields"]!["text"]);
        // A single component inside the item keeps its type and invariant value, with its text at the default.
        var extra = Fields(input)["extra"]!.AsObject();
        Assert.Equal("e1", (string?)extra["key"]);
        Assert.Equal("formExtra", (string?)extra["type"]);
        Assert.Equal("extra-code", (string?)extra["fields"]!["code"]);
        Assert.Null((string?)extra["fields"]!["note"]);
        // An invariant value holding a list is the same whole in every language, its texts included.
        var fixedChoice = Assert.Single(Fields(input)["fixed"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal("fv1", (string?)fixedChoice["fields"]!["value"]);
        Assert.Equal("Fixed en", (string?)fixedChoice["fields"]!["text"]);

        // With from it is a copy, texts and all.
        var from = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await AddLocaleAsync(host, from, "nb", "en", new JsonObject { ["title"] = "Kopi", ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) })).Expect(HttpStatusCode.Created);
        var copied = await EntryAsync(host, from, "nb");
        Assert.Equal("A nb", (string?)Fields(InputAt(copied, "a"))["label"]);
        Assert.Equal("Kopi", (string?)copied["fields"]!["title"]);
    }

    [Fact]
    public async Task Rule_10_a_new_language_without_from_uses_the_first_language_when_the_default_one_is_missing()
    {
        await using var host = await Hosts.StartAsync();
        // Created first in nb: the entry has no en variant, so en starts its items from nb.
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "nb",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "Etikett", "inv-a")) },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "en", fields: new JsonObject { ["title"] = "Form" })).Expect(HttpStatusCode.Created);
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(["a"], Keys(en));
        Assert.Null((string?)Fields(InputAt(en, "a"))["label"]);
        Assert.Equal("inv-a", (string?)Fields(InputAt(en, "a"))["name"]);
    }

    [Fact]
    public async Task Rule_11_nested_lists_plain_objects_single_components_and_invariant_lists_carry_with_texts_kept_per_language()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host,
            Input("a", "A en", "inv-a",
                options: new JsonArray(Option("o1", "v1", "Option 1 en")),
                choices: new JsonArray(Choice("c1", "cv1", "Choice 1 en")),
                extra: Extra("e1", "Note en", "code-1"),
                @fixed: new JsonArray(Choice("f1", "fv1", "Fixed old"))));
        var id = (string)setup["id"]!;

        (await PatchAsync(host, id, "en",
            new JsonObject
            {
                ["inputs[k:a].extra.code"] = "code-2",
                ["inputs[k:a].extra.note"] = "Note en, edited",
                ["inputs[k:a].fixed"] = new JsonArray(Choice("f1", "fv1", "Fixed new")),
            },
            ops: new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "inputs[k:a].options", ["value"] = Option("o2", "v2", "Option 2 en") },
                new JsonObject { ["op"] = "move", ["path"] = "inputs[k:a].choices", ["key"] = "c1" },
                new JsonObject { ["op"] = "insert", ["path"] = "inputs[k:a].choices", ["value"] = Choice("c2", "cv2", "Choice 2 en") }))).Expect(HttpStatusCode.OK);

        var nbInput = InputAt(await EntryAsync(host, id, "nb"), "a");
        var options = Fields(nbInput)["options"]!.AsArray();
        Assert.Equal(["o1", "o2"], options.Select(o => (string?)o!["key"]));
        Assert.Equal("Option 1 en", (string?)options[0]!["fields"]!["text"]);
        Assert.Equal("v2", (string?)options[1]!["fields"]!["value"]);
        Assert.Null((string?)options[1]!["fields"]!["text"]);
        var choices = Fields(nbInput)["choices"]!.AsArray();
        Assert.Equal(["c1", "c2"], choices.Select(c => (string?)c!["key"]));
        Assert.Equal("Choice 1 en", (string?)choices[0]!["fields"]!["text"]);
        Assert.Equal("cv2", (string?)choices[1]!["fields"]!["value"]);
        Assert.Null((string?)choices[1]!["fields"]!["text"]);
        var extra = Fields(nbInput)["extra"]!.AsObject();
        Assert.Equal("Note en", (string?)extra["fields"]!["note"]);
        Assert.Equal("code-2", (string?)extra["fields"]!["code"]);
        var fixedChoice = Assert.Single(Fields(nbInput)["fixed"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal("Fixed new", (string?)fixedChoice["fields"]!["text"]);
        Assert.Equal("fv1", (string?)fixedChoice["fields"]!["value"]);
    }

    [Fact]
    public async Task A_key_moved_from_choices_into_an_invariant_list_warns_and_checkpoints_the_other_languages_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host,
            Input("a", "A en", "inv-a", choices: new JsonArray(Choice("c1", "cv1", "C en"))));
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a", choices: new JsonArray(Choice("c1", "cv1", "C nb")))),
        })).Expect(HttpStatusCode.Created);

        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].choices"] = new JsonArray(),
            ["inputs[k:a].fixed"] = new JsonArray(Choice("c1", "cv1", "C en")),
        })).Expect(HttpStatusCode.OK).Json;

        var warnings = written["warnings"]!.AsArray();
        Assert.Contains(warnings, w =>
            (string?)w!["code"] == "textsLost" &&
            ((string?)w["message"] ?? "").Contains("'nb'", StringComparison.Ordinal) &&
            ((string?)w["message"] ?? "").Contains("checkpoint", StringComparison.OrdinalIgnoreCase));
        var nb = await EntryAsync(host, id, "nb");
        var fields = Fields(InputAt(nb, "a"));
        Assert.Empty(fields["choices"]!.AsArray());
        var fixedChoice = Assert.Single(fields["fixed"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal("c1", (string?)fixedChoice["key"]);
        Assert.Equal("C en", (string?)fixedChoice["fields"]!["text"]);
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "C nb"));
    }

    [Fact]
    public async Task Rule_11_a_single_plain_object_in_an_item_follows_set_clear_and_new_item_with_invariant_values_and_defaults()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        var detail = new JsonObject { ["value"] = "v1", ["text"] = "Text en" };
        var written = (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail"] = detail.DeepClone() })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var nbDetail = Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["detail"]!.AsObject();
        Assert.Equal(("v1", null), ((string?)nbDetail["value"], (string?)nbDetail["text"]));

        // Both languages write their own text, then the writer clears the object; each lost text is checkpointed.
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail.text"] = "Text en own" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "nb", new JsonObject { ["inputs[k:a].detail.text"] = "Text nb own" })).Expect(HttpStatusCode.OK);
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].detail"] = null })).Expect(HttpStatusCode.OK);
        Assert.Null(Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["detail"]);
        foreach (var (locale, text) in new[] { ("en", "Text en own"), ("nb", "Text nb own") })
        {
            var versions = (await host.Authoring.GetJson($"entries/{id}/versions?locale={locale}&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
            var found = false;
            foreach (var version in versions)
            {
                var read = (await host.Authoring.GetJson($"entries/{id}/versions/{version!["id"]}")).Expect(HttpStatusCode.OK).Json;
                var item = Inputs(read).OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == "a");
                if ((string?)item?["fields"]!["detail"]?["text"] == text)
                {
                    found = true;
                    break;
                }
            }
            Assert.True(found, $"a checkpoint holds the '{locale}' detail text '{text}'");
        }

        // A new item with the object gives the other language the same shape, invariant value and default text.
        (await PatchAsync(host, id, "en", new JsonObject(),
            ops: new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b",
                detail: new JsonObject { ["value"] = "v2", ["text"] = "Text b" }) }))).Expect(HttpStatusCode.OK);
        var newDetail = Fields(InputAt(await EntryAsync(host, id, "nb"), "b"))["detail"]!.AsObject();
        Assert.Equal(("v2", null), ((string?)newDetail["value"], (string?)newDetail["text"]));
    }

    [Fact]
    public async Task Rule_11_shared_components_refer_to_the_same_entry_and_an_ordinary_reference_is_per_language_unless_invariant()
    {
        await using var host = await Hosts.StartAsync();
        var hero1 = await IdAsync(host, "hero", new JsonObject { ["headline"] = "Hero one" });
        var hero2 = await IdAsync(host, "hero", new JsonObject { ["headline"] = "Hero two" });
        var tag1 = await IdAsync(host, "tag", new JsonObject { ["label"] = "Tag one" });
        var tag2 = await IdAsync(host, "tag", new JsonObject { ["label"] = "Tag two" });
        var tag3 = await IdAsync(host, "tag", new JsonObject { ["label"] = "Tag three" });

        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a", tag: tag1, fixedTag: tag1, shared: Shared("hero", hero1)));
        var nb = new JsonArray(Input("a", "A nb", "inv-a", tag: tag2, fixedTag: tag1, shared: Shared("hero", hero1)));
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject { ["title"] = "Skjema", ["inputs"] = nb })).Expect(HttpStatusCode.Created);
        // en changes both references and the shared component.
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].tag"] = tag3,
            ["inputs[k:a].fixedTag"] = tag3,
            ["inputs[k:a].shared"] = Shared("hero", hero2),
        })).Expect(HttpStatusCode.OK);

        var nbEntry = await EntryAsync(host, id, "nb");
        var nbFields = Fields(InputAt(nbEntry, "a"));
        // The ordinary reference is per language; the invariant one and the shared component's entry are the same everywhere.
        Assert.Equal(tag2, (string?)nbFields["tag"]!["id"]);
        Assert.Equal(tag3, (string?)nbFields["fixedTag"]!["id"]);
        Assert.Equal(hero2, (string?)nbFields["shared"]!["sys"]!["ref"]);
        var enFields = Fields(InputAt(await EntryAsync(host, id, "en"), "a"));
        Assert.Equal(tag3, (string?)enFields["tag"]!["id"]);
        Assert.Equal(tag3, (string?)enFields["fixedTag"]!["id"]);
        Assert.Equal(hero2, (string?)enFields["shared"]!["sys"]!["ref"]);
    }

    [Fact]
    public async Task A_removal_compares_the_latest_checkpoint_after_a_field_is_renamed()
    {
        EditedModel.Use(_ => { });
        await using var older = await EditedModel.StartAsync();
        async Task<string> CheckpointedFormAsync(AroniaTestHost host, JsonObject input, bool otherLanguage)
        {
            var id = await CreateFormAsync(host, input);
            if (otherLanguage)
            {
                (await AddLocaleAsync(host, id, "nb", fields: new JsonObject
                {
                    ["title"] = "Skjema",
                    ["inputs"] = new JsonArray(input.DeepClone()),
                })).Expect(HttpStatusCode.Created);
            }
            (await host.Authoring.PostJson($"entries/{id}/checkpoints", new JsonObject { ["locale"] = "en", ["target"] = "shared" }))
                .Expect(HttpStatusCode.Created);
            return id;
        }
        async Task<JsonArray> CheckpointsAsync(AroniaTestHost host, string id) =>
            (await host.Authoring.GetJson($"entries/{id}/versions?locale=en&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

        var unchangedId = await CheckpointedFormAsync(older, Input("a", "A en", "inv-a"), otherLanguage: true);
        var changedId = await CheckpointedFormAsync(older, Input("a", "A en", "inv-a"), otherLanguage: true);
        var noTextId = await CheckpointedFormAsync(older, Input("a", null, "inv-a"), otherLanguage: false);

        EditedModel.Use(m => EditedModel.RenameField(m, "formInput", "label", "caption"));
        await using var host = await older.RestartAsync();

        // The latest checkpoint was written under the older manifest: rekeyed to 'caption' it already holds the draft,
        // so removing the item writes no second checkpoint, and the version still reads with the current field name.
        var before = (await CheckpointsAsync(host, unchangedId)).Count;
        (await PatchAsync(host, unchangedId, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        var checkpoints = await CheckpointsAsync(host, unchangedId);
        Assert.Equal(before, checkpoints.Count);
        var oldVersion = (await host.Authoring.GetJson($"entries/{unchangedId}/versions/{checkpoints[^1]!["id"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A en", (string?)Fields(InputAt(oldVersion, "a"))["caption"]);

        // When the draft moved on after that checkpoint, removing texts writes a new checkpoint holding them.
        (await PatchAsync(host, changedId, "en", new JsonObject { ["inputs[k:a].caption"] = "A en lost" })).Expect(HttpStatusCode.OK);
        var count = (await CheckpointsAsync(host, changedId)).Count;
        (await PatchAsync(host, changedId, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        checkpoints = await CheckpointsAsync(host, changedId);
        Assert.True(checkpoints.Count > count, "removing texts not in the latest checkpoint writes a checkpoint");
        var found = false;
        foreach (var checkpoint in checkpoints)
        {
            var read = (await host.Authoring.GetJson($"entries/{changedId}/versions/{checkpoint!["id"]}")).Expect(HttpStatusCode.OK).Json;
            if (Inputs(read).OfType<JsonObject>().Any(i => (string?)Fields(i)["caption"] == "A en lost"))
            {
                found = true;
                break;
            }
        }
        Assert.True(found, "a checkpoint holds the text removed after the older checkpoint");

        // An item with no texts is removed without a new checkpoint.
        count = (await CheckpointsAsync(host, noTextId)).Count;
        (await PatchAsync(host, noTextId, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }))).Expect(HttpStatusCode.OK);
        Assert.Equal(count, (await CheckpointsAsync(host, noTextId)).Count);
    }

    [Fact]
    public async Task Rule_15_duplicate_keys_in_matched_list_input_are_refused()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Input("a", "B en", "inv-b")),
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    private static JsonObject NestedInput(string key, string suffix, string? label = null, string? name = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label ?? $"A {suffix}",
            ["name"] = name ?? "inv-a",
            ["options"] = new JsonArray(
                new JsonObject
                {
                    ["key"] = "o1",
                    ["type"] = "formOption",
                    ["fields"] = new JsonObject
                    {
                        ["value"] = "v1",
                        ["text"] = $"Option {suffix}",
                        ["options"] = new JsonArray(
                            new JsonObject
                            {
                                ["key"] = "c",
                                ["type"] = "formOption",
                                ["fields"] = new JsonObject { ["value"] = "vc", ["text"] = $"Child {suffix}", ["options"] = new JsonArray(), ["extra"] = null },
                            }),
                        ["extra"] = Extra("eo1", $"Option extra {suffix}", "extra-code"),
                    },
                }),
            ["choices"] = new JsonArray(Choice("c1", "cv1", $"Choice {suffix}")),
            ["detail"] = null,
            ["extra"] = Extra("e1", $"Input extra {suffix}", "code-1"),
            ["fixed"] = new JsonArray(Choice("f1", "fv1", $"Fixed {suffix}")),
        },
    };

    private static JsonArray KeylessOptions(JsonArray options) => new([.. options.Select(node =>
    {
        var copy = (JsonObject)node!.DeepClone();
        copy.Remove("key");
        var fields = copy["fields"]!.AsObject();
        if (fields["options"] is JsonArray nested)
        {
            fields["options"] = KeylessOptions(nested);
        }
        if (fields["extra"] is JsonObject extra)
        {
            extra.Remove("key");
        }
        return (JsonNode)copy;
    })]);

    private static JsonObject KeylessInputs(JsonArray inputs)
    {
        var copy = (JsonArray)inputs.DeepClone();
        foreach (var item in copy.OfType<JsonObject>())
        {
            var fields = item["fields"]!.AsObject();
            fields["options"] = KeylessOptions(fields["options"]!.AsArray());
            foreach (var listName in new[] { "choices", "fixed" })
            {
                foreach (var entry in fields[listName]!.AsArray().OfType<JsonObject>())
                {
                    entry.Remove("key");
                }
            }
            if (fields["extra"] is JsonObject extra)
            {
                extra.Remove("key");
            }
        }
        return new JsonObject { ["inputs"] = copy };
    }

    [Fact]
    public async Task Nested_items_sent_without_keys_keep_their_stored_keys_and_the_other_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", NestedInput("a", "en")))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(NestedInput("a", "nb")),
        })).Expect(HttpStatusCode.Created);
        var before = await EntryAsync(host, id, "en");
        var body = new JsonObject { ["locale"] = "en", ["target"] = "shared", ["set"] = KeylessInputs(before["fields"]!["inputs"]!.AsArray()) };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Empty(written["otherLocales"]!.AsArray());
        var en = await EntryAsync(host, id, "en");
        var item = InputAt(en, "a");
        var fields = Fields(item);
        Assert.Equal("o1", (string?)fields["options"]![0]!["key"]);
        Assert.Equal("c", (string?)fields["options"]![0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("eo1", (string?)fields["options"]![0]!["fields"]!["extra"]!["key"]);
        Assert.Equal("c1", (string?)fields["choices"]![0]!["key"]);
        Assert.Equal("e1", (string?)fields["extra"]!["key"]);
        Assert.Equal("f1", (string?)fields["fixed"]![0]!["key"]);
        var nb = await EntryAsync(host, id, "nb");
        var nf = Fields(InputAt(nb, "a"));
        Assert.Equal("Option nb", (string?)nf["options"]![0]!["fields"]!["text"]);
        Assert.Equal("Child nb", (string?)nf["options"]![0]!["fields"]!["options"]![0]!["fields"]!["text"]);
        Assert.Equal("Option extra nb", (string?)nf["options"]![0]!["fields"]!["extra"]!["fields"]!["note"]);
        Assert.Equal("Choice nb", (string?)nf["choices"]![0]!["fields"]!["text"]);
        Assert.Equal("Input extra nb", (string?)nf["extra"]!["fields"]!["note"]);
    }

    [Fact]
    public async Task A_nested_list_set_by_its_path_without_keys_keeps_its_keys_and_the_other_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", NestedInput("a", "en")))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(NestedInput("a", "nb")),
        })).Expect(HttpStatusCode.Created);
        var en = await EntryAsync(host, id, "en");
        var options = Fields(InputAt(en, "a"))["options"]!.AsArray();
        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].options"] = KeylessOptions(options),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Empty(written["otherLocales"]!.AsArray());
        var after = Fields(InputAt(await EntryAsync(host, id, "en"), "a"));
        Assert.Equal("o1", (string?)after["options"]![0]!["key"]);
        Assert.Equal("c", (string?)after["options"]![0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("eo1", (string?)after["options"]![0]!["fields"]!["extra"]!["key"]);
        var nbFields = Fields(InputAt(await EntryAsync(host, id, "nb"), "a"));
        Assert.Equal("Option nb", (string?)nbFields["options"]![0]!["fields"]!["text"]);
        Assert.Equal("Child nb", (string?)nbFields["options"]![0]!["fields"]!["options"]![0]!["fields"]!["text"]);
        Assert.Equal("Option extra nb", (string?)nbFields["options"]![0]!["fields"]!["extra"]!["fields"]!["note"]);
    }

    [Fact]
    public async Task Rule_15_whole_lists_sent_without_keys_reuse_positional_keys_or_keep_explicit_ones_from_api()
    {
        await using var host = await Hosts.StartAsync();
        async Task<JsonObject> WholeAsync(string id, bool dry, JsonObject body)
        {
            var path = $"entries/{id}" + (dry ? "?dryRun=true" : "");
            return (await host.Authoring.PatchJson(path, body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        }
        static JsonObject Keyless(string label, string name) => new()
        {
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = name },
        };

        // Same length and types: keys are reused by position, the other language keeps its texts, and both dry and real warn.
        var first = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        var firstId = (string)first["id"]!;
        var positional = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = new JsonArray(Keyless("A en new", "inv-a"), Keyless("B en new", "inv-b")) },
        };
        var dry = await WholeAsync(firstId, true, positional);
        Assert.Contains(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        var written = await WholeAsync(firstId, false, positional);
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Empty(written["otherLocales"]!.AsArray());
        var en = await EntryAsync(host, firstId, "en");
        Assert.Equal(["a", "b"], Keys(en));
        Assert.Equal(("A en new", "B en new"), ((string?)Fields(InputAt(en, "a"))["label"], (string?)Fields(InputAt(en, "b"))["label"]));
        var nb = await EntryAsync(host, firstId, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal(("A nb", "B nb"), ((string?)Fields(InputAt(nb, "a"))["label"], (string?)Fields(InputAt(nb, "b"))["label"]));

        // Shorter and keyless: the keyless item gets a new key, existing a and b go away and warn.
        var second = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        var secondId = (string)second["id"]!;
        var replaced = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = new JsonArray(Keyless("B en replacement", "inv-x")) },
        };
        var replacedDry = await WholeAsync(secondId, true, replaced);
        Assert.Contains(replacedDry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        var replacedWritten = await WholeAsync(secondId, false, replaced);
        Assert.Contains(replacedWritten["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        en = await EntryAsync(host, secondId, "en");
        var newKey = Assert.Single(Keys(en))!;
        Assert.DoesNotContain(newKey, new[] { "a", "b" });
        nb = await EntryAsync(host, secondId, "nb");
        Assert.Equal([newKey], Keys(nb));
        Assert.Equal((null, "inv-x"), ((string?)Fields(InputAt(nb, newKey))["label"], (string?)Fields(InputAt(nb, newKey))["name"]));

        // Keeping every existing item and adding a keyless one is a plain addition, without a warning.
        var third = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var thirdId = (string)third["id"]!;
        var addition = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Keyless("B en", "inv-b")) },
        };
        var addedDry = await WholeAsync(thirdId, true, addition);
        Assert.DoesNotContain(addedDry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        var addedWritten = await WholeAsync(thirdId, false, addition);
        Assert.DoesNotContain(addedWritten["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        en = await EntryAsync(host, thirdId, "en");
        var addedKey = Keys(en)[1]!;
        Assert.Equal("a", Keys(en)[0]);
        Assert.NotEqual("a", addedKey);
        nb = await EntryAsync(host, thirdId, "nb");
        Assert.Equal(["a", addedKey], Keys(nb));
        Assert.Equal("A nb", (string?)Fields(InputAt(nb, "a"))["label"]);
        Assert.Equal((null, "inv-b"), ((string?)Fields(InputAt(nb, addedKey))["label"], (string?)Fields(InputAt(nb, addedKey))["name"]));

        // Explicit keys are kept; a keyless item next to one gets a new key, and a gone item warns.
        var fourth = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b"));
        var fourthId = (string)fourth["id"]!;
        var mixed = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = new JsonArray(Input("x", "X en", "inv-x"), Keyless("Y en", "inv-y")) },
        };
        var mixedWritten = await WholeAsync(fourthId, false, mixed);
        Assert.Contains(mixedWritten["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        var keys = Keys(await EntryAsync(host, fourthId, "en"));
        Assert.Equal("x", keys[0]);
        Assert.DoesNotContain(keys[1], new[] { "a", "b", "x" });
    }

    [Fact]
    public async Task Rule_10_a_new_language_skips_the_language_the_changeset_takes_down()
    {
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "Down en");
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject { ["changeset"] = changeset, ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        var addedB = (await PatchAsync(host, id, "nb", new JsonObject(), changeset, ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B nb", "inv-b") }))).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(addedB["otherLocales"]!.AsArray());

        var addedDe = await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["changeset"] = changeset, ["fields"] = new JsonObject { ["title"] = "Formular" },
        });
        addedDe.Expect(HttpStatusCode.Created);
        var de = await EntryAsync(host, id, "de", changeset);
        Assert.Equal(["a", "b"], Keys(de));
        Assert.Equal((null, "inv-a"), ((string?)Fields(InputAt(de, "a"))["label"], (string?)Fields(InputAt(de, "a"))["name"]));
        Assert.Equal((null, "inv-b"), ((string?)Fields(InputAt(de, "b"))["label"], (string?)Fields(InputAt(de, "b"))["name"]));
    }

    [Fact]
    public async Task Rule_10_replacePart_creating_a_language_keeps_the_items_the_new_language_starts_with()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        var read = await EntryAsync(host, id, "en");
        var revision = (long)read["sys"]!["revision"]!;
        var body = new JsonObject
        {
            ["fields"] = new JsonObject { ["title"] = "Skjema" },
            ["baseRevision"] = revision,
            ["target"] = "shared",
        };
        var dry = (await host.Authoring.PutJson($"entries/{id}/parts/nb?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        _ = dry;
        (await host.Authoring.PutJson($"entries/{id}/parts/nb", body)).Expect(HttpStatusCode.OK);
        var en = await EntryAsync(host, id, "en");
        Assert.Equal(["a"], Keys(en));
        Assert.Equal("A en", (string?)Fields(InputAt(en, "a"))["label"]);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("Skjema", (string?)nb["fields"]!["title"]);
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal((null, "inv-a"), ((string?)Fields(InputAt(nb, "a"))["label"], (string?)Fields(InputAt(nb, "a"))["name"]));

        // A matched list the same write gives keeps the seeded items it doesn't name, in a dry run and for real.
        var explicitId = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        var explicitRevision = (long)(await EntryAsync(host, explicitId, "en"))["sys"]!["revision"]!;
        var explicitBody = new JsonObject
        {
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("x", "X nb", "inv-x")) },
            ["baseRevision"] = explicitRevision,
            ["target"] = "shared",
        };
        var explicitDry = (await host.Authoring.PutJson($"entries/{explicitId}/parts/nb?dryRun=true", (JsonObject)explicitBody.DeepClone()))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a", "x"], Keys(explicitDry["entry"]!));
        Assert.Equal(("X nb", "inv-x"), ((string?)Fields(InputAt(explicitDry["entry"]!, "x"))["label"], (string?)Fields(InputAt(explicitDry["entry"]!, "x"))["name"]));
        Assert.Equal(["a"], Keys(await EntryAsync(host, explicitId, "en")));
        (await host.Authoring.PutJson($"entries/{explicitId}/parts/nb", explicitBody)).Expect(HttpStatusCode.OK);
        var explicitNb = await EntryAsync(host, explicitId, "nb");
        Assert.Equal(["a", "x"], Keys(explicitNb));
        Assert.Equal(("X nb", "inv-x"), ((string?)Fields(InputAt(explicitNb, "x"))["label"], (string?)Fields(InputAt(explicitNb, "x"))["name"]));
    }

    [Fact]
    public async Task Rule_10_updating_a_new_variant_seeds_its_matched_lists_and_a_given_list_keeps_the_items_it_was_not_shown()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host,
            Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Option en"))));
        var created = (await PatchAsync(host, id, "nb", new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], Keys(created["entry"]!));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a"], Keys(nb));
        var input = InputAt(nb, "a");
        Assert.Null((string?)Fields(input)["label"]);
        Assert.Equal("inv-a", (string?)Fields(input)["name"]);
        var option = Assert.Single(Fields(input)["options"]!.AsArray().OfType<JsonObject>())!;
        Assert.Equal(("o1", "v1", null), ((string?)option["key"], (string?)option["fields"]!["value"], (string?)option["fields"]!["text"]));

        var explicitId = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await PatchAsync(host, explicitId, "nb", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("x", "X nb", "inv-x")),
        })).Expect(HttpStatusCode.OK);
        var explicitNb = await EntryAsync(host, explicitId, "nb");
        Assert.Equal(["a", "x"], Keys(explicitNb));
        Assert.Equal(("X nb", "inv-x"), ((string?)Fields(InputAt(explicitNb, "x"))["label"], (string?)Fields(InputAt(explicitNb, "x"))["name"]));
    }

    [Fact]
    public async Task Rule_4_an_added_or_moved_nested_item_keeps_the_other_languages_texts()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        async Task<bool> CheckpointHasAsync(string id, string locale, string text)
        {
            await using var session = await storage.BeginAsync(Ct);
            var versions = await session.Content.ListVersionsAsync(Guid.Parse(id), locale, "checkpoint", Guid.Empty, null, 200, Ct);
            var full = versions.Count == 0 ? [] : await session.Content.GetVersionsAsync([.. versions.Select(v => v.Id)], Ct);
            return full.Any(v => v.Data.ToJsonString().Contains(text, StringComparison.Ordinal));
        }

        // An item added at the writer whose key and type already exist in the other language keeps its texts there.
        var first = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var firstId = (string)first["id"]!;
        await using (var session = await storage.BeginAsync(Ct))
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(firstId), Ct)).Single(d => d.Locale == "nb");
            var data = (JsonObject)draft.Data.DeepClone();
            var item = (JsonObject)data["inputs"]![0]!.DeepClone();
            item["key"] = "b";
            item["fields"]!["label"] = "B nb";
            item["fields"]!["name"] = "inv-b";
            data["inputs"]!.AsArray().Add((JsonNode)item);
            await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
            await session.CommitAsync(Ct);
        }
        (await PatchAsync(host, firstId, "en", new JsonObject(), ops: new JsonArray(
            new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }))).Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, firstId, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal(("B nb", "inv-b"), ((string?)Fields(InputAt(nb, "b"))["label"], (string?)Fields(InputAt(nb, "b"))["name"]));
        Assert.False(await CheckpointHasAsync(firstId, "nb", "B nb"));

        // Moving a nested item to another parent in one write keeps its text in the other language.
        var movedId = await CreateFormAsync(host,
            Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Option en"))),
            Input("b", "B en", "inv-b"));
        (await AddLocaleAsync(host, movedId, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(
                Input("a", "A nb", "inv-a", options: new JsonArray(Option("o1", "v1", "Option nb"))),
                Input("b", "B nb", "inv-b")),
        })).Expect(HttpStatusCode.Created);
        (await PatchAsync(host, movedId, "en", new JsonObject
        {
            ["inputs"] = new JsonArray(
                Input("a", "A en", "inv-a"),
                Input("b", "B en", "inv-b", options: new JsonArray(Option("o1", "v2", "Option en moved")))),
        })).Expect(HttpStatusCode.OK);
        nb = await EntryAsync(host, movedId, "nb");
        Assert.Empty(Fields(InputAt(nb, "a"))["options"]!.AsArray());
        var moved = Assert.Single(Fields(InputAt(nb, "b"))["options"]!.AsArray())!;
        Assert.Equal(("v2", "Option nb"), ((string?)moved["fields"]!["value"], (string?)moved["fields"]!["text"]));
        Assert.False(await CheckpointHasAsync(movedId, "nb", "Option nb"));
    }

    [Fact]
    public async Task Rule_11_a_replaced_single_component_with_a_new_key_loses_the_other_languages_text()
    {
        await using var host = await Hosts.StartAsync();
        var id = await CreateFormAsync(host, Input("a", "A en", "inv-a", extra: Extra("x", "Note en", "code-1")));
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a", extra: Extra("x", "Note nb", "code-1"))),
        })).Expect(HttpStatusCode.Created);
        var written = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["inputs[k:a].extra"] = Extra("y", "Note en, edited", "code-2"),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "textsLost");
        var nb = await EntryAsync(host, id, "nb");
        var extra = Fields(InputAt(nb, "a"))["extra"]!.AsObject();
        Assert.Equal("y", (string?)extra["key"]);
        Assert.Equal((null, "code-2"), ((string?)extra["fields"]!["note"], (string?)extra["fields"]!["code"]));
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "Note nb"));
    }

    [Fact]
    public async Task Rule_6_a_removal_checkpoint_uses_the_drafts_author_and_time_and_skips_a_published_language_without_a_draft()
    {
        const string Kari = "kari@example.com";
        const string Ola = "ola@example.com";
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:editor:0"] = "content.read",
            ["Aronia:Access:Roles:editor:1"] = "content.write",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
        });
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, "Ola", ["content:read", "content:write"], Ct));
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        var start = host.Clock.GetUtcNow();
        host.Clock.Advance(TimeSpan.FromHours(1));
        var kariTime = host.Clock.GetUtcNow();
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].label"] = "Kari text" },
        })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        (await ola.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs"] = new JsonArray() },
        })).Expect(HttpStatusCode.OK);
        var enCheckpoints = (await host.Authoring.GetJson($"entries/{id}/versions?locale=en&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        JsonObject? removed = null;
        foreach (var checkpoint in enCheckpoints.OfType<JsonObject>())
        {
            var read = (await host.Authoring.GetJson($"entries/{id}/versions/{checkpoint!["id"]}")).Expect(HttpStatusCode.OK).Json;
            if (Inputs(read).OfType<JsonObject>().Any(i => (string?)Fields(i)["label"] == "Kari text"))
            {
                removed = checkpoint;
                break;
            }
        }
        Assert.NotNull(removed);
        Assert.Equal(Kari, (string?)removed!["actor"]!["id"]);
        Assert.Equal(kariTime, DateTimeOffset.Parse((string)removed["createdAt"]!, System.Globalization.CultureInfo.InvariantCulture));

        // A published language with no draft has no checkpoint to write: its published version holds the texts.
        var publishedId = await CreateFormAsync(host, Input("a", "A en", "inv-a"));
        (await host.Authoring.PostJson($"entries/{publishedId}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{publishedId}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs"] = new JsonArray() },
        })).Expect(HttpStatusCode.OK);
        var none = (await host.Authoring.GetJson($"entries/{publishedId}/versions?locale=en&kind=checkpoint")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Empty(none);
        var published = (await host.Authoring.GetJson($"entries/{publishedId}/versions?locale=en&kind=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.NotEmpty(published);
    }

    [Fact]
    public async Task Rule_7_a_limited_grant_refusal_names_every_language_it_may_not_change()
    {
        const string Limited = "limited@example.com";
        EditedModel.Use(m => ((JsonObject)m["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!)["locales"] = new JsonArray("en", "nb", "de"));
        await using var host = await EditedModel.StartAsync(new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
        });
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await AddLocaleAsync(host, id, "de", "en", new JsonObject { ["title"] = "Formular", ["inputs"] = new JsonArray(Input("a", "A de", "inv-a")) }))
            .Expect(HttpStatusCode.Created);
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited", ["content:read", "content:write"], Ct));

        var refused = (await limited.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }),
        })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains("'nb'", (string?)refused["detail"]);
        Assert.Contains("'de'", (string?)refused["detail"]);
    }

    /// <summary>How many SQL statements the host sent while <paramref name="act"/> ran (a Postgres batch counts once).</summary>
    private static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await act();
            var ran = sqlite.StatementCount - before;
            Assert.True(ran > 0, "SQLite ran statements");
            return ran;
        }
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }

    [Fact]
    public async Task Types_without_matched_lists_write_with_no_statements_for_carrying()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "note", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["heading"] = "Note" },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        var shared = await StatementsAsync(host, async () =>
        {
            var written = (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "Changed" })).Expect(HttpStatusCode.OK).Json;
            Assert.Empty(written["otherLocales"]!.AsArray());
        });
        var added = await StatementsAsync(host, async () =>
        {
            var reply = await AddLocaleAsync(host, id, "nb", fields: new JsonObject { ["heading"] = "Notat" });
            reply.Expect(HttpStatusCode.Created);
            Assert.Empty(reply.Json["otherLocales"]!.AsArray());
        });
        var changeset = await Cs.CreateAsync(host, "Note changes");
        var inChangeset = await StatementsAsync(host, async () =>
        {
            var written = (await PatchAsync(host, id, "en", new JsonObject { ["summary"] = "In changeset" }, changeset)).Expect(HttpStatusCode.OK).Json;
            Assert.Empty(written["otherLocales"]!.AsArray());
        });
        output.WriteLine($"No matched list statements: shared={shared}, addLocale={added}, changeset={inChangeset}");
        Assert.Equal(3, new[] { shared, added, inChangeset }.Count(c => c > 0));
    }

    [Fact]
    public async Task Create_with_several_languages_and_duplicate_copy_every_language_with_no_carry()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", Input("a", "A en", "inv-a")))).Expect(HttpStatusCode.Created).Json;
        Assert.Empty(created["otherLocales"]!.AsArray());
        var id = (string)created["entry"]!["id"]!;
        var added = (await AddLocaleAsync(host, id, "nb", "en", new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) }))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Empty(added["otherLocales"]!.AsArray());
        var copy = (await host.Authoring.PostJson($"entries/{id}/duplicate")).Expect(HttpStatusCode.Created).Json;
        Assert.Empty(copy["otherLocales"]!.AsArray());
        var copyId = (string)copy["entry"]!["id"]!;
        var en = await EntryAsync(host, copyId, "en");
        var nb = await EntryAsync(host, copyId, "nb");
        Assert.Equal(["a"], Keys(en));
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal(("A en", "inv-a"), ((string?)Fields(InputAt(en, "a"))["label"], (string?)Fields(InputAt(en, "a"))["name"]));
        Assert.Equal(("A nb", "inv-a"), ((string?)Fields(InputAt(nb, "a"))["label"], (string?)Fields(InputAt(nb, "a"))["name"]));
    }

    [Fact]
    public async Task A_plan_with_several_steps_on_one_list_carries_each_step()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Guid.NewGuid().ToString(),
            ["changeset"] = new JsonObject { ["title"] = "List steps" },
            ["steps"] = new JsonArray(
                new JsonObject { ["set"] = id, ["locale"] = "en", ["fields"] = new JsonObject { ["inputs[k:a].name"] = "inv-a2" } },
                new JsonObject
                {
                    ["set"] = id, ["locale"] = "en",
                    ["fields"] = new JsonObject { ["inputs"] = new JsonArray(Input("a", "A en, plan", "inv-a3"), Input("b", "B en", "inv-b")) },
                }),
        };
        var applied = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.OK).Json;
        var changeset = (string)applied["changeset"]!;
        var nb = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("inv-a3", (string?)Fields(InputAt(nb, "a"))["name"]);
        Assert.Equal("A nb", (string?)Fields(InputAt(nb, "a"))["label"]);
        Assert.Equal("inv-b", (string?)Fields(InputAt(nb, "b"))["name"]);
        Assert.Null((string?)Fields(InputAt(nb, "b"))["label"]);
    }

    [Fact]
    public async Task An_agent_confirms_a_publishing_plan_that_carries_a_matched_list_with_its_dry_runs_token()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await FormWithBothLanguagesAsync(host, Input("a", "A en", "inv-a"));
        var id = (string)setup["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Guid.NewGuid().ToString(),
            ["changeset"] = new JsonObject { ["title"] = "Confirm carry" },
            ["publish"] = true,
            ["steps"] = new JsonArray(
                new JsonObject
                {
                    ["set"] = id, ["locale"] = "en",
                    ["fields"] = new JsonObject { ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b")) },
                },
                new JsonObject { ["set"] = id, ["locale"] = "nb", ["fields"] = new JsonObject { ["inputs[k:b].label"] = "B nb" } }),
        };
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        var body = new JsonObject { ["plan"] = plan };
        (await agent.PostJson("plans/apply", body.DeepClone())).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);
        var applied = (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(nb));
        Assert.Equal("B nb", (string?)Fields(InputAt(nb, "b"))["label"]);
        Assert.Equal("B en", (string?)Fields(InputAt(await EntryAsync(host, id, "en"), "b"))["label"]);
    }

    [Fact]
    public async Task Create_duplicate_and_addLocale_name_no_other_language_changed()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", Input("a", "A en", "inv-a")))).Expect(HttpStatusCode.Created).Json;
        Assert.Empty(created["otherLocales"]!.AsArray());
        var id = (string)created["entry"]!["id"]!;
        var added = (await AddLocaleAsync(host, id, "nb", fields: new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) }))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Empty(added["otherLocales"]!.AsArray());
        var copy = (await host.Authoring.PostJson($"entries/{id}/duplicate")).Expect(HttpStatusCode.Created).Json;
        Assert.Empty(copy["otherLocales"]!.AsArray());
        var copyId = (string)copy["entry"]!["id"]!;
        Assert.Equal("A en", (string?)Fields(InputAt(await EntryAsync(host, copyId, "en"), "a"))["label"]);
        Assert.Equal("A nb", (string?)Fields(InputAt(await EntryAsync(host, copyId, "nb"), "a"))["label"]);
    }

    [Fact]
    public async Task Ops_that_insert_without_a_key_get_a_new_key_and_do_not_reuse_removed_keys()
    {
        await using var host = await Hosts.StartAsync();
        var enInputs = new JsonArray(
            Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Option 1 en"), Option("o2", "v2", "Option 2 en"))),
            Input("b", "B en", "inv-b"));
        var created = (await host.Authoring.PostJson("entries", Form("Form", enInputs.OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone()).ToArray())))
            .Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(
                Input("a", "A nb", "inv-a", options: new JsonArray(Option("o1", "v1", "Option 1 nb"), Option("o2", "v2", "Option 2 nb"))),
                Input("b", "B nb", "inv-b")),
        })).Expect(HttpStatusCode.Created);

        var topBody = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" },
                new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Keyless(Input("ignored", "New en", "inv-new")) }),
        };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)topBody.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(dry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var dryKeys = Keys(dry["entry"]!);
        Assert.Equal("a", dryKeys[0]);
        Assert.NotNull(dryKeys[1]);
        Assert.NotEqual("b", dryKeys[1]);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));

        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)topBody.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var en = await EntryAsync(host, id, "en");
        var enKeys = Keys(en);
        Assert.Equal("a", enKeys[0]);
        Assert.NotNull(enKeys[1]);
        Assert.NotEqual("b", enKeys[1]);
        var added = InputAt(en, enKeys[1]!);
        Assert.Equal(("New en", "inv-new"), ((string?)Fields(added)["label"], (string?)Fields(added)["name"]));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(enKeys, Keys(nb));
        var nbAdded = InputAt(nb, enKeys[1]!);
        Assert.Equal((null, "inv-new"), ((string?)Fields(nbAdded)["label"], (string?)Fields(nbAdded)["name"]));
        Assert.True(await CheckpointHoldsAsync(host, id, "en", "B en"));
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "B nb"));

        var nestedBody = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "remove", ["path"] = "inputs[k:a].options", ["key"] = "o2" },
                new JsonObject { ["op"] = "insert", ["path"] = "inputs[k:a].options", ["value"] = Keyless(Option("ignored", "v3", "New option en")) }),
        };
        var nestedDry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)nestedBody.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(nestedDry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var nestedDryKeys = Fields(InputAt(nestedDry["entry"]!, "a"))["options"]!.AsArray().Select(o => (string?)o!["key"]).ToList();
        Assert.Equal("o1", nestedDryKeys[0]);
        Assert.NotNull(nestedDryKeys[1]);
        Assert.NotEqual("o2", nestedDryKeys[1]);

        var nested = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)nestedBody.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(nested["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        en = await EntryAsync(host, id, "en");
        var enOptions = Fields(InputAt(en, "a"))["options"]!.AsArray();
        var nestedNewKey = enOptions[1]!["key"]?.GetValue<string>();
        Assert.NotNull(nestedNewKey);
        Assert.NotEqual("o2", nestedNewKey);
        Assert.Equal("o1", enOptions[0]!["key"]?.GetValue<string>());
        Assert.Equal("New option en", (string?)enOptions[1]!["fields"]!["text"]);
        var nbOptions = Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["options"]!.AsArray();
        Assert.Equal(["o1", nestedNewKey], nbOptions.Select(o => (string?)o!["key"]));
        Assert.Null((string?)nbOptions[1]!["fields"]!["text"]);
        Assert.True(await CheckpointHoldsAsync(host, id, "en", "Option 2 en"));
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "Option 2 nb"));
    }

    [Fact]
    public async Task A_move_with_a_keyless_replacement_does_not_pair_the_replacement_with_the_moved_key()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form",
            Input("a", "A en", "inv-a", options: new JsonArray(Option("p", "value-p", "P en"))),
            Input("b", "B en", "inv-b")))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(
                Input("a", "A nb", "inv-a", options: new JsonArray(Option("p", "value-p", "P nb"))),
                Input("b", "B nb", "inv-b")),
        })).Expect(HttpStatusCode.Created);

        var set = new JsonObject
        {
            ["inputs"] = new JsonArray(
                Input("a", "A en", "inv-a", options: new JsonArray(Keyless(Option("ignored", "new-value", "New en")))),
                Input("b", "B en", "inv-b", options: new JsonArray(Option("p", "value-p", "P en moved")))),
        };
        var body = new JsonObject { ["locale"] = "en", ["target"] = "shared", ["set"] = set };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Contains(dry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var dryNew = Fields(InputAt(dry["entry"]!, "a"))["options"]![0]!["key"]?.GetValue<string>();
        Assert.NotNull(dryNew);
        Assert.NotEqual("p", dryNew);

        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var en = await EntryAsync(host, id, "en");
        var newKey = Fields(InputAt(en, "a"))["options"]![0]!["key"]?.GetValue<string>();
        Assert.NotNull(newKey);
        Assert.NotEqual("p", newKey);
        Assert.Equal("p", Fields(InputAt(en, "b"))["options"]![0]!["key"]?.GetValue<string>());
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(newKey, Fields(InputAt(nb, "a"))["options"]![0]!["key"]?.GetValue<string>());
        Assert.Null((string?)Fields(InputAt(nb, "a"))["options"]![0]!["fields"]!["text"]);
        Assert.Equal("p", Fields(InputAt(nb, "b"))["options"]![0]!["key"]?.GetValue<string>());
        Assert.Equal("P nb", (string?)Fields(InputAt(nb, "b"))["options"]![0]!["fields"]!["text"]);
    }

    [Fact]
    public async Task A_carry_that_uses_a_key_twice_in_another_language_is_refused_whole()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", Input("a", "A en", "inv-a")))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")),
            ["ordinary"] = new JsonArray(Input("x", "X nb", "inv-x")),
        })).Expect(HttpStatusCode.Created);
        var body = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("x", "X en", "inv-x") }),
        };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone()))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("'nb'", (string?)dry["detail"]);
        Assert.Contains("'x'", (string?)dry["detail"]);
        var real = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone()))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("'nb'", (string?)real["detail"]);
        Assert.Contains("'x'", (string?)real["detail"]);
        Assert.Equal((string?)dry["detail"], (string?)real["detail"]);
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "en")));
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal(["x"], nb["fields"]!["ordinary"]!.AsArray().Select(i => (string?)i!["key"]));
    }

    [Fact]
    public async Task A_replaced_component_text_is_checkpointed()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form", Input("a", "A en", "inv-a", extra: Extra("e1", "Note en", "code")))))
            .Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, id, "nb", fields: new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a", extra: Extra("e1", "Note nb", "code"))),
        })).Expect(HttpStatusCode.Created);
        var changeset = await Cs.CreateAsync(host, "Clear extra");
        (await PatchAsync(host, id, "en", new JsonObject { ["inputs[k:a].extra"] = null }, changeset)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        // Publishing the removal carries it to nb's shared draft too, and nb's text is checkpointed first (rule 13).
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "Note nb"));
        Assert.Null(Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["extra"]);

        var body = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:a].extra"] = Extra("e2", "Note en again", "code") },
        };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(dry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");

        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var nbExtra = Fields(InputAt(await EntryAsync(host, id, "nb"), "a"))["extra"]!.AsObject();
        Assert.Equal("e2", (string?)nbExtra["key"]);
        Assert.Null((string?)nbExtra["fields"]!["note"]);
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "Note nb"));
    }

    [Fact]
    public async Task A_child_of_a_moved_item_sent_without_a_key_keeps_its_stored_key_and_warns()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", Form("Form",
            Input("a", "A en", "inv-a", options: new JsonArray(NestedOption("p", "value-p", "P en", Option("c", "value-c", "Child en")))),
            Input("b", "B en", "inv-b")))).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
        {
            ["title"] = "Skjema",
            ["inputs"] = new JsonArray(
                Input("a", "A nb", "inv-a", options: new JsonArray(NestedOption("p", "value-p", "P nb", Option("c", "value-c", "Child nb")))),
                Input("b", "B nb", "inv-b")),
        })).Expect(HttpStatusCode.Created);

        var body = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["inputs"] = new JsonArray(
                    Input("a", "A en", "inv-a"),
                    Input("b", "B en", "inv-b", options: new JsonArray(NestedOption("p", "value-p", "P en moved", Keyless(Option("ignored", "value-c", "Child en moved")))))),
            },
        };
        var dry = (await host.Authoring.PatchJson($"entries/{id}?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(dry["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Contains(dry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var dryMoved = Fields(InputAt(dry["entry"]!, "b"))["options"]![0]!.AsObject();
        Assert.Equal("c", Fields(dryMoved)["options"]![0]!["key"]?.GetValue<string>());

        var written = (await host.Authoring.PatchJson($"entries/{id}", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(written["warnings"]!.AsArray(), w => (string?)w!["code"] == "matchedListKeys");
        Assert.Contains(written["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Empty(Fields(InputAt(nb, "a"))["options"]!.AsArray());
        var nbMoved = Fields(InputAt(nb, "b"))["options"]![0]!.AsObject();
        var nbChild = Fields(nbMoved)["options"]![0]!.AsObject();
        Assert.Equal("c", (string?)nbChild["key"]);
        Assert.Equal("Child nb", (string?)nbChild["fields"]!["text"]);
    }

    [Fact]
    public async Task An_ordinary_lists_nested_path_without_keys_gets_new_keys_and_a_whole_list_keeps_them_by_position()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(),
                ["ordinary"] = new JsonArray(Input("a", "A en", "inv-a", options: new JsonArray(Option("o1", "v1", "Option en")))),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;

        var nested = (await PatchAsync(host, id, "en", new JsonObject
        {
            ["ordinary[k:a].options"] = new JsonArray(Keyless(Option("ignored", "v1", "Option en"))),
        })).Expect(HttpStatusCode.OK).Json;
        var first = nested["entry"]!["fields"]!["ordinary"]![0]!["fields"]!["options"]![0]!;
        var newKey = first["key"]?.GetValue<string>();
        Assert.NotNull(newKey);
        Assert.NotEqual("o1", newKey);
        Assert.DoesNotContain(nested["warnings"]?.AsArray() ?? [], w => (string?)w!["code"] == "matchedListKeys");

        var wholeItem = Keyless(Input("ignored", "A en", "inv-a", options: new JsonArray(Keyless(Option("ignored", "v1", "Option en")))));
        var whole = (await PatchAsync(host, id, "en", new JsonObject { ["ordinary"] = new JsonArray(wholeItem) }))
            .Expect(HttpStatusCode.OK).Json;
        var item = whole["entry"]!["fields"]!["ordinary"]![0]!;
        Assert.Equal("a", (string?)item["key"]);
        Assert.Equal(newKey, item["fields"]!["options"]![0]!["key"]?.GetValue<string>());
        Assert.DoesNotContain(whole["warnings"]?.AsArray() ?? [], w => (string?)w!["code"] == "matchedListKeys");
    }

    [Fact]
    public async Task A_nested_list_sent_without_keys_keeps_its_keys_when_the_patch_changes_the_outer_list()
    {
        await using var host = await Hosts.StartAsync();

        async Task<string> SetupAsync()
        {
            var created = (await host.Authoring.PostJson("entries", Form("Form", NestedInput("a", "en")))).Expect(HttpStatusCode.Created).Json;
            var id = (string)created["entry"]!["id"]!;
            (await AddLocaleAsync(host, id, "nb", "en", new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(NestedInput("a", "nb")),
            })).Expect(HttpStatusCode.Created);
            return id;
        }

        async Task<JsonNode> SendAsync(string id, JsonObject body, bool dry)
        {
            var path = $"entries/{id}" + (dry ? "?dryRun=true" : "");
            return (await host.Authoring.PatchJson(path, (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK).Json;
        }

        static void Positional(JsonNode response)
        {
            var warnings = response["warnings"]?.AsArray() ?? [];
            Assert.Contains(warnings, w => (string?)w!["code"] == "matchedListKeys" &&
                ((string?)w["message"] ?? "").Contains("took the stored keys by position and type", StringComparison.Ordinal));
            Assert.DoesNotContain(warnings, w => (string?)w!["code"] == "matchedListKeys" &&
                ((string?)w["message"] ?? "").Contains("goes away", StringComparison.Ordinal));
        }

        static JsonArray Options(JsonNode entry) => Fields(InputAt(entry, "a"))["options"]!.AsArray();

        // An op on the outer list and a nested options list set by its path without keys.
        var firstId = await SetupAsync();
        var firstEn = await EntryAsync(host, firstId, "en");
        var firstBody = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:a].options"] = KeylessOptions(Options(firstEn)) },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }),
        };
        var firstDry = await SendAsync(firstId, firstBody, dry: true);
        Positional(firstDry);
        var firstDryOptions = Options(firstDry["entry"]!);
        Assert.Equal("o1", (string?)firstDryOptions[0]!["key"]);
        Assert.Equal("c", (string?)firstDryOptions[0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("eo1", (string?)firstDryOptions[0]!["fields"]!["extra"]!["key"]);
        Assert.Contains(firstDry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var firstWritten = await SendAsync(firstId, firstBody, dry: false);
        Positional(firstWritten);
        var firstNb = Fields(InputAt(await EntryAsync(host, firstId, "nb"), "a"));
        Assert.Equal("o1", (string?)firstNb["options"]![0]!["key"]);
        Assert.Equal("Option nb", (string?)firstNb["options"]![0]!["fields"]!["text"]);
        Assert.Equal("c", (string?)firstNb["options"]![0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("Child nb", (string?)firstNb["options"]![0]!["fields"]!["options"]![0]!["fields"]!["text"]);
        Assert.Equal("eo1", (string?)firstNb["options"]![0]!["fields"]!["extra"]!["key"]);
        Assert.Equal("Option extra nb", (string?)firstNb["options"]![0]!["fields"]!["extra"]!["fields"]!["note"]);

        // The same one level deeper: the child list under o1, with the outer list changed by an op.
        var deeperId = await SetupAsync();
        var deeperEn = await EntryAsync(host, deeperId, "en");
        var childOptions = Fields(Options(deeperEn)[0]!.AsObject())["options"]!.AsArray();
        var deeperBody = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs[k:a].options[k:o1].options"] = KeylessOptions(childOptions) },
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }),
        };
        var deeperDry = await SendAsync(deeperId, deeperBody, dry: true);
        Positional(deeperDry);
        var deeperDryOptions = Options(deeperDry["entry"]!);
        Assert.Equal("o1", (string?)deeperDryOptions[0]!["key"]);
        Assert.Equal("c", (string?)deeperDryOptions[0]!["fields"]!["options"]![0]!["key"]);
        Assert.Contains(deeperDry["otherLocales"]!.AsArray(), o => (string?)o!["locale"] == "nb");
        var deeperWritten = await SendAsync(deeperId, deeperBody, dry: false);
        Positional(deeperWritten);
        var deeperNb = Fields(InputAt(await EntryAsync(host, deeperId, "nb"), "a"));
        Assert.Equal("Option nb", (string?)deeperNb["options"]![0]!["fields"]!["text"]);
        Assert.Equal("c", (string?)deeperNb["options"]![0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("Child nb", (string?)deeperNb["options"]![0]!["fields"]!["options"]![0]!["fields"]!["text"]);

        // The whole outer list with its keys, while the nested options list is set by path without keys.
        var wholeId = await SetupAsync();
        var wholeEn = await EntryAsync(host, wholeId, "en");
        var wholeBody = new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["set"] = new JsonObject
            {
                ["inputs"] = wholeEn["fields"]!["inputs"]!.DeepClone(),
                ["inputs[k:a].options"] = KeylessOptions(Options(wholeEn)),
            },
        };
        var wholeDry = await SendAsync(wholeId, wholeBody, dry: true);
        Positional(wholeDry);
        Assert.Equal("o1", (string?)Options(wholeDry["entry"]!)[0]!["key"]);
        Assert.Equal("c", (string?)Options(wholeDry["entry"]!)[0]!["fields"]!["options"]![0]!["key"]);
        var wholeWritten = await SendAsync(wholeId, wholeBody, dry: false);
        Positional(wholeWritten);
        Assert.Empty(wholeWritten["otherLocales"]!.AsArray());
        var wholeNb = Fields(InputAt(await EntryAsync(host, wholeId, "nb"), "a"));
        Assert.Equal("o1", (string?)wholeNb["options"]![0]!["key"]);
        Assert.Equal("Option nb", (string?)wholeNb["options"]![0]!["fields"]!["text"]);
        Assert.Equal("c", (string?)wholeNb["options"]![0]!["fields"]!["options"]![0]!["key"]);
        Assert.Equal("Child nb", (string?)wholeNb["options"]![0]!["fields"]!["options"]![0]!["fields"]!["text"]);
    }
}
